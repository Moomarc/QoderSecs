using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using QoderSecs.App.Commands;
using QoderSecs.Core.Messages;
using QoderSecs.Core.Profiles;

namespace QoderSecs.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly ProfileStore _profileStore;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private CancellationTokenSource? _saveDebounce;
    private ProfileItemViewModel? _selectedProfile;
    private bool _loadingEditor;
    private MessageLibrary _library = MessageLibrary.Empty;
    private string _libraryPath = string.Empty;
    private string _searchText = string.Empty;
    private MessageEntry? _selectedMessage;
    private readonly List<StructureNodeViewModel> _structureNodes = [];
    private StructureNodeViewModel? _selectedNode;
    private string _pasteSmlText = string.Empty;
    private string _profileName = string.Empty;
    private EndpointRole _role;
    private ConnectionMode _mode;
    private string _ipAddress = string.Empty;
    private int _port;
    private int _deviceId;
    private int _t3Seconds;
    private int _t5Seconds;
    private int _t6Seconds;
    private int _t7Seconds;
    private int _t8Seconds;
    private bool _linkTestEnabled;
    private int _linkTestIntervalSeconds;
    private bool _isConfigPanelOpen;
    private string _statusMessage = "正在加载配置…";

    public MainViewModel(ProfileStore profileStore)
    {
        _profileStore = profileStore;
        CreateProfileCommand = new AsyncRelayCommand(CreateProfileAsync);
        CloseConfigPanelCommand = new AsyncRelayCommand(() =>
        {
            IsConfigPanelOpen = false;
            return Task.CompletedTask;
        });
        ImportLibraryCommand = new AsyncRelayCommand(ImportLibraryAsync);
        ExportLibraryCommand = new AsyncRelayCommand(ExportLibraryAsync);
        ClearLibraryCommand = new AsyncRelayCommand(() =>
        {
            ClearLibrary();
            return Task.CompletedTask;
        });
        NewMessageCommand = new AsyncRelayCommand(() =>
        {
            NewMessage();
            return Task.CompletedTask;
        });
        AddChildCommand = new RelayCommand<SecsItemType>(
            AddChild,
            () => SelectedNode is not null && StructureEditor.CanAddChild(SelectedNode.Element));
        AddSiblingCommand = new RelayCommand<SecsItemType>(
            AddSibling,
            () => SelectedNode is not null && StructureEditor.CanAddSibling(SelectedNode.Element));
        DeleteNodeCommand = new RelayCommand(DeleteNode, () => SelectedNode is not null);
        ApplySmlCommand = new RelayCommand(
            ApplyPastedSml,
            () => SelectedMessage is not null && PasteSmlText.Trim().Length > 0);
    }

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = [];

    public ObservableCollection<MessageEntry> Messages { get; } = [];

    public IReadOnlyList<EndpointRole> EndpointRoles { get; } = Enum.GetValues<EndpointRole>();

    public IReadOnlyList<ConnectionMode> ConnectionModes { get; } = Enum.GetValues<ConnectionMode>();

    public AsyncRelayCommand CreateProfileCommand { get; }

    public AsyncRelayCommand CloseConfigPanelCommand { get; }

    public AsyncRelayCommand ImportLibraryCommand { get; }

    public AsyncRelayCommand ExportLibraryCommand { get; }

    public AsyncRelayCommand ClearLibraryCommand { get; }

    public AsyncRelayCommand NewMessageCommand { get; }

    public RelayCommand<SecsItemType> AddChildCommand { get; }

    public RelayCommand<SecsItemType> AddSiblingCommand { get; }

    public RelayCommand DeleteNodeCommand { get; }

    public RelayCommand ApplySmlCommand { get; }

    public IReadOnlyList<ItemTypeOption> ItemTypeOptions { get; } = ItemTypeOption.All;

    public ObservableCollection<StructureNodeViewModel> StructureRootItems { get; } = [];

    public StructureNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (ReferenceEquals(_selectedNode, value))
            {
                return;
            }

            var previous = _selectedNode;
            _selectedNode = value;
            if (previous is not null)
            {
                previous.IsSelected = false;
            }

            if (value is not null)
            {
                value.IsSelected = true;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedNode));
            RaiseTreeCommandCanExecute();
        }
    }

    public bool HasSelectedNode => SelectedNode is not null;

    /// <summary>结构页签没树可显示时的提示语；有树时是空串，XAML 用它把提示隐藏掉。</summary>
    public string StructureHint => SelectedMessage is null
        ? "选择或新建消息后编辑结构"
        : StructureRootItems.Count == 0
            ? "这条消息没有消息体，用「＋ 子项」添加根节点"
            : string.Empty;

    /// <summary>
    /// SML 页签的预览。转不出来时把原因直接写进预览框——
    /// 值不合法禁止发送这条规则，在发送做出来之前先在这里看得见。
    /// </summary>
    public string SmlPreviewText
    {
        get
        {
            if (SelectedMessage is null)
            {
                return string.Empty;
            }

            return SmlConverter.TryToSml(SelectedMessage, out var sml, out var error)
                ? sml
                : $"这条消息现在转不成 SML，发送会被拦下：{error}";
        }
    }

    public bool SmlPreviewHasError =>
        SelectedMessage is not null && !SmlConverter.TryToSml(SelectedMessage, out _, out _);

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

    public ProfileItemViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (value is not null && !value.IsAvailable)
            {
                return;
            }

            if (SetProperty(ref _selectedProfile, value))
            {
                LoadEditor(value?.Profile);
                OnPropertyChanged(nameof(HasSelectedProfile));
            }
        }
    }

    public bool HasSelectedProfile => SelectedProfile is not null;

    public string ProfileName
    {
        get => _profileName;
        set => SetEditorProperty(ref _profileName, value);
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

    public int DeviceId
    {
        get => _deviceId;
        set => SetEditorProperty(ref _deviceId, value);
    }

    public int T3Seconds
    {
        get => _t3Seconds;
        set => SetEditorProperty(ref _t3Seconds, value);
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

    public string ConfigurationSummary => SelectedProfile is null
        ? "没有可用配置"
        : $"{Role} · {Mode} · {IpAddress}:{Port} · Dev {DeviceId} · T3 {T3Seconds}s";

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string LibraryHeader
    {
        get
        {
            var source = _libraryPath.Length == 0 ? "消息库" : $"消息库 · {Path.GetFileName(_libraryPath)}";
            return $"{source}（{_library.Messages.Count} 条）";
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                RefreshMessages();
            }
        }
    }

    public MessageEntry? SelectedMessage
    {
        get => _selectedMessage;
        set
        {
            if (SetProperty(ref _selectedMessage, value))
            {
                RefreshStructure();
            }
        }
    }

    public bool HasMessages => Messages.Count > 0;

    public string EmptyHint => _library.Messages.Count == 0
        ? "消息库为空，用「文件 → 导入 .sxml…」打开一个"
        : "没有匹配的消息";

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var profiles = await _profileStore.LoadAllAsync(cancellationToken);
            if (profiles.Count == 0)
            {
                var defaultProfile = ConnectionProfile.CreateDefault();
                await _profileStore.SaveAsync(defaultProfile, cancellationToken);
                profiles = [defaultProfile];
            }

            foreach (var profile in profiles.OrderBy(profile => profile.Name))
            {
                Profiles.Add(new ProfileItemViewModel(
                    profile,
                    ProfileLease.IsAvailable(profile.Id)));
            }

            SelectedProfile = Profiles.FirstOrDefault(profile => profile.IsAvailable);
            StatusMessage = SelectedProfile is null
                ? "所有配置都已被其他实例使用。"
                : $"已加载 {Profiles.Count} 个配置。";
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            StatusMessage = $"加载配置失败：{exception.Message}";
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
    }

    private async Task CreateProfileAsync()
    {
        try
        {
            await FlushAsync();
            var source = SelectedProfile?.Profile ?? ConnectionProfile.CreateDefault();
            var profile = source with
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = $"{source.Name}-副本"
            };
            await _profileStore.SaveAsync(profile);

            var item = new ProfileItemViewModel(profile, true);
            Profiles.Add(item);
            SelectedProfile = item;
            StatusMessage = $"已新建配置：{profile.Name}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusMessage = $"新建配置失败：{exception.Message}";
        }
    }

    private async Task ImportLibraryAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入消息库",
            Filter = "SecsExpress 消息库 (*.sxml)|*.sxml|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var library = await LibraryFile.LoadAsync(dialog.FileName);
            _library = library;
            _libraryPath = dialog.FileName;
            _searchText = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            RefreshMessages();
            StatusMessage = $"已导入 {library.Messages.Count} 条消息：{Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or XmlException or FormatException)
        {
            StatusMessage = $"导入失败：{exception.Message}";
        }
    }

    private async Task ExportLibraryAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出消息库",
            Filter = "SecsExpress 消息库 (*.sxml)|*.sxml",
            DefaultExt = ".sxml",
            AddExtension = true,
            FileName = _libraryPath.Length == 0 ? "消息库.sxml" : Path.GetFileName(_libraryPath)
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await LibraryFile.SaveAsync(_library, dialog.FileName);
            _libraryPath = dialog.FileName;
            OnPropertyChanged(nameof(LibraryHeader));
            StatusMessage = $"已导出 {_library.Messages.Count} 条消息到 {dialog.FileName}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"导出失败：{exception.Message}";
        }
    }

    private void ClearLibrary()
    {
        var count = _library.Messages.Count;
        if (count == 0)
        {
            StatusMessage = "消息库已经是空的。";
            return;
        }

        // 防误触：默认焦点落在「否」上，回车不会直接清空。
        var answer = MessageBox.Show(
            $"确定要清空消息库里的 {count} 条消息吗？没有导出过的改动会全部丢失。",
            "清空消息库",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _library.Clear();
        _libraryPath = string.Empty;
        RefreshMessages();
        StatusMessage = $"已清空消息库（原有 {count} 条消息）。";
    }

    private void NewMessage()
    {
        try
        {
            var entry = _library.NewMessage(1, 1, "新消息");
            _searchText = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            RefreshMessages();
            SelectedMessage = Messages.FirstOrDefault(message => message.Index == entry.Index);
            StatusMessage = $"已新建 {entry.Signature}「{entry.Name}」。";
        }
        catch (Exception exception) when (exception is FormatException or ArgumentOutOfRangeException)
        {
            StatusMessage = $"新建消息失败：{exception.Message}";
        }
    }

    /// <summary>
    /// 搜索框每敲一个字都会走到这里，所以要按 Index 把当前选中的消息找回来，
    /// 否则过滤一次选中就跳回第一条，中栏正在编辑的内容会莫名其妙换掉。
    /// </summary>
    private void RefreshMessages()
    {
        var selected = SelectedMessage?.Index;
        var entries = _library.Query(SearchText);

        Messages.Clear();
        foreach (var entry in entries)
        {
            Messages.Add(entry);
        }

        SelectedMessage = selected is null
            ? null
            : entries.FirstOrDefault(entry => entry.Index == selected);

        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(LibraryHeader));
    }

    private void AddChild(SecsItemType type)
    {
        var node = SelectedNode;
        if (node is null)
        {
            return;
        }

        var added = StructureEditor.AddChild(node.Element, type);
        if (added is null)
        {
            StatusMessage = "这个位置不能加子项。";
            return;
        }

        RefreshStructure();
        var addedNode = FindStructureNode(added);
        if (addedNode?.Parent is { } parent)
        {
            parent.IsExpanded = true;
        }

        SelectedNode = addedNode;
        StatusMessage = $"已添加子项 {SecsItemTypes.ElementName(type)}。";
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
            StatusMessage = "这个位置不能加同级。";
            return;
        }

        RefreshStructure();
        var addedNode = FindStructureNode(added);
        if (addedNode?.Parent is { } parent)
        {
            parent.IsExpanded = true;
        }

        SelectedNode = addedNode;
        StatusMessage = $"已添加同级 {SecsItemTypes.ElementName(type)}。";
    }

    private void DeleteNode()
    {
        var node = SelectedNode;
        if (node is null)
        {
            return;
        }

        var parentElement = node.Element.Parent;
        if (!StructureEditor.Delete(node.Element))
        {
            StatusMessage = "这个节点删不掉。";
            return;
        }

        RefreshStructure();
        SelectedNode = parentElement is null ? null : FindStructureNode(parentElement);
        StatusMessage = $"已删除 {node.TypeLabel} 节点。";
    }

    /// <summary>
    /// 用粘贴的一条完整 SML 覆盖当前消息的消息头和结构，Name、AutoReply 等其余内容保留。
    /// 解析失败只报状态不动消息，粘错的文本留在输入框里方便改。
    /// </summary>
    private void ApplyPastedSml()
    {
        var entry = SelectedMessage;
        if (entry is null)
        {
            return;
        }

        if (!SmlParser.TryParse(PasteSmlText, out var parsed, out var error) || parsed is null)
        {
            StatusMessage = $"SML 解析失败：{error}";
            return;
        }

        var updated = _library.ApplySml(entry, parsed);
        PasteSmlText = string.Empty;
        RefreshMessages();
        StatusMessage = $"已用粘贴的 SML 覆盖 {updated.Signature} 的消息头和结构。";
    }

    /// <summary>节点的名字或值改了：SML 预览要跟着变。</summary>
    internal void OnStructureEdited()
    {
        OnPropertyChanged(nameof(SmlPreviewText));
        OnPropertyChanged(nameof(SmlPreviewHasError));
    }

    /// <summary>
    /// 树整体重建而不是增量改：StructureNode 构造时就把子节点拍成快照，
    /// 增量同步要自己维护两套树的对应关系，重建只要按 XElement 身份找回展开和选中状态。
    /// </summary>
    private void RefreshStructure()
    {
        var collapsed = _structureNodes
            .Where(node => !node.IsExpanded)
            .Select(node => node.Element)
            .ToList();
        var selected = SelectedNode?.Element;

        _structureNodes.Clear();
        StructureRootItems.Clear();

        var root = SelectedMessage is null ? null : StructureNode.FromStructure(SelectedMessage.Structure);
        if (root is not null)
        {
            StructureRootItems.Add(new StructureNodeViewModel(root, null, this));
        }

        foreach (var node in _structureNodes)
        {
            node.IsExpanded = !collapsed.Contains(node.Element);
        }

        SelectedNode = selected is null ? null : FindStructureNode(selected);
        OnPropertyChanged(nameof(StructureHint));
        OnPropertyChanged(nameof(SmlPreviewText));
        OnPropertyChanged(nameof(SmlPreviewHasError));
        RaiseTreeCommandCanExecute();
    }

    internal void RegisterStructureNode(StructureNodeViewModel node) => _structureNodes.Add(node);

    private StructureNodeViewModel? FindStructureNode(XElement element) =>
        _structureNodes.FirstOrDefault(node => ReferenceEquals(node.Element, element));

    private void RaiseTreeCommandCanExecute()
    {
        AddChildCommand.RaiseCanExecuteChanged();
        AddSiblingCommand.RaiseCanExecuteChanged();
        DeleteNodeCommand.RaiseCanExecuteChanged();
    }

    private void LoadEditor(ConnectionProfile? profile)
    {
        _loadingEditor = true;
        try
        {
            if (profile is null)
            {
                return;
            }

            ProfileName = profile.Name;
            Role = profile.Role;
            Mode = profile.Mode;
            IpAddress = profile.IpAddress;
            Port = profile.Port;
            DeviceId = profile.DeviceId;
            T3Seconds = profile.T3Seconds;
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
        var item = SelectedProfile;
        if (item is null)
        {
            return;
        }

        var profile = item.Profile with
        {
            Name = ProfileName,
            Role = Role,
            Mode = Mode,
            IpAddress = IpAddress,
            Port = Port,
            DeviceId = DeviceId,
            T3Seconds = T3Seconds,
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
            StatusMessage = errors[0];
            return;
        }

        try
        {
            await _saveGate.WaitAsync(cancellationToken);
            try
            {
                await _profileStore.SaveAsync(profile, cancellationToken);
            }
            finally
            {
                _saveGate.Release();
            }

            item.Update(profile);
            StatusMessage = $"已保存配置：{profile.Name}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"保存配置失败：{exception.Message}";
        }
    }
}
