using System.Text.Json;
using System.Text.Json.Serialization;

namespace QoderSecs.Core.Profiles;

public sealed class ProfileStore
{
    /// <summary>配置文件的读写格式；会话目录里的 effective-profile.json 也用这一份。</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _directory;

    public ProfileStore(string directory)
    {
        _directory = Path.GetFullPath(directory);
    }

    public async Task<IReadOnlyList<ConnectionProfile>> LoadAllAsync(
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_directory);
        var profiles = new List<ConnectionProfile>();

        foreach (var path in Directory.EnumerateFiles(_directory, "*.json").Order())
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var profile = await JsonSerializer.DeserializeAsync<ConnectionProfile>(
                stream,
                JsonOptions,
                cancellationToken);

            if (profile is null)
            {
                throw new InvalidDataException($"配置文件为空：{path}");
            }

            var errors = ConnectionProfileValidator.Validate(profile);
            if (errors.Count > 0)
            {
                throw new InvalidDataException($"配置文件无效：{path}{Environment.NewLine}{string.Join(Environment.NewLine, errors)}");
            }

            profiles.Add(profile);
        }

        return profiles;
    }

    public async Task SaveAsync(
        ConnectionProfile profile,
        CancellationToken cancellationToken = default)
    {
        var errors = ConnectionProfileValidator.Validate(profile);
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(Environment.NewLine, errors), nameof(profile));
        }

        Directory.CreateDirectory(_directory);
        var path = GetProfilePath(profile.Id);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, profile, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private string GetProfilePath(string profileId)
    {
        if (!Guid.TryParseExact(profileId, "N", out _))
        {
            throw new ArgumentException("配置 ID 无效。", nameof(profileId));
        }

        return Path.Combine(_directory, $"{profileId}.json");
    }
}
