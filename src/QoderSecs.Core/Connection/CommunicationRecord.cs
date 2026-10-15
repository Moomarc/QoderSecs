using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace QoderSecs.Core.Connection;

/// <summary>通信记录里的一条。状态和耗时会随配对结果变化，因此实现 INotifyPropertyChanged。</summary>
public sealed class CommunicationRecord : INotifyPropertyChanged
{
    private RecordStatus _status;
    private int? _elapsedMilliseconds;
    private int? _linkedSystemBytes;

    public CommunicationRecord(
        SecsDirection direction,
        int systemBytes,
        SecsHeader header,
        DateTimeOffset timestamp,
        string sml,
        RecordStatus status)
    {
        Direction = direction;
        SystemBytes = systemBytes;
        Header = header;
        Timestamp = timestamp;
        Sml = sml;
        _status = status;
    }

    public SecsDirection Direction { get; }

    public int SystemBytes { get; }

    public SecsHeader Header { get; }

    public DateTimeOffset Timestamp { get; }

    public string Sml { get; }

    public RecordStatus Status
    {
        get => _status;
        internal set
        {
            if (_status == value)
            {
                return;
            }

            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
        }
    }

    /// <summary>请求与配对回复之间的耗时；只有请求收到回复后才有值。</summary>
    public int? ElapsedMilliseconds
    {
        get => _elapsedMilliseconds;
        internal set
        {
            if (_elapsedMilliseconds == value)
            {
                return;
            }

            _elapsedMilliseconds = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ElapsedText));
        }
    }

    /// <summary>回复指向的请求，或请求收到的回复，用的都是 SystemBytes。</summary>
    public int? LinkedSystemBytes
    {
        get => _linkedSystemBytes;
        internal set
        {
            if (_linkedSystemBytes == value)
            {
                return;
            }

            _linkedSystemBytes = value;
            OnPropertyChanged();
        }
    }

    public string StatusText => _status switch
    {
        RecordStatus.Sent => Direction == SecsDirection.Out ? "已发送" : "已收到",
        RecordStatus.AwaitingSecondary => "等待回复",
        RecordStatus.SecondaryReceived => "收到回复",
        RecordStatus.TimedOut => "T3 超时",
        RecordStatus.Received => "已收到",
        RecordStatus.AwaitingReply => "待本端回复",
        RecordStatus.Answered => "已自动回复",
        RecordStatus.AutoReplySkipped => "未自动回复",
        RecordStatus.PairedSecondary => "配对回复",
        RecordStatus.LateSecondary => "迟到回复",
        RecordStatus.OrphanSecondary => "无人等待的回复",
        _ => _status.ToString()
    };

    public string ElapsedText => ElapsedMilliseconds is { } ms ? $"{ms} ms" : string.Empty;

    public string Signature => Header.Signature;

    /// <summary>列表里「消息」那一列：没有名称时只显示 SxFy。</summary>
    public string MessageText => string.IsNullOrWhiteSpace(Header.Name)
        ? Signature
        : $"{Signature} {Header.Name}";

    public string DirectionText => Direction == SecsDirection.Out ? "发出" : "收到";

    public string SystemBytesText => SystemBytes.ToString("X8");

    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm:ss.fff");

    /// <summary>详情面板的整块文本；状态或耗时变了要重新生成。</summary>
    public string DetailText
    {
        get
        {
            var lines = new List<string>
            {
                $"时间     {TimeText}",
                $"方向     {DirectionText}",
                $"消息     {MessageText}",
                $"系统字节 {SystemBytesText}",
                $"状态     {StatusText}"
            };
            if (ElapsedMilliseconds is { } ms)
            {
                lines.Add($"耗时     {ms} ms");
            }

            lines.Add(string.Empty);
            lines.Add(Sml);

            return string.Join(Environment.NewLine, lines);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
