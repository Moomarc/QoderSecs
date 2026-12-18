using System.Threading.Channels;
using QoderSecs.Core.Localization;

namespace QoderSecs.Core.Connection;

/// <summary>
/// 一条 SECS-I 线的参数。设备号在 Host 和 Equipment 两边填的是同一个数，
/// 差别只在 IsEquipment：它决定头里的方向位 R，也决定线上撞车时谁先退让。
/// T1/T2/T4 三个默认值照 secs4j 的 SecsTimeout 取（1 / 15 / 45 秒），本机没有仪器可核。
/// </summary>
public sealed record Secs1LineOptions(
    int DeviceId,
    bool IsEquipment,
    TimeSpan InterCharacterTimeout,
    TimeSpan ProtocolTimeout,
    TimeSpan InterBlockTimeout,
    int RetryCount)
{
    /// <summary>块内两个字节之间的空档（T1）。</summary>
    public static readonly TimeSpan DefaultInterCharacterTimeout = TimeSpan.FromSeconds(1);

    /// <summary>握手一步的等待（T2）：发 ENQ 等 EOT、发一块等 ACK 都用它。</summary>
    public static readonly TimeSpan DefaultProtocolTimeout = TimeSpan.FromSeconds(15);

    /// <summary>回完 ACK 之后等对方再敲下一块的门（T4）。多块消息中间的空档按这一档算。</summary>
    public static readonly TimeSpan DefaultInterBlockTimeout = TimeSpan.FromSeconds(45);

    /// <summary>整条消息重发的轮数，同一块被 NAK 或没等到 ACK 的重发次数也用它。</summary>
    public const int DefaultRetryCount = 3;

    public static Secs1LineOptions CreateDefault(int deviceId, bool isEquipment) =>
        new(
            deviceId,
            isEquipment,
            DefaultInterCharacterTimeout,
            DefaultProtocolTimeout,
            DefaultInterBlockTimeout,
            DefaultRetryCount);
}

/// <summary>一条 SECS-I 消息上线的结果。Detail 直接进界面状态栏，所以要把话说清楚。</summary>
public sealed record Secs1SendOutcome(bool Sent, string Detail);

/// <summary>
/// SECS-I 的块传输：在一段双向字节流上跑 ENQ / EOT / 一块 / ACK 这套握手，
/// 把半双工线上两个方向的发送排成先后，并把收到的块攒回消息。
/// 流是什么不重要——串口、命名管道、内存里的测试管道都行，所以整段可以不带硬件测。
/// 没做：控制块（SELECT、ENABLE 那一类）；SRQ 和 EIC 只记录不处理；双方同时发 ENQ 时不分主从，
/// 一律先收对方的再重发自己这条；多点共线时不按设备号过滤别人的通信（本程序一条线只走点对点）。
/// 接串口之前要记一件事：`SerialPort.BaseStream` 的 ReadAsync 是同步包异步，取消令牌要等下一个
/// 字节到达才生效。真接上串口时，T1/T2/T4 和关线程都得靠 `SerialPort.Close()` 来打断，
/// 本类现在的写法只在"读能立刻响应取消"的流上验过（内存管道）。
/// </summary>
public sealed class Secs1Line : IAsyncDisposable
{
    private enum Step
    {
        Done,
        Failed,
        Collided
    }

    private readonly Stream _stream;
    private readonly Secs1LineOptions _options;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _transferGate = new(1, 1);
    private readonly Channel<Secs1Message> _received = Channel.CreateUnbounded<Secs1Message>();
    private readonly Secs1Assembler _assembler = new();
    private readonly object _gate = new();
    private int _receivedCount;
    private TaskCompletionSource<Secs1Control>? _controlWaiter;
    private TaskCompletionSource _receiveFinished = Idle();
    private Task? _pump;
    private CancellationTokenSource? _cts;

