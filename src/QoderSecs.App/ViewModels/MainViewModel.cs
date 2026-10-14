using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Xml;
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
        set => SetProperty(ref _selectedMessage, value);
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
