using System.Globalization;
using QoderSecs.Core.Messages;

namespace QoderSecs.App.ViewModels;

/// <summary>
/// 消息头与自动回复编辑条的独立状态。加载快照时只刷新绑定、不回写消息库；
/// 用户编辑时通过回调交给 MainViewModel 执行原有 Core 操作。
/// </summary>
internal sealed class MessageEditorState : ObservableObject
{
    private readonly Action _commitName;
    private readonly Action _commitDescription;
    private readonly Action _commitHeader;
    private readonly Action _commitAutoReply;
    private bool _loading;
    private string _messageName = string.Empty;
    private string _messageDescription = string.Empty;
    private string _streamText = string.Empty;
    private string _functionText = string.Empty;
    private bool _messageWBit;
    private AutoReplyOption _messageAutoReply = AutoReplyOptions.None;
    private IReadOnlyList<AutoReplyOption> _autoReplyCandidates = [AutoReplyOptions.None];

    public MessageEditorState(
        Action commitName,
        Action commitDescription,
        Action commitHeader,
        Action commitAutoReply)
    {
        _commitName = commitName;
        _commitDescription = commitDescription;
        _commitHeader = commitHeader;
        _commitAutoReply = commitAutoReply;
    }

    public string MessageName
    {
        get => _messageName;
        set
        {
            if (SetProperty(ref _messageName, value) && !_loading)
            {
                _commitName();
            }
        }
    }

    public string MessageDescription
    {
        get => _messageDescription;
        set
        {
            if (SetProperty(ref _messageDescription, value) && !_loading)
            {
                _commitDescription();
            }
        }
    }

    public string StreamText
    {
        get => _streamText;
        set
        {
            if (SetProperty(ref _streamText, value) && !_loading)
            {
                _commitHeader();
            }
        }
    }

    public string FunctionText
    {
        get => _functionText;
        set
        {
            if (SetProperty(ref _functionText, value) && !_loading)
            {
                _commitHeader();
            }
        }
    }

    public bool MessageWBit
    {
        get => _messageWBit;
        set
        {
            if (SetProperty(ref _messageWBit, value) && !_loading)
            {
                _commitHeader();
            }
        }
    }

    public AutoReplyOption MessageAutoReply
    {
        get => _messageAutoReply;
        set
        {
            // ComboBox 换候选列表时会先反推 null，那不是用户清除自动回复。
            if (value is null)
            {
                return;
            }

            if (SetProperty(ref _messageAutoReply, value) && !_loading)
            {
                _commitAutoReply();
            }
        }
    }

    public IReadOnlyList<AutoReplyOption> AutoReplyCandidates
    {
        get => _autoReplyCandidates;
        private set => SetProperty(ref _autoReplyCandidates, value);
    }

    public void Load(MessageEntry? entry, IReadOnlyList<AutoReplyOption> candidates)
    {
        _loading = true;
        try
        {
            MessageName = entry?.Name ?? string.Empty;
            MessageDescription = entry?.Description ?? string.Empty;
            StreamText = entry?.Stream.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            FunctionText = entry?.Function.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            MessageWBit = entry?.WBit ?? false;
            AutoReplyCandidates = candidates;
            MessageAutoReply = AutoReplyOptions.Find(candidates, entry?.AutoReply);
        }
        finally
        {
            _loading = false;
        }
    }
}
