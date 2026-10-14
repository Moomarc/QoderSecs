using QoderSecs.Core.Profiles;

namespace QoderSecs.Tests;

[TestClass]
public sealed class ProfileLeaseTests
{
    [TestMethod]
    public void LeaseIsExclusiveAndReusable()
    {
        var profileId = Guid.NewGuid().ToString("N");

        Assert.IsTrue(ProfileLease.TryAcquire(profileId, out var first));
        using (first)
        {
            Assert.IsFalse(ProfileLease.TryAcquire(profileId, out _));
        }

        Assert.IsTrue(ProfileLease.TryAcquire(profileId, out var second));
        second.Dispose();
    }
}