    public Secs1Line(Stream stream, Secs1LineOptions options)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        _stream = stream;
        _options = options;
    }

    /// <summary>线上发生的一切都走这里：谁发了几块、谁 NAK 了、为什么丢掉半条消息。</summary>
    public Action<string>? TraceSink { get; init; }

    public Secs1LineOptions Options => _options;

    /// <summary>已经拼好、还等着上层取走的消息数。测试用它判断有没有收全。</summary>
    public int ReceivedCount => Volatile.Read(ref _receivedCount);

    /// <summary>起一个读线程。半双工线上所有字节都经过这一个读者，收发不会自己踩自己。</summary>
    public void Start(CancellationToken cancellation = default)
    {
        lock (_gate)
        {
            if (_pump is not null)
            {
                throw new InvalidOperationException(Loc.T(
                    "这条线已经启动了。",
                    "This line is already started.",
                    "이 회선은 이미 시작되었습니다."));
            }

            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            _pump = Task.Run(() => PumpAsync(_cts.Token), CancellationToken.None);
        }
    }

    /// <summary>取一条拼好的消息；线上没有完整消息时等。</summary>
    public async Task<Secs1Message> ReceiveMessageAsync(CancellationToken cancellation = default)
    {
        var message = await _received.Reader.ReadAsync(cancellation).ConfigureAwait(false);
        Interlocked.Decrement(ref _receivedCount);
        return message;
    }

    /// <summary>
    /// 发一条消息：ENQ 敲门，等 EOT，逐块发出去并等 ACK，全部确认才算发成功。
    /// 失败不抛异常，返回一句能直接给人看的说明——这条线随时可能被对端掐断，那是常态。
    /// </summary>
    public async Task<Secs1SendOutcome> SendAsync(Secs1Message message, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        IReadOnlyList<Secs1Block> blocks;
        try
        {
            blocks = message.ToBlocks(_options.DeviceId, _options.IsEquipment);
        }
        catch (ArgumentException exception)
        {
            // S255、F0、正文大到块号装不下：这种消息切不出能上线的块。
            // 上面承诺了「失败不抛异常」，所以在这儿收住，界面拿到的是话不是堆栈。
            return new Secs1SendOutcome(false, Loc.T(
                $"{message.Header.Signature} 上不了线：{exception.Message}",
                $"{message.Header.Signature} cannot be sent: {exception.Message}",
                $"{message.Header.Signature}을(를) 회선에 보낼 수 없습니다: {exception.Message}"));
        }

        var gateTaken = false;
        try
        {
            await _transferGate.WaitAsync(cancellation).ConfigureAwait(false);
            gateTaken = true;
            var lastDetail = string.Empty;
            var rounds = _options.RetryCount + 1;
            for (var attempt = 1; attempt <= rounds; attempt++)
            {
                // 对方正在往这头发：先让它发完，免得两头同时写字节。
                await WaitForReceiveFinishedAsync(cancellation).ConfigureAwait(false);
                var (step, detail) = await TransferOnceAsync(blocks, message, attempt, cancellation)
                    .ConfigureAwait(false);
                lastDetail = detail;

                if (step == Step.Done)
                {
                    return new Secs1SendOutcome(true, detail);
                }

                if (step == Step.Failed)
                {
                    // 单块自己已经重试过 RetryCount 次了。整条再从第一块重发，会把对面已经
                    // 确认过的块再灌一遍，所以到这里收手，把原因原样交出去。
                    Trace(detail);
                    return new Secs1SendOutcome(false, detail);
                }

                if (cancellation.IsCancellationRequested)
                {
                    return new Secs1SendOutcome(false, Loc.T(
                        $"{message.Header.Signature} 没发完就断开了：{detail}",
                        $"{message.Header.Signature} interrupted before completion: {detail}",
                        $"{message.Header.Signature} 전송 완료 전에 연결이 끊겼습니다: {detail}"));
                }

                // 只剩撞车这一种：这一轮根本没发出去，重发整条是对的。
                Trace(Loc.T(
                    $"{detail}先让它发完，再重发自己这条。",
                    $"{detail} Letting the peer finish first, then resending this message.",
                    $"{detail} 상대 전송을 먼저 끝내게 한 뒤 이 메시지를 다시 보냅니다."));
            }

            return new Secs1SendOutcome(false,
                Loc.T(
                    $"{message.Header.Signature} 和对方撞了 {rounds} 次还是没发出去：{lastDetail}",
                    $"{message.Header.Signature} collided with the peer {rounds} times and still could not be sent: {lastDetail}",
                    $"{message.Header.Signature}이(가) 상대와 {rounds}번 충돌했지만 보내지 못했습니다: {lastDetail}"));
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // 上面承诺了失败只出一句话。取消令牌（断开或退出）和流被掐断都能从写字节那一路抛上来，
            // 这里收住，界面拿到的还是话。
            var detail = Loc.T(
                $"{message.Header.Signature} 没发完，这条线被关掉了（断开或退出）：{exception.Message}",
                $"{message.Header.Signature} incomplete; the line was closed (disconnect or exit): {exception.Message}",
                $"{message.Header.Signature} 미완료; 회선이 닫혔습니다(연결 해제 또는 종료): {exception.Message}");
            Trace(detail);
            return new Secs1SendOutcome(false, detail);
        }
        finally
        {
            // 取消可能正好落在排队这一步上，那时锁没拿到，不能还。
            if (gateTaken)
            {
                _transferGate.Release();
            }
        }
    }

    private async Task<(Step Step, string Detail)> TransferOnceAsync(
        IReadOnlyList<Secs1Block> blocks,
        Secs1Message message,
        int attempt,
        CancellationToken cancellation)
    {
        var signature = message.Header.Signature;
        Trace(Loc.T(
            $"发送 {signature} sys={message.SystemBytes:X8} 共{blocks.Count}块（第{attempt}轮）",
            $"Send {signature} sys={message.SystemBytes:X8} {blocks.Count} block(s) (round {attempt})",
            $"송신 {signature} sys={message.SystemBytes:X8} 총 {blocks.Count}블록({attempt}회차)"));

        foreach (var block in blocks)
        {
            // 每一块都要先敲门：对面发完 ACK 就退出接收状态了，secs4java 和 secs4js 都是这么发的。
            var (step, detail) = await SendBlockAsync(block, cancellation).ConfigureAwait(false);
            if (step != Step.Done)
            {
                return (step, detail);
            }
        }

        return (Step.Done, Loc.T(
            $"{signature} sys={message.SystemBytes:X8} {blocks.Count} 块全部确认。",
            $"{signature} sys={message.SystemBytes:X8} all {blocks.Count} block(s) acknowledged.",
            $"{signature} sys={message.SystemBytes:X8} {blocks.Count}개 블록 모두 확인됨."));
    }

    /// <summary>
    /// 送一块：敲一次门、写字节、等 ACK。没成就连门一起重来——secs4j 的重试也是重新发 ENQ，
    /// 因为对面回完 NAK 就退出接收状态了，不敲门直接再发一块它接不到。
    /// </summary>
    private async Task<(Step Step, string Detail)> SendBlockAsync(Secs1Block block, CancellationToken cancellation)
    {
        var buffer = block.Encode();
        var rounds = _options.RetryCount + 1;

        for (var attempt = 1; attempt <= rounds; attempt++)
        {
            var (doorStep, doorDetail) = await OpenDoorAsync(block, cancellation).ConfigureAwait(false);
            if (doorStep == Step.Collided)
            {
                return (doorStep, doorDetail);
            }

            if (doorStep == Step.Failed)
            {
                // 线被关掉时不算「这一轮没门」，重试没有意义，再敲一次只是拿一个已经取消的
                // 令牌去排队，那会当场抛 TaskCanceledException 跑到承诺之外。
                if (attempt == rounds || cancellation.IsCancellationRequested)
                {
                    return (doorStep, doorDetail);
                }

                Trace(Loc.T(
                    $"{doorDetail}第{attempt}次没开门，重新敲。",
                    $"{doorDetail} Door attempt {attempt} failed; knocking again.",
                    $"{doorDetail} {attempt}번째 문 두드리기 실패, 다시 시도합니다."));
                continue;
            }

            // 先把等待挂上再写字节：本地管道上对面的 ACK 可能在这两行之间就到，
            // 先写后等会把它当成「没人等的控制字节」丢掉，然后白等一轮 T2。
            var waiting = WaitForControlAsync(_options.ProtocolTimeout, cancellation);
            await WriteAsync(buffer, cancellation).ConfigureAwait(false);
            var (reply, cancelled) = await waiting.ConfigureAwait(false);

            if (cancelled)
            {
                return (Step.Failed, Loc.T(
                    $"{block} 发出去之后这条线被关掉了（断开或退出），没等到 ACK。",
                    $"{block}: line closed after sending (disconnect or exit); no ACK.",
                    $"{block} 전송 후 회선이 닫혀(연결 해제 또는 종료) ACK를 받지 못했습니다."));
            }

            if (reply == Secs1Control.Ack)
            {
                return (Step.Done, Loc.T($"{block} 已确认。", $"{block} acknowledged.", $"{block} 확인됨."));
            }

            if (reply == Secs1Control.Enq)
            {
                return (Step.Collided, Loc.T(
                    $"{block} 发出去之后收到对方的 ENQ，半双工撞车。",
                    $"{block}: received peer ENQ after sending; half-duplex collision.",
                    $"{block} 전송 후 상대 ENQ를 받았습니다. 반이중 충돌입니다."));
            }

            var detail = reply is null
                ? Loc.T(
                    $"{block} 第{attempt}次发出去没等到 ACK（T2 到点）。",
                    $"{block}: no ACK on attempt {attempt} (T2 expired).",
                    $"{block}: {attempt}번째 전송 후 ACK 없음(T2 초과).")
                : Loc.T(
                    $"{block} 第{attempt}次收到 {Name(reply.Value)}。",
                    $"{block}: attempt {attempt} got {Name(reply.Value)}.",
                    $"{block}: {attempt}번째 시도에서 {Name(reply.Value)} 수신.");

            if (attempt == rounds || cancellation.IsCancellationRequested)
            {
                return (Step.Failed, detail);
            }

            Trace(Loc.T(
                $"{detail}重新敲门再发这块。",
                $"{detail} Knocking again and resending this block.",
                $"{detail} 다시 문을 두드리고 이 블록을 보냅니다."));
        }

        return (Step.Failed, Loc.T(
            $"{block} 连发 {rounds} 次没成功。",
            $"{block} failed after {rounds} attempts.",
            $"{block} {rounds}번 시도했지만 실패했습니다."));
    }

    /// <summary>发 ENQ 敲门并等 EOT。等来 ENQ 就是半双工撞车，这一轮作废。</summary>
    private async Task<(Step Step, string Detail)> OpenDoorAsync(
        Secs1Block block,
        CancellationToken cancellation)
    {
        var waiting = WaitForControlAsync(_options.ProtocolTimeout, cancellation);
        await WriteControlAsync(Secs1Control.Enq, cancellation).ConfigureAwait(false);
        var (reply, cancelled) = await waiting.ConfigureAwait(false);

        if (cancelled)
        {
            return (Step.Failed, Loc.T(
                $"{block} 敲门之后这条线被关掉了（断开或退出），没等到 EOT。",
                $"{block}: line closed after knocking (disconnect or exit); no EOT.",
                $"{block} 문을 두드린 뒤 회선이 닫혀(연결 해제 또는 종료) EOT를 받지 못했습니다."));
        }

        if (reply is null)
        {
            return (Step.Failed, Loc.T(
                $"{block} 敲门后等了 T2 没等到 EOT，对方不接。",
                $"{block}: no EOT within T2 after knock; peer not answering.",
                $"{block} 문을 두드린 뒤 T2 안에 EOT가 없습니다. 상대가 응답하지 않습니다."));
        }

        if (reply == Secs1Control.Enq)
        {
            return (Step.Collided, Loc.T(
                $"{block} 敲门时收到对方的 ENQ，半双工撞车。",
                $"{block}: received peer ENQ while knocking; half-duplex collision.",
                $"{block} 문 두드리는 중 상대 ENQ를 받았습니다. 반이중 충돌입니다."));
        }

        if (reply != Secs1Control.Eot)
        {
            return (Step.Failed, Loc.T(
                $"{block} 的 ENQ 换来的是 {Name(reply.Value)}，不是 EOT。",
                $"{block}: ENQ got {Name(reply.Value)} instead of EOT.",
                $"{block}의 ENQ에 EOT 대신 {Name(reply.Value)}을(를) 받았습니다."));
        }

        return (Step.Done, Loc.T($"{block} 敲开门。", $"{block}: door opened.", $"{block} 문 열림."));
    }

    private async Task PumpAsync(CancellationToken cancellation)
    {
        try
        {
            while (true)
            {
                // 这里不传 timeout：空闲时一直等，等到的 null 只会是流到尽头。
                var (raw, _) = await ReadControlByteAsync(cancellation).ConfigureAwait(false);
                if (raw is null)
                {
                    Trace(Loc.T(
                        "线上没有更多字节了（对端断开或端口已关闭）。",
                        "No more bytes on the line (peer disconnected or port closed).",
                        "회선에 더 이상 바이트가 없습니다(상대 연결 끊김 또는 포트 닫힘)."));
                    break;
                }

                var control = (Secs1Control)raw.Value;
                if (control == Secs1Control.Enq)
                {
                    // 先把「我在收了」挂上去，再把这个 ENQ 交给正在等回复的发送方：
                    // 顺序反过来，发送方可能抢在这之前写出下一个字节，两头同时写就乱了。
                    // 撞车时那个 ENQ 必须交出去，让发送方本轮作废；但字节是这次读到的，
                    // 对方的块还跟在后面，所以之后照常当接收方。
                    var finished = BeginReceiving();
                    TryDeliverControl(control);
                    try
                    {
                        await ReceiveTransferAsync(cancellation).ConfigureAwait(false);
                    }
                    finally
                    {
                        EndReceiving(finished);
                    }

                    continue;
                }

                if (!TryDeliverControl(control))
                {
                    Trace(control is Secs1Control.Srq or Secs1Control.Eic
                        ? Loc.T(
                            $"收到 {Name(control)}。本版不当成消息处理。",
                            $"Received {Name(control)}; this version does not treat it as a message.",
                            $"수신 {Name(control)}; 이 버전에서는 메시지로 처리하지 않습니다.")
                        : Loc.T(
                            $"收到没人等的 {Name(control)}。",
                            $"Received unawaited {Name(control)}.",
                            $"대기 중이지 않은 {Name(control)} 수신."));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            // 读线程断了不能把异常抛回 Task.Run：等它的地方只认取消，
            // 别的异常会冒到调用断开的那一层，看到的是一句没头没尾的错误。
            Trace(Loc.T(
                $"接收线程异常结束：{exception.GetType().Name} {exception.Message}",
                $"Receive thread ended with an error: {exception.GetType().Name} {exception.Message}",
                $"수신 스레드 비정상 종료: {exception.GetType().Name} {exception.Message}"));
        }
        finally
        {
            Abandon(Loc.T("接收线程结束", "receive thread ended", "수신 스레드 종료"));
            _received.Writer.TryComplete();
        }
    }

    /// <summary>当接收方：回 EOT，读一块，验算之后回 ACK 或 NAK，直到结束位那一块。</summary>
    private async Task ReceiveTransferAsync(CancellationToken cancellation)
    {
        await WriteControlAsync(Secs1Control.Eot, cancellation).ConfigureAwait(false);
        while (true)
        {
            var block = await ReadBlockAsync(cancellation).ConfigureAwait(false);
            if (block is null)
            {
                Abandon(Loc.T(
                    "这一块没读全，这一轮到此为止",
                    "block read was incomplete; ending this round",
                    "블록을 다 읽지 못해 이번 회차를 종료합니다"));
                return;
            }

            var outcome = _assembler.Feed(block);
            if (outcome.Problem is not null)
            {
                Trace(outcome.Problem);
            }

            if (outcome.Message is not null)
            {
                Trace(Loc.T(
                          $"收齐 {outcome.Message.Header.Signature} sys={outcome.Message.SystemBytes:X8} ",
                          $"Received complete {outcome.Message.Header.Signature} sys={outcome.Message.SystemBytes:X8} ",
                          $"수신 완료 {outcome.Message.Header.Signature} sys={outcome.Message.SystemBytes:X8} ")
                      + Loc.T(
                          $"正文{outcome.Message.Body.Length}字节。",
                          $"body {outcome.Message.Body.Length} bytes.",
                          $"본문 {outcome.Message.Body.Length}바이트."));
                Interlocked.Increment(ref _receivedCount);
                _received.Writer.TryWrite(outcome.Message);
                return;
            }

            // 还没到结束位：对方要再发一块，得先敲门。这一步只能自己读线上字节——读线程就是这里，
            // 挂个等待没有第二个读者会喂它。等的是 T4：回完 ACK 到对方敲下一块门之间的空档，
            // 按 E4 是单独一档，跟握手那一步的 T2 不同。
            var (next, ended) = await ReadControlByteAsync(cancellation, _options.InterBlockTimeout)
                .ConfigureAwait(false);
            if (next == (byte)Secs1Control.Enq)
            {
                await WriteControlAsync(Secs1Control.Eot, cancellation).ConfigureAwait(false);
                continue;
            }

            if (next is { } strayByte)
            {
                var stray = (Secs1Control)strayByte;
                if (TryDeliverControl(stray))
                {
                    // 这颗是替别人收的：撞车窗口里发送方也可能在等一个控制字节。交出去之后接着等
                    // 下一块的 ENQ——一颗不属于本轮的字节不该把整条消息判死。
                    Trace(Loc.T(
                        $"收到 {Name(stray)}，交给正在等它的人，继续等下一块的 ENQ。",
                        $"Received {Name(stray)}; delivering it to the waiter and still waiting for the next block ENQ.",
                        $"수신 {Name(stray)}; 기다리는 쪽에 전달하고 다음 블록 ENQ를 계속 기다립니다."));
                    continue;
                }
            }

            Abandon(ended
                ? Loc.T(
                    "读线上字节时流到了尽头",
                    "stream ended while reading wire bytes",
                    "회선 바이트를 읽는 중 스트림이 끝났습니다")
                : next is null
                    ? Loc.T(
                        $"等下一块的 ENQ 超过 T4（{(int)_options.InterBlockTimeout.TotalMilliseconds} 毫秒）",
                        $"waited over T4 ({(int)_options.InterBlockTimeout.TotalMilliseconds} ms) for the next block ENQ",
                        $"다음 블록 ENQ 대기가 T4({(int)_options.InterBlockTimeout.TotalMilliseconds}ms)를 초과했습니다")
                    : Loc.T(
                        $"等下一块的 ENQ，先收到 {Name((Secs1Control)next.Value)}",
                        $"waiting for the next block ENQ but got {Name((Secs1Control)next.Value)} first",
                        $"다음 블록 ENQ 대기 중 {Name((Secs1Control)next.Value)}을(를) 먼저 받았습니다"));
            return;
        }
    }

    private TaskCompletionSource BeginReceiving()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _receiveFinished = finished;
        }

        return finished;
    }

    private void EndReceiving(TaskCompletionSource finished)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_receiveFinished, finished))
            {
                _receiveFinished = Idle();
            }
        }

        finished.TrySetResult();
    }

    /// <summary>
    /// 读一个整块：长度字节等 T2（对方回完 EOT 到把块发出来，中间停几秒是正常的），
    /// 块内字节之间才等 T1。长度不合法、头不合法、校验对不上、块没读全，都扫掉失步字节再回 NAK，
    /// 结束这一轮，等对方重新敲门。
    /// </summary>
    private async Task<Secs1Block?> ReadBlockAsync(CancellationToken cancellation)
    {
        var (lengthBuffer, ended) = await ReadExactlyAsync(1, _options.ProtocolTimeout, cancellation)
            .ConfigureAwait(false);
        if (lengthBuffer is null)
        {
            if (!ended)
            {
                await RejectAsync(
                    Loc.T(
                    $"等了 T2（{(int)_options.ProtocolTimeout.TotalMilliseconds} 毫秒）没等到块的长度字节",
                    $"no block length byte within T2 ({(int)_options.ProtocolTimeout.TotalMilliseconds} ms)",
                    $"T2({(int)_options.ProtocolTimeout.TotalMilliseconds}ms) 안에 블록 길이 바이트가 없습니다"),
                    cancellation).ConfigureAwait(false);
            }

            return null;
        }

        var length = lengthBuffer[0];
        if (length < Secs1Block.MinLength || length > Secs1Block.MaxLength)
        {
            await RejectAsync(
                Loc.T(
                $"长度字节 0x{length:X2} 不在 {Secs1Block.MinLength} 到 {Secs1Block.MaxLength} 之间",
                $"length byte 0x{length:X2} is outside {Secs1Block.MinLength}..{Secs1Block.MaxLength}",
                $"길이 바이트 0x{length:X2}이(가) {Secs1Block.MinLength}에서 {Secs1Block.MaxLength} 범위를 벗어났습니다"),
                cancellation).ConfigureAwait(false);
            return null;
        }

        var (rest, restEnded) = await ReadExactlyAsync(
            length + Secs1Block.ChecksumBytes, _options.InterCharacterTimeout, cancellation).ConfigureAwait(false);
        if (rest is null)
        {
            if (!restEnded)
            {
                await RejectAsync(Loc.T(
                    $"这一块没读全（长度字节说头加正文该有 {length} 字节）",
                    $"block read incomplete (length byte says header plus body should be {length} bytes)",
                    $"블록을 다 읽지 못했습니다(길이 바이트 기준 헤더+본문 {length}바이트)"), cancellation)
                    .ConfigureAwait(false);
            }

            return null;
        }

        var frame = new byte[length + 3];
        frame[0] = length;
        rest.CopyTo(frame, 1);

        if (!Secs1Block.TryDecode(frame, out var block, out var error))
        {
            await RejectAsync(Loc.T(
                $"块解不开：{error}",
                $"cannot decode block: {error}",
                $"블록 해석 실패: {error}"), cancellation).ConfigureAwait(false);
            return null;
        }

        Trace(Loc.T($"收到 {block}。", $"Received {block}.", $"수신 {block}."));
        await WriteControlAsync(Secs1Control.Ack, cancellation).ConfigureAwait(false);
        return block;
    }

    /// <summary>
    /// 这一轮收不下去了。先把线上还没归属的字节扫干净再回 NAK——两头读到这儿已经对不齐了，
    /// 不扫的话这些字节会混进下一轮，secs4j 也是这个顺序。
    /// </summary>
    private async Task RejectAsync(string reason, CancellationToken cancellation)
    {
        Trace(Loc.T($"{reason}，回 NAK。", $"{reason}; replying NAK.", $"{reason}; NAK 회신."));

        await DrainStrayBytesAsync(cancellation).ConfigureAwait(false);
        await WriteControlAsync(Secs1Control.Nak, cancellation).ConfigureAwait(false);
    }

    /// <summary>字节失步时把还没归属的字节读掉，读到线上安静下来为止（按 T1 判）。</summary>
    private async Task DrainStrayBytesAsync(CancellationToken cancellation)
    {
        var buffer = new byte[64];
        var total = 0;
        while (true)
        {
            var (read, _) = await ReadSomeAsync(
                buffer, _options.InterCharacterTimeout, cancellation, traceOnTimeout: false).ConfigureAwait(false);
            if (read is null)
            {
                break;
            }

            total += read.Value;
        }

        if (total > 0)
        {
            Trace(Loc.T(
                $"扫掉 {total} 个对不上块的字节。",
                $"Drained {total} out-of-sync bytes.",
                $"동기화가 어긋난 바이트 {total}개를 비웠습니다."));
        }
    }

    /// <summary>
    /// 读线上下一个字节。不给 timeout 就空闲一直等；ended 为 true 表示流到尽头（对端断开）。
    /// 给了 timeout 时控制字节为 null 而 ended 是 false，就是这一步没等到。
    /// </summary>
    private async Task<(byte? Control, bool Ended)> ReadControlByteAsync(
        CancellationToken cancellation,
        TimeSpan? timeout = null)
    {
        var buffer = new byte[1];
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (timeout is { } limit)
        {
            source.CancelAfter(limit);
        }

        int read;
        try
        {
            read = await _stream.ReadAsync(buffer, source.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return (null, false);
        }

        return read == 0 ? (null, true) : (buffer[0], false);
    }

    /// <summary>
    /// 读满 count 个字节：第一个字节按 firstTimeout 等（块的长度字节等的是 T2，对方回完 EOT
    /// 到真把块发出来中间可能停几秒），后续字节之间按 T1 等。
    /// Buffer 为 null 时 Ended 说清楚是流到尽头还是这一步没等到。
    /// </summary>
    private async Task<(byte[]? Buffer, bool Ended)> ReadExactlyAsync(
        int count,
        TimeSpan firstTimeout,
        CancellationToken cancellation)
    {
        var buffer = new byte[count];
        var offset = 0;
        var wait = firstTimeout;
        while (offset < count)
        {
            var (read, ended) = await ReadSomeAsync(buffer.AsMemory(offset, count - offset), wait, cancellation)
                .ConfigureAwait(false);
            if (read is null)
            {
                return (null, ended);
            }

            offset += read.Value;

            // 第一个字节到了以后，剩下的就是块内字符间隔那一档。
            wait = _options.InterCharacterTimeout;
        }

        return (buffer, false);
    }

    /// <summary>
    /// 读一批字节。返回的条数为 null 时，Ended 是 true 表示流到了尽头，false 表示这一等超时了。
    /// traceOnTimeout 关掉时不写日志：扫失步字节就是靠"读到没动静"收尾的，每次都记一行会变成噪音。
    /// </summary>
    private async Task<(int? Count, bool Ended)> ReadSomeAsync(
        Memory<byte> buffer,
        TimeSpan timeout,
        CancellationToken cancellation,
        bool traceOnTimeout = true)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        try
        {
            var read = await _stream.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
            return read == 0 ? (null, true) : (read, false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            if (traceOnTimeout)
            {
                Trace(Loc.T(
                    $"读字节超过 {(int)timeout.TotalMilliseconds} 毫秒。",
                    $"Byte read exceeded {(int)timeout.TotalMilliseconds} ms.",
                    $"바이트 읽기가 {(int)timeout.TotalMilliseconds}ms를 초과했습니다."));
            }

            return (null, false);
        }
    }

    /// <summary>
    /// 发送方等读线程递过来的一个控制字节（握手的一步）。没等到时 Cancelled 说清楚是这一等超时了
    /// 还是这条线被关掉：界面拿到的那句话不能把用户主动断开报成「对方不回」。
    /// 同一时刻只有一个发送方在等，读线程自己收块时不走这里。
    /// </summary>
    private async Task<(Secs1Control? Control, bool Cancelled)> WaitForControlAsync(
        TimeSpan timeout,
        CancellationToken cancellation)
    {
        var waiter = new TaskCompletionSource<Secs1Control>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _controlWaiter = waiter;
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeoutSource.CancelAfter(timeout);
        using var registration = timeoutSource.Token.Register(static state =>
            ((TaskCompletionSource<Secs1Control>)state!).TrySetCanceled(), waiter);

        try
        {
            return (await waiter.Task.ConfigureAwait(false), false);
        }
        catch (OperationCanceledException)
        {
            return (null, cancellation.IsCancellationRequested);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_controlWaiter, waiter))
                {
                    _controlWaiter = null;
                }
            }
        }
    }

    private bool TryDeliverControl(Secs1Control control)
    {
        TaskCompletionSource<Secs1Control>? waiter;
        lock (_gate)
        {
            waiter = _controlWaiter;
        }

        return waiter?.TrySetResult(control) == true;
    }

    private async Task WaitForReceiveFinishedAsync(CancellationToken cancellation)
    {
        Task waiting;
        lock (_gate)
        {
            waiting = _receiveFinished.Task;
        }

        await waiting.WaitAsync(cancellation).ConfigureAwait(false);
    }

    private void Abandon(string reason)
    {
        var problem = _assembler.Abandon(reason);
        if (problem is not null)
        {
            Trace(problem);
        }
    }

    private async Task WriteControlAsync(Secs1Control control, CancellationToken cancellation) =>
        await WriteAsync([(byte)control], cancellation).ConfigureAwait(false);

    private async Task WriteAsync(byte[] data, CancellationToken cancellation)
    {
        await _writeGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(data, cancellation).ConfigureAwait(false);
            await _stream.FlushAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void Trace(string detail) => TraceSink?.Invoke(detail);

    private static TaskCompletionSource Idle()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    internal static string Name(Secs1Control control) => control switch
    {
        Secs1Control.Enq => "ENQ",
        Secs1Control.Eot => "EOT",
        Secs1Control.Ack => "ACK",
        Secs1Control.Nak => "NAK",
        Secs1Control.Srq => "SRQ",
        Secs1Control.Eic => "EIC",
        _ => $"0x{(byte)control:X2}"
    };

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        Task? pump;
        lock (_gate)
        {
            cts = _cts;
            pump = _pump;
            _cts = null;
            _pump = null;
        }

        cts?.Cancel();

        // 先关流再等读线程：串口的 ReadAsync 是同步包异步，取消令牌要等下一个字节才生效。
        // 只取消不关流，读线程会一直挂在 Read 上，断开窗口就永远关不掉。
        // 内存管道上先关也一样：读那边会拿到取消或 ObjectDisposed，PumpAsync 自己收住。
        _stream.Dispose();

        if (pump is not null)
        {
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                // 收线时的异常不往外抛：原因已经在 TraceSink 那句「接收线程异常结束」里了。
            }
        }

        // 两个闸门故意不 Dispose：断开时可能还有一条发送正在 finally 里 Release，
        // 提前销毁会让它抛 ObjectDisposedException 冒到界面上。SemaphoreSlim 不持有系统句柄，放着不碍事。
    }
}
