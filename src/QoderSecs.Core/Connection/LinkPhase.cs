using QoderSecs.Core.Localization;

namespace QoderSecs.Core.Connection;

public enum LinkPhase
{
    /// <summary>尚未连接。</summary>
    Offline,

    /// <summary>正在建立 HSMS 或等待 Select。</summary>
    Connecting,

    /// <summary>TCP 已连通但还没收到 SelectResponse。</summary>
    Connected,

    /// <summary>已 Select，可以收发 SECS 消息。</summary>
    Online,

    /// <summary>上过线之后对端断了。本端连接对象还在，槽位仍被占着，要手动断开才能重连。</summary>
    PeerLost,

    /// <summary>对端断开后 Secs4Net 正在重连。</summary>
    Retrying,

    /// <summary>连上 TCP 却反复在 Select 之前夭折（或对端回 Communication Already Active）：对端已被别的主机占用，已停止自动重连。</summary>
    Occupied,

    /// <summary>正在主动断开。</summary>
    Disconnecting
}

public static class LinkPhaseExtensions
{
    public static bool IsLocked(this LinkPhase phase) => phase != LinkPhase.Offline;

    public static string Text(this LinkPhase phase) => phase switch
    {
        LinkPhase.Offline => Loc.T("未连接", "Offline", "오프라인"),
        LinkPhase.Connecting => Loc.T("连接中", "Connecting", "연결 중"),
        LinkPhase.Connected => Loc.T("已连通，等待 Select", "Connected, waiting Select", "연결됨, Select 대기"),
        LinkPhase.Online => Loc.T("已连接", "Connected", "연결됨"),
        LinkPhase.PeerLost => Loc.T("对方已断开", "Peer closed", "상대 끊김"),
        LinkPhase.Retrying => Loc.T("重连中", "Reconnecting", "재연결 중"),
        LinkPhase.Occupied => Loc.T("连接已被占用", "Connection in use", "연결 사용 중"),
        LinkPhase.Disconnecting => Loc.T("断开中", "Disconnecting", "연결 해제 중"),
        _ => phase.ToString()
    };
}
