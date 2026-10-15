using QoderSecs.Core.Profiles;

namespace QoderSecs.Tests;

[TestClass]
public sealed class AppDataPathsTests
{
    private string _testDirectory = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            AppContext.BaseDirectory,
            "test-data",
            Guid.NewGuid().ToString("N"));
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
    public void CreatesPortableDataAndSessionDirectories()
    {
        var paths = new AppDataPaths(_testDirectory);
        paths.EnsureCreated();
        var profileId = Guid.NewGuid().ToString("N");

        var sessionDirectory = paths.CreateSessionDirectory(
            profileId,
            new DateTimeOffset(2026, 10, 15, 9, 30, 0, TimeSpan.Zero),
            42);

        Assert.IsTrue(Directory.Exists(paths.DataDirectory));
        Assert.IsTrue(Directory.Exists(paths.LogsDirectory));
        Assert.IsTrue(Directory.Exists(sessionDirectory));
        StringAssert.Contains(sessionDirectory, profileId);
        StringAssert.EndsWith(sessionDirectory, "20261015_093000_42");
        StringAssert.EndsWith(paths.SettingsPath, Path.Combine("data", "settings.json"));
    }
}