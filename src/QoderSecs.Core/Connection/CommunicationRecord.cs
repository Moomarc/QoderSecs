using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace QoderSecs.Core.Connection;

/// <summary>通信记录里的一条。状态和耗时会随配对结果变化，因此实现 INotifyPropertyChanged。</summary>
public sealed class CommunicationRecord : INotifyPropertyChanged
{
    private RecordStatus _status;
    private int? _elapsedMilliseconds;
    private int? _linkedSystemBytes;
    private string? _displayName;
    private bool _hasInferredName;

    public CommunicationRecord(
        SecsDirection direction,
        int systemBytes,
        SecsHeader header,
        DateTimeOffset timestamp,
        string? sml,
        RecordStatus status)
    {
        Direction = direction;
        SystemBytes = systemBytes;
        Header = header;
        Timestamp = timestamp;
        Sml = sml;
        _status = status;
        _displayName = header.Name;
    }

    public SecsDirection Direction { get; }

    public int SystemBytes { get; }

    public SecsHeader Header { get; }

    public DateTimeOffset Timestamp { get; }

    /// <summary>小消息的完整 SML。大消息为 null，正文只在 sml.log 里，按 SmlSequence 去读。</summary>
    public string? Sml { get; }

    /// <summary>sml.log 里这条正文的序号；没开日志时为 null。</summary>
    public long? SmlSequence { get; internal set; }

    private long? _smlByteLength;

    /// <summary>正文的字节数：小消息是 SML 文本的长度，大消息是 sml.log 里那块正文的实际长度。</summary>
    public long? SmlByteLength
    {
        get => _smlByteLength;
        internal set
        {
            if (_smlByteLength == value)
            {
                return;
            }

            _smlByteLength = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SmlSizeText));
        }
    }

    public string SmlSizeText => SmlByteLength is not { } bytes
        ? string.Empty
        : bytes < 10240
            ? $"{bytes} B"
            : $"{bytes / 1024.0 / 1024.0:F2} MB";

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
            OnPropertyChanged(nameof(StatusColumnText));
            OnPropertyChanged(nameof(RowTooltip));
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
        RecordStatus.SendFailed => "发送失败",
        RecordStatus.Received => "已收到",
        RecordStatus.AwaitingReply => "待本端回复",
        RecordStatus.Answered => "已自动回复",
        RecordStatus.AutoReplySkipped => "未自动回复",
        RecordStatus.PairedSecondary => "配对回复",
        RecordStatus.LateSecondary => "迟到回复",
        RecordStatus.OrphanSecondary => "无人等待的回复",
        RecordStatus.LinkClosed => "连接已断开",
        RecordStatus.WaitAbandoned => "已取消等待",
        RecordStatus.ReplyDiscarded => "回复被丢弃",
        _ => _status.ToString()
    };

    /// <summary>只给格子里填数字，单位在表头「耗时(ms)」上，列宽才收得下来。</summary>
    public string ElapsedText => ElapsedMilliseconds is { } ms ? ms.ToString() : string.Empty;

    /// <summary>状态列只留有信息量的那几种：方向箭头和耗时已经说完的四种留空，全词仍在行提示里。</summary>
    public string StatusColumnText => _status switch
    {
        RecordStatus.Sent or RecordStatus.Received
            or RecordStatus.PairedSecondary or RecordStatus.SecondaryReceived => string.Empty,
        _ => StatusText
    };

    public string Signature => Header.Signature;

    public string? DisplayName => _displayName;

    public bool HasInferredName => _hasInferredName;

    public void SetInferredName(string? name)
    {
        if (!string.IsNullOrWhiteSpace(Header.Name))
        {
            return;
        }

        var inferred = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (_displayName == inferred && _hasInferredName == (inferred is not null))
        {
            return;
        }

        _displayName = inferred;
        _hasInferredName = inferred is not null;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(HasInferredName));
        OnPropertyChanged(nameof(MessageText));
        OnPropertyChanged(nameof(RowTooltip));
    }

    /// <summary>列表里「消息」那一列：没有名称时只显示 SxFy。</summary>
    public string MessageText => string.IsNullOrWhiteSpace(_displayName)
        ? Signature
        : $"{Signature} {_displayName}";

    public string DirectionText => Direction == SecsDirection.Out ? "发出" : "收到";

    /// <summary>方向列的箭头：右＝发出，左＝收到。文字留给日志和行提示。</summary>
    public string DirectionGlyph => Direction == SecsDirection.Out ? "→" : "←";

    public string SystemBytesText => SystemBytes.ToString("X8");

    /// <summary>行提示的完整文本。SystemBytes 不再占列，但值还得能查到；
    /// 不在 XAML 里用 StringFormat 拼，那个写法在标记扩展里会被吞掉只剩裸值。</summary>
    public string SystemBytesTooltip => $"SystemBytes {SystemBytesText}";

    /// <summary>状态列留空的那几种，全词只能在这里看到。</summary>
    public string RowTooltip => $"{SystemBytesTooltip}  {StatusText}" +
        (_hasInferredName ? "  名称按 SxFy 从本端消息库补全" : string.Empty);

    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm:ss.fff");

    /// <summary>
    /// 详情面板的整块文本。规格只要求时间和 SML 正文：方向、消息、SystemBytes、状态
    /// 列表那一行都有，不在这里重复。大消息正文在日志里，这里只给折叠行。
    /// </summary>
    public string DetailText
    {
        get
        {
            if (Sml is { } sml)
            {
                return $"时间     {TimeText}{Environment.NewLine}{Environment.NewLine}{sml}";
            }

            var size = SmlSizeText.Length == 0 ? "写入中" : SmlSizeText;
            return $"时间     {TimeText}{Environment.NewLine}{Environment.NewLine}" +
                   $"SML 共 {size}，正文在 sml.log 里，双击这里展开。";
        }
    }

    /// <summary>列表行没有显式设置 AutomationProperties.Name 时，UI 自动化会退回这个值；
    /// 不覆盖就会把 CLR 类型名念出来，读屏和自动化都拿不到有用信息。</summary>
    public override string ToString() => $"{TimeText} {DirectionText} {MessageText} {StatusText}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
