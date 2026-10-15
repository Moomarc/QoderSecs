using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using QoderSecs.Core.Connection;
using QoderSecs.Core.Profiles;
using Secs4Net;

namespace QoderSecs.Tests;

[TestClass]
public sealed class HsmsLinkLoopbackTests
{
    [TestMethod]
    public async Task PassiveAndActiveLinksBothReachOnline()
    {
        var port = ReservePort();
        await using var server = new HsmsLink();
        await using var client = new HsmsLink();

        server.Connect(Passive(port));
        client.Connect(Active(port));

        await WaitFor("服务端", () => server.Phase == LinkPhase.Online);
        await WaitFor("客户端", () => client.Phase == LinkPhase.Online);
        Assert.AreEqual(LinkPhase.Online, server.Phase);
        Assert.AreEqual(LinkPhase.Online, client.Phase);

        await client.DisconnectAsync();

        Assert.AreEqual(LinkPhase.Offline, client.Phase);
        Assert.IsTrue(client.CanConnect);
        await WaitFor("服务端离开 Online", () => server.Phase != LinkPhase.Online);
    }

    /// <summary>界面复用同一个 HsmsLink 实例，断开后必须能再次连接。</summary>
    [TestMethod]
    public async Task TheSameLinkCanBeConnectedAgainAfterDisconnect()
    {
        var port = ReservePort();
        await using var server = new HsmsLink();
        await using var client = new HsmsLink();

        server.Connect(Passive(port));
        client.Connect(Active(port));
        await WaitFor("第一次就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

        await client.DisconnectAsync();

        Assert.AreEqual(LinkPhase.Offline, client.Phase);
        Assert.IsTrue(client.CanConnect);

        client.Connect(Active(port));

        await WaitFor("重连后再次就绪", () => client.Phase == LinkPhase.Online);
        Assert.IsFalse(client.CanConnect);
    }

    [TestMethod]
    public async Task PeerPrimaryWithoutWBitBecomesReceivedRecord()
    {
        await using var server = new HsmsLink();
        var records = Watch(server);
        server.Connect(Passive(ReservePort()));

        await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));
        await peer.SendAsync(new SecsMessage(2, 41, replyExpected: false)
        {
            Name = "REMOTE-STATE",
            SecsItem = Item.L(Item.U4(1))
        });

