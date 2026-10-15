using Microsoft.Extensions.Options;
using QoderSecs.Core.Profiles;
using Secs4Net;
using Secs4Net.Sml;

namespace QoderSecs.Core.Connection;

/// <summary>
/// 一条 HSMS 连接。Role 只影响 profile 里的配置，Host 和 Equipment 走同一套代码。
/// 通信记录来自 Secs4Net 的收发回调，因此孤立和迟到的 Secondary 也能看到。
/// </summary>
public sealed class HsmsLink : IAsyncDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private HsmsConnection? _connection;
    private SecsGem? _gem;
    private Task? _receiveTask;

    public TranscriptCorrelator Transcript { get; } = new();

    public LinkPhase Phase { get; private set; } = LinkPhase.Offline;

    public ConnectionProfile? Profile { get; private set; }

    public event EventHandler<LinkPhase>? PhaseChanged;

    public bool CanConnect
    {
        get
        {
            lock (_gate)
            {
                return _connection is null;
            }
        }
    }

    public void Connect(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var options = SecsGemOptionsFactory.Create(profile);
        var holder = Options.Create(options);
        var logger = new TranscriptLogger(this);
        var connection = new HsmsConnection(holder, logger);
        var gem = new SecsGem(holder, connection, logger);
        var cts = new CancellationTokenSource();

        lock (_gate)
        {
            if (_connection is not null)
            {
                gem.Dispose();
                connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw new InvalidOperationException("当前已经有一条连接，请先断开。");
            }

            connection.ConnectionChanged += OnConnectionChanged;
            _connection = connection;
            _gem = gem;
            _cts = cts;
            Profile = profile;
        }

        try
        {
            connection.Start(cts.Token);
        }
        catch (Exception ex)
        {
            _ = DisconnectAsync();
            throw new InvalidOperationException(DescribeStartFailure(profile, ex), ex);
        }

        _receiveTask = Task.Run(() => PumpAsync(gem, cts.Token), CancellationToken.None);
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
                // v1 到阶段 4 才回复；这里只释放解码出来的数组。
                request.PrimaryMessage.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Record(SecsDirection direction, int systemBytes, SecsMessage message)
    {
        var header = new SecsHeader(message.S, message.F, message.ReplyExpected, message.Name);
        string sml;
        try
        {
            sml = SmlWriter.ToSml(message);
        }
        catch (Exception ex)
        {
            sml = $"{header.Signature} 无法转成 SML：{ex.Message}";
        }

        var at = DateTimeOffset.Now;
        if (direction == SecsDirection.Out)
        {
            Transcript.RecordOutbound(header, systemBytes, sml, at);
        }
        else
        {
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
