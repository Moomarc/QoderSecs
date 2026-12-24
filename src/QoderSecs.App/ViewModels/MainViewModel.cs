using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using QoderSecs.App.Commands;
using QoderSecs.Core.Connection;
using QoderSecs.Core.Messages;
using QoderSecs.Core.Profiles;
using QoderSecs.Core.Localization;

namespace QoderSecs.App.ViewModels;

/// <summary>传输方式下拉框的一行。显示文字和枚举分开，界面上写「SECS I」，代码里仍是 TransportKind.Secs1。</summary>
public sealed record TransportOption(TransportKind Kind, string Display);

public sealed class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>详情区一次最多灌这么多字符，再多 TextBox 就画不动了；剩下的指路到 sml.log。</summary>
    private const int DetailCharacterCap = 512 * 1024;

    /// <summary>SML 预览的上限，同样是 TextBox 画不动的问题；超过就只显示一句说明。</summary>
    private const int SmlPreviewCharacterCap = 256 * 1024;

    /// <summary>结构改动到刷新 SML 预览之间的等待。打字期间不断重建大消息，界面会跟不上手。</summary>
    private const int StructureRefreshDelayMilliseconds = 250;

    /// <summary>小树维持全部展开；超过这个规模只展开根节点，其余层首次展开时再创建。</summary>
    private const int EagerTreeNodeLimit = 256;

    /// <summary>状态点的颜色。冻结过的画刷可以跨线程给绑定用，不用每次新建。</summary>
    private static readonly Brush OnlineBrush = Frozen("#16865C");
    private static readonly Brush PeerLostBrush = Frozen("#C93C37");
    private static readonly Brush OccupiedBrush = Frozen("#B56918");
    private static readonly Brush BusyBrush = Frozen("#B56918");
    private static readonly Brush OfflineBrush = Frozen("#98A2B3");

    /// <summary>状态栏两种颜色：平时和 XAML 里的 MutedBrush 一致，报错用红。</summary>
    private static readonly Brush StatusMutedBrush = Frozen("#667085");
    private static readonly Brush StatusErrorBrush = Frozen("#C93C37");

    private readonly ConnectionSettingsStore _settingsStore;
    private readonly ConnectionLink _link = new();
    private bool _isLinkBusy;
    private bool _isSendWaiting;
    private Task? _connectInFlight;
    private LinkPhase _phase = LinkPhase.Offline;
    private CommunicationRecord? _selectedRecord;
    private readonly ListCollectionView _recordsView;
    private string _recordFilterText = string.Empty;
    private bool _recordFilterHasError;
    private int? _filterStream;
    private int? _filterFunction;
    private int _visibleRecordCount;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private CancellationTokenSource? _saveDebounce;
    private ConnectionProfile _profile = ConnectionProfile.CreateDefault();
    private bool _loadingEditor;
    private MessageLibrary _library = MessageLibrary.Empty;
    private string _libraryPath = string.Empty;
    private string _searchText = string.Empty;
    private MessageEntry? _selectedMessage;
    /// <summary>
    /// 两棵树各自的节点登记。条目那一档和消息体那一档的元素永远是两批不同的 XElement，
    /// 分段靠 Core 的 SecsSections，界面上不写第二份判断。
    /// </summary>
    private readonly List<StructureNodeViewModel> _structureNodes = [];
    private readonly List<StructureNodeViewModel> _entryNodes = [];

    /// <summary>每棵树自己的选中项。字典页和结构页各自记一份，切页签不会把选中串到另一棵树上去。</summary>
    private StructureNodeViewModel? _selectedStructureNode;
    private StructureNodeViewModel? _selectedEntryNode;
    private StructureNodeViewModel? _editingNode;
    private int _editorTab;

    /// <summary>
    /// 结构树的剪贴板，进程内一个槽。存的是克隆体——它不挂在任何树上，
    /// 所以换消息、重新导入、删掉原节点都不会让这一份跟着变形。
    /// </summary>
    private XElement? _structureClipboard;
    private CancellationTokenSource? _structureRefresh;
    private string _pasteSmlText = string.Empty;
    private string _smlPreviewText = string.Empty;
    private bool _smlPreviewHasError;
    private bool _loadingMessageEditor;
    private bool _refreshingMessages;
    private bool _deferMessageListRefresh;
    private int? _deferredMessageIndex;
    private string _messageName = string.Empty;
    private string _messageDescription = string.Empty;
    private string _streamText = string.Empty;
    private string _functionText = string.Empty;
    private bool _messageWBit;
    private AutoReplyOption _messageAutoReply = AutoReplyOptions.None;
    private IReadOnlyList<AutoReplyOption> _autoReplyCandidates = [AutoReplyOptions.None];
    private EndpointRole _role;
    private ConnectionMode _mode;
    private TransportKind _transport;
    private string _ipAddress = string.Empty;
    private int _port;
    private string _serialPortName = string.Empty;
    private int _baudRate;
    private int _dataBits;
    private SerialParity _parity;
    private SerialStopBits _stopBits;
    private SerialFlowControl _flowControl;
    private int _deviceId;
    private int _t1Seconds;
    private int _t2Seconds;
    private int _t3Seconds;
    private int _t4Seconds;
    private int _t5Seconds;
    private int _t6Seconds;
    private int _t7Seconds;
    private int _t8Seconds;
    private bool _linkTestEnabled;
    private int _linkTestIntervalSeconds;
    private bool _isConfigPanelOpen;
    private string _statusMessage = Loc.T("正在读取连接参数…", "Loading connection settings…", "연결 설정 불러오는 중…");
    private bool _statusIsError;

    public MainViewModel(ConnectionSettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
        ImportLibraryCommand = AsyncCommand(ImportLibraryAsync);
        ExportLibraryCommand = AsyncCommand(ExportLibraryAsync);
        ClearLibraryCommand = AsyncCommand(() =>
        {
            ClearLibrary();
            return Task.CompletedTask;
        });
        CheckAutoReplyCommand = new RelayCommand(CheckAutoReply);
        NewMessageCommand = AsyncCommand(() =>
        {
            NewMessage();
            return Task.CompletedTask;
        });
        DeleteMessageCommand = new RelayCommand(
            DeleteMessage,
            () => SelectedMessage is not null);
        DuplicateMessageCommand = new RelayCommand(
            DuplicateMessage,
            () => SelectedMessage is not null);
        AddChildCommand = new RelayCommand<SecsItemType>(AddChild, CanAddChildToSelection);
        AddSiblingCommand = new RelayCommand<SecsItemType>(
            AddSibling,
            () => SelectedNode is { IsDictionaryTree: false } node && StructureEditor.CanAddSibling(node.Element));
        DeleteNodeCommand = new RelayCommand(DeleteNode, () => SelectedNode is not null);
        CopyNodeCommand = new RelayCommand(CopyNode, () => SelectedNode is not null);
        PasteNodeCommand = new RelayCommand(PasteNode, CanPasteNode);
        SaveNodeAsEntryCommand = new RelayCommand(SaveNodeAsEntry, () => SelectedNode is not null);
        // 「新增数据」永远能点：字典是全局的一堆条目，不归某一条消息，
        // 库里还没有条目时也正好要靠它建第一条。
        NewEntryCommand = new RelayCommand<SecsItemType>(NewEntry);
        DeleteEntryCommand = new RelayCommand(DeleteEntry, () => SelectedDataEntry is not null);
        ApplySmlCommand = AsyncCommand(
            ApplyPastedSmlAsync,
            () => SelectedMessage is not null && PasteSmlText.Trim().Length > 0);
        ConnectCommand = AsyncCommand(ToggleConnectionAsync, () => CanToggleConnection);
        SendCommand = AsyncCommand(SendMessageAsync, () => CanSend);
        CancelSendCommand = new RelayCommand(CancelPendingWait, () => _isSendWaiting);
        OpenLogFolderCommand = new RelayCommand(OpenLogFolder, () => LogFolderPath is not null);
        ApplyRecordFilterCommand = new RelayCommand(ApplyRecordFilter, () => RecordFilterText.Trim().Length > 0);
        ClearRecordFilterCommand = new RelayCommand(
            () => ClearRecordFilter(announce: true),
            () => IsRecordFilterActive);
        ClearSearchCommand = new RelayCommand(
            () => SearchText = string.Empty,
            () => SearchText.Length > 0);
        _recordsView = new ListCollectionView(Records);
        RecordsView = _recordsView;
        _link.PhaseChanged += OnLinkPhaseChanged;
        _link.DeviceIdFollowed += OnDeviceIdFollowed;
        _link.Transcript.RecordAdded += OnRecordAdded;
        _link.Transcript.RecordRemoved += OnRecordRemoved;

        // 载入文件时整份换掉库实例，所以给取值委托而不是存引用。
        _link.LibraryProvider = () => _library;
    }

    public ObservableCollection<MessageEntry> Messages { get; } = [];

    public IReadOnlyList<EndpointRole> EndpointRoles { get; } = Enum.GetValues<EndpointRole>();

    public IReadOnlyList<ConnectionMode> ConnectionModes { get; } = Enum.GetValues<ConnectionMode>();

    public IReadOnlyList<TransportOption> TransportOptions { get; } =
    [
        new(TransportKind.Hsms, "HSMS"),
        new(TransportKind.Secs1, "SECS I")
    ];

    public IReadOnlyList<SerialParity> SerialParities { get; } = Enum.GetValues<SerialParity>();

    public IReadOnlyList<SerialStopBits> SerialStopBitOptions { get; } = Enum.GetValues<SerialStopBits>();

    public IReadOnlyList<SerialFlowControl> SerialFlowControls { get; } = Enum.GetValues<SerialFlowControl>();

    public AsyncRelayCommand ImportLibraryCommand { get; }

    public AsyncRelayCommand ExportLibraryCommand { get; }

    public AsyncRelayCommand ClearLibraryCommand { get; }

    public RelayCommand CheckAutoReplyCommand { get; }

    public AsyncRelayCommand NewMessageCommand { get; }

    public RelayCommand DeleteMessageCommand { get; }

    public RelayCommand DuplicateMessageCommand { get; }

    public RelayCommand<SecsItemType> AddChildCommand { get; }

    public RelayCommand<SecsItemType> AddSiblingCommand { get; }

    public RelayCommand DeleteNodeCommand { get; }

    public RelayCommand CopyNodeCommand { get; }

    public RelayCommand PasteNodeCommand { get; }

    public AsyncRelayCommand ApplySmlCommand { get; }

    public AsyncRelayCommand ConnectCommand { get; }

    public AsyncRelayCommand SendCommand { get; }

    public RelayCommand CancelSendCommand { get; }

    public RelayCommand OpenLogFolderCommand { get; }

    public RelayCommand ApplyRecordFilterCommand { get; }

    public RelayCommand ClearRecordFilterCommand { get; }

    public RelayCommand ClearSearchCommand { get; }

    public IReadOnlyList<ItemTypeOption> ItemTypeOptions { get; } = ItemTypeOption.All;

    public ObservableCollection<StructureNodeViewModel> StructureRootItems { get; } = [];

    /// <summary>字典页那棵树的顶层：一个条目就是一个顶层节点，不垫假根行（条目之间互不隶属）。</summary>
    public ObservableCollection<StructureNodeViewModel> EntryRootItems { get; } = [];

    /// <summary>数据字典那个页签的序号。页签顺序变了改这里，界面上不另找一遍。</summary>
    public const int DictionaryTabIndex = 2;

    /// <summary>SML 那个页签的序号。那一页没有树，属性栏在它上面不显示。</summary>
    public const int SmlTabIndex = 1;

    /// <summary>
    /// 消息编辑区当前停在哪个页签（0 结构、1 SML、2 数据字典）。
    /// 命令落在哪棵树上问它，不问「上一次点的是哪一行」——
    /// 人站在字典页却把删除加到消息结构上，是两棵树最容易出的错。
    /// </summary>
    public int EditorTab
    {
        get => _editorTab;
        set
        {
            if (!SetProperty(ref _editorTab, value))
            {
                return;
            }

            OnPropertyChanged(nameof(SelectedNode));
            OnPropertyChanged(nameof(HasSelectedNode));
            OnPropertyChanged(nameof(ShowsPropertyBar));
            RaiseTreeCommandCanExecute();
        }
    }

    /// <summary>
    /// 名称／值／描述那条属性栏显示不显示。它现在挂在页签外面，结构页和数据字典页共用，
    /// 内容跟着 SelectedNode 走；SML 页没有树、没有选中节点，就整条收起。
    /// </summary>
    public bool ShowsPropertyBar => EditorTab != SmlTabIndex;

    /// <summary>
    /// 当前这棵树的选中节点。两棵树各自记一份，读的时候按页签取，
    /// 所以人站在哪一页，命令就作用在哪一页的选中项上。
    /// </summary>
    public StructureNodeViewModel? SelectedNode =>
        EditorTab == DictionaryTabIndex ? _selectedEntryNode : _selectedStructureNode;

    /// <summary>行 VM 的 IsSelected 变成 true 时走这里。落在哪一份看节点自己在哪一段，不问页签。</summary>
    internal void OnNodeSelected(StructureNodeViewModel? node)
    {
        if (node is null)
        {
            // 命令做完时那个节点可能没建成（Core 拒了），这时保持原有选中，不清另一棵的。
            return;
        }

        if (IsEntryNode(node))
        {
            SetSelectedNode(ref _selectedEntryNode, node);
            SyncSelectedEntryFromTree();
            return;
        }

        SetSelectedNode(ref _selectedStructureNode, node);
    }

    /// <summary>树里没有可选中的节点了（删到空、换消息、整棵树重建）。只清自己那一棵的选中。</summary>
    internal void ClearStructureSelection() => SetSelectedNode(ref _selectedStructureNode, null);

    internal void ClearEntrySelection() => SetSelectedNode(ref _selectedEntryNode, null);

    private void SetSelectedNode(ref StructureNodeViewModel? lane, StructureNodeViewModel? value)
    {
        if (ReferenceEquals(lane, value))
        {
            return;
        }

        var previous = lane;
        lane = value;
        if (previous is not null)
        {
            previous.IsSelected = false;
            // 选中挪走了，上一行的行内编辑就结束。改出去的名称和值留住，不弹确认也不回滚
            // （用户 2026-10-18 定：不做 Esc 取消，提交是即时的）。
            previous.IsEditing = false;
        }

        if (ReferenceEquals(_editingNode, previous))
        {
            _editingNode = null;
        }

        if (value is not null)
        {
            value.IsSelected = true;
        }

        OnPropertyChanged(nameof(SelectedNode));
        OnPropertyChanged(nameof(HasSelectedNode));
        RaiseTreeCommandCanExecute();
    }

    /// <summary>节点属于字典段还是消息段，判断只有一条：Core 的 SecsSections。</summary>
    private static bool IsEntryNode(StructureNodeViewModel node) =>
        SecsSections.Of(node.Element) == SecsSection.Dictionary;

    public bool HasSelectedNode => SelectedNode is not null;

    /// <summary>结构页签没树可显示时的提示语；有树时是空串，XAML 用它把提示隐藏掉。</summary>
    public string StructureHint => SelectedMessage is null
        ? Loc.T("选择或新建消息后编辑结构", "Select or create a message to edit its structure", "메시지를 선택하거나 새로 만든 뒤 구조를 편집하세요")
        : StructureRootItems.Count == 0
            ? Loc.T("无消息体；用「+子项」添加根节点", "No message body; use '+Child' to add a root node", "메시지 본문 없음; '+하위 항목'으로 루트 노드를 추가하세요")
            : string.Empty;

    /// <summary>
    /// SML 页签的预览。转不出来时把原因直接写进预览框——
    /// 值不合法禁止发送这条规则，在发送做出来之前先在这里看得见。
    /// 大 PP body 不生成正文，预览框装不下几十兆文本。
    /// </summary>
    public string SmlPreviewText => _smlPreviewText;

    public bool SmlPreviewHasError => _smlPreviewHasError;

    public string PasteSmlText
    {
        get => _pasteSmlText;
        set
        {
            if (SetProperty(ref _pasteSmlText, value))
            {
                ApplySmlCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsConfigPanelOpen
    {
        get => _isConfigPanelOpen;
        set => SetProperty(ref _isConfigPanelOpen, value);
    }

    public ObservableCollection<CommunicationRecord> Records { get; } = [];

    /// <summary>
    /// 列表实际绑的是这一层视图，不是 <see cref="Records"/> 本身：筛选只换视图，
    /// 记录照常进集合，取消筛选时被藏起来的那些原样回来。
    /// </summary>
    public ICollectionView RecordsView { get; }

    /// <summary>筛选框里的字。回车才应用，光改字不动当前筛选。</summary>
    public string RecordFilterText
    {
        get => _recordFilterText;
        set
        {
            if (SetProperty(ref _recordFilterText, value))
            {
                // 一改字就把红框撤掉：红框只标记「刚才回车那一版写法不对」，
                // 留着不放会让人以为新输入也还没生效。
                RecordFilterHasError = false;
                ApplyRecordFilterCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>筛选框刚被回车校验拒绝。视图据此描红并改提示条文案。</summary>
    public bool RecordFilterHasError
    {
        get => _recordFilterHasError;
        private set => SetProperty(ref _recordFilterHasError, value);
    }

    /// <summary>只给 Stream 的筛选（S6 / 6）时 Function 为 null，视图按「整个 Stream」过滤。</summary>
    public bool IsRecordFilterActive => _filterStream is not null;

    /// <summary>应用到列表上的那一条，按界面写法补回 S 前缀，例如 S6 或 S6F11。</summary>
    public string ActiveRecordFilterText => _filterStream is { } stream
        ? _filterFunction is { } function ? $"S{stream}F{function}" : $"S{stream}"
        : string.Empty;

    /// <summary>通信记录面板空着时的提示语；有记录时是空串，XAML 靠它把提示隐藏掉。</summary>
    public string RecordsHint => Records.Count == 0
        ? Loc.T("尚无通信记录", "No communication records yet", "통신 기록이 아직 없습니다")
        : IsRecordFilterActive && _visibleRecordCount == 0
            ? Loc.T($"没有 {ActiveRecordFilterText} 的记录", $"No records for {ActiveRecordFilterText}", $"{ActiveRecordFilterText} 기록이 없습니다")
            : string.Empty;

    /// <summary>
    /// 本次连接的日志目录；断开后回落到本进程最后一次会话的目录。
    /// 从没连过时为 null，「查看日志」据此变灰。
    /// </summary>
    public string? LogFolderPath => _link.SessionDirectory ?? _link.LastSessionDirectory;

    /// <summary>按钮悬浮提示：说清楚打开的是当前会话还是上一次的目录。</summary>
    public string LogFolderHint => LogFolderPath is not { } path
        ? Loc.T("还没有连接过，暂无日志目录", "Never connected; no log folder yet", "아직 연결한 적이 없어 로그 폴더가 없습니다")
        : _link.SessionDirectory is not null
            ? Loc.T($"打开当前会话的日志目录：{path}", $"Open log folder for current session: {path}", $"현재 세션 로그 폴더 열기: {path}")
            : Loc.T($"打开上次会话的日志目录：{path}", $"Open log folder for previous session: {path}", $"이전 세션 로그 폴더 열기: {path}");

    /// <summary>
    /// 面板标题。超出条数上限被挤掉过老记录就要在这里说一句——
    /// 面板上只剩 5000 条而会话跑了两万条，不写清楚就是「记录凭空少了」，属于交互正确性。
    /// </summary>
    public string RecordsTitle => _link.Transcript.DiscardedRecords > 0
        ? Loc.T($"通信记录（已达 {_link.Transcript.RecordCap} 条上限，丢掉最早的 {_link.Transcript.DiscardedRecords} 条）", $"Records (limit {_link.Transcript.RecordCap} reached; dropped oldest {_link.Transcript.DiscardedRecords})", $"통신 기록(상한 {_link.Transcript.RecordCap}개 도달, 가장 오래된 {_link.Transcript.DiscardedRecords}개 폐기)")
        : Loc.T("通信记录", "Records", "통신 기록");

    public LinkPhase Phase
    {
        get => _phase;
        private set
        {
            if (SetProperty(ref _phase, value))
            {
                RaiseLinkStateNotifications();
            }
        }
    }

    public string PhaseText => Phase.Text();

    /// <summary>状态点：绿=已连接，红=对方断了，棕=连接被占用，橙=正在连或重连，灰=没连。</summary>
    public Brush PhaseBrush => Phase switch
    {
        LinkPhase.Online => OnlineBrush,
        LinkPhase.PeerLost => PeerLostBrush,
        LinkPhase.Occupied => OccupiedBrush,
        LinkPhase.Offline or LinkPhase.Disconnecting => OfflineBrush,
        _ => BusyBrush
    };

    public string ConnectButtonText => Phase.IsLocked()
        ? Loc.T("断开", "Disconnect", "연결 끊기")
        : Loc.T("连接", "Connect", "연결");

    /// <summary>断开时「连接」是顶栏唯一的主动作，用强调色；连上后这颗变成「断开」，退回描边。</summary>
    public bool ShowsConnectAccent => !Phase.IsLocked();

    /// <summary>连上以后配置只读，避免边跑边改端口和定时器。</summary>
    public bool AreParametersEditable => !Phase.IsLocked() && !_isLinkBusy;

    public CommunicationRecord? SelectedRecord
    {
        get => _selectedRecord;
        set
        {
            if (ReferenceEquals(_selectedRecord, value))
            {
                return;
            }

            if (_selectedRecord is not null)
            {
                _selectedRecord.PropertyChanged -= OnSelectedRecordChanged;
            }

            _detailLoad?.Cancel();
            _detailLoad = null;
            _selectedRecord = value;
            _detailExpanded = false;
            if (value is not null)
            {
                value.PropertyChanged += OnSelectedRecordChanged;
            }

            OnPropertyChanged();
            RecordDetail = value is null ? Loc.T("选中一条记录看详情", "Select a record to view details", "기록을 선택하면 상세를 볼 수 있습니다") : value.DetailText;
        }
    }

    private string _recordDetail = Loc.T("选中一条记录看详情", "Select a record to view details", "기록을 선택하면 상세를 볼 수 있습니다");
    private bool _detailExpanded;
    private CancellationTokenSource? _detailLoad;

    public string RecordDetail
    {
        get => _recordDetail;
        private set => SetProperty(ref _recordDetail, value);
    }

    /// <summary>
    /// 大消息正文默认折叠，双击详情区展开或收起。展开时从 sml.log 分段读，
    /// 每读一页就刷新一次，界面跟着往下滚；正文太大的时候不会一次性塞进内存外的控件。
    /// </summary>
    public async Task ToggleDetailExpandAsync()
    {
        if (_selectedRecord is not { } record || record.Sml is not null)
        {
            return;
        }

        _detailLoad?.Cancel();
        _detailLoad = null;

        var header = Loc.T($"时间     {record.TimeText}{Environment.NewLine}{Environment.NewLine}", $"Time     {record.TimeText}{Environment.NewLine}{Environment.NewLine}", $"시간     {record.TimeText}{Environment.NewLine}{Environment.NewLine}");

        if (_detailExpanded)
        {
            _detailExpanded = false;
            RecordDetail = record.DetailText;
            return;
        }

        if (record.SmlSequence is not { } sequence || _link.Log is not { } log)
        {
            RecordDetail = header + Loc.T("这次会话的日志已经关闭，正文读不出来了。", "This session's log is closed; the body cannot be read.", "이 세션의 로그가 닫혀 본문을 읽을 수 없습니다.");
            return;
        }

        if (!log.TryGetSmlLocation(sequence, out var location))
        {
            RecordDetail = header + Loc.T("正文还在写盘，稍后再展开。", "Body is still being written; expand again shortly.", "본문을 아직 기록 중입니다. 잠시 후 다시 펼치세요.");
            return;
        }

        _detailExpanded = true;
        var cancellation = (_detailLoad = new CancellationTokenSource()).Token;
        RecordDetail = header + Loc.T("正在读取 sml.log…", "Reading sml.log…", "sml.log 읽는 중…");
        try
        {
            // 只往界面里灌这么多：10MB 的 B 展开成 SML 有三十兆，TextBox 装不下也画不动。
            var builder = new StringBuilder(header);
            await using var reader = await log.OpenBlockReaderAsync(location, cancellation);
            while (builder.Length < DetailCharacterCap)
            {
                var page = await reader.ReadPageAsync(cancellation);
                if (page is null)
                {
                    break;
                }

                // 这一页可能是在选中已经换掉之后才读回来的。不先看一眼令牌，
                // 上一条记录的正文就会盖到新选中的那条头上。
                cancellation.ThrowIfCancellationRequested();
                builder.Append(page);
                RecordDetail = builder.ToString();
            }

            if (builder.Length >= DetailCharacterCap)
            {
                RecordDetail = builder.Append(
                    Loc.T($"{Environment.NewLine}…… 这里只显示前 {DetailCharacterCap / 1024} KB，", $"{Environment.NewLine}... showing only the first {DetailCharacterCap / 1024} KB; ", $"{Environment.NewLine}... 앞 {DetailCharacterCap / 1024} KB만 표시합니다. ") +
                    Loc.T($"完整正文在 {log.SmlLogPath}", $"full body is in {log.SmlLogPath}", $"전체 본문은 {log.SmlLogPath}에 있습니다.")).ToString();
            }
        }
        catch (OperationCanceledException)
        {
            // 换了选中或收起：这次读取作废，新的选中会重写详情。
        }
        catch (IOException exception)
        {
            RecordDetail = header + Loc.T($"读 sml.log 失败：{exception.Message}", $"Failed to read sml.log: {exception.Message}", $"sml.log 읽기 실패: {exception.Message}");
        }
    }

    public EndpointRole Role
    {
        get => _role;
        set => SetEditorProperty(ref _role, value);
    }

    public ConnectionMode Mode
    {
        get => _mode;
        set => SetEditorProperty(ref _mode, value);
    }

    public TransportKind Transport
    {
        get => _transport;
        set
        {
            if (SetEditorProperty(ref _transport, value))
            {
                OnPropertyChanged(nameof(HsmsSettingsVisibility));
                OnPropertyChanged(nameof(Secs1SettingsVisibility));
            }
        }
    }

    /// <summary>参数面板按传输方式分成两套，同一时刻只露一套。</summary>
    public Visibility HsmsSettingsVisibility =>
        _transport == TransportKind.Hsms ? Visibility.Visible : Visibility.Collapsed;

    public Visibility Secs1SettingsVisibility =>
        _transport == TransportKind.Secs1 ? Visibility.Visible : Visibility.Collapsed;

    public string IpAddress
    {
        get => _ipAddress;
        set => SetEditorProperty(ref _ipAddress, value);
    }

    public int Port
    {
        get => _port;
        set => SetEditorProperty(ref _port, value);
    }

    public string SerialPortName
    {
        get => _serialPortName;
        set => SetEditorProperty(ref _serialPortName, value);
    }

    public int BaudRate
    {
        get => _baudRate;
        set => SetEditorProperty(ref _baudRate, value);
    }

    public int DataBits
    {
        get => _dataBits;
        set => SetEditorProperty(ref _dataBits, value);
    }

    public SerialParity Parity
    {
        get => _parity;
        set => SetEditorProperty(ref _parity, value);
    }

    public SerialStopBits StopBits
    {
        get => _stopBits;
        set => SetEditorProperty(ref _stopBits, value);
    }

    public SerialFlowControl FlowControl
    {
        get => _flowControl;
        set => SetEditorProperty(ref _flowControl, value);
    }

    public int DeviceId
    {
        get => _deviceId;
        set
        {
            if (SetEditorProperty(ref _deviceId, value))
            {
                        OnPropertyChanged(nameof(DeviceIdFollowNote));
            }
        }
    }

    public int T1Seconds
    {
        get => _t1Seconds;
        set => SetEditorProperty(ref _t1Seconds, value);
    }

    public int T2Seconds
    {
        get => _t2Seconds;
        set => SetEditorProperty(ref _t2Seconds, value);
    }

    public int T3Seconds
    {
        get => _t3Seconds;
        set => SetEditorProperty(ref _t3Seconds, value);
    }

    public int T4Seconds
    {
        get => _t4Seconds;
        set => SetEditorProperty(ref _t4Seconds, value);
    }

    public int T5Seconds
    {
        get => _t5Seconds;
        set => SetEditorProperty(ref _t5Seconds, value);
    }

    public int T6Seconds
    {
        get => _t6Seconds;
        set => SetEditorProperty(ref _t6Seconds, value);
    }

    public int T7Seconds
    {
        get => _t7Seconds;
        set => SetEditorProperty(ref _t7Seconds, value);
    }

    public int T8Seconds
    {
        get => _t8Seconds;
        set => SetEditorProperty(ref _t8Seconds, value);
    }

    public bool LinkTestEnabled
    {
        get => _linkTestEnabled;
        set => SetEditorProperty(ref _linkTestEnabled, value);
    }

    public int LinkTestIntervalSeconds
    {
        get => _linkTestIntervalSeconds;
        set => SetEditorProperty(ref _linkTestIntervalSeconds, value);
    }

    /// <summary>顶栏上一眼能看到当前要连哪儿；详细参数在「连接参数」面板里改。</summary>
    public string ConfigurationSummary => _transport == TransportKind.Secs1
        ? $"{Role} · SECS-I {SerialPortName} {BaudRate} · Dev {DeviceIdInUseText} · T3 {T3Seconds}s"
        : $"{Role} · HSMS {Mode} · {IpAddress}:{Port} · Dev {DeviceIdInUseText} · T3 {T3Seconds}s";

    /// <summary>
    /// 顶栏摘要报线路上实际在用的 DeviceId。跟随对端后它和参数框里填的那个不一样，
    /// 摘要必须报实际值，否则界面说的和线上跑的是两回事。
    /// </summary>
    private string DeviceIdInUseText => _link.EffectiveDeviceId is { } followed
        ? Loc.T($"{followed}(跟随)", $"{followed} (peer)", $"{followed}(상대)")
        : DeviceId.ToString();

    /// <summary>
    /// 参数框旁边那行说明。框里始终是用户填的值，跟随后的实际值在这里说清楚，
    /// 两个数都看得到，也不悄悄改持久化配置。没跟随时不占地方。
    /// </summary>
    public string DeviceIdFollowNote => _link.EffectiveDeviceId is { } followed
        ? Loc.T($"实际在用 {followed}（已跟随对端）。上面填的 {DeviceId} 不变，下次连接仍按它起。", $"Using {followed} (following peer). The {DeviceId} above is unchanged; next connect uses it again.", $"실제 사용 중 {followed}(상대 추적). 위에 입력한 {DeviceId}은(는) 바뀌지 않으며 다음 연결 때 다시 사용됩니다.")
        : string.Empty;

    public Visibility DeviceIdFollowNoteVisibility => _link.EffectiveDeviceId is null
        ? Visibility.Collapsed
        : Visibility.Visible;

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            // 写进任何一句新的话，都算上一条错误已经被读掉了，红色跟着退。
            _statusIsError = false;
            SetProperty(ref _statusMessage, value);
            OnPropertyChanged(nameof(StatusIsError));
            OnPropertyChanged(nameof(StatusBrush));
        }
    }

    /// <summary>状态栏这句是不是在报错。</summary>
    public bool StatusIsError => _statusIsError;

    /// <summary>状态栏前景色：平时和 XAML 的 MutedBrush 一致，报错转红。</summary>
    public Brush StatusBrush => _statusIsError ? StatusErrorBrush : StatusMutedBrush;

    /// <summary>
    /// 启动阶段的一次性交代，比如老目录改名结果。
    /// 只能在 InitializeAsync 之后调，否则会被初始化那条状态盖掉。
    /// </summary>
    public void ShowStartupNotice(string notice) => StatusMessage = notice;

    /// <summary>
    /// 大值整段替换后的回执。粘贴、拖放、按钮三条路共用这一句，
    /// 各写一份就会有的报有的不报。
    /// </summary>
    public void ShowValueReplaced(string typeLabel, string source, int characterCount) =>
        StatusMessage = Loc.T($"已整段替换 {typeLabel} 节点的值（{source}，{characterCount:N0} 个字符）。", $"Replaced the whole {typeLabel} node value ({source}, {characterCount:N0} chars).", $"{typeLabel} 노드 값을 전체 교체했습니다({source}, {characterCount:N0}자).");

    /// <summary>
    /// 关窗口时程序要落盘再断开，这期间整窗是禁用的。
    /// 不写一句，用户看到的就是一秒钟的灰窗，和卡死分不出来。
    /// </summary>
    public void ShowShutdownNotice() => StatusMessage = Loc.T("正在保存日志并断开连接，稍等…", "Saving logs and disconnecting…", "로그를 저장하고 연결을 끊는 중…");

    /// <summary>
    /// 失败要说清楚，而且不能被随后到来的连接状态变化冲掉——
    /// 报错之后紧接着一次 PeerLost 或 Retrying，原因就没了，只剩一句无关的话。
    /// </summary>
    private void Fail(string message)
    {
        StatusMessage = message;
        _statusIsError = true;
        OnPropertyChanged(nameof(StatusIsError));
        OnPropertyChanged(nameof(StatusBrush));
    }

    public string LibraryHeader
    {
        // 只报条数：左栏被右侧「文件 + 新消息」挤得只剩一条窄轨，
        // 这个写法最短，三种语言的按钮宽度下都能完整显示。
        get => Loc.T($"消息库 {_library.Messages.Count}", $"Library {_library.Messages.Count}", $"메시지 {_library.Messages.Count}");
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                RefreshMessages();
                ClearSearchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public MessageEntry? SelectedMessage
    {
        get => _selectedMessage;
        set
        {
            if (_refreshingMessages && value is null)
            {
                return;
            }

            if (SetProperty(ref _selectedMessage, value))
            {
                OnPropertyChanged(nameof(HasSelectedMessage));
                EditorTab = 0;
                SyncMessageEditor();
                RefreshStructure();
                SendCommand.RaiseCanExecuteChanged();
                DeleteMessageCommand.RaiseCanExecuteChanged();
                DuplicateMessageCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedMessage => SelectedMessage is not null;

    public string MessageName
    {
        get => _messageName;
        set
        {
            if (SetProperty(ref _messageName, value) && !_loadingMessageEditor)
            {
                CommitMessageName();
            }
        }
    }

    public string MessageDescription
    {
        get => _messageDescription;
        set
        {
            if (SetProperty(ref _messageDescription, value) && !_loadingMessageEditor)
            {
                CommitDescription();
            }
        }
    }

    public string StreamText
    {
        get => _streamText;
        set
        {
            if (SetProperty(ref _streamText, value) && !_loadingMessageEditor)
            {
                CommitHeader();
            }
        }
    }

    public string FunctionText
    {
        get => _functionText;
        set
        {
            if (SetProperty(ref _functionText, value) && !_loadingMessageEditor)
            {
                CommitHeader();
            }
        }
    }

    public bool MessageWBit
    {
        get => _messageWBit;
        set
        {
            if (SetProperty(ref _messageWBit, value) && !_loadingMessageEditor)
            {
                CommitHeader();
            }
        }
    }

    /// <summary>下拉框选中的一项。存进库的还是名字（TargetName），界面上看的是 Display。</summary>
    public AutoReplyOption MessageAutoReply
    {
        get => _messageAutoReply;
        set
        {
            // 换候选列表时 ComboBox 会先把选中项清成 null，那一下不是用户操作，不能拿去改写库。
            if (value is null)
            {
                return;
            }

            if (SetProperty(ref _messageAutoReply, value) && !_loadingMessageEditor)
            {
                CommitAutoReply();
            }
        }
    }

    public IReadOnlyList<AutoReplyOption> AutoReplyCandidates => _autoReplyCandidates;

    /// <summary>字段标题带上本条的 SxF（和 W），用户不用回左栏去核对这条是几号。</summary>
    /// <summary>
    /// 标签只写字段名。带上「本条 S1F2 W」在中栏 3* 的宽度里会被截成「本条 S1F…」，
    /// 而 SxFy 和 W 就在旁边那几格，标签里再写一遍只是挤占下拉框的宽度。
    /// </summary>
    public string AutoReplyFieldLabel => Loc.T("自动回复", "Auto-reply", "자동 응답");

    public bool HasMessages => Messages.Count > 0;

    public string EmptyHint => _library.Messages.Count == 0
        ? Loc.T("消息库为空\n用「文件」菜单导入 .sxml", "Library is empty\nImport .sxml from the File menu", "메시지 라이브러리가 비어 있음\n'파일' 메뉴에서 .sxml을 가져오세요")
        : Loc.T("没有匹配的消息", "No matching messages", "일치하는 메시지가 없습니다");

    /// <summary>
    /// 读那份唯一的连接参数。文件不存在或内容不可用时退回默认值，原因写在状态栏里，
    /// 程序照常能用：用户直接在面板上改 IP 和端口就行，不需要先有一个"配置"。
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var loaded = await _settingsStore.LoadAsync(cancellationToken);

        _profile = loaded.Profile;
        LoadEditor(_profile);

        // 参数文件读不出来、内容坏了或参数越界，程序会退回默认值继续用。
        // 这是要让人看见的事，标红；但不拦住使用。
        if (loaded.Problem is { } problem)
        {
            Fail(problem);
        }
        else
        {
            StatusMessage = Loc.T("连接参数已就绪，点「连接」开始。", "Settings ready; click Connect to start.", "연결 설정 준비 완료. '연결'을 누르세요.");
        }
    }

    public async Task FlushAsync()
    {
        CancelScheduledSave();
        await SaveCurrentProfileAsync(CancellationToken.None);
    }

    public void Dispose()
    {
        CancelScheduledSave();
        CancelStructureRefresh();
    }

    /// <summary>关窗口时先落盘再断开，端口要还给系统。</summary>
    public async Task ShutdownAsync()
    {
        await FlushAsync();

        // 连接跑在线程池上，关窗口可能正好撞上「正在打开串口」。
        // 不等它结束就断开，会在连接刚建好之后把端口和日志丢给一次已经跑完的收尾。
        if (_connectInFlight is { } connecting)
        {
            try
            {
                await connecting;
            }
            catch (Exception)
            {
                // 连接失败的原因由 ConnectAsync 那边写状态栏；这里只是等它结束。
            }
        }

        await DisconnectAsync();
    }

    private bool CanToggleConnection => !_isLinkBusy;

    private async Task ToggleConnectionAsync()
    {
        if (_link.CanConnect)
        {
            await ConnectAsync();
            return;
        }

        await DisconnectAsync();
    }

    private async Task ConnectAsync()
    {
        SetLinkBusy(true);
        try
        {
            CancelScheduledSave();
            if (!TryBuildProfile(out var profile, out var error))
            {
                Fail(error);
                return;
            }

            // 存不下也要连：数据目录只读不该拦住用户测机台，参数照样抄进会话目录。
            await SaveProfileAsync(profile);

            // 新连接从「不筛选」开始：否则重连后可能一条都看不见，像没收到消息。
            ClearRecordFilter(announce: false);
            Records.Clear();
            _visibleRecordCount = 0;
            OnPropertyChanged(nameof(RecordsHint));
            OnPropertyChanged(nameof(RecordsTitle));

            // 这句要在 Connect 之前写：SECS-I 打开串口是同步的，连上以后阶段事件会把
            // 「已连接」先写上去，事后再写「正在打开」就把它盖掉了。
            StatusMessage = profile.Transport == TransportKind.Secs1
                ? Loc.T($"正在打开串口 {profile.SerialPortName}（{profile.BaudRate}，{profile.DataBits} 位数据）。", $"Opening serial port {profile.SerialPortName} ({profile.BaudRate}, {profile.DataBits} data bits).", $"시리얼 포트 {profile.SerialPortName} 여는 중({profile.BaudRate}, 데이터 비트 {profile.DataBits}).")
                : Loc.T($"正在连接 {profile.IpAddress}:{profile.Port}（{profile.Mode}）。", $"Connecting to {profile.IpAddress}:{profile.Port} ({profile.Mode}).", $"{profile.IpAddress}:{profile.Port} 연결 중({profile.Mode}).");

            var connecting = Task.Run(() => _link.Connect(profile));
            _connectInFlight = connecting;
            try
            {
                // 串口打开是同步调用，碰上不听话的驱动会把界面卡住；放到线程池上等，
                // 上面那句「正在打开串口」才真能画出来。
                await connecting;
            }
            catch (InvalidOperationException exception)
            {
                Fail(exception.Message);
                return;
            }
            finally
            {
                if (ReferenceEquals(_connectInFlight, connecting))
                {
                    _connectInFlight = null;
                }
            }

            // 丢弃计数是 Core 在 Connect 里清的，这里再报一次面板标题才不会留旧数字。
            OnPropertyChanged(nameof(RecordsTitle));
        }
        finally
        {
            SetLinkBusy(false);
        }
    }

    private async Task DisconnectAsync()
    {
        SetLinkBusy(true);
        try
        {
            await _link.DisconnectAsync();
        }
        finally
        {
            SetLinkBusy(false);
            StatusMessage = Loc.T("已断开。", "Disconnected.", "연결이 끊겼습니다.");
        }
    }

    private void OnLinkPhaseChanged(object? sender, LinkPhase phase)
    {
        OnUiThread(() =>
        {
            Phase = phase;
            RefreshDeviceIdInUse();

            // 刚报过错就别盖掉：连接状态胶囊自己会用颜色和文字说清楚现在是什么阶段，
            // 状态栏留着那句失败原因更有用，否则用户只看到一句无关的话，错在哪查不到。
            if (_statusIsError && phase != LinkPhase.Occupied)
            {
                return;
            }

            // 胶囊变了，旁边那句状态栏也得跟着变，不然连上以后还一直写着「正在连接」。
            // Offline 不在这里说话：断开是命令发起的，那边已经写了「已断开。」，别盖掉。
            StatusMessage = phase switch
            {
                LinkPhase.Online => Loc.T($"已连接 {_link.Profile?.Label}。", $"Connected to {_link.Profile?.Label}.", $"{_link.Profile?.Label}에 연결되었습니다."),
                LinkPhase.PeerLost when _link.Profile?.Transport == TransportKind.Secs1 =>
                    Loc.T("串口无数据：对端断开或端口拔出。点「断开」后再重连。", "No data on serial port: peer disconnected or cable unplugged. Click Disconnect, then reconnect.", "시리얼 데이터 없음: 상대 연결이 끊겼거나 포트가 빠졌습니다. '연결 끊기'를 누른 뒤 다시 연결하세요."),
                LinkPhase.PeerLost => Loc.T("对方已断开；本端仍在等待，可点「断开」后重连。", "Peer disconnected; still waiting. Click Disconnect, then reconnect.", "상대 연결이 끊겼습니다. 계속 대기 중입니다. '연결 끊기' 후 다시 연결할 수 있습니다."),
                LinkPhase.Retrying => Loc.T("还没连上，正在重连。", "Not connected yet; reconnecting.", "아직 연결되지 않았습니다. 재연결 중입니다."),
                LinkPhase.Occupied => Loc.T("连接已被占用：对端可能已与另一台主机相连，自动重连已停止。请确认后点「断开」再重连。", "Connection is in use: the peer may be connected to another host. Auto-reconnect stopped; check, then click Disconnect and reconnect.", "연결이 사용 중입니다: 상대가 다른 호스트에 연결되어 있을 수 있어 자동 재연결을 중지했습니다. 확인 후 '연결 끊기'를 누르고 다시 연결하세요."),
                _ => StatusMessage
            };
        });
    }

    private void OnDeviceIdFollowed(object? sender, int deviceId) => OnUiThread(RefreshDeviceIdInUse);

    /// <summary>参数框旁边那行说明和顶栏摘要都读实际值，跟随和断开都要重报一次。</summary>
    private void RefreshDeviceIdInUse()
    {
        OnPropertyChanged(nameof(DeviceIdFollowNote));
        OnPropertyChanged(nameof(DeviceIdFollowNoteVisibility));
        OnPropertyChanged(nameof(ConfigurationSummary));
    }

    private bool CanSend =>
        Phase == LinkPhase.Online && SelectedMessage is not null && !_isLinkBusy && !SmlPreviewHasError;

    /// <summary>结构里的值转不成 SECS 数据时不发，只把原因写进状态栏。</summary>
    private async Task SendMessageAsync()
    {
        var entry = SelectedMessage;
        if (entry is null)
        {
            return;
        }

        if (!SmlConverter.TryToMessage(entry, out var message, out var error))
        {
            Fail(error);
            return;
        }

        // 带 W 的消息在途时间是 T3，最长能配到一天。这段时间不写出「正在等、可以取消」，
        // 发送按键变灰就又被读成程序卡死，这句提示不能省。
        SetSendWaiting(true);
        StatusMessage = entry.WBit
            ? Loc.T($"等待 {entry.Signature} 回复（T3 {_t3Seconds} 秒），可取消。", $"Waiting for {entry.Signature} reply (T3 {_t3Seconds}s); cancellable.", $"{entry.Signature} 응답 대기 중(T3 {_t3Seconds}초), 취소 가능.")
            : Loc.T($"正在发送 {entry.Signature}。", $"Sending {entry.Signature}.", $"{entry.Signature} 전송 중.");

        try
        {
            var outcome = await _link.SendAsync(message);

            // 发出去了和没发出去（T3 超时、发送失败）都是这一句返回值，靠开头那个词分开。
            if (outcome.StartsWith(ConnectionLink.SentPrefix, StringComparison.Ordinal))
            {
                StatusMessage = outcome;
            }
            else
            {
                Fail(outcome);
            }
        }
        catch (InvalidOperationException exception)
        {
            Fail(exception.Message);
        }
        finally
        {
            SetSendWaiting(false);
            message.Dispose();
        }
    }

    /// <summary>
    /// 「取消等待」按下去之后消息已经在线上了，取消的只是等回复这件事，
    /// 所以说法要说清结果，不能只写「已取消」让人以为没发出去。
    /// Core 没在等（回复正好到了）时不改写状态栏那一句结果。
    /// </summary>
    private void CancelPendingWait()
    {
        // 按下去马上给一句反馈，Core 那边「已发出…已取消等待回复」随后覆盖它。
        // 返回 false 是回复正好到了，那一句话已经在路上，这里不抢着改写。
        if (_link.CancelPendingSend())
        {
            StatusMessage = Loc.T("已取消等待回复。", "Reply wait cancelled.", "응답 대기를 취소했습니다.");
        }
    }

    private void SetSendWaiting(bool value)
    {
        if (_isSendWaiting == value)
        {
            return;
        }

        _isSendWaiting = value;
        OnPropertyChanged(nameof(CancelSendVisibility));
        CancelSendCommand.RaiseCanExecuteChanged();
    }

    /// <summary>按钮只在真有等待时出现；跟命令的可用条件用同一个字段，不另找一遍状态。</summary>
    public Visibility CancelSendVisibility => _isSendWaiting ? Visibility.Visible : Visibility.Collapsed;

    private void OnRecordAdded(CommunicationRecord record)
    {
        OnUiThread(() =>
        {
            record.SetInferredName(_library.FindName(record.Header.Stream, record.Header.Function));
            Records.Add(record);
            if (RecordMatchesFilter(record))
            {
                _visibleRecordCount++;
            }

            OnPropertyChanged(nameof(RecordsHint));
        });
    }

    private void RefreshRecordNames()
    {
        var names = new Dictionary<(int Stream, int Function), string>();
        foreach (var entry in _library.Messages)
        {
            if (!string.IsNullOrWhiteSpace(entry.Name))
            {
                names.TryAdd((entry.Stream, entry.Function), entry.Name);
            }
        }

        foreach (var record in Records)
        {
            record.SetInferredName(names.GetValueOrDefault((record.Header.Stream, record.Header.Function)));
        }
    }

    /// <summary>
    /// Core 挤出上限之外的老记录时才会走到这里。面板上少一条是看得见的变化，
    /// 所以标题里那句「丢掉最早的 N 条」要跟着一起刷新，不能只删列表。
    /// </summary>
    private void OnRecordRemoved(CommunicationRecord record)
    {
        OnUiThread(() =>
        {
            Records.Remove(record);
            if (RecordMatchesFilter(record))
            {
                _visibleRecordCount--;
            }

            OnPropertyChanged(nameof(RecordsHint));
            OnPropertyChanged(nameof(RecordsTitle));
        });
    }

    /// <summary>没开筛选时任何一条都算「可见」，计数在两种状态下走同一套加减。</summary>
    private bool RecordMatchesFilter(CommunicationRecord record) =>
        _filterStream is not { } stream
        || (record.Header.Stream == stream
            && (_filterFunction is not { } function || record.Header.Function == function));

    /// <summary>
    /// 只换列表视图，不动 <see cref="Records"/>：筛选期间到达的消息照样进集合，
    /// 取消筛选时全部回来，不会缺一段。
    /// </summary>
    private void ApplyRecordFilter()
    {
        var text = RecordFilterText.Trim();
        if (!MessageLibrary.TryParseSignatureOrStream(text, out var stream, out var function))
        {
            RecordFilterHasError = true;
            Fail(Loc.T("筛选写法不对，例如 S6 或 S6F11。", "Invalid filter; try S6 or S6F11.", "필터 형식이 잘못되었습니다. 예: S6 또는 S6F11."));
            return;
        }

        RecordFilterHasError = false;
        _filterStream = stream;
        _filterFunction = function;
        RecordFilterText = function is { } f ? $"S{stream}F{f}" : $"S{stream}";
        _recordsView.Filter = item => item is CommunicationRecord record && RecordMatchesFilter(record);
        _recordsView.Refresh();
        _visibleRecordCount = Records.Count(RecordMatchesFilter);
        OnPropertyChanged(nameof(IsRecordFilterActive));
        OnPropertyChanged(nameof(ActiveRecordFilterText));
        OnPropertyChanged(nameof(RecordsHint));
        ClearRecordFilterCommand.RaiseCanExecuteChanged();
        StatusMessage = _visibleRecordCount == 0
            ? Loc.T($"筛选已开启：只看 {ActiveRecordFilterText}，当前没有匹配记录（共 {Records.Count} 条）。", $"Filter on: {ActiveRecordFilterText} only, no matches ({Records.Count} total).", $"필터 켜짐: {ActiveRecordFilterText}만 표시, 일치 기록 없음(전체 {Records.Count}개).")
            : Loc.T($"筛选已开启：只看 {ActiveRecordFilterText}（共 {Records.Count} 条，显示 {_visibleRecordCount} 条）。", $"Filter on: {ActiveRecordFilterText} only ({Records.Count} total, showing {_visibleRecordCount}).", $"필터 켜짐: {ActiveRecordFilterText}만 표시(전체 {Records.Count}개 중 {_visibleRecordCount}개).");
    }

    /// <summary>
    /// 取消筛选时把框里的字也清掉，否则框里还写着 S6F11、列表却已经全回来了，看着像没生效。
    /// 新连接前也走这里，只是不报状态栏那句话。
    /// </summary>
    private void ClearRecordFilter(bool announce)
    {
        var wasActive = IsRecordFilterActive;
        RecordFilterHasError = false;
        _filterStream = null;
        _filterFunction = null;
        _recordsView.Filter = null;
        _recordsView.Refresh();
        RecordFilterText = string.Empty;
        _visibleRecordCount = Records.Count;
        if (wasActive)
        {
            OnPropertyChanged(nameof(IsRecordFilterActive));
            OnPropertyChanged(nameof(ActiveRecordFilterText));
            OnPropertyChanged(nameof(RecordsHint));
        }

        ClearRecordFilterCommand.RaiseCanExecuteChanged();
        if (announce && wasActive)
        {
            StatusMessage = Loc.T($"已取消筛选，恢复显示 {Records.Count} 条记录。", $"Filter cleared; showing all {Records.Count} records.", $"필터를 해제했습니다. 기록 {Records.Count}개를 모두 표시합니다.");
        }
    }

    /// <summary>
    /// 打开当前或上一次会话的日志目录。目录被外部清掉时不弹窗，只在状态栏说清楚，
    /// 免得一个 Explorer 失败把整窗挡住。
    /// </summary>
    private void OpenLogFolder()
    {
        if (LogFolderPath is not { } path)
        {
            Fail(Loc.T("还没有会话日志。先连接一次再查看。", "No session log yet. Connect once first.", "세션 로그가 없습니다. 먼저 한 번 연결하세요."));
            return;
        }

        if (!Directory.Exists(path))
        {
            Fail(Loc.T($"日志目录不存在：{path}。可能已被清理。", $"Log folder not found: {path}. It may have been cleaned up.", $"로그 폴더가 없습니다: {path}. 정리되었을 수 있습니다."));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            StatusMessage = Loc.T("已在资源管理器中打开日志目录。", "Opened the log folder in Explorer.", "리소스 관리자에서 로그 폴더를 열었습니다.");
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            Fail(Loc.T($"打不开日志目录：{exception.Message}", $"Cannot open log folder: {exception.Message}", $"로그 폴더를 열 수 없습니다: {exception.Message}"));
        }
    }

    /// <summary>
    /// 记录的状态和正文长度是在收发线程上改的，这个处理器也就在那个线程上跑。
    /// 详情文本会牵动 MainWindow 里的滚动逻辑（直接碰 TextBox），必须回到 UI 线程再改，
    /// 否则抛 InvalidOperationException，异常还会顺着收发回调把连接带崩。
    /// </summary>
    private void OnSelectedRecordChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(CommunicationRecord.Status) or nameof(CommunicationRecord.SmlByteLength))
            || sender is not CommunicationRecord record)
        {
            return;
        }

        OnUiThread(() =>
        {
            // 排队期间选中可能已经换掉或者正文已经展开，别把旧的详情盖上去。
            if (_detailExpanded || !ReferenceEquals(_selectedRecord, record))
            {
                return;
            }

            RecordDetail = record.DetailText;
        });
    }

    /// <summary>
    /// Secs4Net 的收发回调在它自己的线程上，集合和绑定只能回到 UI 线程改。
    /// 用 BeginInvoke 不用 Invoke：Invoke 会把 UI 线程里的异常原样抛回收发回调，
    /// 而回调里冒出去的异常会直接把 HSMS 连接带崩；顺便也不会被卡住的 UI 线程拖住收消息。
    /// </summary>
    private static void OnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(action);
    }

    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color?)ColorConverter.ConvertFromString(hex) ?? Colors.Gray);
        brush.Freeze();
        return brush;
    }

    /// <summary>所有异步命令共用一个异常出口：写状态栏，不要让进程消失。</summary>
    private AsyncRelayCommand AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null) =>
        new(execute, canExecute, OnCommandFailed);

    private void OnCommandFailed(Exception exception) =>
        Fail(Loc.T($"操作失败（{exception.GetType().Name}）：{exception.Message}", $"Operation failed ({exception.GetType().Name}): {exception.Message}", $"작업 실패({exception.GetType().Name}): {exception.Message}"));

    private void SetLinkBusy(bool value)
    {
        _isLinkBusy = value;
        RaiseLinkStateNotifications();
    }

    private void RaiseLinkStateNotifications()
    {
        OnPropertyChanged(nameof(PhaseText));
        OnPropertyChanged(nameof(PhaseBrush));
        OnPropertyChanged(nameof(ConnectButtonText));
        OnPropertyChanged(nameof(ShowsConnectAccent));
        OnPropertyChanged(nameof(AreParametersEditable));
        ConnectCommand.RaiseCanExecuteChanged();
        SendCommand.RaiseCanExecuteChanged();
        // 连接一开就有会话目录了，断开后还要留在上次那份上；
        // 阶段和忙碌状态变的时候一并刷新按钮和提示。
        OnPropertyChanged(nameof(LogFolderPath));
        OnPropertyChanged(nameof(LogFolderHint));
        OpenLogFolderCommand.RaiseCanExecuteChanged();
    }

    private async Task ImportLibraryAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("导入消息库", "Import library", "메시지 라이브러리 가져오기"),
            Filter = Loc.T("SecsExpress 消息库 (*.sxml)|*.sxml|所有文件 (*.*)|*.*", "SecsExpress library (*.sxml)|*.sxml|All files (*.*)|*.*", "SecsExpress 라이브러리 (*.sxml)|*.sxml|모든 파일 (*.*)|*.*"),
            CheckFileExists = true
        };

        // 这次会话还没导入过东西时，把对话框停在默认消息集目录
        // （启动时从程序里解出来的样本就在这儿）。
        // 导入过了就按系统记住的位置走，别每次都跳回来。
        if (_libraryPath.Length == 0)
        {
            var messageSet = new AppDataPaths(AppContext.BaseDirectory).MessageSetDirectory;
            if (Directory.Exists(messageSet))
            {
                dialog.InitialDirectory = messageSet;
            }
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        await ImportFromPathAsync(dialog.FileName);
    }

    /// <summary>
    /// 导入的两条路径共用这一段：换成新库、清掉搜索、刷新列表和状态栏。
    /// 返回成功与否，拖放那条要在成功之后才追加「只用了第一个文件」那句。
    /// </summary>
    private async Task<bool> ImportFromPathAsync(string path, string? note = null)
    {
        try
        {
            var library = await LibraryFile.LoadAsync(path);
            _library = library;
            _libraryPath = path;
            RefreshRecordNames();
            _searchText = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            RefreshMessages();
            // 换库就是把整份文档换掉，字典条目跟着整体重取。
            RefreshDataEntries();
            RefreshEntryTree();
            var entriesNote = library.DataEntries.Count == 0
                ? string.Empty
                : Loc.T($"、{library.DataEntries.Count} 个字典条目", $", {library.DataEntries.Count} dictionary entries", $", 사전 항목 {library.DataEntries.Count}개");
            StatusMessage = Loc.T($"已导入 {library.Messages.Count} 条消息{entriesNote}：{Path.GetFileName(path)}{note}", $"Imported {library.Messages.Count} messages{entriesNote}: {Path.GetFileName(path)}{note}", $"메시지 {library.Messages.Count}개{entriesNote} 가져옴: {Path.GetFileName(path)}{note}");
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or XmlException or FormatException)
        {
            Fail(Loc.T($"导入失败：{exception.Message}", $"Import failed: {exception.Message}", $"가져오기 실패: {exception.Message}"));
            return false;
        }
    }

    /// <summary>
    /// 从资源管理器把文件拖到左栏。空库直接导入；库里有消息先弹确认再整体替换。
    /// 「文件」菜单导入不走这里，它不弹框，两条路径反应不一样是有意的。
    /// 后缀不对的直接拒掉，不去读文件内容。一次拖多个只取第一个，并在状态栏说清用了哪个。
    /// </summary>
    public async Task ImportDroppedFileAsync(string path, int droppedCount)
    {
        var fileName = Path.GetFileName(path);
        if (!LibraryFile.HasLibraryExtension(path))
        {
            Fail(Loc.T($"拖入的不是 .sxml 或 .xml 文件：{fileName}", $"Dropped file is not .sxml or .xml: {fileName}", $"끌어다 놓은 파일이 .sxml 또는 .xml이 아닙니다: {fileName}"));
            return;
        }

        var count = _library.Messages.Count;
        if (count > 0)
        {
            // 拖放比点菜单容易误触，所以这一路加确认；默认焦点落在「否」，和清空、删除同一防线口径。
            var answer = MessageBox.Show(
                Loc.T($"消息库里有 {count} 条消息，导入 {fileName} 会全部替换。{Environment.NewLine}没有导出过的改动会丢失。", $"The library has {count} messages; importing {fileName} replaces all of them.{Environment.NewLine}Unexported changes will be lost.", $"라이브러리에 메시지가 {count}개 있습니다. {fileName}을(를) 가져오면 모두 바뀝니다.{Environment.NewLine}내보내지 않은 변경 사항은 사라집니다."),
                Loc.T("替换消息库", "Replace library", "라이브러리 바꾸기"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                StatusMessage = Loc.T("已取消，消息库不变。", "Cancelled; library unchanged.", "취소했습니다. 라이브러리는 그대로입니다.");
                return;
            }
        }

        await ImportFromPathAsync(path, droppedCount > 1 ? Loc.T($"（拖入 {droppedCount} 个文件，只用了第一个）", $" (dropped {droppedCount} files; used only the first)", $"(파일 {droppedCount}개를 끌어다 놓았지만 첫 번째만 사용)") : null);
    }

    private async Task ExportLibraryAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = Loc.T("导出消息库", "Export library", "메시지 라이브러리 내보내기"),
            Filter = Loc.T("SecsExpress 消息库 (*.sxml)|*.sxml", "SecsExpress library (*.sxml)|*.sxml", "SecsExpress 라이브러리 (*.sxml)|*.sxml"),
            DefaultExt = ".sxml",
            AddExtension = true,
            FileName = _libraryPath.Length == 0 ? Loc.T("消息库.sxml", "library.sxml", "라이브러리.sxml") : Path.GetFileName(_libraryPath)
        };
        var messageSet = new AppDataPaths(AppContext.BaseDirectory).MessageSetDirectory;
        var initialDirectory = _libraryPath.Length > 0 ? Path.GetDirectoryName(_libraryPath) : null;
        if (string.IsNullOrEmpty(initialDirectory) || !Directory.Exists(initialDirectory))
        {
            initialDirectory = Directory.Exists(messageSet) ? messageSet : null;
        }

        if (initialDirectory is not null)
        {
            dialog.InitialDirectory = initialDirectory;
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await LibraryFile.SaveAsync(_library, dialog.FileName);
            _libraryPath = dialog.FileName;
            OnPropertyChanged(nameof(LibraryHeader));
            StatusMessage = Loc.T($"已导出 {_library.Messages.Count} 条消息到 {dialog.FileName}", $"Exported {_library.Messages.Count} messages to {dialog.FileName}", $"메시지 {_library.Messages.Count}개를 {dialog.FileName}에 내보냈습니다");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Fail(Loc.T($"导出失败：{exception.Message}", $"Export failed: {exception.Message}", $"내보내기 실패: {exception.Message}"));
        }
    }

    private void ClearLibrary()
    {
        // 清空是整份文档没了，字典条目跟着一起走，所以确认框里要把两样都报出来：
        // 只有条目、没有消息的库也算「有东西可清」，不能提前当空库放过。
        var parts = new List<string>();
        if (_library.Messages.Count > 0)
        {
            parts.Add(Loc.T($"{_library.Messages.Count} 条消息", $"{_library.Messages.Count} messages", $"메시지 {_library.Messages.Count}개"));
        }

        if (_library.DataEntries.Count > 0)
        {
            parts.Add(Loc.T($"{_library.DataEntries.Count} 个字典条目", $"{_library.DataEntries.Count} dictionary entries", $"사전 항목 {_library.DataEntries.Count}개"));
        }

        if (parts.Count == 0)
        {
            StatusMessage = Loc.T("消息库已经是空的。", "The library is already empty.", "메시지 라이브러리가 이미 비어 있습니다.");
            return;
        }

        var summary = string.Join(Loc.T("、", ", ", ", "), parts);

        // 防误触：默认焦点落在「否」上，回车不会直接清空。
        var answer = MessageBox.Show(
            Loc.T($"确定要清空消息库里的 {summary} 吗？没有导出过的改动会全部丢失。", $"Clear {summary} from the library? Unexported changes will be lost.", $"라이브러리에서 {summary}을(를) 비울까요? 내보내지 않은 변경 사항은 사라집니다."),
            Loc.T("清空消息库", "Clear library", "라이브러리 비우기"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _library.Clear();
        _libraryPath = string.Empty;
        RefreshRecordNames();
        RefreshMessages();
        RefreshDataEntries();
        RefreshEntryTree();
        StatusMessage = Loc.T($"已清空消息库（原有 {summary}）。", $"Library cleared (had {summary}).", $"라이브러리를 비웠습니다(기존 {summary}).");
    }

    /// <summary>
    /// 整库扫一遍 AutoReply，只报不改。状态栏不标红：检查跑完了，不是程序出错；
    /// 问题逐条写在报告里，断指仍走改名/删除那条置空口径，不在这里顺手改文本。
    /// </summary>
    private void CheckAutoReply()
    {
        var report = AutoReplyAudit.Run(_library);
        var count = _library.Messages.Count;

        if (!report.HasIssues)
        {
            StatusMessage = Loc.T($"自动回复检查：{count} 条消息，未发现问题。", $"Auto-reply check: {count} messages, no issues.", $"자동 응답 검사: 메시지 {count}개, 문제 없음.");
            MessageBox.Show(
                Loc.T($"检查了 {count} 条消息，自动回复配置一致。", $"Checked {count} messages; auto-reply settings are consistent.", $"메시지 {count}개를 검사했습니다. 자동 응답 설정이 일관됩니다."),
                Loc.T("自动回复检查", "Auto-reply check", "자동 응답 검사"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var lines = new List<string>
        {
            Loc.T($"检查了 {count} 条消息，发现 {report.Issues.Count} 处问题", $"Checked {count} messages; found {report.Issues.Count} issue(s) ", $"메시지 {count}개 검사 결과 문제 {report.Issues.Count}건 ")
            + Loc.T($"（错误 {report.ErrorCount}、警告 {report.WarningCount}）。", $"({report.ErrorCount} errors, {report.WarningCount} warnings).", $"(오류 {report.ErrorCount}, 경고 {report.WarningCount})."),
            string.Empty
        };
        lines.AddRange(report.Issues.Select(issue =>
            Loc.T(
                $"[{SeverityLabel(issue.Severity)}] {MessageLabel(issue.Message)}：{issue.Text}",
                $"[{SeverityLabel(issue.Severity)}] {MessageLabel(issue.Message)}: {issue.Text}",
                $"[{SeverityLabel(issue.Severity)}] {MessageLabel(issue.Message)}: {issue.Text}")));

        StatusMessage = Loc.T($"自动回复检查：{count} 条消息，发现 {report.Issues.Count} 处问题", $"Auto-reply check: {count} messages, {report.Issues.Count} issue(s) ", $"자동 응답 검사: 메시지 {count}개, 문제 {report.Issues.Count}건 ")
            + Loc.T($"（错误 {report.ErrorCount}、警告 {report.WarningCount}）。", $"({report.ErrorCount} errors, {report.WarningCount} warnings).", $"(오류 {report.ErrorCount}, 경고 {report.WarningCount}).");
        MessageBox.Show(
            string.Join(Environment.NewLine, lines),
            Loc.T("自动回复检查", "Auto-reply check", "자동 응답 검사"),
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private static string SeverityLabel(AutoReplyIssueSeverity severity) =>
        severity == AutoReplyIssueSeverity.Error
            ? Loc.T("错误", "Error", "오류")
            : Loc.T("警告", "Warning", "경고");

    private static string MessageLabel(MessageEntry entry) =>
        entry.Name.Length == 0 ? entry.Signature : $"{entry.Signature} · {entry.Name}";

    private void NewMessage()
    {
        try
        {
            // 名字自动取一个没被占用的：连着按两次「新建」就是「NewMessage」「NewMessage 2」。
            // 消息名必须唯一（SxFy 可以重复，名字不行），撞名不再是报错的理由。
            // 默认名用英文，和消息名本身的命名习惯一致。
            var entry = _library.NewMessage(1, 1, _library.NextFreeMessageName("NewMessage"));
            _searchText = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            RefreshMessages();
            SelectedMessage = Messages.FirstOrDefault(message => message.Index == entry.Index);
            StatusMessage = Loc.T($"已新建 {entry.Signature}「{entry.Name}」。", $"Created {entry.Signature} '{entry.Name}'.", $"새로 만듦: {entry.Signature} '{entry.Name}'.");
        }
        catch (Exception exception) when (exception is FormatException or ArgumentOutOfRangeException or ArgumentException)
        {
            Fail(Loc.T($"新建消息失败：{exception.Message}", $"New message failed: {exception.Message}", $"새 메시지 만들기 실패: {exception.Message}"));
        }
    }

    /// <summary>
    /// 复制选中的那条，副本紧跟在原条后面。除名字以外全部照抄，名字一律换成「原名 Copy」，
    /// 撞了就依次试「原名 Copy 2」——后缀用英文是跟着消息名的命名习惯走的。
    /// 名字必须和原条不同、也必须非空：自动回复按 Name 指向消息，两条同名之后指向落到谁身上
    /// 变成看库里的顺序。SxFy 相同不要紧，同一 S2F41 可以有 START、STOP、PP_SELECT 三条。
    /// 不弹确认：这一步无损，撤销这套工具本来也不做。
    /// </summary>
    private void DuplicateMessage()
    {
        var entry = SelectedMessage;
        if (entry is null)
        {
            return;
        }

        var baseName = entry.Name.Length == 0 ? "Copy" : $"{entry.Name} Copy";
        MessageEntry copy;
        try
        {
            copy = _library.DuplicateMessage(entry, _library.NextFreeMessageName(baseName));
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            Fail(Loc.T($"复制失败：{exception.Message}", $"Duplicate failed: {exception.Message}", $"복제 실패: {exception.Message}"));
            return;
        }

        // RefreshMessages 会按 Index 把选中留在原条上，这里要显式挪到副本：
        // 副本的名字就地可改，选中留在原条就等于让用户自己去列表里找那一行。
        RefreshMessages();
        SelectedMessage = Messages.FirstOrDefault(message => message.Index == copy.Index);
        StatusMessage = Loc.T($"已复制为 {copy.Name}。", $"Duplicated as {copy.Name}.", $"{copy.Name}(으)로 복제했습니다.");
    }

    /// <summary>
    /// 删掉选中的那条消息。没有撤销（用户 2026-10-18 定），确认框是唯一防线：默认焦点落在「否」上。
    /// 正文只说两件必须说的事：不可恢复、有几条自动回复指向它。
    /// 指着它的引用由 Core 在删除时一并置空（不是只提示不改），
    /// 所以确认框说的是「删完之后会被置空」，不是「留着但不再命中」。
    /// </summary>
    private void DeleteMessage()
    {
        var entry = SelectedMessage;
        if (entry is null)
        {
            return;
        }

        var label = entry.Name.Length == 0
            ? entry.Signature
            : Loc.T(
                $"{entry.Name}（{entry.Signature}）",
                $"{entry.Name} ({entry.Signature})",
                $"{entry.Name} ({entry.Signature})");

        // 数指向它的自动回复改用 Core 那一条口径（和 FindTarget 取目标是同一比法），
        // 界面不自己数第二遍：数法不一致的话提醒说没有、实际已经断了。
        // 空名字的消息不可能被指向，Core 那边空目标直接给空列表。
        var brokenReferences = AutoReplyResolver.FindReferrers(_library, entry.Name, entry);

        var lines = new List<string> { Loc.T($"确定删除 {label}？不可恢复。", $"Delete {label}? This cannot be undone.", $"{label}을(를) 삭제할까요? 되돌릴 수 없습니다.") };
        if (brokenReferences.Count > 0)
        {
            lines.Add(Loc.T($"{brokenReferences.Count} 条自动回复指向它，删完之后这些引用会被置空。", $"{brokenReferences.Count} auto-reply target(s) point to it; those references will be cleared after deletion.", $"자동 응답 {brokenReferences.Count}개가 이를 가리키고 있으며, 삭제 후 해당 참조는 비워집니다."));
        }

        var answer = MessageBox.Show(
            string.Join(Environment.NewLine, lines),
            Loc.T("删除消息", "Delete message", "메시지 삭제"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            _library.RemoveMessage(entry);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            Fail(Loc.T($"删除失败：{exception.Message}", $"Delete failed: {exception.Message}", $"삭제 실패: {exception.Message}"));
            return;
        }

        // 删完之后 SelectedMessage 手上那条已经不在库里了，但它的 Index 正好落到原来那条的下一条上，
        // RefreshMessages 按 Index 找回选中，效果就是选中往下走一格；删的是最后一条时选中变空。
        RefreshMessages();
        StatusMessage = brokenReferences.Count == 0
            ? Loc.T($"已删除 {label}。", $"Deleted {label}.", $"{label}을(를) 삭제했습니다.")
            : Loc.T($"已删除 {label}，{brokenReferences.Count} 条自动回复已置空。", $"Deleted {label}; cleared {brokenReferences.Count} auto-reply reference(s).", $"{label}을(를) 삭제하고 자동 응답 {brokenReferences.Count}개의 참조를 비웠습니다.");
    }

    /// <summary>
    /// 搜索框每敲一个字都会走到这里，所以要按 Index 把当前选中的消息找回来，
    /// 否则过滤一次选中就跳回第一条，中栏正在编辑的内容会莫名其妙换掉。
    /// </summary>
    private void RefreshMessages()
    {
        var selected = SelectedMessage?.Index;
        var entries = _library.Query(SearchText);

        // Clear 会让 ListBox 反推一个 null 上来，中栏跟着清空一次：
        // 树重建、编辑条被禁用、正在输入的框失去焦点。改个名字闪一下不值得，
        // 所以重建期间先把这个 null 挡掉，等列表填好了再决定选中谁。
        _refreshingMessages = true;
        try
        {
            Messages.Clear();
            foreach (var entry in entries)
            {
                Messages.Add(entry);
            }
        }
        finally
        {
            _refreshingMessages = false;
        }

        var next = selected is null
            ? null
            : entries.FirstOrDefault(entry => entry.Index == selected);
        if (!ReferenceEquals(next, _selectedMessage))
        {
            if (Equals(next, _selectedMessage))
            {
                // 值一样但快照是新的：说明 XML 改过而消息头没变（例如粘贴同一条 SxFy 的 SML），
                // 记录相等判断看不出来，得手动重刷一遍，顺便把新实例推回 ListBox
                // （Clear 已经把它的选中项抹掉了，不推一次列表上就没有高亮）。
                _selectedMessage = next;
                OnPropertyChanged(nameof(SelectedMessage));
                OnPropertyChanged(nameof(HasSelectedMessage));
                SyncMessageEditor();
                RefreshStructure();
            }
            else
            {
                SelectedMessage = next;
            }
        }

        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(LibraryHeader));
    }

    private void AddChild(SecsItemType type)
    {
        // 空结构没有可选中的节点，加的是这条消息的根元素：Core 的 AddChild 对空 <Structure>
        // 就是这个语义，提示语让点的也是这一步，不能在这里断掉。
        // 字典那一页不套用这一步：条目之间互不隶属，没选中条目就没有落点，不能替人挑一条。
        var parent = SelectedNode?.Element
            ?? (EditorTab == DictionaryTabIndex ? null : SelectedMessage?.Structure);
        if (parent is null)
        {
            return;
        }

        var isRoot = SelectedNode is null;
        var added = StructureEditor.AddChild(parent, type);
        if (added is null)
        {
            Fail(isRoot ? Loc.T("这条消息已经有消息体了。", "This message already has a body.", "이 메시지에는 이미 본문이 있습니다.") : Loc.T("这个位置不能加子项。", "Cannot add a child here.", "이 위치에는 하위 항목을 추가할 수 없습니다."));
            return;
        }

        RefreshTreeOf(added);
        var addedNode = FindNode(added);
        if (addedNode?.Parent is { } parentNode)
        {
            parentNode.IsExpanded = true;
        }

        OnNodeSelected(addedNode);
        StatusMessage = isRoot
            ? Loc.T($"已添加根节点 {SecsItemTypes.ElementName(type)}。", $"Added root node {SecsItemTypes.ElementName(type)}.", $"루트 노드 {SecsItemTypes.ElementName(type)}을(를) 추가했습니다.")
            : Loc.T($"已添加子项 {SecsItemTypes.ElementName(type)}。", $"Added child {SecsItemTypes.ElementName(type)}.", $"하위 항목 {SecsItemTypes.ElementName(type)}을(를) 추가했습니다.");
    }

    private void AddSibling(SecsItemType type)
    {
        var node = SelectedNode;
        if (node is null)
        {
            return;
        }

        var added = StructureEditor.AddSibling(node.Element, type);
        if (added is null)
        {
            Fail(Loc.T("这个位置不能加同级。", "Cannot add a sibling here.", "이 위치에는 같은 레벨 항목을 추가할 수 없습니다."));
            return;
        }

        RefreshTreeOf(added);
        var addedNode = FindNode(added);
        if (addedNode?.Parent is { } parent)
        {
            parent.IsExpanded = true;
        }

        OnNodeSelected(addedNode);
        StatusMessage = Loc.T($"已添加同级 {SecsItemTypes.ElementName(type)}。", $"Added sibling {SecsItemTypes.ElementName(type)}.", $"같은 레벨 항목 {SecsItemTypes.ElementName(type)}을(를) 추가했습니다.");
    }

    private void DeleteNode()
    {
        var node = SelectedNode;
        if (node is null)
        {
            return;
        }

        // 字典那一层的节点就是条目本身，删它要走 RemoveEntry：连它前面那段换行缩进一起删，
        // 才不留成片空行给同事比对。StructureEditor.Delete 只管元素，不懂这一段排版。
        if (IsEntryNode(node) && node.Parent is null)
        {
            DeleteEntry();
            return;
        }

        // 段要在删之前问：元素一脱离文档就落到 Elsewhere，那棵树该刷哪一棵就再也问不出来了。
        var isEntry = IsEntryNode(node);
        var parentElement = node.Element.Parent;
        if (!StructureEditor.Delete(node.Element))
        {
            Fail(Loc.T("这个节点删不掉。", "This node cannot be deleted.", "이 노드는 삭제할 수 없습니다."));
            return;
        }

        if (isEntry)
        {
            RefreshEntryTree();
        }
        else
        {
            RefreshStructure();
        }

        if (parentElement is not null && FindNode(parentElement) is { } parentNode)
        {
            OnNodeSelected(parentNode);
        }

        StatusMessage = Loc.T($"已删除 {node.TypeLabel} 节点。", $"Deleted {node.TypeLabel} node.", $"{node.TypeLabel} 노드를 삭제했습니다.");
    }

    private void CopyNode()
    {
        var node = SelectedNode;
        if (node is null)
        {
            return;
        }

        _structureClipboard = StructureEditor.CloneSubtree(node.Element);
        StatusMessage = Loc.T($"已复制 {node.TypeLabel} 节点。", $"Copied {node.TypeLabel} node.", $"{node.TypeLabel} 노드를 복사했습니다.");
        RaiseTreeCommandCanExecute();
    }

    /// <summary>
    /// 粘贴落在哪：选中的节点；结构页没选中就是这条消息的结构，那时收下的可能是根。
    /// 字典页没选中条目时不给落点——条目互不隶属，粘到「字典根」等于凭空多出一条，
    /// 那件事该由「新增数据」或「存入字典」明着做，不由 Ctrl+V 顺手做。
    /// </summary>
    private XElement? PasteTarget() => SelectedNode?.Element
        ?? (EditorTab == DictionaryTabIndex ? null : SelectedMessage?.Structure);

    private bool CanPasteNode()
    {
        if (_structureClipboard is null)
        {
            return false;
        }

        var target = PasteTarget();
        return target is not null && StructureEditor.PlacementOf(target) != PastePlacement.Nowhere;
    }

    private void PasteNode()
    {
        var source = _structureClipboard;
        var target = PasteTarget();
        if (source is null || target is null)
        {
            return;
        }

        var placement = StructureEditor.PlacementOf(target);
        if (placement == PastePlacement.Nowhere)
        {
            Fail(Loc.T("这个位置不能粘贴：它既不收子项，也没有同级位置。", "Cannot paste here: it accepts neither children nor siblings.", "여기에 붙여넣을 수 없습니다. 하위 항목도, 같은 레벨 위치도 받지 않습니다."));
            return;
        }

        // 每次粘的都是槽里这一份的克隆：槽本身必须一直不挂树，否则粘第二次
        // 插进去的就是同一个实例，Core 会当成「搬活节点」拦下。
        var pasted = StructureEditor.PasteInto(StructureEditor.CloneSubtree(source), target);
        if (pasted is null)
        {
            Fail(Loc.T("这个位置不能粘贴。", "Cannot paste here.", "여기에 붙여넣을 수 없습니다."));
            return;
        }

        RefreshTreeOf(pasted);
        var pastedNode = FindNode(pasted);
        if (pastedNode?.Parent is { } parent)
        {
            parent.IsExpanded = true;
        }

        OnNodeSelected(pastedNode);
        StatusMessage = placement switch
        {
            PastePlacement.AsChild when target.Name.LocalName == "Structure"
                => Loc.T($"已粘贴为这条消息的根节点 {pasted.Name.LocalName}。", $"Pasted as this message's root node {pasted.Name.LocalName}.", $"이 메시지의 루트 노드 {pasted.Name.LocalName}(으)로 붙여넣었습니다."),
            PastePlacement.AsChild => Loc.T($"已粘贴为子项 {pasted.Name.LocalName}。", $"Pasted as child {pasted.Name.LocalName}.", $"하위 항목 {pasted.Name.LocalName}(으)로 붙여넣었습니다."),
            _ => Loc.T($"已粘贴为同级 {pasted.Name.LocalName}。", $"Pasted as sibling {pasted.Name.LocalName}.", $"같은 레벨 항목 {pasted.Name.LocalName}(으)로 붙여넣었습니다.")
        };
    }

    /// <summary>
    /// 拖动时这个落点收不收、以什么方式收（搬走还是复制一份）。光标形状和放下去那一步都问它，
    /// 界面那层不再判第二遍。zone 是目标行的上/中/下三段。
    /// </summary>
    public DropWay NodeDropWay(StructureNodeViewModel dragged, StructureNodeViewModel target, DropZone zone) =>
        StructureEditor.DropWayOf(dragged.Element, target.Element, zone);

    /// <summary>把 dragged 放到 target 的上段、中段或下段。搬还是复制由 Core 判，界面只看它给的答案。</summary>
    public void DropNode(StructureNodeViewModel dragged, StructureNodeViewModel target, DropZone zone)
    {
        ArgumentNullException.ThrowIfNull(dragged);
        ArgumentNullException.ThrowIfNull(target);

        switch (StructureEditor.DropWayOf(dragged.Element, target.Element, zone))
        {
            case DropWay.Move:
                MoveNode(dragged, target, zone);
                return;
            case DropWay.Copy:
                CopyNodeInto(dragged, target, zone);
                return;
            default:
                Fail(DropRefusalReason(dragged.Element, target.Element, zone));
                return;
        }
    }

    /// <summary>
    /// 字典页跨条目那一种落点：在落点插一份克隆，来源那一条不动。
    /// 状态栏要说清这是复制，不然人会以为原来那条被挪走了。
    /// </summary>
    private void CopyNodeInto(StructureNodeViewModel dragged, StructureNodeViewModel target, DropZone zone)
    {
        // 落点要在动之前问：插完之后 target 那一档可能就变了，照插完的状态会说错话。
        var placement = StructureEditor.DropPlacementOf(dragged.Element, target.Element, zone);
        var copy = StructureEditor.CopyForDrop(dragged.Element, target.Element, zone);
        if (copy is null)
        {
            Fail(Loc.T("这个位置不收：复制一份也插不进去。", "Not accepted here: even a copy cannot be inserted.", "이 위치는 받지 않습니다. 복사본도 넣을 수 없습니다."));
            return;
        }

        RefreshTreeOf(copy);
        SelectDropped(FindNode(copy));
        StatusMessage = placement switch
        {
            PastePlacement.AsChild =>
                Loc.T($"已把 {dragged.TypeLabel} 复制一份放进 {target.TypeLabel} 里，原来那一条没动。", $"Copied {dragged.TypeLabel} into {target.TypeLabel}; the original is unchanged.", $"{dragged.TypeLabel}을(를) {target.TypeLabel} 안에 복사해 넣었습니다. 원본은 그대로입니다."),
            PastePlacement.AsSiblingBefore =>
                Loc.T($"已把 {dragged.TypeLabel} 复制一份插到 {target.TypeLabel} 前面，原来那一条没动。", $"Copied {dragged.TypeLabel} before {target.TypeLabel}; the original is unchanged.", $"{dragged.TypeLabel}을(를) {target.TypeLabel} 앞에 복사해 넣었습니다. 원본은 그대로입니다."),
            _ => Loc.T($"已把 {dragged.TypeLabel} 复制一份排到 {target.TypeLabel} 后面，原来那一条没动。", $"Copied {dragged.TypeLabel} after {target.TypeLabel}; the original is unchanged.", $"{dragged.TypeLabel}을(를) {target.TypeLabel} 뒤에 복사해 넣었습니다. 원본은 그대로입니다.")
        };
    }

    /// <summary>把 dragged 搬到 target 的上段、中段或下段。落点不收时树不动，状态栏说清为什么。</summary>
    private void MoveNode(StructureNodeViewModel dragged, StructureNodeViewModel target, DropZone zone)
    {
        // 落点要在搬之前问：搬完之后 target 那一档可能就变了（往空 <Structure> 里放一个节点，
        // 它就不再接收了），照搬完的状态会说错话。
        var placement = StructureEditor.DropPlacementOf(dragged.Element, target.Element, zone);
        if (!StructureEditor.Move(dragged.Element, target.Element, zone))
        {
            Fail(DropRefusalReason(dragged.Element, target.Element, zone));
            return;
        }

        RefreshTreeOf(dragged.Element);
        SelectDropped(FindNode(dragged.Element));
        StatusMessage = placement switch
        {
            PastePlacement.AsChild => Loc.T($"已把 {dragged.TypeLabel} 放进 {target.TypeLabel} 里。", $"Moved {dragged.TypeLabel} into {target.TypeLabel}.", $"{dragged.TypeLabel}을(를) {target.TypeLabel} 안으로 옮겼습니다."),
            PastePlacement.AsSiblingBefore => Loc.T($"已把 {dragged.TypeLabel} 移到 {target.TypeLabel} 前面。", $"Moved {dragged.TypeLabel} before {target.TypeLabel}.", $"{dragged.TypeLabel}을(를) {target.TypeLabel} 앞으로 옮겼습니다."),
            _ => Loc.T($"已把 {dragged.TypeLabel} 移到 {target.TypeLabel} 后面。", $"Moved {dragged.TypeLabel} after {target.TypeLabel}.", $"{dragged.TypeLabel}을(를) {target.TypeLabel} 뒤로 옮겼습니다.")
        };
    }

    /// <summary>放下之后选中新位置那一行，父项顺手展开，不然复制出来的那份藏在折叠的节点里看不见。</summary>
    private void SelectDropped(StructureNodeViewModel? droppedNode)
    {
        if (droppedNode?.Parent is { } parent)
        {
            parent.IsExpanded = true;
        }

        OnNodeSelected(droppedNode);
    }

    /// <summary>
    /// 拒绝原因。判断顺序照 Core 的 DropPlacementOf：先能不能动，再是不是自己身上，
    /// 再是不是自己的子树，然后是不是跨段，最后才是这个位置两档都不收。
    /// 上段和下段还要多一句：根元素没有同级位置。
    /// </summary>
    private static string DropRefusalReason(XElement dragged, XElement target, DropZone zone)
    {
        if (!StructureEditor.CanMove(dragged))
        {
            return Loc.T("这个节点不能拖：根元素只收东西，值和 Maps 不是能搬的元素。", "This node cannot be dragged: the root only receives items; values and Maps cannot be moved.", "이 노드는 끌 수 없습니다. 루트 요소는 항목만 받고, 값과 Maps는 옮길 수 없습니다.");
        }

        if (ReferenceEquals(dragged, target))
        {
            return Loc.T("不能放在自己身上。", "Cannot drop a node onto itself.", "자기 자신 위에는 놓을 수 없습니다.");
        }

        for (var parent = target.Parent; parent is not null; parent = parent.Parent)
        {
            if (ReferenceEquals(parent, dragged))
            {
                return Loc.T("不能把它放进自己的子树里。", "Cannot drop a node inside its own subtree.", "자기 하위 트리 안에는 넣을 수 없습니다.");
            }
        }

        if (SecsSections.Of(dragged) != SecsSections.Of(target))
        {
            return Loc.T("消息结构和数据字典之间不能拖，用右键的复制和粘贴。", "Cannot drag between message structure and data dictionary; use right-click Copy and Paste.", "메시지 구조와 데이터 사전 사이에는 끌 수 없습니다. 마우스 오른쪽 메뉴의 복사/붙여넣기를 사용하세요.");
        }

        if (zone != DropZone.Middle && !StructureEditor.CanAddSibling(target))
        {
            return zone == DropZone.Top
                ? Loc.T("它上面没有同级位置：根元素不能再加兄弟。", "No sibling position above: the root cannot have siblings.", "위에 같은 레벨 위치가 없습니다. 루트 요소에는 형제를 추가할 수 없습니다.")
                : Loc.T("它下面没有同级位置：根元素不能再加兄弟。", "No sibling position below: the root cannot have siblings.", "아래에 같은 레벨 위치가 없습니다. 루트 요소에는 형제를 추가할 수 없습니다.");
        }

        return Loc.T("这个位置不收：它既不能当父项，也没有同级位置。", "Not accepted here: it can be neither a parent nor a sibling position.", "이 위치는 받지 않습니다. 부모 항목도, 같은 레벨 위치도 될 수 없습니다.");
    }

    /// <summary>
    /// 用粘贴的一条完整 SML 覆盖当前消息的消息头和结构，Name、AutoReply 等其余内容保留。
    /// 解析失败只报状态不动消息，粘错的文本留在输入框里方便改。
    /// </summary>
    private async Task ApplyPastedSmlAsync()
    {
        var entry = SelectedMessage;
        if (entry is null)
        {
            return;
        }

        var source = PasteSmlText;
        StatusMessage = Loc.T(
            "正在后台解析 SML，完成后更新结构树…",
            "Parsing SML in the background; the structure tree will update when ready…",
            "백그라운드에서 SML을 해석하는 중입니다. 완료되면 구조 트리를 업데이트합니다…");
        var result = await Task.Run(() =>
        {
            var success = SmlParser.TryParse(source, out var message, out var parseError) && message is not null;
            return (success, message, parseError);
        });

        if (!result.success || result.message is null)
        {
            Fail(Loc.T($"SML 解析失败：{result.parseError}", $"SML parse failed: {result.parseError}", $"SML 해석 실패: {result.parseError}"));
            return;
        }

        if (!ReferenceEquals(SelectedMessage, entry))
        {
            StatusMessage = Loc.T(
                "SML 已解析，但选中消息已改变，本次未覆盖。",
                "SML was parsed, but the selected message changed; nothing was replaced.",
                "SML 해석은 완료했지만 선택한 메시지가 바뀌어 덮어쓰지 않았습니다.");
            return;
        }

        var updated = _library.ApplySml(entry, result.message);
        // 解析期间新输入的内容属于下一次操作，不能随本次成功一起清掉。
        if (string.Equals(PasteSmlText, source, StringComparison.Ordinal))
        {
            PasteSmlText = string.Empty;
        }

        RefreshMessages();
        StatusMessage = Loc.T($"已用粘贴的 SML 覆盖 {updated.Signature} 的消息头和结构。", $"Replaced the header and structure of {updated.Signature} with the pasted SML.", $"붙여넣은 SML로 {updated.Signature}의 헤더와 구조를 덮어썼습니다.");
    }

    /// <summary>
    /// 改一个节点的名字或值都要重建整条消息的 SML 预览和校验。
    /// 实测 1MB 的 B 值一次要 40ms（预览）加 100ms（校验），还分配 17MB；
    /// 边打字边重建界面就跟不上手了，所以停下来一会儿再刷一次。
    /// </summary>
    /// <summary>
    /// 进就地编辑。同时只承认一行在编辑，否则两行的框都在、改的却是同一个 SelectedNode，
    /// 看着就是「明明点的是这一行，写进去的是另一行」。
    /// </summary>
    internal void BeginStructureEdit(StructureNodeViewModel node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (_editingNode is { } previous && !ReferenceEquals(previous, node))
        {
            previous.IsEditing = false;
        }

        _editingNode = node;
        node.IsEditing = true;
    }

    /// <summary>
    /// 把行内编辑收掉。名称和值是边敲边写进 XML 的，这里没有要提交的东西，只把「正在编辑」
    /// 这个状态交出去。点到正在编辑那一行以外（树的空白处、工具栏、别的页签）走这一条——
    /// 之前只有「选中挪到别的行」和「整棵树重建」两条路会收框，点空白处不改选中，
    /// 那个框就一直开着。行内按回车也走这一条，返回值让调用方知道确实是收了一个框。
    /// </summary>
    internal bool EndStructureEdit()
    {
        if (_editingNode is not { } editing)
        {
            return false;
        }

        // B 类的负数到这一下才转十六进制：逐字输入时转换会把刚敲的 '-' 当成完整值。
        editing.CommitValue();
        CommitNodeName(editing);
        editing.IsEditing = false;
        _editingNode = null;
        return true;
    }

    /// <summary>
    /// 名称框失焦：把首尾空格去掉，顺带说明存成了什么。字典条目改名原来走带 trim 和状态栏
    /// 反馈的那条路，属性栏共用之后容易变成「改了但不知道存成什么」，这里补回来。
    /// </summary>
    internal void CommitNodeName(StructureNodeViewModel node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (node.CommitName() is { } trimmed)
        {
            StatusMessage = trimmed.Length == 0
                ? Loc.T("名字只剩空格，已清空。", "Name was only spaces; cleared.", "이름이 공백뿐이라 비웠습니다.")
                : Loc.T($"已去掉名字首尾的空格，存为「{trimmed}」。", $"Trimmed surrounding spaces; saved as '{trimmed}'.", $"이름 앞뒤 공백을 제거해 '{trimmed}'(으)로 저장했습니다.");
        }
    }

    /// <summary>
    /// 行上填完一个字：延迟重算 SML 预览和校验。改的是字典里的条目时，条目快照也换一份——
    /// DataEntry 是构造时拍的照片，不会自己跟着 XML 走，不刷名字框就还显示改之前那个值。
    /// </summary>
    internal void OnStructureEdited(StructureNodeViewModel node)
    {
        ArgumentNullException.ThrowIfNull(node);

        CancelStructureRefresh();
        var cancellation = (_structureRefresh = new CancellationTokenSource()).Token;
        _ = RaiseStructureNotificationsAfterDelayAsync(cancellation);

        if (IsEntryNode(node))
        {
            RefreshDataEntries();
        }
    }

    private async Task RaiseStructureNotificationsAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(StructureRefreshDelayMilliseconds, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        RaiseStructureNotifications();
    }

    private void CancelStructureRefresh()
    {
        var cancellation = Interlocked.Exchange(ref _structureRefresh, null);
        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    private void RaiseStructureNotifications()
    {
        var entry = SelectedMessage;
        var preview = string.Empty;
        string? error = null;
        var succeeded = entry is not null
            && SmlConverter.TryToPreviewSml(entry, SmlPreviewCharacterCap, out preview, out error);
        _smlPreviewText = entry is null
            ? string.Empty
            : succeeded
                ? preview
                : Loc.T($"无法生成 SML，发送已拦截：{error}", $"Cannot generate SML; send blocked: {error}", $"SML을 생성할 수 없어 전송을 막았습니다: {error}");
        _smlPreviewHasError = entry is not null && !succeeded;
        OnPropertyChanged(nameof(SmlPreviewText));
        OnPropertyChanged(nameof(SmlPreviewHasError));
        SendCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 树整体重建而不是增量改：StructureNode 构造时就把子节点拍成快照，
    /// 增量同步要自己维护两套树的对应关系，重建只要按 XElement 身份找回展开和选中状态。
    /// </summary>
    private void RefreshStructure()
    {
        // 这里马上就会重新算一遍预览，打字时挂着的那次延迟刷新可以撤掉。
        CancelStructureRefresh();

        var expansionStates = _structureNodes.ToDictionary<StructureNodeViewModel, XElement, bool>(
            node => node.Element,
            node => node.IsExpanded,
            ReferenceEqualityComparer.Instance);
        // 这里问的是结构那一轨，不能问 SelectedNode：后者跟着页签走，人停在字典页时
        // 换一条消息也会走到这里，拿到的会是字典条目，塞回结构轨之后所有结构命令
        // 都会作用在字典元素上（条目被加子项、结构树看起来「点不动」）。
        var selected = _selectedStructureNode?.Element;

        _structureNodes.Clear();
        StructureRootItems.Clear();
        // 这一棵的旧 VM 全部作废，编辑态跟着结束（新 VM 的 IsEditing 默认就是 false）。
        // 正在编辑的要是字典那棵树上的行，不能顺手一起清：字典树没重建，那一行的框还开着，
        // 而 _editingNode 一清空就没人再去关它，再双击另一行变成两行同时编辑
        // （1597 行那条「同时只承认一行在编辑」的规矩就是这么破的）。
        if (_editingNode is { } editing && !IsEntryNode(editing))
        {
            _editingNode = null;
        }

        var root = SelectedMessage is null ? null : StructureNode.FromStructure(SelectedMessage.Structure);
        if (root is not null)
        {
            StructureRootItems.Add(new StructureNodeViewModel(
                root,
                null,
                this,
                expansionStates: expansionStates,
                expandByDefault: CountSnapshotNodes(root) <= EagerTreeNodeLimit));
        }

        if (selected is null || FindNode(selected) is not { } restored)
        {
            ClearStructureSelection();
        }
        else
        {
            SetSelectedNode(ref _selectedStructureNode, restored);
        }

        OnPropertyChanged(nameof(StructureHint));
        RaiseStructureNotifications();
        RaiseTreeCommandCanExecute();
    }

    private static int CountSnapshotNodes(StructureNode node) =>
        1 + node.Children.Sum(CountSnapshotNodes);

    /// <summary>把选中消息的属性抄到编辑条上。带 guard，避免加载又反过来触发提交。</summary>
    private void SyncMessageEditor()
    {
        _loadingMessageEditor = true;
        try
        {
            var entry = SelectedMessage;
            MessageName = entry?.Name ?? string.Empty;
            MessageDescription = entry?.Description ?? string.Empty;
            StreamText = entry?.Stream.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            FunctionText = entry?.Function.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            MessageWBit = entry?.WBit ?? false;
            _autoReplyCandidates = AutoReplyOptions.Build(_library, entry);
            OnPropertyChanged(nameof(AutoReplyCandidates));
            OnPropertyChanged(nameof(AutoReplyFieldLabel));
            MessageAutoReply = AutoReplyOptions.Find(_autoReplyCandidates, entry?.AutoReply);
        }
        finally
        {
            _loadingMessageEditor = false;
        }
    }

    private void CommitMessageName()
    {
        var entry = SelectedMessage;
        if (entry is null)
        {
            return;
        }

        var name = MessageName.Trim();
        if (name == entry.Name)
        {
            // 只多敲了空格：把输入框显示回真正存下来的名字。
            OnPropertyChanged(nameof(MessageName));
            return;
        }

        try
        {
            var oldName = entry.Name;
            // 指着旧名的引用会被 SetName 一并置空，所以名单必须在改之前取，改完再数就是 0 了。
            var cleared = AutoReplyResolver.FindReferrers(_library, oldName);
            var updated = _library.SetName(entry, name);
            RefreshAfterMessageEdit(updated.Index);
            StatusMessage = Loc.T($"已把 {updated.Signature} 的名称改成「{updated.Name}」。{ClearedAutoReplyNote(cleared, oldName)}", $"Renamed {updated.Signature} to '{updated.Name}'. {ClearedAutoReplyNote(cleared, oldName)}", $"{updated.Signature}의 이름을 '{updated.Name}'(으)로 바꿨습니다. {ClearedAutoReplyNote(cleared, oldName)}");
        }
        catch (ArgumentException exception)
        {
            // 空名字或者撞了别的消息：名字非空且唯一是 SecsExpress 对消息体的硬要求，
            // 写进去同事那边打不开，所以这里拒掉并把框里的字改回存下来的那一个。
            Fail(Loc.T($"改名失败：{exception.Message}", $"Rename failed: {exception.Message}", $"이름 변경 실패: {exception.Message}"));
            SyncMessageEditor();
        }
    }

    private void CommitDescription()
    {
        var entry = SelectedMessage;
        if (entry is null)
        {
            return;
        }

        var description = MessageDescription.Trim();
        if (description == entry.Description)
        {
            // 只多了首尾空格：把框里的字改回存下来的那一份。
            OnPropertyChanged(nameof(MessageDescription));
            return;
        }

        var updated = _library.SetDescription(entry, description);
        RefreshAfterMessageEdit(updated.Index);
        StatusMessage = description.Length == 0
            ? Loc.T($"已清空 {updated.Signature} 的描述。", $"Cleared the description of {updated.Signature}.", $"{updated.Signature}의 설명을 비웠습니다.")
            : Loc.T($"已更新 {updated.Signature} 的描述。", $"Updated the description of {updated.Signature}.", $"{updated.Signature}의 설명을 업데이트했습니다.");
    }

    /// <summary>
    /// 改名会把指着旧名的自动回复置空（Core 里做的），置空了几条、是哪几条得当场说一句：
    /// 不然用户只看到目标名字变了，不知道自己顺手关掉了别人的回复。
    /// 状态栏那句带省略号和 ToolTip，名单长了悬停能看全。
    /// </summary>
    private static string ClearedAutoReplyNote(IReadOnlyList<MessageEntry> cleared, string oldName)
    {
        if (cleared.Count == 0)
        {
            return string.Empty;
        }

        var who = string.Join(Loc.T("、", ", ", ", "), cleared.Select(entry => $"{entry.Signature} {entry.Name}"));
        return Loc.T($"另有 {cleared.Count} 条自动回复原来指着「{oldName}」，已置空：{who}。", $"Cleared {cleared.Count} auto-reply target(s) that pointed to '{oldName}': {who}.", $"'{oldName}'을(를) 가리키던 자동 응답 {cleared.Count}개를 비웠습니다: {who}.");
    }

    private void CommitHeader()
    {
        var entry = SelectedMessage;
        if (entry is null)
        {
            return;
        }

        if (!TryParseHeaderField(StreamText, out var stream) || !TryParseHeaderField(FunctionText, out var function))
        {
            Fail(Loc.T("S 和 F 必须是 1 到 255 之间的整数，已改回原值。", "S and F must be integers from 1 to 255; reverted.", "S와 F는 1에서 255 사이의 정수여야 합니다. 원래 값으로 되돌렸습니다."));
            SyncMessageEditor();
            return;
        }

        if (stream == entry.Stream && function == entry.Function && MessageWBit == entry.WBit)
        {
            SyncMessageEditor();
            return;
        }

        try
        {
            var updated = _library.SetHeader(entry, stream, function, MessageWBit);
            RefreshAfterMessageEdit(updated.Index);
            StatusMessage = Loc.T($"已把消息头改成 {updated.Signature}{(updated.WBit ? " W" : string.Empty)}。", $"Changed header to {updated.Signature}{(updated.WBit ? " W" : string.Empty)}.", $"헤더를 {updated.Signature}{(updated.WBit ? " W" : string.Empty)}(으)로 바꿨습니다.");
        }
        catch (ArgumentOutOfRangeException exception)
        {
            Fail(Loc.T($"改消息头失败：{exception.Message}", $"Header change failed: {exception.Message}", $"헤더 변경 실패: {exception.Message}"));
            SyncMessageEditor();
        }
    }

    private void CommitAutoReply()
    {
        var entry = SelectedMessage;
        if (entry is null)
        {
            return;
        }

        var target = MessageAutoReply.TargetName;
        if (target == entry.AutoReply)
        {
            return;
        }

        var updated = _library.SetAutoReply(entry, target);
        RefreshAfterMessageEdit(updated.Index);
        StatusMessage = target is null
            ? Loc.T($"已取消 {updated.Signature} 的自动回复。", $"Cleared auto-reply for {updated.Signature}.", $"{updated.Signature}의 자동 응답을 해제했습니다.")
            : Loc.T($"已把 {updated.Signature} 的自动回复设成「{MessageAutoReply.Display}」。", $"Set auto-reply for {updated.Signature} to '{MessageAutoReply.Display}'.", $"{updated.Signature}의 자동 응답을 '{MessageAutoReply.Display}'(으)로 설정했습니다.");
    }

    /// <summary>
    /// 鼠标按下时提交消息头，提交原本会立刻重建左栏；重建发生在 ListBox 处理这次点击之前，
    /// 被点的行会被换掉，点击就丢了。先把重建压到这次输入事件处理完之后再做。
    /// </summary>
    internal void DeferMessageListRefresh() => _deferMessageListRefresh = true;

    /// <summary>把推迟的重建补上；没有待办就只把开关落回去。</summary>
    internal void FlushDeferredMessageListRefresh()
    {
        _deferMessageListRefresh = false;
        if (_deferredMessageIndex is not { } index)
        {
            return;
        }

        _deferredMessageIndex = null;
        RefreshAfterMessageEditCore(index);
    }

    /// <summary>
    /// MessageEntry 是一次性快照，改完属性必须重建列表，左栏的名字和 SxFy 才会跟着变。
    /// 改名或改头可能让这条消息不再匹配搜索词——用户正盯着它编辑，
    /// 让它从列表里消失太莫名，所以清掉搜索词再找回来。
    /// </summary>
    private void RefreshAfterMessageEdit(int index)
    {
        if (_deferMessageListRefresh)
        {
            _deferredMessageIndex = index;
            return;
        }

        RefreshAfterMessageEditCore(index);
    }

    private void RefreshAfterMessageEditCore(int index)
    {
        RefreshMessages();
        RefreshRecordNames();
        if (SelectedMessage is not null)
        {
            return;
        }

        _searchText = string.Empty;
        OnPropertyChanged(nameof(SearchText));
        RefreshMessages();
        SelectedMessage = Messages.FirstOrDefault(message => message.Index == index);
    }

    private static bool TryParseHeaderField(string text, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
        && value is >= 1 and <= 255;

    /// <summary>
    /// 行 VM 造出来就按自己所在的段登记：字典段的进条目那一本，其余进消息结构那一本。
    /// 两本分开，重建一棵树才不会把另一棵的展开和选中一起丢掉。
    /// </summary>
    internal void RegisterNode(StructureNodeViewModel node)
    {
        ArgumentNullException.ThrowIfNull(node);

        var registry = IsEntryNode(node) ? _entryNodes : _structureNodes;
        registry.Add(node);
    }

    private StructureNodeViewModel? FindNode(XElement element)
    {
        var isEntry = SecsSections.Of(element) == SecsSection.Dictionary;
        var registry = isEntry ? _entryNodes : _structureNodes;
        var materialized = registry.FirstOrDefault(node => ReferenceEquals(node.Element, element));
        if (materialized is not null)
        {
            return materialized;
        }

        // 大树里目标可能还没物化。只沿 XML 祖先路径展开，不扫描创建无关子树。
        var roots = isEntry ? EntryRootItems : StructureRootItems;
        foreach (var root in roots)
        {
            if (FindNodeBelow(root, element) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static StructureNodeViewModel? FindNodeBelow(StructureNodeViewModel node, XElement element)
    {
        if (ReferenceEquals(node.Element, element))
        {
            return node;
        }

        if (!node.Element.Descendants().Any(descendant => ReferenceEquals(descendant, element)))
        {
            return null;
        }

        node.IsExpanded = true;
        foreach (var child in node.Children)
        {
            if (FindNodeBelow(child, element) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// 命令只改了其中一棵树，就只重建那一棵。
    /// 字典这棵不能直接重建：条目 VM 包的是 <see cref="DataEntry"/> 那份快照，
    /// 命令改的是活文档里的 XElement，快照不重取的话「添加子项」加进去的那一层
    /// 在树上根本不会出现；所以先重取条目再重建。
    /// </summary>
    private void RefreshTreeOf(XElement element)
    {
        if (SecsSections.Of(element) == SecsSection.Dictionary)
        {
            // 先让库把条目清单按文档重拍，再往界面上抄：拖动改的是顶层条目的先后次序，
            // 不重拍这一步，XML 换了序、字典页还是老序。
            _library.SyncDataEntries();
            RefreshDataEntries();
            RefreshEntryTree();
        }
        else
        {
            RefreshStructure();
        }
    }

    /// <summary>
    /// 「添加子项」能不能点。判断必须和 AddChild 里算落点那一句是同一条，
    /// 否则就是「菜单亮着、点下去没反应」。空结构那一步只归结构页。
    /// </summary>
    private bool CanAddChildToSelection() => SelectedNode is { } node
        ? StructureEditor.CanAddChild(node.Element)
        : EditorTab != DictionaryTabIndex
            && SelectedMessage?.Structure is { } structure && StructureEditor.CanAddChild(structure);

    private void RaiseTreeCommandCanExecute()
    {
        AddChildCommand.RaiseCanExecuteChanged();
        AddSiblingCommand.RaiseCanExecuteChanged();
        DeleteNodeCommand.RaiseCanExecuteChanged();
        CopyNodeCommand.RaiseCanExecuteChanged();
        PasteNodeCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HasAddChildTarget));
        OnPropertyChanged(nameof(HasAddSiblingTarget));
        // 「存入字典」和条目那一侧的「删除」看的是同一个选中项，跟着树命令一起刷，不另找时机。
        RaiseEntryCommandCanExecute();
    }

    /// <summary>
    /// 工具栏那两个带下级的菜单能不能展开。没有落点时菜单里的 15 个类型全是灰的，
    /// 不如整行灰掉，省得点开一屏灰菜单再猜为什么。
    /// </summary>
    public bool HasAddChildTarget => CanAddChildToSelection();

    public bool HasAddSiblingTarget => SelectedNode is { IsDictionaryTree: false } node
        && StructureEditor.CanAddSibling(node.Element);

    // ---------- 数据字典条目：单独存起来的 data 和 list ----------

    private DataEntry? _selectedDataEntry;
    private bool _refreshingEntries;

    public ObservableCollection<DataEntry> DataEntries { get; } = [];

    public RelayCommand SaveNodeAsEntryCommand { get; }

    public RelayCommand<SecsItemType> NewEntryCommand { get; }

    public RelayCommand DeleteEntryCommand { get; }

    public DataEntry? SelectedDataEntry
    {
        get => _selectedDataEntry;
        set
        {
            // 列表重建时控件会反推一个 null 上来，那一次不算用户取消选中，和消息列表同一条处理。
            if (_refreshingEntries && value is null)
            {
                return;
            }

            if (SetProperty(ref _selectedDataEntry, value))
            {
                RaiseEntryCommandCanExecute();
            }
        }
    }

    /// <summary>
    /// 条目列表整体重建：DataEntry 是活节点的一次性快照，存、改、删之后手上那份都可能作废，
    /// 所以和左栏消息列表用同一套做法，不做增量同步。
    /// keepIndex 是给「刚存进去的那一条要选中」用的。
    /// </summary>
    private void RefreshDataEntries(int? keepIndex = null)
    {
        var selected = keepIndex ?? SelectedDataEntry?.Index;
        _refreshingEntries = true;
        try
        {
            DataEntries.Clear();
            foreach (var entry in _library.DataEntries)
            {
                DataEntries.Add(entry);
            }
        }
        finally
        {
            _refreshingEntries = false;
        }

        SelectedDataEntry = selected is null ? null : DataEntries.FirstOrDefault(entry => entry.Index == selected);
        OnPropertyChanged(nameof(EntryHint));
        RaiseEntryCommandCanExecute();
    }

    /// <summary>
    /// 条目树整体重建，和结构树那一条同一个做法：按 XElement 身份找回展开和选中，不做增量同步。
    /// 条目里改过结构之后必须刷，否则 DataEntry 那份快照还是旧的，名字框会把改之前的值显示回去。
    /// </summary>
    private void RefreshEntryTree()
    {
        var expansionStates = _entryNodes.ToDictionary<StructureNodeViewModel, XElement, bool>(
            node => node.Element,
            node => node.IsExpanded,
            ReferenceEqualityComparer.Instance);
        var selected = _selectedEntryNode?.Element;

        _entryNodes.Clear();
        EntryRootItems.Clear();

        // 条目正在就地编辑时重建，那一行的框就没了；结构页那棵树没动，它的编辑态要留着。
        if (_editingNode is { } editing && IsEntryNode(editing))
        {
            _editingNode = null;
        }

        for (var i = 0; i < DataEntries.Count; i++)
        {
            // 从活元素重新拍一份，不能用 entry.Node：那份是条目解析时的快照，
            // 之后在字典里加的子项、改的值都不在里面——旧写法就是这么让树上一个字没变的。
            var snapshot = new StructureNode(DataEntries[i].Element);
            EntryRootItems.Add(new StructureNodeViewModel(
                snapshot,
                null,
                this,
                hasNextSibling: i < DataEntries.Count - 1,
                isDictionaryTree: true,
                expansionStates: expansionStates,
                expandByDefault: CountSnapshotNodes(snapshot) <= EagerTreeNodeLimit));
        }

        if (selected is not null && FindNode(selected) is { } restored)
        {
            SetSelectedNode(ref _selectedEntryNode, restored);
        }
        else
        {
            ClearEntrySelection();
        }

        SyncSelectedEntryFromTree();
        OnPropertyChanged(nameof(EntryHint));
        RaiseTreeCommandCanExecute();
    }

    /// <summary>字典页没条目时的提示语，和结构页那条同一个用法。</summary>
    public string EntryHint => DataEntries.Count == 0
        ? Loc.T("无条目；点「新增数据」新建，或在结构页将节点存入字典", "No entries; click New data to create one, or save a node from the Structure tab", "항목 없음. '새 데이터'를 누르거나 구조 탭에서 노드를 사전에 저장하세요")
        : string.Empty;

    /// <summary>
    /// 条目那一侧的命令要认的是条目本身，可人可能选在条目里面的某一节上，
    /// 所以顺着父链走到顶层那一节点，再按元素身份认回它是哪一条条目。
    /// </summary>
    private void SyncSelectedEntryFromTree()
    {
        var root = _selectedEntryNode;
        while (root?.Parent is { } parent)
        {
            root = parent;
        }

        SelectedDataEntry = root is null
            ? null
            : DataEntries.FirstOrDefault(entry => ReferenceEquals(entry.Element, root.Element));
    }

    /// <summary>
    /// 把结构页选中的那个节点存成条目。名字就取节点自己的名字，没有名字也照样存——
    /// 数据元素的名字可空可重（SecsExpress 实测），不是主键，也不值得为它编一个。
    /// 一律追加、重名也另起一条、不弹确认：条目和消息之间又是复制关系，所以存一次不可能改坏哪条消息。
    /// </summary>
    private void SaveNodeAsEntry()
    {
        var node = SelectedNode;
        if (node is null)
        {
            return;
        }

        DataEntry entry;
        try
        {
            entry = _library.SaveEntry(node.DisplayName, node.Element);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            Fail(Loc.T($"存入字典失败：{exception.Message}", $"Save to dictionary failed: {exception.Message}", $"사전 저장 실패: {exception.Message}"));
            return;
        }

        RefreshDataEntries(entry.Index);
        RefreshEntryTree();
        StatusMessage = entry.Name.Length == 0
            ? Loc.T($"已把 {node.TypeLabel} 存入字典（没有名字）。", $"Saved {node.TypeLabel} to the dictionary (no name).", $"{node.TypeLabel}을(를) 사전에 저장했습니다(이름 없음).")
            : Loc.T($"已把 {node.TypeLabel} 存入字典「{entry.Name}」。", $"Saved {node.TypeLabel} to the dictionary as '{entry.Name}'.", $"{node.TypeLabel}을(를) 사전에 '{entry.Name}'(으)로 저장했습니다.");
    }

    /// <summary>
    /// 「新增数据」的类型菜单走这里，建在末尾。
    /// </summary>
    private void NewEntry(SecsItemType type) => CreateEntry(type);

    /// <summary>
    /// 建一条条目。建出来先不带名字：数据元素的名字可空也可重（SecsExpress 实测），
    /// 空着让人在行上填，比编一个「新条目」那种假名字干净。
    /// </summary>
    private void CreateEntry(SecsItemType type)
    {
        DataEntry entry;
        try
        {
            entry = _library.NewEntry(string.Empty, type);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            Fail(Loc.T($"新建条目失败：{exception.Message}", $"New entry failed: {exception.Message}", $"새 항목 만들기 실패: {exception.Message}"));
            return;
        }

        RefreshDataEntries(entry.Index);
        RefreshEntryTree();
        if (FindNode(entry.Element) is { } node)
        {
            OnNodeSelected(node);
            BeginStructureEdit(node);
        }

        StatusMessage = Loc.T($"已在字典里新建 {SecsItemTypes.ElementName(type)} 条目，名字直接在行上填（可以留空）。", $"Created {SecsItemTypes.ElementName(type)} entry in the dictionary; edit the name inline (optional).", $"사전에 {SecsItemTypes.ElementName(type)} 항목을 만들었습니다. 이름은 행에서 바로 입력하세요(비워 둘 수 있음).");
    }

    /// <summary>
    /// 删掉选中的条目。这里弹确认，和删树节点不弹是两档：树节点删了从条目再插一份就回来，
    /// 条目删了那份内容就没有下一个入口了。正文要说清已插入消息的那些副本不受影响，
    /// 否则用户会以为删条目能把消息里那一坨也一起带走。
    /// </summary>
    private void DeleteEntry()
    {
        var entry = SelectedDataEntry;
        if (entry is null)
        {
            return;
        }

        var label = entry.Name.Length == 0 ? Loc.T("（没有名字的那一条）", "(the unnamed entry)", "(이름 없는 항목)") : $"「{entry.Name}」";
        var answer = MessageBox.Show(
            Loc.T($"确定删除条目{label}？不可恢复。已经复制进消息的那些内容不受影响。", $"Delete entry {label}? This cannot be undone. Content already copied into messages is unaffected.", $"항목 {label}을(를) 삭제할까요? 되돌릴 수 없습니다. 이미 메시지에 복사된 내용은 영향받지 않습니다."),
            Loc.T("删除条目", "Delete entry", "항목 삭제"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        var index = entry.Index;
        try
        {
            _library.RemoveEntry(entry);
        }
        catch (ArgumentException exception)
        {
            Fail(Loc.T($"删除失败：{exception.Message}", $"Delete failed: {exception.Message}", $"삭제 실패: {exception.Message}"));
            RefreshDataEntries();
            RefreshEntryTree();
            return;
        }

        // 删完往下走一格，和删消息同一行为；删的是最后一条时选中变空。
        RefreshDataEntries(index);
        RefreshEntryTree();
        StatusMessage = Loc.T($"已删除条目{label}。", $"Deleted entry {label}.", $"항목 {label}을(를) 삭제했습니다.");
    }

    private void RaiseEntryCommandCanExecute()
    {
        SaveNodeAsEntryCommand.RaiseCanExecuteChanged();
        DeleteEntryCommand.RaiseCanExecuteChanged();
    }

    private void LoadEditor(ConnectionProfile profile)
    {
        _loadingEditor = true;
        try
        {
            Role = profile.Role;
            Mode = profile.Mode;
            Transport = profile.Transport;
            IpAddress = profile.IpAddress;
            Port = profile.Port;
            SerialPortName = profile.SerialPortName;
            BaudRate = profile.BaudRate;
            DataBits = profile.DataBits;
            Parity = profile.Parity;
            StopBits = profile.StopBits;
            FlowControl = profile.FlowControl;
            DeviceId = profile.DeviceId;
            T1Seconds = profile.T1Seconds;
            T2Seconds = profile.T2Seconds;
            T3Seconds = profile.T3Seconds;
            T4Seconds = profile.T4Seconds;
            T5Seconds = profile.T5Seconds;
            T6Seconds = profile.T6Seconds;
            T7Seconds = profile.T7Seconds;
            T8Seconds = profile.T8Seconds;
            LinkTestEnabled = profile.LinkTestEnabled;
            LinkTestIntervalSeconds = profile.LinkTestIntervalSeconds;
        }
        finally
        {
            _loadingEditor = false;
            OnPropertyChanged(nameof(ConfigurationSummary));
        }
    }

    private bool SetEditorProperty<T>(
        ref T field,
        T value,
        [CallerMemberName] string? propertyName = null)
    {
        if (!SetProperty(ref field, value, propertyName))
        {
            return false;
        }

        OnPropertyChanged(nameof(ConfigurationSummary));
        if (!_loadingEditor)
        {
            ScheduleSave();
        }

        return true;
    }

    private void ScheduleSave()
    {
        CancelScheduledSave();
        _saveDebounce = new CancellationTokenSource();
        _ = SaveAfterDelayAsync(_saveDebounce.Token);
    }

    private void CancelScheduledSave()
    {
        var cancellation = Interlocked.Exchange(ref _saveDebounce, null);
        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    private async Task SaveAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(350, cancellationToken);
            await SaveCurrentProfileAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SaveCurrentProfileAsync(CancellationToken cancellationToken)
    {
        if (!TryBuildProfile(out var profile, out var error))
        {
            Fail(error);
            return;
        }

        await SaveProfileAsync(profile, cancellationToken);
    }

    /// <summary>把面板上的编辑值合成一份参数并验一遍；连接和保存共用这一份口径。</summary>
    private bool TryBuildProfile(
        [NotNullWhen(true)] out ConnectionProfile? profile,
        out string error)
    {
        profile = _profile with
        {
            Role = Role,
            Mode = Mode,
            Transport = Transport,
            IpAddress = IpAddress,
            Port = Port,
            SerialPortName = SerialPortName,
            BaudRate = BaudRate,
            DataBits = DataBits,
            Parity = Parity,
            StopBits = StopBits,
            FlowControl = FlowControl,
            DeviceId = DeviceId,
            T1Seconds = T1Seconds,
            T2Seconds = T2Seconds,
            T3Seconds = T3Seconds,
            T4Seconds = T4Seconds,
            T5Seconds = T5Seconds,
            T6Seconds = T6Seconds,
            T7Seconds = T7Seconds,
            T8Seconds = T8Seconds,
            LinkTestEnabled = LinkTestEnabled,
            LinkTestIntervalSeconds = LinkTestIntervalSeconds
        };

        var errors = ConnectionProfileValidator.Validate(profile);
        if (errors.Count > 0)
        {
            error = errors[0];
            return false;
        }

        error = string.Empty;
        return true;
    }

    private async Task SaveProfileAsync(
        ConnectionProfile profile,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _saveGate.WaitAsync(cancellationToken);
            try
            {
                await _settingsStore.SaveAsync(profile, cancellationToken);
            }
            finally
            {
                _saveGate.Release();
            }

            _profile = profile;
            StatusMessage = Loc.T($"连接参数已保存：{profile.Label}", $"Connection settings saved: {profile.Label}", $"연결 설정 저장됨: {profile.Label}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Fail(Loc.T($"连接参数没能存下来：{exception.Message}", $"Could not save connection settings: {exception.Message}", $"연결 설정을 저장하지 못했습니다: {exception.Message}"));
        }
    }
}