        var record = await TakeAsync(records);
        Assert.AreEqual(SecsDirection.In, record.Direction);
        Assert.AreEqual("S2F41", record.Signature);
        Assert.AreEqual(RecordStatus.Received, record.Status);
        StringAssert.Contains(record.Sml, "<U4");
        StringAssert.Contains(record.Sml, "S2F41");
    }

    [TestMethod]
    public async Task PeerPrimaryWithWBitAwaitsLocalReply()
    {
        await using var server = new HsmsLink();
        var records = Watch(server);
        server.Connect(Passive(ReservePort()));

        await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));
        await peer.SendExpectingNoReplyAsync(new SecsMessage(1, 1, replyExpected: true)
        {
            Name = "ARE-YOU-THERE",
            SecsItem = Item.A("ping")
        });

        var record = await TakeAsync(records);
        Assert.AreEqual("S1F1W", record.Signature);
        Assert.AreEqual(RecordStatus.AwaitingReply, record.Status);
        Assert.IsTrue(record.Header.ReplyExpected);
    }

    [TestMethod]
    public async Task UnsolicitedSecondaryStillShowsUpAsOrphan()
    {
        await using var server = new HsmsLink();
        var records = Watch(server);
        server.Connect(Passive(ReservePort()));

        await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));

        // 没有任何请求在等这条 S1F2：Secs4Net 的接收管线不会交出它，只有收发回调能看到。
        await peer.SendAsync(new SecsMessage(1, 2, replyExpected: false)
        {
            Name = "UNWANTED",
            SecsItem = Item.A("nobody")
        });

        var record = await TakeAsync(records);
        Assert.AreEqual("S1F2", record.Signature);
        Assert.AreEqual(RecordStatus.OrphanSecondary, record.Status);
        Assert.AreEqual("无人等待的回复", record.StatusText);
    }

    [TestMethod]
    public async Task SentNonWPrimaryAppearsOnBothEnds()
    {
        var port = ReservePort();
        await using var server = new HsmsLink();
        await using var client = new HsmsLink();
        var incoming = Watch(server);

        server.Connect(Passive(port));
        client.Connect(Active(port));
        await WaitFor("两端就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

        using var request = new SecsMessage(2, 41, replyExpected: false)
        {
            Name = "远程状态",
            SecsItem = Item.U4(1)
        };
        var outcome = await client.SendAsync(request);

        StringAssert.Contains(outcome, "已发出 S2F41");
        var outbound = client.Transcript.Records.Single();
        Assert.AreEqual(SecsDirection.Out, outbound.Direction);
        Assert.AreEqual("已发送", outbound.StatusText);
        StringAssert.Contains(outbound.Sml, "<U4 [1] 1>");

        // 名称要出现在记录里，但不能混进 SML，否则这段 SML 粘不回来。
        Assert.AreEqual("S2F41 远程状态", outbound.MessageText);
        Assert.IsFalse(outbound.Sml.Contains("远程状态", StringComparison.Ordinal));

        var inbound = await TakeAsync(incoming);
        Assert.AreEqual("S2F41", inbound.Signature);
        Assert.AreEqual("已收到", inbound.StatusText);
    }

    /// <summary>对端在阶段 4 之前不会回复，所以带 W 的发送只能走到 T3 超时这条路径。</summary>
    [TestMethod]
    public async Task WPrimaryWithoutReplyIsMarkedT3TimedOut()
    {
        var port = ReservePort();
        await using var server = new HsmsLink();
        await using var client = new HsmsLink();
        var incoming = Watch(server);

        server.Connect(Passive(port));
        client.Connect(Active(port));
        await WaitFor("两端就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

        using var request = new SecsMessage(1, 1, replyExpected: true)
        {
            SecsItem = Item.A("ping")
        };
        var outcome = await client.SendAsync(request);

        StringAssert.Contains(outcome, "超时");
        StringAssert.Contains(outcome, "T3");
        var outbound = client.Transcript.Records.Single();
        Assert.AreEqual(RecordStatus.TimedOut, outbound.Status);
        Assert.IsGreaterThanOrEqualTo(800, outbound.ElapsedMilliseconds ?? 0);

        var inbound = await TakeAsync(incoming);
        Assert.AreEqual("S1F1W", inbound.Signature);
        Assert.AreEqual("待本端回复", inbound.StatusText);
    }

    /// <summary>阶段 3 的主路径：本端发 W 请求，对端回复，记录要按 SystemBytes 配对并算出耗时。</summary>
    [TestMethod]
    public async Task WPrimaryWithReplyIsPairedWithElapsed()
    {
        var port = ReservePort();
        await using var server = new HsmsLink();
        server.Connect(Passive(port) with { T3Seconds = 10 });

        await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));
        peer.StartReplying();
        await WaitFor("本端就绪", () => server.Phase == LinkPhase.Online);

        using var request = new SecsMessage(1, 1, replyExpected: true)
        {
            Name = "在线确认",
            SecsItem = Item.A("ping")
        };
        var outcome = await server.SendAsync(request);

        StringAssert.Contains(outcome, "已发出 S1F1W");
        StringAssert.Contains(outcome, "收到 S1F2");

        var outbound = server.Transcript.Records.Single(record => record.Direction == SecsDirection.Out);
        var inbound = server.Transcript.Records.Single(record => record.Direction == SecsDirection.In);

        Assert.AreEqual(RecordStatus.SecondaryReceived, outbound.Status);
        Assert.IsNotNull(outbound.ElapsedMilliseconds);
        Assert.AreEqual("S1F1W 在线确认", outbound.MessageText);
        Assert.AreEqual("S1F2", inbound.Signature);
        Assert.AreEqual(RecordStatus.PairedSecondary, inbound.Status);
        Assert.AreEqual(outbound.SystemBytes, inbound.SystemBytes);
        Assert.AreEqual(outbound.SystemBytes, inbound.LinkedSystemBytes);
    }

    [TestMethod]
    public async Task SendingBeforeConnectIsRejected()
    {
        await using var link = new HsmsLink();
        using var request = new SecsMessage(2, 41, replyExpected: false)
        {
            SecsItem = Item.U4(1)
        };

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => link.SendAsync(request));

        StringAssert.Contains(error.Message, "尚未连接");
        Assert.IsEmpty(link.Transcript.Records);
    }

    [TestMethod]
    public async Task SecondPassiveLinkOnTheSamePortReportsListenFailure()
    {
        var port = ReservePort();
        await using var first = new HsmsLink();
        first.Connect(Passive(port));
        await WaitFor("第一个监听", () => first.Phase is LinkPhase.Connecting or LinkPhase.Connected or LinkPhase.Online);

        await using var second = new HsmsLink();
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Task.Run(() => second.Connect(Passive(port))));

        StringAssert.Contains(error.Message, "监听");
        Assert.AreEqual(LinkPhase.Offline, second.Phase);
    }

    [TestMethod]
    public async Task ConnectingWhileAlreadyConnectedIsRejected()
    {
        var port = ReservePort();
        await using var link = new HsmsLink();
        link.Connect(Passive(port));

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Task.Run(() => link.Connect(Passive(port))));

        StringAssert.Contains(error.Message, "已经有一条连接");
    }

    [TestMethod]
    public void OptionsMappingUsesProfileTimersAndMode()
    {
        var options = SecsGemOptionsFactory.Create(new ConnectionProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "EQP-测试",
            Role = EndpointRole.Equipment,
            Mode = ConnectionMode.Passive,
            IpAddress = "127.0.0.1",
            Port = 5060,
            DeviceId = 7,
            T3Seconds = 12,
            T5Seconds = 10,
            T6Seconds = 5,
            T7Seconds = 10,
            T8Seconds = 5,
            LinkTestEnabled = false,
            LinkTestIntervalSeconds = 30
        });

        Assert.AreEqual(12_000, options.T3);
        Assert.AreEqual(10_000, options.T5);
        Assert.AreEqual(5_000, options.T6);
        Assert.IsFalse(options.IsActive);
        Assert.AreEqual(5060, options.Port);
        Assert.AreEqual((ushort)7, options.DeviceId);
        Assert.AreEqual(0, options.LinkTestInterval);
    }

    [TestMethod]
    public void OptionsMappingRejectsInvalidProfile()
    {
        var profile = ConnectionProfile.CreateDefault() with { Port = 0 };

        var error = Assert.ThrowsExactly<ArgumentException>(() => SecsGemOptionsFactory.Create(profile));

        StringAssert.Contains(error.Message, "端口");
    }

    private static int PortOf(HsmsLink link) =>
        link.Profile is null ? throw new InvalidOperationException("尚未连接") : link.Profile.Port;

    private static BlockingCollection<CommunicationRecord> Watch(HsmsLink link)
    {
        var sink = new BlockingCollection<CommunicationRecord>();
        link.Transcript.RecordAdded += record => sink.Add(record);
        return sink;
    }

    private static Task<CommunicationRecord> TakeAsync(BlockingCollection<CommunicationRecord> records)
    {
        if (records.TryTake(out var record, 5000))
        {
            return Task.FromResult(record);
        }

        throw new AssertFailedException("5 秒内没有收到通信记录。");
    }

    private static async Task WaitFor(string what, Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }

        if (!condition())
        {
            throw new AssertFailedException($"等待“{what}”超时。");
        }
    }

    private static ConnectionProfile Passive(int port) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = "被动",
        Role = EndpointRole.Equipment,
        Mode = ConnectionMode.Passive,
        IpAddress = "127.0.0.1",
        Port = port,
        DeviceId = 0,
        T3Seconds = 1,
        T5Seconds = 1,
        T6Seconds = 1,
        T7Seconds = 1,
        T8Seconds = 1,
        LinkTestEnabled = false,
        LinkTestIntervalSeconds = 1
    };

    private static ConnectionProfile Active(int port) => Passive(port) with
    {
        Name = "主动",
        Role = EndpointRole.Host,
        Mode = ConnectionMode.Active
    };

    private static int ReservePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>用 Secs4Net 原语模拟对端机台：能主动发，也能按需回复收到的 Primary。</summary>
    private sealed class SecsPeer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly HsmsConnection _connection;
        private readonly SecsGem _gem;

        private SecsPeer(HsmsConnection connection, SecsGem gem)
        {
            _connection = connection;
            _gem = gem;
        }

        public static async Task<SecsPeer> ConnectAsync(string ip, int port)
        {
            var holder = Options.Create(new SecsGemOptions
            {
                IpAddress = ip,
                Port = port,
                DeviceId = 0,
                IsActive = true,
                T3 = 1000,
                T5 = 1000,
                T6 = 1000,
                T7 = 1000,
                T8 = 1000,
                LinkTestInterval = 0
            });
            var logger = new NullLogger();
            var connection = new HsmsConnection(holder, logger);
            var gem = new SecsGem(holder, connection, logger);
            var peer = new SecsPeer(connection, gem);
            connection.Start(peer._cts.Token);

            for (var i = 0; i < 100 && connection.State != ConnectionState.Selected; i++)
            {
                await Task.Delay(50);
            }

            if (connection.State != ConnectionState.Selected)
            {
                await peer.DisposeAsync();
                throw new AssertFailedException($"对端无法选中 {ip}:{port}。");
            }

            return peer;
        }

        public Task<SecsMessage> SendAsync(SecsMessage message) => _gem.SendAsync(message, _cts.Token);

        public async Task SendExpectingNoReplyAsync(SecsMessage message)
        {
            try
            {
                using var ignored = await SendAsync(message);
            }
            catch (SecsException)
            {
                // 本阶段不回复 W 请求，对端 T3 超时是预期结果。
            }
        }

        /// <summary>把收到的每条 Primary 都回一条 Secondary：HsmsLink 到阶段 4 才会自动回复，主路径只能靠这里验证。</summary>
        public void StartReplying() =>
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var request in _gem.GetPrimaryMessageAsync(_cts.Token))
                    {
                        var primary = request.PrimaryMessage;
                        using var reply = new SecsMessage(primary.S, (byte)(primary.F + 1), replyExpected: false)
                        {
                            SecsItem = Item.A("pong")
                        };
                        await request.TryReplyAsync(reply, _cts.Token);
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
                {
                    // 对端释放时管线结束属于正常路径。
                }
            });

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _gem.Dispose();
            await _connection.DisposeAsync();
            _cts.Dispose();
        }

        private sealed class NullLogger : ISecsGemLogger
        {
            public void Debug(string msg)
            {
            }

            public void Info(string msg)
            {
            }

            public void Warning(string msg)
            {
            }

            public void Error(string msg)
            {
            }

            public void Error(string msg, Exception ex)
            {
            }

            public void Error(string msg, SecsMessage? message, Exception? ex)
            {
            }

            public void MessageIn(SecsMessage msg, int id)
            {
            }

            public void MessageOut(SecsMessage msg, int id)
            {
            }
        }
    }
}
