using QoderSecs.Core.Profiles;

namespace QoderSecs.Tests;

[TestClass]
public sealed class ProfileStoreTests
{
    private string _testDirectory = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            AppContext.BaseDirectory,
            "test-data",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, true);
        }
    }

    [TestMethod]
    public async Task SaveAndLoadPreservesProfile()
    {
        var store = new ProfileStore(_testDirectory);
        var profile = ConnectionProfile.CreateDefault() with
        {
            Role = EndpointRole.Equipment,
            Mode = ConnectionMode.Passive,
            Port = 6200,
            DeviceId = 12
        };

        await store.SaveAsync(profile);
        var loaded = await store.LoadAllAsync();

        Assert.HasCount(1, loaded);
        Assert.AreEqual(profile, loaded[0]);
        Assert.AreEqual(0, Directory.EnumerateFiles(_testDirectory, "*.tmp").Count());
    }

    [TestMethod]
    public async Task SaveRejectsInvalidProfile()
    {
        var store = new ProfileStore(_testDirectory);
        var profile = ConnectionProfile.CreateDefault() with
        {
            IpAddress = "not-an-ip",
            Port = 0
        };

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => store.SaveAsync(profile));
    }

    [TestMethod]
    public void ValidatorChecksSecsAndNetworkRanges()
    {
        var profile = ConnectionProfile.CreateDefault() with
        {
            DeviceId = 32768,
            T3Seconds = 0,
            LinkTestIntervalSeconds = 86401
        };

        var errors = ConnectionProfileValidator.Validate(profile);

        Assert.HasCount(3, errors);
    }

    /// <summary>配置没有名字，界面上靠参数拼出来的标签区分。</summary>
    [TestMethod]
    public void LabelIdentifiesAProfileByItsParameters()
    {
        var profile = ConnectionProfile.CreateDefault() with
        {
            Role = EndpointRole.Equipment,
            Mode = ConnectionMode.Passive,
            Port = 5050
        };

        Assert.AreEqual("Equipment Passive 127.0.0.1:5050", profile.Label);
    }

    /// <summary>已经存在的配置文件里还带着 Name，读的时候要当没看见，不能因此报错。</summary>
    [TestMethod]
    public async Task LoadIgnoresTheNameFieldLeftOverFromOlderFiles()
    {
        var store = new ProfileStore(_testDirectory);
        var profile = ConnectionProfile.CreateDefault();
        await store.SaveAsync(profile);

        var path = Directory.EnumerateFiles(_testDirectory, "*.json").Single();
        var json = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, json.Replace("\"Id\":", "\"Name\": \"HOST-测试\",\n  \"Id\":", StringComparison.Ordinal));

        var loaded = await store.LoadAllAsync();

        Assert.HasCount(1, loaded);
        Assert.AreEqual(profile, loaded[0]);
    }
}