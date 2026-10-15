using Microsoft.Extensions.Options;
using QoderSecs.Core.Messages;
using QoderSecs.Core.Profiles;
using Secs4Net;

namespace QoderSecs.Core.Connection;

/// <summary>
/// 一条 HSMS 连接。Role 只影响 profile 里的配置，Host 和 Equipment 走同一套代码。
/// 通信记录来自 Secs4Net 的收发回调，因此孤立和迟到的 Secondary 也能看到。
/// </summary>
public sealed class HsmsLink : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    // SecsMessage 不公开 SystemBytes，只能靠对象引用把收发回调看到的 id 交给接收管线。
    private readonly Dictionary<SecsMessage, int> _inboundRequests = new(ReferenceEqualityComparer.Instance);
    private bool _slotTaken;
    private CancellationTokenSource? _cts;
    private HsmsConnection? _connection;
    private SecsGem? _gem;
    private Task? _receiveTask;
    private SecsMessage? _inFlightMessage;
    private int? _inFlightSystemBytes;

    public TranscriptCorrelator Transcript { get; } = new();

    /// <summary>当前消息库。界面载入新文件时会整份换掉实例，所以每次要回复时现取。</summary>
    public Func<MessageLibrary?>? LibraryProvider { get; set; }

    public LinkPhase Phase { get; private set; } = LinkPhase.Offline;

    public ConnectionProfile? Profile { get; private set; }

    public event EventHandler<LinkPhase>? PhaseChanged;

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
                throw new InvalidOperationException("当前已经有一条连接，请先断开。");
            }

            // Passive 模式在 HsmsConnection 构造时就会绑定端口，所以要先占位。
            _slotTaken = true;
        }

        try
        {
            var holder = Options.Create(options);
            var logger = new TranscriptLogger(this);
            var connection = new HsmsConnection(holder, logger);
            var gem = new SecsGem(holder, connection, logger);
            var cts = new CancellationTokenSource();

            connection.ConnectionChanged += OnConnectionChanged;
            lock (_gate)
            {
                _connection = connection;
                _gem = gem;
                _cts = cts;
                Profile = profile;
            }

            connection.Start(cts.Token);
            _receiveTask = Task.Run(() => PumpAsync(gem, cts.Token), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _ = DisconnectQuietlyAsync();
            throw new InvalidOperationException(DescribeStartFailure(profile, ex), ex);
        }
    }

    public async ValueTask DisconnectAsync()
    {
        HsmsConnection? connection;
        SecsGem? gem;
        CancellationTokenSource? cts;
        Task? receiveTask;

        lock (_gate)
        {
            connection = _connection;
            gem = _gem;
            cts = _cts;
            receiveTask = _receiveTask;
            _connection = null;
            _gem = null;
            _cts = null;
            _receiveTask = null;
            _slotTaken = false;
            _inboundRequests.Clear();
            Profile = null;
        }

        if (connection is null)
        {
            SetPhase(LinkPhase.Offline);
            return;
        }

        SetPhase(LinkPhase.Disconnecting);
        cts?.Cancel();

        if (receiveTask is not null)
        {
            try
            {
                await receiveTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 接收管线因断开而结束属于正常路径。
            }
        }

        gem?.Dispose();
        await connection.DisposeAsync().ConfigureAwait(false);
        Transcript.ClearPending();
        SetPhase(LinkPhase.Offline);
    }

    public ValueTask DisposeAsync() => DisconnectAsync();

    /// <summary>
    /// 发送一条消息。带 W 位时等对方回复，T3 到点把记录标成超时。
    /// 返回值会直接写进界面状态栏，所以成功和失败都要把话说清楚。
    /// </summary>
    public async Task<string> SendAsync(SecsMessage message, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        SecsGem gem;
        lock (_gate)
        {
            if (_gem is null)
            {
                throw new InvalidOperationException("尚未连接，不能发送。");
            }

            gem = _gem;
        }

        var header = new SecsHeader(message.S, message.F, message.ReplyExpected, message.Name);
        await _sendGate.WaitAsync(cancellation).ConfigureAwait(false);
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
                reply = await gem.SendAsync(message, cancellation).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SecsException or OperationCanceledException or ObjectDisposedException)
            {
                int? systemBytes;
                lock (_gate)
                {
                    systemBytes = _inFlightSystemBytes;
                }

                if (exception.Message.Contains("T3", StringComparison.OrdinalIgnoreCase) && systemBytes is { } timedOut)
                {
                    Transcript.MarkTimedOut(timedOut, DateTimeOffset.Now);
                    return $"{header.Signature} 等待回复超时（T3 {Profile?.T3Seconds ?? 0} 秒）。";
                }

                return $"{header.Signature} 发送失败：{exception.Message}";
            }

            if (reply is null)
            {
                return $"已发出 {header.Signature}。";
            }

            using (reply)
            {
                var replyHeader = new SecsHeader(reply.S, reply.F, reply.ReplyExpected);
                return $"已发出 {header.Signature}，收到 {replyHeader.Signature}。";
            }
        }
        finally
        {
            lock (_gate)
            {
                _inFlightMessage = null;
            }

            _sendGate.Release();
        }
    }

    private async Task DisconnectQuietlyAsync()
    {
        try
        {
            await DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Start 已经失败，这里的清理异常不携带额外信息，真正的原因由 Start 的异常给出。
        }
    }

    private static string DescribeStartFailure(ConnectionProfile profile, Exception ex) =>
        profile.Mode == ConnectionMode.Passive
            ? $"无法在 {profile.IpAddress}:{profile.Port} 监听：{ex.Message}"
            : $"无法连接 {profile.IpAddress}:{profile.Port}：{ex.Message}";

    private void OnConnectionChanged(object? sender, ConnectionState state)
    {
        var phase = state switch
        {
            ConnectionState.Connecting => LinkPhase.Connecting,
            ConnectionState.Connected => LinkPhase.Connected,
            ConnectionState.Selected => LinkPhase.Online,
            ConnectionState.Retry => LinkPhase.Retrying,
            _ => LinkPhase.Offline
        };

        SetPhase(phase);
    }

    private void SetPhase(LinkPhase phase)
    {
        lock (_gate)
        {
            if (Phase == phase)
            {
                return;
            }

            Phase = phase;
        }

        PhaseChanged?.Invoke(this, phase);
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
    }

    /// <summary>
    /// 只有库里给这条 SxFy 配了 AutoReply 才回，回不出去就把记录标成未自动回复，
    /// 不然界面上会一直挂着「待本端回复」。
    /// </summary>
    private async Task ReplyAsync(PrimaryMessageWrapper request, CancellationToken cancellation)
    {
        using var primary = request.PrimaryMessage;
        if (!primary.ReplyExpected)
        {
            return;
        }

        var systemBytes = TakeInboundSystemBytes(primary);
        var library = LibraryProvider?.Invoke();
        var target = library is null ? null : AutoReplyResolver.FindTarget(library, primary.S, primary.F);
        if (target is null || !SmlConverter.TryToMessage(target, replyExpected: false, out var reply, out _))
        {
            MarkAutoReplySkipped(systemBytes);
            return;
        }

        using (reply)
        {
            try
            {
                if (!await request.TryReplyAsync(reply, cancellation).ConfigureAwait(false))
                {
                    MarkAutoReplySkipped(systemBytes);
                }
            }
            catch (Exception exception) when (exception is SecsException or OperationCanceledException or ObjectDisposedException)
            {
                // 对端已经走了或正在断开：回不出去不是错误，记录标成未自动回复就够了。
                MarkAutoReplySkipped(systemBytes);
            }
        }
    }

    private int? TakeInboundSystemBytes(SecsMessage message)
    {
        lock (_gate)
        {
            return _inboundRequests.Remove(message, out var systemBytes) ? systemBytes : null;
        }
    }

    private void MarkAutoReplySkipped(int? systemBytes)
    {
        if (systemBytes is { } bytes)
        {
            Transcript.MarkAutoReplySkipped(bytes);
        }
    }

    private void Record(SecsDirection direction, int systemBytes, SecsMessage message)
    {
        var header = new SecsHeader(message.S, message.F, message.ReplyExpected, message.Name);
        string sml;
        try
        {
            sml = SmlConverter.ToSml(message);
        }
        catch (Exception ex)
        {
            sml = $"{header.Signature} 无法转成 SML：{ex.Message}";
        }

        var at = DateTimeOffset.Now;
        if (direction == SecsDirection.Out)
        {
            lock (_gate)
            {
                if (ReferenceEquals(message, _inFlightMessage))
                {
                    _inFlightSystemBytes = systemBytes;
                }
            }

            Transcript.RecordOutbound(header, systemBytes, sml, at);
        }
        else
        {
            if (header.ReplyExpected && !header.IsSecondary)
            {
                lock (_gate)
                {
                    _inboundRequests[message] = systemBytes;
                }
            }

            Transcript.RecordInbound(header, systemBytes, sml, at);
        }
    }

    private sealed class TranscriptLogger(HsmsLink link) : ISecsGemLogger
    {
        public void Debug(string msg)
        {
        }

        public void Info(string msg)
        {
        }

        public void Warning(string msg)
        {
        }

        public void Error(string msg)
        {
        }

        public void Error(string msg, Exception ex)
        {
        }

        public void Error(string msg, SecsMessage? message, Exception? ex)
        {
        }

        public void MessageIn(SecsMessage msg, int id) => link.Record(SecsDirection.In, id, msg);

        public void MessageOut(SecsMessage msg, int id) => link.Record(SecsDirection.Out, id, msg);
    }
}
