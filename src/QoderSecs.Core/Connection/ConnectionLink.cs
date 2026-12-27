using QoderSecs.Core.Messages;
using QoderSecs.Core.Profiles;
using Secs4Net;
using QoderSecs.Core.Localization;

namespace QoderSecs.Core.Connection;

/// <summary>
/// 界面上那一条「连接」。传输方式由参数里的 Transport 决定：
/// HSMS 走 <see cref="HsmsLink"/>，SECS-I 走 <see cref="Secs1Link"/>；
/// 记录、配对、日志、自动回复和阶段都挂在同一个 <see cref="SecsSession"/> 上，
/// 换传输方式不会换掉界面订阅的那一份记录。
/// </summary>
public sealed class ConnectionLink : IAsyncDisposable
{
    /// <summary>两种传输共用的成功文案前缀；业务状态由 <see cref="SendResult.Status"/> 表达。</summary>
    public static readonly string SentPrefix = SecsSession.SentPrefix;

    private readonly object _gate = new();
    private readonly SecsSession _session = new();
    private ISecsTransportLink? _active;

    /// <summary>测试替身：SECS-I 不打开串口，直接用内存管道。</summary>
    internal Func<ConnectionProfile, Stream>? Secs1StreamFactory { get; init; }

    /// <summary>测试替身：验证传输选择与收尾次数，不启动真实连接。</summary>
    internal Func<ConnectionProfile, ISecsTransportLink>? TransportLinkFactory { get; init; }

    public TranscriptCorrelator Transcript => _session.Transcript;

    public Func<MessageLibrary?>? LibraryProvider
    {
        get => _session.LibraryProvider;
        set => _session.LibraryProvider = value;
    }

    public Func<ConnectionProfile, string>? SessionDirectoryFactory
    {
        get => _session.SessionDirectoryFactory;
        set => _session.SessionDirectoryFactory = value;
    }

    public TranscriptLog? Log => _session.Log;

    /// <summary>本次连接的日志目录；断开后为 null。</summary>
    public string? SessionDirectory => _session.SessionDirectory;

    /// <summary>本进程最后一次开过的会话目录；断开后仍保留，界面用它定位日志。</summary>
    public string? LastSessionDirectory => _session.LastSessionDirectory;

    public LinkPhase Phase => _session.Phase;

    public ConnectionProfile? Profile { get; private set; }

    public event EventHandler<LinkPhase>? PhaseChanged
    {
        add => _session.PhaseChanged += value;
        remove => _session.PhaseChanged -= value;
    }

    /// <summary>线路上实际在用的 DeviceId，跟随对端后才有值；配置里填的那个不变。</summary>
    public int? EffectiveDeviceId => _session.EffectiveDeviceId;

    public event EventHandler<int>? DeviceIdFollowed
    {
        add => _session.DeviceIdFollowed += value;
        remove => _session.DeviceIdFollowed -= value;
    }

    public bool CanConnect
    {
        get
        {
            lock (_gate)
            {
                return _active is null;
            }
        }
    }

    public void Connect(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        ISecsTransportLink link;
        lock (_gate)
        {
            if (_active is not null)
            {
                throw new InvalidOperationException(Loc.T(
                    "当前已经有一条连接，请先断开。",
                    "A connection is already active; disconnect first.",
                    "이미 연결이 하나 있습니다. 먼저 연결을 끊으세요."));
            }

            link = TransportLinkFactory?.Invoke(profile) ?? (profile.Transport switch
            {
                TransportKind.Secs1 => new Secs1Link(_session) { StreamFactory = Secs1StreamFactory },
                _ => new HsmsLink(_session)
            });
            _active = link;
            Profile = profile;
        }

        try
        {
            link.Connect(profile);
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_active, link))
                {
                    _active = null;
                    Profile = null;
                }
            }

            throw;
        }
    }

    public async ValueTask DisconnectAsync()
    {
        ISecsTransportLink? link;
        lock (_gate)
        {
            link = _active;
            _active = null;
            Profile = null;
        }

        if (link is null)
        {
            await _session.CloseAsync().ConfigureAwait(false);
            return;
        }

        // 两种实现的 DisposeAsync 都等价于 DisconnectAsync；这里只走一次，
        // 避免先 Disconnect 再 Dispose 把会话收尾重复执行。
        await link.DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => DisconnectAsync();

    public Task<SendResult> SendAsync(SecsMessage message, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        ISecsTransportLink? link;
        lock (_gate)
        {
            link = _active;
        }

        return link?.SendAsync(message, cancellation)
            ?? throw new InvalidOperationException(Loc.T(
                "尚未连接，不能发送。",
                "Not connected; cannot send.",
                "연결되어 있지 않아 보낼 수 없습니다."));
    }

    public bool CancelPendingSend()
    {
        ISecsTransportLink? link;
        lock (_gate)
        {
            link = _active;
        }

        return link?.CancelPendingSend() ?? false;
    }
}

/// <summary>ConnectionLink 只关心这三件事；两种传输各自实现。</summary>
internal interface ISecsTransportLink : IAsyncDisposable
{
    ConnectionProfile? Profile { get; }

    bool CanConnect { get; }

    void Connect(ConnectionProfile profile);

    ValueTask DisconnectAsync();

    Task<SendResult> SendAsync(SecsMessage message, CancellationToken cancellation = default);

    bool CancelPendingSend();
}
