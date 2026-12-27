using System.Buffers.Binary;
using System.Reflection;
using Microsoft.Extensions.Options;
using QoderSecs.Core.Messages;
using QoderSecs.Core.Profiles;
using Secs4Net;
using QoderSecs.Core.Localization;

namespace QoderSecs.Core.Connection;

/// <summary>
/// 一条 HSMS 连接。Role 只影响 profile 里的配置，Host 和 Equipment 走同一套代码。
/// 通信记录来自 Secs4Net 的收发回调，因此孤立和迟到的 Secondary 也能看到。
/// </summary>
public sealed class HsmsLink : IAsyncDisposable, ISecsTransportLink
{
    /// <summary>成功文案前缀；是否已发送由 <see cref="SendResult.Status"/> 独立表达。</summary>
    public static readonly string SentPrefix = SecsSession.SentPrefix;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SecsSession _session;
    private bool _slotTaken;

    public HsmsLink()
        : this(new SecsSession())
    {
    }

    /// <summary>ConnectionLink 把同一份会话交给 HSMS 和 SECS-I 共用，记录和日志才不会分成两摞。</summary>
    internal HsmsLink(SecsSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    /// <summary>本端正在主动断开。Secs4Net 会把断开时的取消当错误报上来，靠这个区分措辞。</summary>
    private bool _closing;

    /// <summary>
    /// 在途那一条发送的取消源。断开和「取消等待」都经它叫停等回复，
    /// 取、消、放都在 _gate 里做，界面点取消不会碰上已释放的取消源。
    /// </summary>
    private CancellationTokenSource? _pendingSend;
    private CancellationTokenSource? _cts;
    private Generation? _generation;
    private SemaphoreSlim? _restartSignal;
    private Task? _supervisorTask;
    private bool _recovering;
    private bool _occupiedPending;
    private readonly Queue<DateTime> _prematureFailures = new();
    private SecsMessage? _inFlightMessage;
    private int? _inFlightSystemBytes;

    // Secs4Net 先发字节再调 MessageOut，本机回环时回复的 MessageIn 可能先到：
    // 在途请求的 MessageOut 还没落记录前，先把 Secondary 暂存，等它落完再按顺序补记；
    // 自动回复发送期间同理，把后续入站 Primary 暂存到自动回复出站记录写完再补记。
    private readonly Queue<(int SystemBytes, SecsMessage Message)> _deferredSecondaries = new();
    private readonly Queue<(int SystemBytes, SecsMessage Message)> _deferredPrimaries = new();
    private bool _autoReplyInFlight;

    /// <summary>一次生成的 Secs4Net 连接对象。重连时整代换新，旧代连同它的取消源一起作废。</summary>
    private sealed class Generation
    {
        public required HsmsConnection Connection { get; init; }
        public required SecsGem Gem { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public Task? ReceiveTask { get; set; }
        public bool ReachedConnected;
        public bool ReachedOnline;
        public bool Retired;
    }

    /// <summary>连续的「连上 TCP 但没走到 Select」失败窗口：窗口内累计到这个数就判定对端已被占用，停止自动重连。</summary>
    private const int OccupiedFailureThreshold = 3;

    private static readonly TimeSpan OccupiedFailureWindow = TimeSpan.FromSeconds(30);

    /// <summary>回复被协议层丢弃的那条请求的 SystemBytes，发送收尾时据此换措辞。</summary>
    private int? _discardedReplySystemBytes;

    // Secs4Net 3.1.0 拒收 DeviceId 不符的入站消息、回 S9F1，且不把那条回复交给等待中的发送；
    // DeviceId 是只读属性，跟随对端只能改它的 backing field。版本一变这里就是 null。
    private static readonly FieldInfo? PeerDeviceIdField = typeof(SecsGem).GetField(
        "<DeviceId>k__BackingField",
        BindingFlags.Instance | BindingFlags.NonPublic);

    private bool _followFailureLogged;

    public TranscriptCorrelator Transcript => _session.Transcript;

    /// <summary>当前消息库。界面载入新文件时会整份换掉实例，所以每次要回复时现取。</summary>
    public Func<MessageLibrary?>? LibraryProvider
    {
        get => _session.LibraryProvider;
        set => _session.LibraryProvider = value;
    }

    /// <summary>本次连接的磁盘日志；连接时创建，断开时关闭。没连接时为 null。</summary>
    public TranscriptLog? Log => _session.Log;

    /// <summary>
    /// 会话日志目录怎么来。默认放在 exe 同目录的 QoderSecsData/logs 下按配置和进程区分；
    /// 测试用它指到临时目录。
    /// </summary>
    public Func<ConnectionProfile, string>? SessionDirectoryFactory
    {
        get => _session.SessionDirectoryFactory;
        set => _session.SessionDirectoryFactory = value;
    }

    public LinkPhase Phase => _session.Phase;

    public ConnectionProfile? Profile { get; private set; }

    public event EventHandler<LinkPhase>? PhaseChanged
    {
        add => _session.PhaseChanged += value;
        remove => _session.PhaseChanged -= value;
    }

    /// <summary>线路上实际在用的 DeviceId，跟随对端后才有值；<see cref="Profile"/> 里填的那个不变。</summary>
    public int? EffectiveDeviceId => _session.EffectiveDeviceId;

    public bool CanConnect
    {
        get
        {
            lock (_gate)
            {
                return !_slotTaken;
            }
        }
    }

    public void Connect(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // 参数错误应该在占用连接之前报出来。
        var options = SecsGemOptionsFactory.Create(profile);

        lock (_gate)
        {
            if (_slotTaken)
            {
                throw new InvalidOperationException(Loc.T(
                    "当前已经有一条连接，请先断开。",
                    "A connection is already active; disconnect first.",
                    "이미 연결이 하나 있습니다. 먼저 연결을 끊으세요."));
            }

            // Passive 模式在 HsmsConnection 构造时就会绑定端口，所以要先占位。
            _slotTaken = true;
            _closing = false;
            _recovering = false;
            _occupiedPending = false;
            _prematureFailures.Clear();
        }

        try
        {
            // 记录、日志、配对和自动回复都在共用会话单元里，HSMS 只交自己的连接说明。
            _session.Open(
                profile,
                "HSMS",
                Loc.T($"角色={profile.Role} 模式={profile.Mode} ",
                    $"Role={profile.Role} Mode={profile.Mode} ",
                    $"역할={profile.Role} 모드={profile.Mode} ") +
                Loc.T($"地址={profile.IpAddress}:{profile.Port} DeviceId={profile.DeviceId} T3={profile.T3Seconds}s",
                    $"Addr={profile.IpAddress}:{profile.Port} DeviceId={profile.DeviceId} T3={profile.T3Seconds}s",
                    $"주소={profile.IpAddress}:{profile.Port} DeviceId={profile.DeviceId} T3={profile.T3Seconds}s"));

            var cts = new CancellationTokenSource();
            var signal = new SemaphoreSlim(0, 1);
            lock (_gate)
            {
                _cts = cts;
                _restartSignal = signal;
                Profile = profile;
            }

            StartGeneration(profile, cts.Token, signal);
            lock (_gate)
            {
                _supervisorTask = Task.Run(() => SuperviseAsync(profile, cts.Token, signal), CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            // 字段要在抛出之前同步摘干净：端口清理是后台跑的，
            // 用户改完 IP 马上重点「连接」时，新的连接不能被这次残留的清理碰掉。
            CancellationTokenSource? failedCts;
            SemaphoreSlim? failedSignal;
            Task? failedSupervisor;
            lock (_gate)
            {
                failedCts = _cts;
                failedSignal = _restartSignal;
                failedSupervisor = _supervisorTask;
                _cts = null;
                _restartSignal = null;
                _supervisorTask = null;
                _slotTaken = false;
                _closing = true;
                Profile = null;
            }

            var failedGeneration = DetachGeneration();
            failedCts?.Cancel();
            failedGeneration?.Cts.Cancel();
            _ = CleanupAfterFailedStartAsync(failedGeneration, failedSupervisor, failedSignal, failedCts);
            _session.AbortOpenAsync(Loc.T(
                $"会话开始失败：{ex.Message}",
                $"Failed to start session: {ex.Message}",
                $"세션 시작 실패: {ex.Message}")).AsTask().GetAwaiter().GetResult();
            _session.SetPhase(LinkPhase.Offline);
            throw new InvalidOperationException(DescribeStartFailure(profile, ex), ex);
        }
    }

    /// <summary>
    /// 新建一代 Secs4Net 对象。Secs4Net 3.1.0 在 Retry 时会不取消旧循环再 Start 一次，
    /// 同一对象反复 Retry 会长出成倍的连接循环；所以每次重连都换新对象，旧代由监督循环统一收尾。
    /// </summary>
    private void StartGeneration(ConnectionProfile profile, CancellationToken linkToken, SemaphoreSlim signal)
    {
        var options = SecsGemOptionsFactory.Create(profile);
        var holder = Options.Create(options);
        var logger = new TranscriptLogger(this);
        var connection = new HsmsConnection(holder, logger);
        SecsGem? gem = null;
        var generationCts = CancellationTokenSource.CreateLinkedTokenSource(linkToken);
        try
        {
            gem = new SecsGem(holder, connection, logger);
            var generation = new Generation
            {
                Connection = connection,
                Gem = gem,
                Cts = generationCts
            };

            connection.ConnectionChanged += (_, state) => OnConnectionChanged(generation, state, signal);

            lock (_gate)
            {
                if (linkToken.IsCancellationRequested || _closing)
                {
                    throw new OperationCanceledException(linkToken);
                }

                _generation = generation;
            }

            connection.Start(generationCts.Token);
            generation.ReceiveTask = Task.Run(
                () => PumpAsync(gem, generationCts.Token),
                CancellationToken.None);
        }
        catch
        {
            lock (_gate)
            {
                if (_generation is not null && ReferenceEquals(_generation.Cts, generationCts))
                {
                    _generation = null;
                }
            }

            generationCts.Cancel();
            gem?.Dispose();
            try
            {
                connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // 启动失败或取消途中，收尾异常没有额外信息。
            }

            generationCts.Dispose();
            throw;
        }
    }

    private Generation? DetachGeneration()
    {
        lock (_gate)
        {
            var generation = _generation;
            _generation = null;
            return generation;
        }
    }

    /// <summary>
    /// 收起一代连接，返回收尾异常（没有异常返回 null）。调用方已经把它从字段上摘掉了。
    /// </summary>
    private static async Task<Exception?> CleanupGenerationAsync(Generation generation)
    {
        Exception? failure = null;
        try
        {
            generation.Cts.Cancel();
            if (generation.ReceiveTask is not null)
            {
                try
                {
                    await generation.ReceiveTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            generation.Gem.Dispose();
            await generation.Connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            generation.Cts.Dispose();
        }

        return failure;
    }

    private async Task CleanupAfterFailedStartAsync(
        Generation? generation,
        Task? supervisor,
        SemaphoreSlim? signal,
        CancellationTokenSource? cts)
    {
        try
        {
            if (supervisor is not null)
            {
                await supervisor.ConfigureAwait(false);
            }

            if (generation is not null)
            {
                await CleanupGenerationAsync(generation).ConfigureAwait(false);
            }

            cts?.Dispose();
            signal?.Dispose();
        }
        catch (Exception)
        {
            // Start 已经失败，清理时的异常不携带额外信息，真正的原因由 Start 的异常给出。
        }
    }

    /// <summary>
    /// 单一监督循环：一代 retired（对端断开、T6/T7 超时、解码器报错、Select 被拒等）后由这里收尾，
    /// 再按 Active 的 T5（Passive 短一些）只建下一代，绝不让两代同时跑。
    /// </summary>
    private async Task SuperviseAsync(ConnectionProfile profile, CancellationToken linkToken, SemaphoreSlim signal)
    {
        try
        {
            while (!linkToken.IsCancellationRequested)
            {
                await signal.WaitAsync(linkToken).ConfigureAwait(false);

                // Retry 事件是在 Secs4Net 自己的 CommunicationStateChanging 里同步发出来的，
                // 让它的 Disconnect/Start 先跑完再动对象，避免和它自己的清理撞车。
                await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);

                var generation = DetachGeneration();
                Exception? teardownFailure = null;
                if (generation is not null)
                {
                    teardownFailure = await CleanupGenerationAsync(generation).ConfigureAwait(false);
                }

                if (teardownFailure is not null)
                {
                    Log?.EnqueueDetail(
                        Loc.T(
                            $"连接对象收尾时抛了 {teardownFailure.GetType().Name}：{teardownFailure.Message}；本端已按断开处理。",
                            $"Connection teardown threw {teardownFailure.GetType().Name}: {teardownFailure.Message}; treating the link as disconnected.",
                            $"연결 정리 중 {teardownFailure.GetType().Name} 예외: {teardownFailure.Message}; 로컬에서는 연결이 끊긴 것으로 처리합니다."));
                }

                if (linkToken.IsCancellationRequested)
                {
                    return;
                }

                bool occupied;
                int failures;
                lock (_gate)
                {
                    failures = _prematureFailures.Count;
                    occupied = _occupiedPending;
                }

                if (occupied)
                {
                    Log?.EnqueueDetail(
                        failures > 0
                            ? Loc.T(
                                $"连续 {failures} 次 TCP 连通后没能完成 Select，判定对端已被另一台主机占用，",
                                $"{failures} consecutive TCP connects failed to complete Select; the peer is likely used by another host. ",
                                $"TCP 연결 후 Select를 완료하지 못한 상태가 {failures}회 연속되었습니다. 상대가 다른 호스트에 사용 중인 것으로 판단합니다. ")
                              + Loc.T(
                                "停止自动重连；请确认后点「断开」再重连。",
                                "Auto-reconnect stopped; check and click Disconnect, then reconnect.",
                                "자동 재연결을 중지했습니다. 확인 후 '연결 끊기'를 누른 뒤 다시 연결하세요.")
                            : Loc.T(
                                "判定连接已被占用，停止自动重连；请确认后点「断开」再重连。",
                                "Connection is in use; auto-reconnect stopped. Check and click Disconnect, then reconnect.",
                                "연결이 사용 중인 것으로 판단해 자동 재연결을 중지했습니다. 확인 후 '연결 끊기'를 누른 뒤 다시 연결하세요."));
                    _session.SetPhase(LinkPhase.Occupied);
                    return;
                }

                _session.SetPhase(_session.WasOnline ? LinkPhase.PeerLost : LinkPhase.Retrying);

                var delay = profile.Mode == ConnectionMode.Passive
                    ? TimeSpan.FromMilliseconds(200)
                    : TimeSpan.FromSeconds(Math.Max(1, profile.T5Seconds));

                while (!linkToken.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(delay, linkToken).ConfigureAwait(false);
                        StartGeneration(profile, linkToken, signal);
                        break;
                    }
                    catch (OperationCanceledException) when (linkToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        Log?.EnqueueDetail(
                            Loc.T(
                            $"重新建立连接失败：{exception.GetType().Name} {exception.Message}",
                            $"Reconnect failed: {exception.GetType().Name} {exception.Message}",
                            $"재연결 실패: {exception.GetType().Name} {exception.Message}"));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (linkToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log?.EnqueueDetail(Loc.T(
                $"连接监督循环异常结束：{exception.GetType().Name} {exception.Message}",
                $"Connection supervisor ended with an error: {exception.GetType().Name} {exception.Message}",
                $"연결 감시 루프 비정상 종료: {exception.GetType().Name} {exception.Message}"));
        }
        finally
        {
            var generation = DetachGeneration();
            if (generation is not null)
            {
                await CleanupGenerationAsync(generation).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisconnectAsync()
    {
        CancellationTokenSource? cts;
        Task? supervisor;
        SemaphoreSlim? signal;
        bool hadLink;

        lock (_gate)
        {
            cts = _cts;
            supervisor = _supervisorTask;
            signal = _restartSignal;
            _cts = null;
            _supervisorTask = null;
            _restartSignal = null;
            _slotTaken = false;
            _closing = true;
            Profile = null;
            hadLink = cts is not null;
        }

        if (!hadLink)
        {
            // 没有活连接（没连过、或已经断过）：只剩收尾。
            // CloseAsync 会先把还挂着「等待回复」的记录落到「连接已断开」，再关日志。
            await _session.CloseAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            _session.SetPhase(LinkPhase.Disconnecting);
            cts!.Cancel();

            if (supervisor is not null)
            {
                await supervisor.ConfigureAwait(false);
            }
            else
            {
                var generation = DetachGeneration();
                if (generation is not null)
                {
                    generation.Cts.Cancel();
                    var teardownFailure = await CleanupGenerationAsync(generation).ConfigureAwait(false);
                    if (teardownFailure is not null)
                    {
                        Log?.EnqueueDetail(
                            Loc.T(
                            $"连接对象收尾时抛了 {teardownFailure.GetType().Name}：{teardownFailure.Message}；本端已按断开处理。",
                            $"Connection teardown threw {teardownFailure.GetType().Name}: {teardownFailure.Message}; treating the link as disconnected.",
                            $"연결 정리 중 {teardownFailure.GetType().Name} 예외: {teardownFailure.Message}; 로컬에서는 연결이 끊긴 것으로 처리합니다."));
                    }
                }
            }
        }
        finally
        {
            // 清理必须跑完：漏掉 connection.DisposeAsync()，Passive 模式下端口会一直被占着，
            // 再点连接只会得到「地址已在使用」，用户看不出来是上一次没清干净。
            cts?.Dispose();
            signal?.Dispose();

            // 把还挂着的记录落到「连接已断开」，这几条状态变化要写进本次会话的 detail.log，
            // 所以日志留到最后再关。
            await _session.CloseAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => DisconnectAsync();

    /// <summary>
    /// 发送一条消息。带 W 位时等对方回复，T3 到点、本端断开或取消等待都会叫停，
    /// 三种落定的说法不一样，所以返回值直接写进界面状态栏。
    /// </summary>
    public async Task<SendResult> SendAsync(SecsMessage message, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        SecsGem gem;
        CancellationTokenSource linkCancellation;
        CancellationToken generationToken;
        lock (_gate)
        {
            if (_generation is null || _cts is null)
            {
                throw new InvalidOperationException(Loc.T(
                "尚未连接，不能发送。",
                "Not connected; cannot send.",
                "연결되어 있지 않아 보낼 수 없습니다."));
            }

            gem = _generation.Gem;
            linkCancellation = _cts;
            generationToken = _generation.Cts.Token;
        }

        // 等回复必须连着这条连接的生命周期：Secs4Net 只在回复到达或 T3 到点时落定，
        // T3 能配到 86400 秒，不取消就把发送闸门一直握着，界面会读成「按键变灰不能操作」。
        // 代 token 也挂上：重连时旧代被换掉，挂在旧代上的等待要立刻结束。
        var sendCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellation,
            linkCancellation.Token,
            generationToken);
        var header = new SecsHeader(message.S, message.F, message.ReplyExpected, message.Name);
        try
        {
            await _sendGate.WaitAsync(sendCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            sendCancellation.Dispose();
            return NotSentText(header, linkCancellation);
        }

        // 拿到闸门才算在途：闸门一次只放一条出去，所以「取消等待」取消的必然是正在等回复的那一条，
        // 不会误伤还排在后面的发送。
        lock (_gate)
        {
            _pendingSend = sendCancellation;
        }

        try
        {
            // 出站回调对所有消息都会触发（阶段 4 的自动回复也是），只能靠引用相等认领本次请求。
            lock (_gate)
            {
                _inFlightMessage = message;
                _inFlightSystemBytes = null;
            }

            SecsMessage? reply;
            try
            {
                // 编码和出站回调都在 gem.SendAsync 的同步段里跑，大消息的 SML 落盘也在那里，
                // 所以整段扔到线程池上：界面调进来时不能被这条消息的体积卡住。
                reply = await Task.Run(() => gem.SendAsync(message, sendCancellation.Token), sendCancellation.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SecsException or OperationCanceledException or ObjectDisposedException)
            {
                int? systemBytes;
                int? discarded;
                lock (_gate)
                {
                    systemBytes = _inFlightSystemBytes;
                    discarded = _discardedReplySystemBytes;
                    _discardedReplySystemBytes = null;
                }

                if (exception.Message.Contains("T3", StringComparison.OrdinalIgnoreCase) && systemBytes is { } timedOut)
                {
                    Transcript.MarkTimedOut(timedOut, DateTimeOffset.Now);
                    Log?.EnqueueDetail(
                        Loc.T(
                        $"T3 超时 {header.Signature} sys={timedOut:X8}：等待回复超过 {Profile?.T3Seconds ?? 0} 秒",
                        $"T3 timeout {header.Signature} sys={timedOut:X8}: waited over {Profile?.T3Seconds ?? 0}s for reply",
                        $"T3 타임아웃 {header.Signature} sys={timedOut:X8}: 응답 대기 {Profile?.T3Seconds ?? 0}초 초과"));
                    return SendResult.Failed(
                        $"{header.Signature} 等待回复超时（T3 {Profile?.T3Seconds ?? 0} 秒）。",
                        $"{header.Signature} reply timed out (T3 {Profile?.T3Seconds ?? 0}s).",
                        $"{header.Signature} 응답 대기 시간 초과(T3 {Profile?.T3Seconds ?? 0}초).");
                }

                if (exception is OperationCanceledException)
                {
                    if (systemBytes is { } abandoned)
                    {
                        if (discarded == abandoned)
                        {
                            Log?.EnqueueDetail(Loc.T(
                                $"回复被丢弃 {header.Signature} sys={abandoned:X8}：",
                                $"Reply dropped {header.Signature} sys={abandoned:X8}: ",
                                $"응답 폐기 {header.Signature} sys={abandoned:X8}: ")
                                + Loc.T(
                                "对端 DeviceId 不符，协议层没把回复交给这次发送；已跟随对端，重发这一条即可",
                                "peer DeviceId mismatch; the protocol layer did not deliver the reply to this send. Peer DeviceId is now followed; resend this message.",
                                "상대 DeviceId 불일치로 프로토콜 계층이 이 응답을 전달하지 않았습니다. 상대 DeviceId를 따르도록 바꿨으니 이 메시지를 다시 보내세요."));
                            return SendResult.Failed(
                                $"{header.Signature} 的回复被协议层丢弃（DeviceId 不符），已跟随对端，请重发。",
                                $"{header.Signature} reply was dropped by the protocol layer (DeviceId mismatch); peer DeviceId is now followed, please resend.",
                                $"{header.Signature} 응답이 프로토콜 계층에서 폐기되었습니다(DeviceId 불일치). 상대 DeviceId를 따랐으니 다시 보내세요.");
                        }

                        if (generationToken.IsCancellationRequested && !linkCancellation.IsCancellationRequested)
                        {
                            Log?.EnqueueDetail(Loc.T(
                                $"连接中断，不再等 {header.Signature} sys={abandoned:X8} 的回复",
                                $"Connection interrupted; no longer waiting for reply to {header.Signature} sys={abandoned:X8}",
                                $"연결 중단으로 {header.Signature} sys={abandoned:X8} 응답 대기를 중단합니다"));
                            return SendResult.Sent(
                                $"{SentPrefix} {header.Signature}，连接中断，没等到回复。",
                                $"{SentPrefix} {header.Signature}, connection interrupted before reply.",
                                $"{SentPrefix} {header.Signature}, 연결이 중단되어 응답을 받지 못했습니다.");
                        }

                        return AbandonWaitResult(header, abandoned, linkCancellation);
                    }

                    // 还没上线就被叫停（排在闸门后面、或断开正好赶在发送之前）。
                    Log?.EnqueueDetail(Loc.T(
                        $"未发出 {header.Signature}：{StopReason(linkCancellation)}",
                        $"Not sent {header.Signature}: {StopReason(linkCancellation)}",
                        $"미송신 {header.Signature}: {StopReason(linkCancellation)}"));
                    return NotSentText(header, linkCancellation);
                }

                if (generationToken.IsCancellationRequested && !linkCancellation.IsCancellationRequested)
                {
                    Log?.EnqueueDetail(Loc.T(
                        $"连接中断 {header.Signature}：{exception.Message}",
                        $"Connection interrupted {header.Signature}: {exception.Message}",
                        $"연결 중단 {header.Signature}: {exception.Message}"));
                    return SendResult.Failed(
                        $"{header.Signature} 发送中断：连接已换了一代。",
                        $"{header.Signature} send interrupted: the connection generation changed.",
                        $"{header.Signature} 전송 중단: 연결 세대가 바뀌었습니다.");
                }

                Log?.EnqueueDetail(Loc.T(
                    $"发送失败 {header.Signature}：{exception.Message}",
                    $"Send failed {header.Signature}: {exception.Message}",
                    $"전송 실패 {header.Signature}: {exception.Message}"));
                return SendResult.Failed(
                    $"{header.Signature} 发送失败：{exception.Message}",
                    $"{header.Signature} send failed: {exception.Message}",
                    $"{header.Signature} 전송 실패: {exception.Message}");
            }

            if (reply is null)
            {
                return SendResult.Sent(
                    $"{SentPrefix} {header.Signature}。",
                    $"{SentPrefix} {header.Signature}.",
                    $"{SentPrefix} {header.Signature}.");
            }

            using (reply)
            {
                var replyHeader = new SecsHeader(reply.S, reply.F, reply.ReplyExpected);
                return SendResult.Sent(
                    $"{SentPrefix} {header.Signature}，收到 {replyHeader.Signature}。",
                    $"{SentPrefix} {header.Signature}, received {replyHeader.Signature}.",
                    $"{SentPrefix} {header.Signature}, {replyHeader.Signature} 수신.");
            }
        }
        finally
        {
            List<(int SystemBytes, SecsMessage Message)>? orphaned = null;
            lock (_gate)
            {
                _inFlightMessage = null;
                _inFlightSystemBytes = null;
                if (_deferredSecondaries.Count > 0)
                {
                    orphaned = [.. _deferredSecondaries];
                    _deferredSecondaries.Clear();
                }
            }

            foreach (var (systemBytes, deferred) in orphaned ?? [])
            {
                _session.Record(SecsDirection.In, systemBytes, deferred);
            }

            DisposePendingSend(sendCancellation);
            _sendGate.Release();
        }
    }

    /// <summary>
    /// 取消正在等回复的那条发送。消息已经上线了，取消掉的只是「等」这件事：
    /// 记录落到已取消等待，闸门立刻放开，发送按键跟着恢复。没有等待中的发送时返回 false。
    /// </summary>
    public bool CancelPendingSend()
    {
        lock (_gate)
        {
            if (_pendingSend is null)
            {
                return false;
            }

            _pendingSend.Cancel();
            return true;
        }
    }

    private void DisposePendingSend(CancellationTokenSource sendCancellation)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_pendingSend, sendCancellation))
            {
                _pendingSend = null;
            }

            // 取消源和它的释放都在同一把锁里，CancelPendingSend 不会碰见已释放的对象。
            sendCancellation.Dispose();
        }
    }

    private SendResult AbandonWaitResult(SecsHeader header, int systemBytes, CancellationTokenSource linkCancellation)
    {
        // 两种叫停都返回 SendStatus.Sent：消息确实上线了，界面不写成红色报错。
        // 原文仍保留「已发出」前缀，确保三种语言的状态栏文案不变。
        // 断开叫停的不改写记录：DisconnectAsync 收尾时统一落到「连接已断开」。
        if (linkCancellation.IsCancellationRequested)
        {
            Log?.EnqueueDetail(Loc.T(
                $"连接已断开，不再等 {header.Signature} sys={systemBytes:X8} 的回复",
                $"Disconnected; no longer waiting for reply to {header.Signature} sys={systemBytes:X8}",
                $"연결이 끊겨 {header.Signature} sys={systemBytes:X8} 응답 대기를 중단합니다"));
            return SendResult.Sent(
                $"{SentPrefix} {header.Signature}，连接已断开，没等到回复。",
                $"{SentPrefix} {header.Signature}, disconnected before reply.",
                $"{SentPrefix} {header.Signature}, 연결이 끊겨 응답을 받지 못했습니다.");
        }

        Transcript.MarkWaitAbandoned(systemBytes, DateTimeOffset.Now);
        Log?.EnqueueDetail(Loc.T(
                $"取消等待 {header.Signature} sys={systemBytes:X8} 的回复",
                $"Wait cancelled for reply to {header.Signature} sys={systemBytes:X8}",
                $"{header.Signature} sys={systemBytes:X8} 응답 대기 취소"));
        return SendResult.Sent(
                $"{SentPrefix} {header.Signature}，已取消等待回复。",
                $"{SentPrefix} {header.Signature}, wait for reply cancelled.",
                $"{SentPrefix} {header.Signature}, 응답 대기를 취소했습니다.");
    }

    private static SendResult NotSentText(SecsHeader header, CancellationTokenSource linkCancellation) =>
        SendResult.Failed(
            $"{header.Signature} 未发出：{StopReason(linkCancellation)}。",
            $"{header.Signature} not sent: {StopReason(linkCancellation)}.",
            $"{header.Signature} 미송신: {StopReason(linkCancellation)}.");

    private static string StopReason(CancellationTokenSource linkCancellation) =>
        linkCancellation.IsCancellationRequested
            ? Loc.T("连接已断开", "Disconnected", "연결 끊김")
            : Loc.T("已取消等待", "Wait cancelled", "대기 취소");


    private static string DescribeStartFailure(ConnectionProfile profile, Exception ex) =>
        profile.Mode == ConnectionMode.Passive
            ? Loc.T(
                $"无法在 {profile.IpAddress}:{profile.Port} 监听：{ex.Message}",
                $"Cannot listen on {profile.IpAddress}:{profile.Port}: {ex.Message}",
                $"{profile.IpAddress}:{profile.Port}에서 수신 대기할 수 없습니다: {ex.Message}")
            : Loc.T(
                $"无法连接 {profile.IpAddress}:{profile.Port}：{ex.Message}",
                $"Cannot connect to {profile.IpAddress}:{profile.Port}: {ex.Message}",
                $"{profile.IpAddress}:{profile.Port}에 연결할 수 없습니다: {ex.Message}");

    private void OnConnectionChanged(Generation generation, ConnectionState state, SemaphoreSlim signal)
    {
        bool closing;
        lock (_gate)
        {
            closing = _closing;
            if (!ReferenceEquals(_generation, generation) || generation.Retired)
            {
                return;
            }
        }

        // 本端正在断开时，Secs4Net 途中可能报一次 Retry（时序不定）。那不是"正在重连"，
        // 放上去只会把界面刚写好的「已断开。」盖成「正在按 T5 重试」。
        if (closing)
        {
            return;
        }

        LinkPhase? next = null;
        switch (state)
        {
            case ConnectionState.Connecting:
            case ConnectionState.Connected:
                lock (_gate)
                {
                    if (state == ConnectionState.Connected)
                    {
                        generation.ReachedConnected = true;
                    }

                    // 监督循环重建新代期间保持「重连中/对方已断开」，不让状态胶囊来回闪。
                    if (!_recovering)
                    {
                        next = state == ConnectionState.Connected ? LinkPhase.Connected : LinkPhase.Connecting;
                    }
                }
                break;

            case ConnectionState.Selected:
                lock (_gate)
                {
                    generation.ReachedOnline = true;
                    _recovering = false;
                    _prematureFailures.Clear();
                    _occupiedPending = false;
                    next = LinkPhase.Online;
                }
                break;

            case ConnectionState.Retry:
                lock (_gate)
                {
                    if (generation.Retired)
                    {
                        return;
                    }

                    generation.Retired = true;
                    if (generation.ReachedConnected && !generation.ReachedOnline)
                    {
                        RecordPrematureFailureLocked();
                    }

                    _recovering = true;
                    // 上过线又掉回 Connecting/Retry，是对端走了，不是本端正在发起连接。
                    next = _session.WasOnline ? LinkPhase.PeerLost : LinkPhase.Retrying;
                }

                // Retry 是在 Secs4Net 自己的 CommunicationStateChanging 里同步发出来的：
                // 先取消这一代的 token，让库里随后执行的 Start(_stoppingToken) 拿到已取消的 token
                // 不再自行起循环；真正的新一代交给监督循环去建。
                try
                {
                    generation.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                try
                {
                    signal.Release();
                }
                catch (SemaphoreFullException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                break;

            default:
                lock (_gate)
                {
                    if (!_recovering)
                    {
                        next = LinkPhase.Offline;
                    }
                }
                break;
        }

        if (next is { } phase)
        {
            _session.SetPhase(phase);
        }
    }

    private void RecordPrematureFailureLocked()
    {
        var now = DateTime.UtcNow;
        _prematureFailures.Enqueue(now);
        while (_prematureFailures.Count > 0 && now - _prematureFailures.Peek() > OccupiedFailureWindow)
        {
            _prematureFailures.Dequeue();
        }

        if (_prematureFailures.Count >= OccupiedFailureThreshold)
        {
            _occupiedPending = true;
        }
    }

    /// <summary>对端明确回「Communication Already Active」：不必等早夭次数攒满，立刻判定占用并停掉重连。</summary>
    private void MarkOccupiedByPeerRejection()
    {
        Generation? generation;
        SemaphoreSlim? signal;
        lock (_gate)
        {
            if (_closing)
            {
                return;
            }

            if (_occupiedPending && _generation is null)
            {
                return;
            }

            _occupiedPending = true;
            generation = _generation;
            signal = _restartSignal;
            if (generation is not null && !generation.Retired)
            {
                generation.Retired = true;
            }
            else
            {
                generation = null;
            }
        }

        Log?.EnqueueDetail(Loc.T(
            "对端回复 SelectResponse 状态 1（Communication Already Active），判定连接已被占用，停止自动重连",
            "Peer replied SelectResponse status 1 (Communication Already Active); marking connection occupied and stopping auto-reconnect",
            "상대가 SelectResponse 상태 1(Communication Already Active)을 반환해 연결이 사용 중인 것으로 판단하고 자동 재연결을 중지합니다"));
        if (generation is not null)
        {
            try
            {
                generation.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            if (signal is not null)
            {
                try
                {
                    signal.Release();
                }
                catch (SemaphoreFullException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task PumpAsync(ISecsGem gem, CancellationToken cancellation)
    {
        try
        {
            await foreach (var request in gem.GetPrimaryMessageAsync(cancellation).ConfigureAwait(false))
            {
                // 串行：一条回完再收下一条。模拟器不需要并发回复。
                await ReplyAsync(request, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception exception)
        {
            // 管线自己断了也不能把异常抛回 Task.Run：断开时 await receiveTask 只认 OperationCanceledException，
            // 别的异常会从 DisconnectAsync 冒到界面上，用户看到的是一句莫名其妙的错误。
            Log?.EnqueueDetail(Loc.T(
                $"接收管线异常结束：{exception.GetType().Name} {exception.Message}",
                $"Receive pipeline ended with an error: {exception.GetType().Name} {exception.Message}",
                $"수신 파이프라인 비정상 종료: {exception.GetType().Name} {exception.Message}"));
        }
    }

    /// <summary>
    /// 只有库里给这条 SxFy 配了 AutoReply 才回；回不出去就把记录标成未自动回复。
    /// 选取、转换和日志都在共用会话单元里，这里只交出 Secs4Net 的事务回复。
    /// </summary>
    private async Task ReplyAsync(PrimaryMessageWrapper request, CancellationToken cancellation)
    {
        using var primary = request.PrimaryMessage;
        lock (_gate)
        {
            _autoReplyInFlight = true;
        }

        try
        {
            await _session.AutoReplyAsync(
                    primary,
                    (reply, token) => request.TryReplyAsync(reply, token),
                    cancellation)
                .ConfigureAwait(false);
        }
        finally
        {
            List<(int SystemBytes, SecsMessage Message)>? deferred = null;
            lock (_gate)
            {
                _autoReplyInFlight = false;
                if (_deferredPrimaries.Count > 0)
                {
                    deferred = [.. _deferredPrimaries];
                    _deferredPrimaries.Clear();
                }
            }

            foreach (var (systemBytes, message) in deferred ?? [])
            {
                _session.Record(SecsDirection.In, systemBytes, message);
            }
        }
    }

    /// <summary>
    /// 记一条收发。记录本身在共用会话单元里做；HSMS 这边多一步：
    /// 认出这次发送的对象引用，把 Secs4Net 分配的 SystemBytes 收进在途信息，
    /// T3 超时时才有东西可以标。
    /// </summary>
    private void Record(SecsDirection direction, int systemBytes, SecsMessage message)
    {
        if (direction == SecsDirection.In)
        {
            lock (_gate)
            {
                if (message.F % 2 == 0)
                {
                    if (_inFlightMessage is not null && _inFlightSystemBytes is null)
                    {
                        _deferredSecondaries.Enqueue((systemBytes, message));
                        return;
                    }
                }
                else if (_autoReplyInFlight)
                {
                    _deferredPrimaries.Enqueue((systemBytes, message));
                    return;
                }
            }

            _session.Record(direction, systemBytes, message);
            return;
        }

        _session.Record(direction, systemBytes, message);

        List<(int SystemBytes, SecsMessage Message)>? deferred = null;
        lock (_gate)
        {
            if (ReferenceEquals(message, _inFlightMessage))
            {
                _inFlightSystemBytes = systemBytes;
                if (_deferredSecondaries.Count > 0)
                {
                    deferred = [.. _deferredSecondaries];
                    _deferredSecondaries.Clear();
                }
            }
        }

        foreach (var (deferredBytes, deferredMessage) in deferred ?? [])
        {
            _session.Record(SecsDirection.In, deferredBytes, deferredMessage);
        }

        if (FollowPeerDeviceId(message) is { } rejected)
        {
            AbandonDiscardedReply(rejected);
        }
    }

    /// <summary>
    /// HSMS 下 DeviceId 不寻址，机台各填各的，所以本端跟随对端而不是拒收。
    /// 对端的值只能从 Secs4Net 自动回出的那条 S9F1 正文里读：正文就是被拒消息的 10 字节报文头。
    /// 返回被拒那条的 SystemBytes——本端正在等它的话，那个等待已经没救了，见 <see cref="AbandonDiscardedReply"/>。
    /// </summary>
    private int? FollowPeerDeviceId(SecsMessage message)
    {
        if (message is not { S: 9, F: 1, SecsItem.Format: SecsFormat.Binary }
            || message.SecsItem.GetMemory<byte>() is not { Length: >= 10 } header)
        {
            return null;
        }

        var peerDeviceId = (ushort)(((header.Span[0] & 0x7F) << 8) | header.Span[1]);
        var rejectedSystemBytes = BinaryPrimitives.ReadInt32BigEndian(header.Span.Slice(6, 4));

        lock (_gate)
        {
            var gem = _generation?.Gem;
            if (gem is null)
            {
                return null;
            }

            // 回复带的就是请求的 SystemBytes，所以被拒的那条和本端在途那条对得上时，
            // 说明丢的是自己的回复。对不上就是拒了别人的报文，只跟随，不动本端的等待。
            int? discarded = _inFlightSystemBytes == rejectedSystemBytes ? rejectedSystemBytes : null;

            if (peerDeviceId == gem.DeviceId)
            {
                return discarded;
            }

            if (PeerDeviceIdField is null)
            {
                if (!_followFailureLogged)
                {
                    _followFailureLogged = true;
                    Log?.EnqueueDetail(Loc.T(
                        $"对端 DeviceId={peerDeviceId}，本端 {gem.DeviceId}；当前 Secs4Net 版本不支持自动跟随，",
                        $"Peer DeviceId={peerDeviceId}, local {gem.DeviceId}; this Secs4Net version cannot follow automatically. ",
                        $"상대 DeviceId={peerDeviceId}, 로컬 {gem.DeviceId}; 이 Secs4Net 버전은 자동 추적을 지원하지 않습니다. ")
                        + Loc.T(
                        "请把连接参数里的 DeviceId 改成对端的值。",
                        "Change DeviceId in the connection settings to the peer's value.",
                        "연결 설정의 DeviceId를 상대 값으로 바꾸세요."));
                }

                return discarded;
            }

            var configured = gem.DeviceId;
            PeerDeviceIdField.SetValue(gem, peerDeviceId);
            Log?.EnqueueDetail(
                Loc.T(
                $"对端 DeviceId={peerDeviceId}，本端原为 {configured}，已跟随对端；后续收发都用 {peerDeviceId}。",
                $"Peer DeviceId={peerDeviceId}, local was {configured}; now following the peer. Subsequent traffic uses {peerDeviceId}.",
                $"상대 DeviceId={peerDeviceId}, 로컬은 {configured}이었으며 상대를 따릅니다. 이후 송수신은 {peerDeviceId}을(를) 사용합니다."));
            _session.ReportDeviceIdFollowed(peerDeviceId);
            return discarded;
        }
    }

    /// <summary>
    /// DeviceId 不符时 Secs4Net 把收到的回复丢掉、不交给等待中的发送，那条请求再等也不会有结果。
    /// 让它挂满 T3（最大能配 86400 秒）看起来就是卡死，所以这里立刻叫停并说明原因。
    /// 不自动重发：重发与否是用户的决定。
    /// </summary>
    private void AbandonDiscardedReply(int systemBytes)
    {
        Transcript.MarkReplyDiscarded(systemBytes);

        lock (_gate)
        {
            _discardedReplySystemBytes = systemBytes;
            _pendingSend?.Cancel();
        }
    }

    /// <summary>
    /// Secs4Net 把本端主动断开时的取消也当错误报上来（Passive 侧一次断开能报两回），
    /// 那是我们自己 Cancel 接收循环的后果，不是故障，断开窗口里直接丢掉。
    /// 对方断开之后 Secs4Net 仍在按 T5 等对端回来，期间的拆线异常和重连被拒都归到
    /// 「对方断开后」，和界面上的「对方已断开」对上；其余报错原文一个字不少地保留。
    /// </summary>
    internal void ReportLinkError(string message, Exception? exception, SecsMessage? secsMessage)
    {
        if (message.Contains("Communication Already Active", StringComparison.Ordinal))
        {
            MarkOccupiedByPeerRejection();
        }

        bool closing;
        bool peerLost;
        bool retrying;
        lock (_gate)
        {
            closing = _closing;
            peerLost = Phase == LinkPhase.PeerLost;
            retrying = Phase == LinkPhase.Retrying;
        }

        if (closing && IsSelfCancellation(message, exception))
        {
            return;
        }

        var prefix = closing
            ? Loc.T("断开时", "Closing", "연결 해제 중")
            : peerLost
                ? Loc.T("对方断开后", "After peer closed", "상대 종료 후")
                : retrying
                    ? Loc.T("重连时", "Reconnecting", "재연결 중")
                    : Loc.T("异常", "Error", "오류");

        Log?.EnqueueDetail(
            $"{prefix} {message}" +
            (secsMessage is null ? string.Empty : $" S{secsMessage.S}F{secsMessage.F}") +
            (exception is null
                ? string.Empty
                : Loc.T(
                    $"：{exception.GetType().Name} {exception.Message}",
                    $": {exception.GetType().Name} {exception.Message}",
                    $": {exception.GetType().Name} {exception.Message}")));
    }

    /// <summary>取消异常的报文是固定英文，Secs4Net 有时只给字符串不给异常对象，两种都要认。</summary>
    private static bool IsSelfCancellation(string message, Exception? exception) =>
        exception is OperationCanceledException ||
        message.Contains("The operation was canceled.", StringComparison.Ordinal);

    private sealed class TranscriptLogger(HsmsLink link) : ISecsGemLogger
    {
        public void Debug(string msg)
        {
        }

        public void Info(string msg)
        {
        }

        public void Warning(string msg) => link.Log?.EnqueueDetail(Loc.T($"警告 {msg}", $"Warning {msg}", $"경고 {msg}"));

        public void Error(string msg) => link.ReportLinkError(msg, null, null);

        public void Error(string msg, Exception ex) => link.ReportLinkError(msg, ex, null);

        public void Error(string msg, SecsMessage? message, Exception? ex) =>
            link.ReportLinkError(msg, ex, message);

        public void MessageIn(SecsMessage msg, int id) => link.Record(SecsDirection.In, id, msg);

        public void MessageOut(SecsMessage msg, int id) => link.Record(SecsDirection.Out, id, msg);
    }
}
