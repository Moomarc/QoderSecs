using System.Threading.Channels;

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
                throw new InvalidOperationException("这条线已经启动了。");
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

        var blocks = message.ToBlocks(_options.DeviceId, _options.IsEquipment);
        await _transferGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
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

                // 每一轮没走完的原因都要留在日志里，不然只看得到「第2轮」这种没头没尾的行。
                Trace(step == Step.Collided ? $"{detail}先让它发完，再重发自己这条。" : detail);

                if (cancellation.IsCancellationRequested)
                {
                    return new Secs1SendOutcome(false, $"{message.Header.Signature} 没发完就断开了：{detail}");
                }

                // Collided 和 Failed 都往下一轮：撞车时这一轮根本没发出去，重发整条就是对的。
            }

            return new Secs1SendOutcome(false,
                $"{message.Header.Signature} 重发 {rounds} 轮仍然没发出去：{lastDetail}");
        }
        finally
        {
            _transferGate.Release();
        }
    }

    private async Task<(Step Step, string Detail)> TransferOnceAsync(
        IReadOnlyList<Secs1Block> blocks,
        Secs1Message message,
        int attempt,
        CancellationToken cancellation)
    {
        var signature = message.Header.Signature;
        Trace($"发送 {signature} sys={message.SystemBytes:X8} 共{blocks.Count}块（第{attempt}轮）");

        foreach (var block in blocks)
        {
            // 每一块都要先敲门：对面发完 ACK 就退出接收状态了，secs4java 和 secs4js 都是这么发的。
            var (step, detail) = await SendBlockAsync(block, cancellation).ConfigureAwait(false);
            if (step != Step.Done)
            {
                return (step, detail);
            }
        }

        return (Step.Done, $"{signature} sys={message.SystemBytes:X8} {blocks.Count} 块全部确认。");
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
                if (attempt == rounds)
                {
                    return (doorStep, doorDetail);
                }

                Trace($"{doorDetail}第{attempt}次没开门，重新敲。");
                continue;
            }

            // 先把等待挂上再写字节：本地管道上对面的 ACK 可能在这两行之间就到，
            // 先写后等会把它当成「没人等的控制字节」丢掉，然后白等一轮 T2。
            var waiting = WaitForControlAsync(_options.ProtocolTimeout, cancellation);
            await WriteAsync(buffer, cancellation).ConfigureAwait(false);
            var reply = await waiting.ConfigureAwait(false);

            if (reply == Secs1Control.Ack)
            {
                return (Step.Done, $"{block} 已确认。");
            }

            if (reply == Secs1Control.Enq)
            {
                return (Step.Collided, $"{block} 发出去之后收到对方的 ENQ，半双工撞车。");
            }

            var detail = reply is null
                ? $"{block} 第{attempt}次发出去没等到 ACK（T2 到点）。"
                : $"{block} 第{attempt}次收到 {Name(reply.Value)}。";

            if (attempt == rounds)
            {
                return (Step.Failed, detail);
            }

            Trace($"{detail}重新敲门再发这块。");
        }

        return (Step.Failed, $"{block} 连发 {rounds} 次没成功。");
    }

    /// <summary>发 ENQ 敲门并等 EOT。等来 ENQ 就是半双工撞车，这一轮作废。</summary>
    private async Task<(Step Step, string Detail)> OpenDoorAsync(
        Secs1Block block,
        CancellationToken cancellation)
    {
        var waiting = WaitForControlAsync(_options.ProtocolTimeout, cancellation);
        await WriteControlAsync(Secs1Control.Enq, cancellation).ConfigureAwait(false);
        var reply = await waiting.ConfigureAwait(false);

        if (reply is null)
        {
            return (Step.Failed, $"{block} 敲门后等了 T2 没等到 EOT，对方不接。");
        }

        if (reply == Secs1Control.Enq)
        {
            return (Step.Collided, $"{block} 敲门时收到对方的 ENQ，半双工撞车。");
        }

        if (reply != Secs1Control.Eot)
        {
            return (Step.Failed, $"{block} 的 ENQ 换来的是 {Name(reply.Value)}，不是 EOT。");
        }

        return (Step.Done, $"{block} 敲开门。");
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
                    Trace("线上没有更多字节了（对端断开或端口已关闭）。");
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
                        ? $"收到 {Name(control)}。本版不当成消息处理。"
                        : $"收到没人等的 {Name(control)}。");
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
            Trace($"接收线程异常结束：{exception.GetType().Name} {exception.Message}");
        }
        finally
        {
            Abandon("接收线程结束");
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
                Abandon("这一块没读全，这一轮到此为止");
                return;
            }

            var outcome = _assembler.Feed(block);
            if (outcome.Problem is not null)
            {
                Trace(outcome.Problem);
            }

            if (outcome.Message is not null)
            {
                Trace($"收齐 {outcome.Message.Header.Signature} sys={outcome.Message.SystemBytes:X8} " +
                      $"正文{outcome.Message.Body.Length}字节。");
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

            Abandon(ended
                ? "读线上字节时流到了尽头"
                : next is null
                    ? $"等下一块的 ENQ 超过 T4（{(int)_options.InterBlockTimeout.TotalMilliseconds} 毫秒）"
                    : $"等下一块的 ENQ，先收到 {Name((Secs1Control)next.Value)}");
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

    /// <summary>读一个整块。长度不合法或校验和对不上就回 NAK 并结束这一轮，等对方重新敲门再发。</summary>
    private async Task<Secs1Block?> ReadBlockAsync(CancellationToken cancellation)
    {
        var lengthBuffer = await ReadExactlyAsync(1, cancellation).ConfigureAwait(false);
        if (lengthBuffer is null)
        {
            return null;
        }

        var length = lengthBuffer[0];
        if (length < Secs1Block.MinLength || length > Secs1Block.MaxLength)
        {
            Trace($"长度字节 0x{length:X2} 不在 {Secs1Block.MinLength} 到 {Secs1Block.MaxLength} 之间，回 NAK。");

            // 读到这儿基本是两头对不齐了：先把剩下的字节扫干净再回话，secs4j 也是这个顺序。
            await DrainStrayBytesAsync(cancellation).ConfigureAwait(false);
            await WriteControlAsync(Secs1Control.Nak, cancellation).ConfigureAwait(false);
            return null;
        }

        var rest = await ReadExactlyAsync(length + Secs1Block.ChecksumBytes, cancellation).ConfigureAwait(false);
        if (rest is null)
        {
            return null;
        }

        var frame = new byte[length + 3];
        frame[0] = length;
        rest.CopyTo(frame, 1);

        if (!Secs1Block.TryDecode(frame, out var block, out var error))
        {
            Trace($"块解不开：{error}，回 NAK。");
            await DrainStrayBytesAsync(cancellation).ConfigureAwait(false);
            await WriteControlAsync(Secs1Control.Nak, cancellation).ConfigureAwait(false);
            return null;
        }

        Trace($"收到 {block}。");
        await WriteControlAsync(Secs1Control.Ack, cancellation).ConfigureAwait(false);
        return block;
    }

    /// <summary>字节失步时把还没归属的字节读掉，读到线上安静下来为止（按 T1 判）。</summary>
    private async Task DrainStrayBytesAsync(CancellationToken cancellation)
    {
        var buffer = new byte[64];
        var total = 0;
        while (true)
        {
            var read = await ReadSomeAsync(buffer, cancellation).ConfigureAwait(false);
            if (read is null)
            {
                break;
            }

            total += read.Value;
        }

        if (total > 0)
        {
            Trace($"扫掉 {total} 个对不上块的字节。");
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

    /// <summary>读满 count 个字节，任何一个字节之间超过 T1 就报线上断了。</summary>
    private async Task<byte[]?> ReadExactlyAsync(int count, CancellationToken cancellation)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await ReadSomeAsync(buffer.AsMemory(offset, count - offset), cancellation)
                .ConfigureAwait(false);
            if (read is null)
            {
                return null;
            }

            offset += read.Value;
        }

        return buffer;
    }

    /// <summary>返回读到的字节数；null 表示 T1 到点或流到了尽头，调用方据此结束这一轮。</summary>
    private async Task<int?> ReadSomeAsync(Memory<byte> buffer, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(_options.InterCharacterTimeout);
        try
        {
            var read = await _stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            return read == 0 ? null : read;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            Trace($"读字节超过 T1（{(int)_options.InterCharacterTimeout.TotalMilliseconds} 毫秒）。");
            return null;
        }
    }

    /// <summary>
    /// 发送方等读线程递过来的一个控制字节（握手的一步）。没等到返回 null，
    /// 是超时还是断开由调用方判。同一时刻只有一个发送方在等，读线程自己收块时不走这里。
    /// </summary>
    private async Task<Secs1Control?> WaitForControlAsync(TimeSpan timeout, CancellationToken cancellation)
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
            return await waiter.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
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

        _stream.Dispose();
        _writeGate.Dispose();
        _transferGate.Dispose();
    }
}
