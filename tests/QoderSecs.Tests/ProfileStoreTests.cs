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
}