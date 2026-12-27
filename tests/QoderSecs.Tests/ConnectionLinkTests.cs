using QoderSecs.Core.Connection;
using QoderSecs.Core.Profiles;
using Secs4Net;

namespace QoderSecs.Tests;

[TestClass]
public sealed class ConnectionLinkTests
{
    [TestMethod]
    public async Task DisconnectAsync_RunsTransportCleanupOnlyOnce()
    {
        var transport = new FakeTransportLink();
        await using var link = new ConnectionLink { TransportLinkFactory = _ => transport };
        link.Connect(ConnectionProfile.CreateDefault());

        await link.DisconnectAsync();

        Assert.AreEqual(1, transport.DisconnectCount);
        Assert.AreEqual(1, transport.DisposeCount);

        await link.DisconnectAsync();
        Assert.AreEqual(1, transport.DisconnectCount, "重复断开不能再次碰到已移除的传输实例");
        Assert.AreEqual(1, transport.DisposeCount);
    }

    private sealed class FakeTransportLink : ISecsTransportLink
    {
        public int DisconnectCount { get; private set; }

        public int DisposeCount { get; private set; }

        public ConnectionProfile? Profile { get; private set; }

        public bool CanConnect => Profile is null;

        public void Connect(ConnectionProfile profile) => Profile = profile;

        public ValueTask DisconnectAsync()
        {
            DisconnectCount++;
            Profile = null;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return DisconnectAsync();
        }

        public Task<SendResult> SendAsync(SecsMessage message, CancellationToken cancellation = default) =>
            Task.FromResult(SendResult.Sent("unused"));

        public bool CancelPendingSend() => false;
    }
}
