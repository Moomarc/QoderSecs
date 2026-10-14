using QoderSecs.Core.Profiles;

namespace QoderSecs.App.ViewModels;

public sealed class ProfileItemViewModel : ObservableObject
{
    private ConnectionProfile _profile;

    public ProfileItemViewModel(ConnectionProfile profile, bool isAvailable)
    {
        _profile = profile;
        IsAvailable = isAvailable;
    }

    public ConnectionProfile Profile => _profile;

    public string Name => _profile.Name;

    public string DisplayName => IsAvailable ? Name : $"{Name}（另一实例使用中）";

    public bool IsAvailable { get; }

    public void Update(ConnectionProfile profile)
    {
        _profile = profile;
        OnPropertyChanged(nameof(Profile));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(DisplayName));
    }
}
