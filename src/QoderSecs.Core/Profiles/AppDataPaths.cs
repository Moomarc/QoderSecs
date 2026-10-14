namespace QoderSecs.Core.Profiles;

public sealed class AppDataPaths
{
    public AppDataPaths(string executableDirectory)
    {
        DataDirectory = Path.Combine(Path.GetFullPath(executableDirectory), "data");
        ProfilesDirectory = Path.Combine(DataDirectory, "profiles");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
    }

    public string DataDirectory { get; }

    public string ProfilesDirectory { get; }

    public string LogsDirectory { get; }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(ProfilesDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    public string CreateSessionDirectory(string profileId, DateTimeOffset startedAt, int processId)
    {
        if (!Guid.TryParseExact(profileId, "N", out _))
        {
            throw new ArgumentException("配置 ID 无效。", nameof(profileId));
        }

        var directory = Path.Combine(
            LogsDirectory,
            profileId,
            $"{startedAt:yyyyMMdd_HHmmss}_{processId}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
