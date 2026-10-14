using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using QoderSecs.App.Commands;
using QoderSecs.Core.Profiles;

namespace QoderSecs.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly ProfileStore _profileStore;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private CancellationTokenSource? _saveDebounce;
    private ProfileItemViewModel? _selectedProfile;
    private bool _loadingEditor;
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
    }

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = [];

    public IReadOnlyList<EndpointRole> EndpointRoles { get; } = Enum.GetValues<EndpointRole>();

    public IReadOnlyList<ConnectionMode> ConnectionModes { get; } = Enum.GetValues<ConnectionMode>();

    public AsyncRelayCommand CreateProfileCommand { get; }

    public AsyncRelayCommand CloseConfigPanelCommand { get; }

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
