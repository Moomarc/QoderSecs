using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Options;
using QoderSecs.Core.Connection;
using QoderSecs.Core.Messages;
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

    /// <summary>
    /// 对端消失后不能停在"连接中"：这条连接其实已经废了，槽位还占着，界面要说清楚。
    /// 对端回来以后还要能自己恢复成已连接。
    /// </summary>
    [TestMethod]
    public async Task PeerDisappearingIsReportedAsPeerLostAndRecovers()
    {
        var port = ReservePort();
        await using var server = new HsmsLink();
        await using var client = new HsmsLink();

        server.Connect(Passive(port));
        client.Connect(Active(port));
        await WaitFor("两端就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

        await client.DisconnectAsync();

        await WaitFor("服务端认出对端已断开", () => server.Phase == LinkPhase.PeerLost);
        Assert.AreEqual("对方已断开", server.Phase.Text());
        Assert.IsTrue(server.Phase.IsLocked(), "槽位还占着，按钮必须还是「断开」");
        Assert.IsFalse(server.CanConnect);

        client.Connect(Active(port));

        await WaitFor("对端回来后重新就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

        await server.DisconnectAsync();

        await WaitFor("客户端认出对端已断开", () => client.Phase == LinkPhase.PeerLost);
        Assert.AreEqual(LinkPhase.Offline, server.Phase);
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

    /// <summary>自动回复默认不开启：没挂消息库就不回，记录要落到未自动回复，不能一直挂着待本端回复。</summary>
    [TestMethod]
    public async Task PeerPrimaryWithoutALibraryIsNotAutoReplied()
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
        Assert.IsTrue(record.Header.ReplyExpected);
        await WaitFor("未自动回复", () => record.Status == RecordStatus.AutoReplySkipped);
        Assert.AreEqual("未自动回复", record.StatusText);
        Assert.IsEmpty(server.Transcript.Records.Where(entry => entry.Direction == SecsDirection.Out));
    }

    /// <summary>阶段 4 主路径：库里给 S1F1 配了 AutoReply，收到 S1F1W 就回 S1F2，SystemBytes 保持不变。</summary>
    [TestMethod]
    public async Task ConfiguredAutoReplyIsSentAndRecorded()
    {
        await using var server = new HsmsLink { LibraryProvider = SampleLibrary };
        var records = Watch(server);
        server.Connect(Passive(ReservePort()));

        await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));
        using var request = new SecsMessage(1, 1, replyExpected: true)
        {
            SecsItem = Item.A("ping")
        };
        using var reply = await peer.SendAsync(request);

        Assert.AreEqual((byte)2, reply.F);
        Assert.IsFalse(reply.ReplyExpected);
        StringAssert.Contains(SmlConverter.ToSml(reply), "QODERSECS");

        var inbound = await TakeAsync(records);
        var outbound = await TakeAsync(records);

        Assert.AreEqual("S1F1W", inbound.Signature);
        Assert.AreEqual(SecsDirection.Out, outbound.Direction);
        Assert.AreEqual("S1F2 S1F2_OnlineData", outbound.MessageText);
        Assert.AreEqual(RecordStatus.Sent, outbound.Status);
        Assert.AreEqual(inbound.SystemBytes, outbound.SystemBytes);
        StringAssert.Contains(outbound.Sml, "QODERSECS");
        Assert.IsFalse(outbound.Sml.Contains("S1F2_OnlineData", StringComparison.Ordinal));

        await WaitFor("已自动回复", () => inbound.Status == RecordStatus.Answered);
        Assert.AreEqual("已自动回复", inbound.StatusText);
    }

    /// <summary>库里没有这条 SxFy 时同样不回，记录落到未自动回复。</summary>
    [TestMethod]
    public async Task PrimaryWithoutConfiguredAutoReplyIsMarkedSkipped()
    {
        await using var server = new HsmsLink { LibraryProvider = SampleLibrary };
        var records = Watch(server);
        server.Connect(Passive(ReservePort()));

        await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));
        await peer.SendExpectingNoReplyAsync(new SecsMessage(7, 25, replyExpected: true)
        {
            SecsItem = Item.A("TEST-RECIPE")
        });

        var inbound = await TakeAsync(records);
        Assert.AreEqual("S7F25W", inbound.Signature);
        await WaitFor("未自动回复", () => inbound.Status == RecordStatus.AutoReplySkipped);
        Assert.IsEmpty(server.Transcript.Records.Where(entry => entry.Direction == SecsDirection.Out));
    }

    /// <summary>
    /// 手工验收走的就是这两条。S1F1 和 S1F13 都没有正文，要确认空正文既能发出去，
    /// 也能按样本库里的配置回出带正文的 Secondary。
    /// </summary>
    [TestMethod]
    public async Task CommonCommandLibraryRepliesToAreYouThereAndEstablishComms()
    {
        await using var server = new HsmsLink { LibraryProvider = CommonCommands };
        server.Connect(Passive(ReservePort()));

        await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));

        using var areYouThere = new SecsMessage(1, 1, replyExpected: true);
        using var onlineData = await peer.SendAsync(areYouThere);
        Assert.IsFalse(onlineData.ReplyExpected);
        var onlineSml = SmlConverter.ToSml(onlineData);
        StringAssert.Contains(onlineSml, "'S1F2'");
        // 样本库的默认值是填好的，所以这里除了根列表项数，还认得出 MDLN 的实际内容——
        // 证明带正文的 Secondary 真的回出来了，而且带的是库里的值。
        StringAssert.Contains(onlineSml, "<L [2]");
        StringAssert.Contains(onlineSml, "'QODERSECS'");

        using var establish = new SecsMessage(1, 13, replyExpected: true);
        using var ack = await peer.SendAsync(establish);
        Assert.IsFalse(ack.ReplyExpected);
        var ackSml = SmlConverter.ToSml(ack);
        StringAssert.Contains(ackSml, "'S1F14'");
        StringAssert.Contains(ackSml, "<L [2]");

        // 对端收到的头里没有名称，本端发出去的那条才带库里的名字。
        var inbound = server.Transcript.Records.Where(record => record.Direction == SecsDirection.In).ToList();
        Assert.AreEqual("S1F1W", inbound[0].MessageText);
        Assert.AreEqual("S1F13W", inbound[1].MessageText);
        await WaitFor("两条都自动回复", () => inbound.All(record => record.Status == RecordStatus.Answered));

        var outbound = server.Transcript.Records.Where(record => record.Direction == SecsDirection.Out).ToList();
        CollectionAssert.AreEqual(
            new[] { "S1F2 OnlineData", "S1F14 EstablishCommsAck" },
            outbound.Select(record => record.MessageText).ToList());
        Assert.AreEqual(inbound[0].SystemBytes, outbound[0].SystemBytes);
        Assert.AreEqual(inbound[1].SystemBytes, outbound[1].SystemBytes);
    }

    /// <summary>
    /// 两份样本库都填成即用。这里拿新的 sample-msg-rich 走一遍新增和改过的命令：
    /// S2F13/14/15/16、S2F41 三条、S7F1/2、S7F25/26、S12F5/6、S14F1/2，验证结构真能发出去、应答按 SystemBytes 配上、
    /// 应答码是填好的 00 而不是空。
    /// </summary>
    [TestMethod]
    public async Task NewDefaultLibraryCommandsGoOutFilledAndPairWithTheirAcks()
    {
        var port = ReservePort();
        await using var equipment = new HsmsLink { LibraryProvider = CommonCommands };
        await using var host = new HsmsLink { LibraryProvider = CommonCommands };
        equipment.Connect(Passive(port));
        host.Connect(Active(port));
        await WaitFor("两端就绪", () => equipment.Phase == LinkPhase.Online && host.Phase == LinkPhase.Online);

        var library = CommonCommands();
        (string Name, string Reply)[] round =
        [
            ("EquipmentConstantRequest", "S2F14"),
            ("NewEquipmentConstantSend", "S2F16"),
            ("START", "S2F42"),
            ("STOP", "S2F42"),
            ("PP_SELECT", "S2F42"),
            ("ProcessProgramLoadInquire", "S7F2"),
            ("FormattedProcessProgramRequest", "S7F26"),
            ("MapTransmitInquire", "S12F6"),
            ("MapDataRequest", "S12F16"),
            ("GetAttrRequest", "S14F2"),
        ];

        foreach (var (name, reply) in round)
        {
            var entry = library.Messages.Single(message => message.Name == name);
            Assert.IsTrue(SmlConverter.TryToMessage(entry, out var message, out var error), error);
            using (message)
            {
                StringAssert.Contains((await host.SendAsync(message)).Text, reply);
            }
        }

        var sent = host.Transcript.Records.Where(record => record.Direction == SecsDirection.Out).ToList();
        await WaitFor(
            "全部出站都收到回复",
            () => sent.Count == round.Length && sent.All(record => record.Status == RecordStatus.SecondaryReceived),
            () => Describe(sent));

        var received = host.Transcript.Records.Where(record => record.Direction == SecsDirection.In).ToList();
        Assert.HasCount(round.Length, received);
        CollectionAssert.AreEqual(
            round.Select(item => item.Reply).ToList(),
            received.Select(record => record.Signature).ToList());
        CollectionAssert.AreEqual(
            sent.Select(record => record.SystemBytes).ToList(),
            received.Select(record => record.SystemBytes).ToList());

        // 应答码填的是 00，空着发出去对面解析不到结果。
        foreach (var ack in received.Where(record => record.Signature is "S2F16" or "S2F42" or "S7F2" or "S12F6"))
        {
            StringAssert.Contains(ack.Sml!, "0x00");
        }

        // PP_SELECT 带参数，S14F1 要的是 MapData 属性，正文得真的上线。
        var select = sent.Single(record => record.MessageText.Contains("PP_SELECT"));
        StringAssert.Contains(select.Sml!, "'PP_SELECT'");
        StringAssert.Contains(select.Sml!, "'RECIPE01'");
        var getAttr = sent.Single(record => record.MessageText.Contains("GetAttrRequest"));
        StringAssert.Contains(getAttr.Sml!, "'StripMap'");
        StringAssert.Contains(getAttr.Sml!, "'MapData'");
    }

    /// <summary>
    /// S10F3 的正文是 L{B TID; A TEXT}。屏幕亮不亮是机台侧的事，本端能自证的是：
    /// 发出去的结构和值对、W 位带着、对端回 S10F4 后按同一个 SystemBytes 配对。
    /// </summary>
    [TestMethod]
    public async Task TerminalDisplayGoesOutAsListAndComesBackAcknowledged()
    {
        var port = ReservePort();
        await using var equipment = new HsmsLink { LibraryProvider = TerminalDisplayLibrary };
        await using var host = new HsmsLink { LibraryProvider = TerminalDisplayLibrary };
        equipment.Connect(Passive(port));
        host.Connect(Active(port));
        await WaitFor("两端就绪", () => equipment.Phase == LinkPhase.Online && host.Phase == LinkPhase.Online);

        var library = TerminalDisplayLibrary();
        var display = library.Messages.Single(message => message.Signature == "S10F3");
        Assert.IsTrue(SmlConverter.TryToMessage(display, out var request, out var error), error);

        using (request)
        {
            var outcome = await host.SendAsync(request);
            StringAssert.Contains(outcome.Text, "收到 S10F4");
        }

        var sent = host.Transcript.Records.Single(record => record.Direction == SecsDirection.Out);
        Assert.AreEqual("S10F3W", sent.Signature);
        // TID 是 B 类型，TEXT 是 A 类型；两者的类型和值都不能在转换时走样。
        StringAssert.Contains(sent.Sml, "<L [2]");
        StringAssert.Contains(sent.Sml, "<B [1] 0x00>");
        StringAssert.Contains(sent.Sml, "<A [5] 'HELLO'>");

        var reply = host.Transcript.Records.Single(record => record.Direction == SecsDirection.In);
        Assert.AreEqual("S10F4", reply.Signature);
        Assert.AreEqual(sent.SystemBytes, reply.SystemBytes);

        var received = equipment.Transcript.Records.Single(record => record.Direction == SecsDirection.In);
        Assert.AreEqual(sent.SystemBytes, received.SystemBytes);
        await WaitFor("S10F3 已自动回复", () => received.Status == RecordStatus.Answered);

        var ack = equipment.Transcript.Records.Single(record => record.Direction == SecsDirection.Out);
        Assert.AreEqual("S10F4", ack.Signature);
        Assert.AreEqual(received.SystemBytes, ack.SystemBytes);
        Assert.IsFalse(ack.Header.ReplyExpected, "Secondary 不能带 W");
        await WaitFor("S10F4 已发出", () => ack.Status == RecordStatus.Sent);
    }

    /// <summary>
    /// 上下图第 6 条，本端当 Equipment：Host 发来带 7482 字符地图的 S12F9W，按 E5 回 S12F10 的 ACK；
    /// 再发 S12F15W 才回一张同样的图。两种都连发 10 轮，跑完连接还得是 Online——
    /// 大图不许把链路带崩，也不许把发送闸门卡住（第 4 条那个坑）。
    /// </summary>
    [TestMethod]
    public async Task WaferMapRequestsGoBothWaysWhole()
    {
        await using var equipment = new HsmsLink { LibraryProvider = WaferMapLibrary };
        var records = Watch(equipment);
        equipment.Connect(LargeTransfer(Passive(ReservePort())));

        await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(equipment));

        var library = WaferMapLibrary();
        var map = WaferMapBody(library);
        var send = library.Messages.Single(message => message.Signature == "S12F9");
        var request = library.Messages.Single(message => message.Signature == "S12F15");
        var inbound = new List<CommunicationRecord>();
        var outbound = new List<CommunicationRecord>();

        for (var round = 0; round < 10; round++)
        {
            Assert.IsTrue(SmlConverter.TryToMessage(send, replyExpected: true, out var mapMessage, out var error), error);

            using (mapMessage)
            {
                using var ack = await peer.SendAsync(mapMessage);

                Assert.IsFalse(ack.ReplyExpected, "回出去的是 Secondary，不能带 W。");
                Assert.AreEqual((byte)12, ack.S);
                Assert.AreEqual((byte)10, ack.F);
                Assert.AreEqual(SecsFormat.Binary, ack.SecsItem!.Format, "S12F10 是 ACK，不是回图。");
            }

            Assert.IsTrue(SmlConverter.TryToMessage(request, replyExpected: true, out var dataMessage, out error), error);

            using (dataMessage)
            {
                using var data = await peer.SendAsync(dataMessage);

                Assert.IsFalse(data.ReplyExpected, "回出去的是 Secondary，不能带 W。");
                Assert.AreEqual((byte)12, data.S);
                Assert.AreEqual((byte)16, data.F);
                Assert.AreEqual(map, data.SecsItem!.Items[3].GetString(), "地图正文少了或改了。");
            }

            inbound.Add(await TakeAsync(records));
            outbound.Add(await TakeAsync(records));
            inbound.Add(await TakeAsync(records));
            outbound.Add(await TakeAsync(records));
        }

        // 记录状态由 Secs4Net 的回调线程写，回复到手不等于状态已经落定，所以先等再断言
        // （本文件其它状态断言也是这个口径）。等不到就是真断了，断言会把每条状态打出来。
        await WaitFor("二十条入站都记成已自动回复", () => inbound.All(record => record.Status == RecordStatus.Answered));
        await WaitFor("二十条出站都记成已发送", () => outbound.All(record => record.Status == RecordStatus.Sent));

        CollectionAssert.AreEqual(
            Enumerable.Range(0, inbound.Count)
                .Select(index => index % 2 == 0 ? "S12F9W" : "S12F15W")
                .ToList(),
            inbound.Select(record => record.Signature).ToList());
        Assert.IsTrue(inbound.All(record => record.Status == RecordStatus.Answered), $"入站状态不对：{Describe(inbound)}");
        CollectionAssert.AreEqual(
            Enumerable.Range(0, outbound.Count)
                .Select(index => index % 2 == 0 ? "S12F10 WaferMapAck" : "S12F16 WaferMapData")
                .ToList(),
            outbound.Select(record => record.MessageText).ToList());
        Assert.IsTrue(outbound.All(record => record.Status == RecordStatus.Sent), $"出站状态不对：{Describe(outbound)}");
        CollectionAssert.AreEqual(
            inbound.Select(record => record.SystemBytes).ToList(),
            outbound.Select(record => record.SystemBytes).ToList(),
            "每条回复都得挂在它自己那一条请求上。");
        Assert.IsTrue(
            outbound.Where(record => record.Signature == "S12F16")
                .All(record => record.Sml!.Contains(map, StringComparison.Ordinal)),
            "回出去的图必须一字不差。");
        await WaitFor("本端还在线", () => equipment.Phase == LinkPhase.Online);
        Assert.AreEqual(LinkPhase.Online, equipment.Phase);
    }

    /// <summary>
    /// 反过来，本端当 Host：S12F9 只换来 F10 的 ACK，S12F15 才换来同一张图。
    /// 7.6 KB 在 16 KB 内联上限之内，所以记录里就该带着完整正文，不用去 sml.log 捞。
    /// </summary>
    [TestMethod]
    public async Task AHostGetsTheWaferMapOnlyFromTheRequest()
    {
        var port = ReservePort();
        await using var equipment = new HsmsLink { LibraryProvider = WaferMapLibrary };
        await using var host = new HsmsLink { LibraryProvider = WaferMapLibrary };
        equipment.Connect(LargeTransfer(Passive(port)));
        host.Connect(LargeTransfer(Active(port)));
        await WaitFor("两端就绪", () => equipment.Phase == LinkPhase.Online && host.Phase == LinkPhase.Online);

        var library = WaferMapLibrary();
        var map = WaferMapBody(library);
        var send = library.Messages.Single(message => message.Signature == "S12F9");
        var request = library.Messages.Single(message => message.Signature == "S12F15");

        for (var round = 0; round < 10; round++)
        {
            Assert.IsTrue(SmlConverter.TryToMessage(send, out var mapMessage, out var error), error);

            using (mapMessage)
            {
                StringAssert.Contains((await host.SendAsync(mapMessage)).Text, "S12F10");
            }

            Assert.IsTrue(SmlConverter.TryToMessage(request, out var dataMessage, out error), error);

            using (dataMessage)
            {
                StringAssert.Contains((await host.SendAsync(dataMessage)).Text, "S12F16");
            }
        }

        // 记录条数和状态都由 Secs4Net 的回调线程写，SendAsync 落定不等于它们已经写完，
        // 所以先等再断言（本文件其它状态断言也是这个口径）。等不到才是真出问题，
        // 断言会把每条记录的状态打出来。
        await WaitFor(
            "二十条收发记录都登记完",
            () =>
                host.Transcript.Records.Count(record => record.Direction == SecsDirection.Out) == 20 &&
                host.Transcript.Records.Count(record => record.Direction == SecsDirection.In) == 20,
            () => $"out={host.Transcript.Records.Count(record => record.Direction == SecsDirection.Out)} " +
                $"in={host.Transcript.Records.Count(record => record.Direction == SecsDirection.In)}");

        var sent = host.Transcript.Records.Where(record => record.Direction == SecsDirection.Out).ToList();
        var received = host.Transcript.Records.Where(record => record.Direction == SecsDirection.In).ToList();

        await WaitFor(
            "二十条出站都收到回复",
            () => sent.All(record => record.Status == RecordStatus.SecondaryReceived),
            () => Describe(sent));
        await WaitFor(
            "二十条入站都配上对",
            () => received.All(record => record.Status == RecordStatus.PairedSecondary),
            () => Describe(received));
        await WaitFor(
            "两端都还在线",
            () => host.Phase == LinkPhase.Online && equipment.Phase == LinkPhase.Online,
            () => $"host={host.Phase} equipment={equipment.Phase}");

        Assert.HasCount(20, sent);
        Assert.HasCount(20, received);
        Assert.IsTrue(
            sent.All(record => record.Status == RecordStatus.SecondaryReceived),
            $"出站状态不对：{Describe(sent)}");
        Assert.IsTrue(
            received.All(record => record.Status == RecordStatus.PairedSecondary),
            $"入站状态不对：{Describe(received)}");
        CollectionAssert.AreEqual(
            sent.Select(record => record.SystemBytes).ToList(),
            received.Select(record => record.SystemBytes).ToList());
        var maps = received.Where(record => record.Signature == "S12F16").ToList();
        Assert.HasCount(10, maps);
        Assert.IsTrue(maps.All(record => record.Sml!.Contains(map, StringComparison.Ordinal)),
            "收到的那张图必须和库里的一字不差。");
        Assert.IsTrue(
            received.Where(record => record.Signature == "S12F10").All(record => !record.Sml!.Contains(map)),
            "S12F9 的回复是 ACK，不该带着图。");
        Assert.AreEqual(LinkPhase.Online, host.Phase);
        Assert.AreEqual(LinkPhase.Online, equipment.Phase);
    }

    /// <summary>
    /// 出站回调对所有消息都会触发，自动回复不能把在途 W 请求的 SystemBytes 顶掉，
    /// 否则 T3 到点标错记录。
    /// </summary>
    [TestMethod]
    public async Task AutoReplyDoesNotStealTheTimeoutOfAnInFlightRequest()
    {
        await using var server = new HsmsLink { LibraryProvider = SampleLibrary };
        server.Connect(Passive(ReservePort()) with { T3Seconds = 2 });

        await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));
        await WaitFor("本端就绪", () => server.Phase == LinkPhase.Online);

        // 先发一条对端永远不回的请求，让它在 T3 窗口里挂着；这期间对端发来 S1F1W 触发自动回复。
        using var hanging = new SecsMessage(2, 41, replyExpected: true)
        {
            SecsItem = Item.U4(1)
        };
        var inFlight = server.SendAsync(hanging);
        await WaitFor("请求已发出", () => server.Transcript.Records.Any(entry => entry.Signature == "S2F41W"));

        using var probe = new SecsMessage(1, 1, replyExpected: true)
        {
            SecsItem = Item.A("ping")
        };
        using var autoReply = await peer.SendAsync(probe);
        Assert.AreEqual((byte)2, autoReply.F);

        var outcome = await inFlight;
        StringAssert.Contains(outcome.Text, "超时");

        var timedOut = server.Transcript.Records.Single(entry => entry.Signature == "S2F41W");
        Assert.AreEqual(RecordStatus.TimedOut, timedOut.Status);
        Assert.AreEqual("T3 超时", timedOut.StatusText);

        var sent = server.Transcript.Records.Single(entry => entry.Signature == "S1F2");
        Assert.AreEqual(RecordStatus.Sent, sent.Status);
        Assert.AreNotEqual(sent.SystemBytes, timedOut.SystemBytes);

        var answered = server.Transcript.Records.Single(entry => entry.Signature == "S1F1W");
        await WaitFor("已自动回复", () => answered.Status == RecordStatus.Answered);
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

        Assert.AreEqual(SendStatus.Sent, outcome.Status);
        StringAssert.Contains(outcome.Text, "已发出 S2F41");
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

    /// <summary>测试里的对端不回复，所以带 W 的发送只能走到 T3 超时这条路径。</summary>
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

        Assert.AreEqual(SendStatus.Failed, outcome.Status);
        StringAssert.Contains(outcome.Text, "超时");
        StringAssert.Contains(outcome.Text, "T3");
        var outbound = client.Transcript.Records.Single();
        Assert.AreEqual(RecordStatus.TimedOut, outbound.Status);
        Assert.IsGreaterThanOrEqualTo(800, outbound.ElapsedMilliseconds ?? 0);

        var inbound = await TakeAsync(incoming);
        Assert.AreEqual("S1F1W", inbound.Signature);
        await WaitFor("未自动回复", () => inbound.Status == RecordStatus.AutoReplySkipped);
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

        Assert.AreEqual(SendStatus.Sent, outcome.Status);
        StringAssert.Contains(outcome.Text, "已发出 S1F1W");
        StringAssert.Contains(outcome.Text, "收到 S1F2");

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

    /// <summary>
    /// 规格 §8：1MB 的 B 数据双向收发。正文不许留在记录里，只许留在 sml.log，
    /// 而且读回来要和一次性生成的 SML 一模一样。
    /// </summary>
    [TestMethod]
    public async Task OneMegabyteBinaryTravelsBothDirectionsAndIsLoggedWhole()
    {
        var directory = NewSessionDirectory();
        try
        {
            await using var server = new HsmsLink { SessionDirectoryFactory = _ => directory };
            var records = Watch(server);
            server.Connect(LargeTransfer(Passive(ReservePort())));

            await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));
            peer.StartCollecting();
            await WaitFor("本端就绪", () => server.Phase == LinkPhase.Online);

            var payload = Pattern(1024 * 1024);

            using (var message = new SecsMessage(6, 11, replyExpected: false) { SecsItem = Item.B(payload) })
            {
                await peer.SendAsync(message);
            }

            var inbound = await TakeAsync(records, 120_000);
            Assert.AreEqual("S6F11", inbound.Signature);
            Assert.AreEqual(SecsDirection.In, inbound.Direction);
            AssertIsFolded(inbound);
            Assert.AreEqual(HashText(SmlOf(payload)), HashText(await ReadBlockAsync(server.Log!, inbound)));

            using (var message = new SecsMessage(6, 11, replyExpected: false) { Name = "大数据", SecsItem = Item.B(payload) })
            {
                StringAssert.Contains((await server.SendAsync(message)).Text, "已发出 S6F11");
            }

            var outbound = await TakeAsync(records, 120_000);
            Assert.AreEqual(SecsDirection.Out, outbound.Direction);
            AssertIsFolded(outbound);
            // 名称不进 SML：发出去的正文和收进来的那份完全相同。
            Assert.AreEqual(HashText(SmlOf(payload)), HashText(await ReadBlockAsync(server.Log!, outbound)));

            var received = TakeReceived(peer);
            Assert.AreEqual(payload.Length, received.Length);
            Assert.AreEqual(Convert.ToHexString(SHA256.HashData(payload)), received.Hash);

            // 大正文不能把连接带崩：收发线程上真抛了异常，这里早就掉回 Retrying 了。
            Assert.AreEqual(LinkPhase.Online, server.Phase);
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    /// <summary>
    /// 规格 §8：10MB 的 B 数据双向收发。这一档只验证搬得动、正文没留在内存里、
    /// 两个方向的日志正文一致；文本与 SML 逐字对齐由 1MB 那条测试保证。
    /// </summary>
    [TestMethod]
    public async Task TenMegabyteBinaryTravelsBothDirections()
    {
        var directory = NewSessionDirectory();
        try
        {
            await using var server = new HsmsLink { SessionDirectoryFactory = _ => directory };
            var records = Watch(server);
            server.Connect(LargeTransfer(Passive(ReservePort())));

            await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(server));
            peer.StartCollecting();
            await WaitFor("本端就绪", () => server.Phase == LinkPhase.Online);

            var payload = Pattern(10 * 1024 * 1024);

            using (var message = new SecsMessage(6, 11, replyExpected: false) { SecsItem = Item.B(payload) })
            {
                await peer.SendAsync(message);
            }

            var inbound = await TakeAsync(records, 300_000);
            AssertIsFolded(inbound);

            using (var message = new SecsMessage(6, 11, replyExpected: false) { SecsItem = Item.B(payload) })
            {
                StringAssert.Contains((await server.SendAsync(message)).Text, "已发出 S6F11");
            }

            var outbound = await TakeAsync(records, 300_000);
            AssertIsFolded(outbound);

            var log = server.Log!;
            Assert.AreEqual(await HashBlockAsync(log, inbound), await HashBlockAsync(log, outbound));
            Assert.IsGreaterThan(payload.Length * 3L, BlockLength(log, inbound));

            var received = TakeReceived(peer);
            Assert.AreEqual(payload.Length, received.Length);
            Assert.AreEqual(Convert.ToHexString(SHA256.HashData(payload)), received.Hash);

            // 大正文不能把连接带崩：收发线程上真抛了异常，这里早就掉回 Retrying 了。
            Assert.AreEqual(LinkPhase.Online, server.Phase);
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    /// <summary>
    /// 等待回复途中取消，调用要立刻落定，不能一直握着发送闸门到 T3。
    /// 这条是第 4 条修改意见（发送按键变灰不能操作）的最小验证。
    /// </summary>
    [TestMethod]
    public async Task CancellingTheWaitReleasesTheSendGate()
    {
        var port = ReservePort();
        await using var server = new HsmsLink();
        await using var client = new HsmsLink();

        // T3 放到 30 秒：对端不回，等待就只能靠取消结束。
        server.Connect(Passive(port) with { T3Seconds = 30 });
        client.Connect(Active(port) with { T3Seconds = 30 });
        await WaitFor("两端就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

        using var request = new SecsMessage(2, 41, replyExpected: true)
        {
            SecsItem = Item.U4(1)
        };
        using var cancellation = new CancellationTokenSource();
        var sendTask = client.SendAsync(request, cancellation.Token);
        await WaitFor("请求已发出", () => client.Transcript.Records.Count > 0);

        cancellation.Cancel();
        var outcome = await sendTask;

        Assert.IsFalse(string.IsNullOrEmpty(outcome.Text), "取消也要给界面一句话");
        Assert.AreEqual(SendStatus.Sent, outcome.Status,
            $"取消等待得保持「已发出」状态，界面才不会把它写成红色报错：{outcome.Text}");
        StringAssert.StartsWith(outcome.Text, HsmsLink.SentPrefix);

        // 闸门已经放开：紧接着再发一条不等回复的消息，几秒内就该返回。
        using var next = new SecsMessage(2, 41, replyExpected: false)
        {
            SecsItem = Item.U4(2)
        };
        var followUp = client.SendAsync(next);
        var finished = await Task.WhenAny(followUp, Task.Delay(5000));
        Assert.AreSame(followUp, finished, "取消之后闸门没放开，下一条还堵着");

        Assert.AreNotEqual(RecordStatus.AwaitingSecondary, client.Transcript.Records[0].Status, "取消的那条要落到一个说得住的状态");
    }

    /// <summary>
    /// 第 4 条的另一半：等回复途中点「断开」，在途发送要马上落定，不能握着发送闸门到 T3。
    /// 不盯这一条的话，断开再重连之后按键还是灰的，用户看到的还是「程序卡死」。
    /// </summary>
    [TestMethod]
    public async Task DisconnectingReleasesTheSendGateWithoutWaitingForT3()
    {
        var port = ReservePort();
        await using var server = new HsmsLink();
        await using var client = new HsmsLink();

        // T3 放到 30 秒：要是没人取消，这条等待就一定会超过下面的 5 秒门槛。
        server.Connect(Passive(port) with { T3Seconds = 30 });
        client.Connect(Active(port) with { T3Seconds = 30 });
        await WaitFor("两端就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

        using var request = new SecsMessage(2, 41, replyExpected: true)
        {
            SecsItem = Item.U4(1)
        };
        var sendTask = client.SendAsync(request);
        await WaitFor("请求已发出", () => client.Transcript.Records.Count > 0);

        await client.DisconnectAsync();

        var finished = await Task.WhenAny(sendTask, Task.Delay(5000));
        Assert.AreSame(sendTask, finished, "断开之后在途发送没落定，发送按键会一直灰着");

        var outcome = await sendTask;
        Assert.AreEqual(SendStatus.Sent, outcome.Status,
            $"断开时消息已经上线，状态要是「已发出」，界面才不会报成红色：{outcome.Text}");
        StringAssert.StartsWith(outcome.Text, HsmsLink.SentPrefix);
        StringAssert.Contains(outcome.Text, "没等到回复", "要说清是没等到回复，不是没发出去");
        Assert.AreEqual(RecordStatus.LinkClosed, client.Transcript.Records[0].Status);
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

    /// <summary>
    /// 重连要从空记录开始：界面在连接前会清空列表，关联器要是还挂着上一次会话的记录，
    /// 那些行内 SML（每条最多 16KB）就一直回不到内存里。顺带验证断开时端口真的放掉了。
    /// </summary>
    [TestMethod]
    public async Task ReconnectingStartsFromAnEmptyTranscript()
    {
        var port = ReservePort();
        await using var server = new HsmsLink();
        server.Connect(Passive(port));

        await using var client = new HsmsLink();
        client.Connect(Active(port));
        await WaitFor("两端就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

        using (var request = new SecsMessage(2, 41, replyExpected: false) { SecsItem = Item.U4(1) })
        {
            await client.SendAsync(request);
        }

        await WaitFor("第一次会话留下记录", () => server.Transcript.Records.Count > 0);

        await client.DisconnectAsync();
        await server.DisconnectAsync();
        Assert.AreEqual(LinkPhase.Offline, server.Phase);

        server.Connect(Passive(port));
        Assert.IsEmpty(server.Transcript.Records);
    }

    /// <summary>
    /// 主动断开是自己 Cancel 接收循环，Secs4Net 把这当成错误报上来（Passive 侧一次能报两回）。
    /// 这种自找的取消不许进 detail.log，否则每次断开都留两行让人以为出了故障；
    /// 会话收尾的「会话结束」必须还在，证明日志是正常关掉的。
    /// </summary>
    [TestMethod]
    public async Task DisconnectDoesNotLogSelfInflictedCancellation()
    {
        var directory = NewSessionDirectory();
        try
        {
            var port = ReservePort();
            await using var server = new HsmsLink { SessionDirectoryFactory = _ => directory };
            server.Connect(Passive(port));

            await using var client = new HsmsLink();
            client.Connect(Active(port));
            await WaitFor("两端就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

            await server.DisconnectAsync();
            await client.DisconnectAsync();

            var detail = await ReadDetailLogAsync(directory);
            StringAssert.Contains(detail, "会话结束");
            Assert.DoesNotContain(detail, "The operation was canceled.", "断开不该留下取消噪音");
            Assert.DoesNotContain(detail, "断开时", "干净断开不该有任何「断开时」报错");
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    /// <summary>
    /// 对方先断开后，本端按 T5 重建连接；重建途中连接被拒是正常过程，
    /// 但日志里不许写成没来由的「异常」：这些行要归到「对方断开后」，和界面对上。
    /// 还挂在「等待回复」上的记录，在本端点断开时落到「连接已断开」。
    /// </summary>
    [TestMethod]
    public async Task PeerLostLabelsBackgroundRetryErrorsAndFinalizesPendingRecords()
    {
        var directory = NewSessionDirectory();
        try
        {
            var port = ReservePort();
            await using var server = new HsmsLink();
            server.Connect(Passive(port));

            await using var client = new HsmsLink { SessionDirectoryFactory = _ => directory };
            client.Connect(Active(port) with { T3Seconds = 30 });
            await WaitFor("两端就绪", () => server.Phase == LinkPhase.Online && client.Phase == LinkPhase.Online);

            // 对端没有消息库，不会回复；T3 放到 30 秒，让这条记录一直挂在「等待回复」上。
            using var request = new SecsMessage(1, 1, replyExpected: true);
            var sendTask = client.SendAsync(request);
            await WaitFor("请求挂起", () => client.Transcript.Records.Count > 0);

            await server.DisconnectAsync();
            await WaitFor("判定对方断开", () => client.Phase == LinkPhase.PeerLost);

            // T5 是 1 秒，Windows 上连一个没人监听的回环端口还要约 2 秒才报拒绝：
            // 等够一轮重试，后台重连被拒的行必须归到「对方断开后」。
            await Task.Delay(4500);
            var beforeClose = await ReadDetailLogAsync(directory);
            StringAssert.Contains(beforeClose, "连接状态 PeerLost");
            StringAssert.Contains(beforeClose, "对方断开后");
            Assert.DoesNotContain(beforeClose, "异常", "对方断开后的报错不许写成没来由的「异常」");
            Assert.AreEqual(LinkPhase.PeerLost, client.Phase);

            await client.DisconnectAsync();
            await sendTask.ContinueWith(_ => { }, TaskScheduler.Default);

            var detail = await ReadDetailLogAsync(directory);
            StringAssert.Contains(detail, "会话结束");
            Assert.HasCount(1, client.Transcript.Records);
            Assert.AreEqual(RecordStatus.LinkClosed, client.Transcript.Records[0].Status);
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    [TestMethod]
    public void OptionsMappingUsesProfileTimersAndMode()
    {
        var options = SecsGemOptionsFactory.Create(new ConnectionProfile
        {
            Id = Guid.NewGuid().ToString("N"),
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

    /// <summary>
    /// DeviceId 自动跟随改的是 Secs4Net 只读属性的 backing field。换版本后这个字段可能没了，
    /// 那条兼容路径会静默失效，所以单独盯一条：红了就去重看 SecsGem 的拒收逻辑。
    /// </summary>
    [TestMethod]
    public void SecsGemExposesTheDeviceIdBackingFieldThatPeerFollowingWrites()
    {
        Assert.IsNotNull(
            typeof(SecsGem).GetField("<DeviceId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic),
            "Secs4Net 换了版本，DeviceId 自动跟随依赖的 backing field 不在了。");
    }

    /// <summary>
    /// 机台用自己的 DeviceId（现场那台是 32），本端配 0。Secs4Net 会拒收并回 S9F1，
    /// 而且被拒的那条回复不交给等待中的发送——现场表现是每条都「收到回复」却只能点取消等待。
    /// 本端要跟随对端：只许拒一次，之后两个方向的 W 请求都得正常落定。
    /// </summary>
    [TestMethod]
    public async Task PeerDeviceIdIsFollowedSoBothDirectionsStopBeingRejected()
    {
        var directory = NewSessionDirectory();
        try
        {
            var port = ReservePort();
            await using var equipment = new HsmsLink
            {
                LibraryProvider = SampleLibrary,
                SessionDirectoryFactory = _ => directory
            };
            equipment.Connect(Passive(port) with { T3Seconds = 5 });

            await using var peer = await SecsPeer.ConnectAsync("127.0.0.1", PortOf(equipment), deviceId: 32);
            peer.StartReplying();
            await WaitFor("本端就绪", () => equipment.Phase == LinkPhase.Online);

            // 第一条对端报文触发那次拒收，本端从 S9F1 正文里读出 32 并跟随。
            await peer.SendAsync(new SecsMessage(6, 11, replyExpected: false) { SecsItem = Item.U4(1) });
            var followed = false;
            for (var i = 0; i < 100 && !followed; i++)
            {
                followed = (await ReadDetailLogAsync(directory)).Contains("已跟随对端", StringComparison.Ordinal);
                if (!followed)
                {
                    await Task.Delay(50);
                }
            }

            Assert.IsTrue(followed, "本端没有跟随对端 DeviceId。");

            // 本端当 Host 发 W：对端是严格校验的 Secs4Net，外发不跟随就会被它回 S9F1。
            using (var request = new SecsMessage(1, 1, replyExpected: true))
            {
                StringAssert.Contains((await equipment.SendAsync(request)).Text, "收到 S1F2");
            }

            // 对端当 Host 发 W：本端入站不再被拒，自动回复要真的回出去。
            using (var request = new SecsMessage(1, 1, replyExpected: true))
            {
                using var reply = await peer.SendAsync(request);
                Assert.AreEqual((byte)2, reply.F);
            }

            var detail = await ReadDetailLogAsync(directory);
            StringAssert.Contains(detail, "对端 DeviceId=32");
            Assert.HasCount(1, equipment.Transcript.Records.Where(record => record.Signature == "S9F1").ToList());

            await WaitFor(
                "两条 S1F2 都发出去了",
                () => equipment.Transcript.Records.Count(record => record.Signature == "S1F2") == 2,
                () => Describe(equipment.Transcript.Records));
            Assert.IsTrue(
                equipment.Transcript.Records
                    .Where(record => record.Direction == SecsDirection.Out && record.Signature == "S1F1W")
                    .All(record => record.Status == RecordStatus.SecondaryReceived),
                "本端那条 W 请求要落到收到回复，不能停在等待回复。");
            Assert.AreEqual(LinkPhase.Online, equipment.Phase);
        }
        finally
        {
            DeleteQuietly(directory);
        }
    }

    private static int PortOf(HsmsLink link) =>
        link.Profile is null ? throw new InvalidOperationException("尚未连接") : link.Profile.Port;

    /// <summary>
    /// 两端都是本程序、DeviceId 各填各的。
    /// Secs4Net 3.1.0 的校验写成 `S != 9 &amp;&amp; F != 1`，把所有 F=1 都豁免了，
    /// 所以 S1F1 请求不会被拒、被拒的是本端回出去的那条 S1F2——发 S9 的是收回复那一端，不是 Host。
    /// 那条回复被上游丢掉、不交给等待中的发送，所以首发不能挂满 T3，要立刻说明原因。
    /// </summary>
    [TestMethod]
    public async Task DiscardedReplyEndsTheWaitAtOnceAndEffectiveDeviceIdIsReported()
    {
        var hostDirectory = NewSessionDirectory();
        var equipmentDirectory = NewSessionDirectory();
        try
        {
            var port = ReservePort();
            await using var host = new HsmsLink
            {
                LibraryProvider = SampleLibrary,
                SessionDirectoryFactory = _ => hostDirectory
            };
            await using var equipment = new HsmsLink
            {
                LibraryProvider = SampleLibrary,
                SessionDirectoryFactory = _ => equipmentDirectory
            };
            host.Connect(Active(port) with { DeviceId = 11, T3Seconds = 30 });
            equipment.Connect(Passive(port) with { DeviceId = 22, T3Seconds = 30 });
            await WaitFor("两端就绪", () => host.Phase == LinkPhase.Online && equipment.Phase == LinkPhase.Online);

            var stopwatch = Stopwatch.StartNew();
            SendResult outcome;
            using (var request = new SecsMessage(1, 1, replyExpected: true))
            {
                outcome = await equipment.SendAsync(request);
            }

            stopwatch.Stop();
            Assert.AreEqual(SendStatus.Failed, outcome.Status);
            StringAssert.Contains(outcome.Text, "回复被协议层丢弃");
            StringAssert.Contains(outcome.Text, "请重发");
            Assert.IsLessThan(
                10_000, stopwatch.ElapsedMilliseconds,
                $"首发挂了 {stopwatch.ElapsedMilliseconds} ms，T3 是 30 秒，说明还在空等。");

            var sent = equipment.Transcript.Records.Single(
                record => record.Direction == SecsDirection.Out && record.Signature == "S1F1W");
            Assert.AreEqual(
                RecordStatus.ReplyDiscarded, sent.Status,
                "回复被丢弃了，记录不能停在「收到回复」。");

            // 配置里填的那个不动，实际在用的单独报一份，界面两个都要显示。
            Assert.AreEqual(22, equipment.Profile!.DeviceId);
            Assert.AreEqual(11, equipment.EffectiveDeviceId);
            Assert.IsNull(host.EffectiveDeviceId, "Host 没拒过谁，不该报跟随。");

            // 发 S9 的是收回复那一端。Host 只收到，不发出。
            Assert.HasCount(1, equipment.Transcript.Records.Where(
                record => record.Direction == SecsDirection.Out && record.Signature == "S9F1").ToList());
            Assert.HasCount(0, host.Transcript.Records.Where(
                record => record.Direction == SecsDirection.Out && record.Signature == "S9F1").ToList());

            // 跟随之后重发就落定，不再出现 S9。
            using (var retry = new SecsMessage(1, 1, replyExpected: true))
            {
                StringAssert.Contains((await equipment.SendAsync(retry)).Text, "收到 S1F2");
            }

            Assert.HasCount(1, equipment.Transcript.Records.Where(record => record.Signature == "S9F1").ToList());
            StringAssert.Contains(await ReadDetailLogAsync(equipmentDirectory), "回复被丢弃 S1F1W");
        }
        finally
        {
            DeleteQuietly(hostDirectory);
            DeleteQuietly(equipmentDirectory);
        }
    }

    /// <summary>
    /// 对端被别的主机占着时，TCP 能连上却马上被断，旧版本会每几十毫秒来回重连、
    /// 把状态和日志刷爆。现在连到三次「连上又断」就停下并报「连接已被占用」，不再自动重连。
    /// </summary>
    [TestMethod]
    public async Task PeerAcceptingThenDroppingIsReportedAsOccupiedWithoutReconnectStorm()
    {
        var directory = NewSessionDirectory();
        var port = ReservePort();
        var accepted = 0;
        using var listenerCts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var acceptLoop = Task.Run(async () =>
        {
            while (!listenerCts.IsCancellationRequested)
            {
                try
                {
                    using var socket = await listener.AcceptSocketAsync(listenerCts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref accepted);
                    socket.LingerState = new LingerOption(enable: true, seconds: 0);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });

        try
        {
            await using var client = new HsmsLink { SessionDirectoryFactory = _ => directory };
            var connectedShown = 0;
            client.PhaseChanged += (_, phase) =>
            {
                if (phase == LinkPhase.Connected)
                {
                    Interlocked.Increment(ref connectedShown);
                }
            };

            client.Connect(Active(port) with { T5Seconds = 1 });

            await WaitFor("判定连接被占用", () => client.Phase == LinkPhase.Occupied, steps: 240);
            Assert.AreEqual("连接已被占用", client.Phase.Text());
            Assert.IsTrue(client.Phase.IsLocked(), "占用时槽位还占着，按钮仍应是「断开」");
            Assert.IsFalse(client.CanConnect);
            Assert.AreEqual(1, Volatile.Read(ref connectedShown), "重连途中不该反复闪回「已连通」");

            var acceptedAtStop = Volatile.Read(ref accepted);
            Assert.IsGreaterThanOrEqualTo(3, acceptedAtStop);

            await Task.Delay(1600);
            Assert.AreEqual(LinkPhase.Occupied, client.Phase, "判定占用后不该继续自动重连");
            Assert.AreEqual(acceptedAtStop, Volatile.Read(ref accepted), "判定占用后不该再发起新连接");

            var detail = await ReadDetailLogAsync(directory);
            StringAssert.Contains(detail, "判定对端已被另一台主机占用");
            var stateLines = detail.Split('\n').Count(line => line.Contains("连接状态 ", StringComparison.Ordinal));
            Assert.IsLessThanOrEqualTo(6, stateLines, "状态切换次数必须有界，不能来回刷屏");
            Assert.IsLessThan(20, detail.Split('\n').Length, "重试期间的日志行数必须有界");

            await client.DisconnectAsync();
            Assert.AreEqual(LinkPhase.Offline, client.Phase);
            Assert.IsTrue(client.CanConnect);
        }
        finally
        {
            listenerCts.Cancel();
            listener.Stop();
            await acceptLoop;
            DeleteQuietly(directory);
        }
    }

    /// <summary>对端明确回 SelectResponse 状态 1（Communication Already Active）时，一次就判定占用并停手。</summary>
    [TestMethod]
    public async Task SelectResponseAlreadyActiveEndsInOccupiedAtOnce()
    {
        var directory = NewSessionDirectory();
        var port = ReservePort();
        var accepted = 0;
        using var listenerCts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var serverLoop = Task.Run(async () =>
        {
            while (!listenerCts.IsCancellationRequested)
            {
                try
                {
                    using var socket = await listener.AcceptSocketAsync(listenerCts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref accepted);
                    await using var stream = new NetworkStream(socket, ownsSocket: false);
                    var request = new byte[14];
                    var read = 0;
                    while (read < 14)
                    {
                        var n = await stream.ReadAsync(request.AsMemory(read), listenerCts.Token).ConfigureAwait(false);
                        if (n == 0)
                        {
                            break;
                        }

                        read += n;
                    }

                    if (read == 14)
                    {
                        // Select.rsp：状态 1=Communication Already Active，SystemBytes 原样带回。
                        var reply = new byte[14];
                        reply[3] = 10;
                        reply[4] = 0xFF;
                        reply[5] = 0xFF;
                        reply[7] = 1;
                        reply[9] = 2;
                        Array.Copy(request, 10, reply, 10, 4);
                        await stream.WriteAsync(reply, listenerCts.Token).ConfigureAwait(false);
                        await Task.Delay(100, listenerCts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });

        try
        {
            await using var client = new HsmsLink { SessionDirectoryFactory = _ => directory };
            client.Connect(Active(port));

            await WaitFor("判定连接被占用", () => client.Phase == LinkPhase.Occupied);
            Assert.AreEqual(1, Volatile.Read(ref accepted), "对端明确拒绝后不该继续重连");

            var detail = await ReadDetailLogAsync(directory);
            StringAssert.Contains(detail, "Communication Already Active");
            StringAssert.Contains(detail, "判定连接已被占用");

            await Task.Delay(1200);
            Assert.AreEqual(LinkPhase.Occupied, client.Phase);
            Assert.AreEqual(1, Volatile.Read(ref accepted));

            await client.DisconnectAsync();
            Assert.IsTrue(client.CanConnect);
        }
        finally
        {
            listenerCts.Cancel();
            listener.Stop();
            await serverLoop;
            DeleteQuietly(directory);
        }
    }

    /// <summary>样例库里 S1F1 配了 AutoReply 指向 S1F2_OnlineData，其余消息都没配。</summary>
    private static MessageLibrary SampleLibrary() => MessageLibrary.Load(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "sample-library.sxml")));

    /// <summary>随程序发的全量样本库，S1F1、S1F13 这些都配好了自动回复。</summary>
    private static MessageLibrary CommonCommands() => MessageLibrary.Load(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "sample-msg-rich.sxml")));

    /// <summary>上下图素材：S12F9 带 7482 字符地图、按 E5 回 S12F10；S12F15 请求、回 S12F16 同一张图。</summary>
    private static MessageLibrary WaferMapLibrary() => MessageLibrary.Load(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "wafer-map.sxml")));

    /// <summary>S10F3 / S10F4 的最小库：TID 用 00、TEXT 用 HELLO，和机台联调时的填法一致。</summary>
    private static MessageLibrary TerminalDisplayLibrary() => MessageLibrary.Load("""
        <SXML>
            <MessageDictionary>
                <Message Name="S10F3_TerminalDisplaySingle">
                    <Stream>10</Stream>
                    <Function>3</Function>
                    <WBit>1</WBit>
                    <AutoReply>S10F4_TerminalDisplay_Ack</AutoReply>
                    <Structure>
                        <L>
                            <B Name="TID"><Value>00</Value></B>
                            <A Name="TEXT"><Value>HELLO</Value></A>
                        </L>
                    </Structure>
                </Message>
                <Message Name="S10F4_TerminalDisplay_Ack">
                    <Stream>10</Stream>
                    <Function>4</Function>
                    <Structure/>
                </Message>
            </MessageDictionary>
        </SXML>
        """);

    /// <summary>地图正文只认素材里那一份，测试自己抄一份就对不上了。</summary>
    private static string WaferMapBody(MessageLibrary library) => library.Messages[0].Structure!
        .Descendants("A")
        .Single(element => (string?)element.Attribute("Name") == "WAFER_MAP")
        .Element("Value")!.Value;

    private static BlockingCollection<CommunicationRecord> Watch(HsmsLink link)
    {
        var sink = new BlockingCollection<CommunicationRecord>();
        link.Transcript.RecordAdded += record => sink.Add(record);
        return sink;
    }

    private static Task<CommunicationRecord> TakeAsync(BlockingCollection<CommunicationRecord> records) =>
        TakeAsync(records, 5000);

    private static Task<CommunicationRecord> TakeAsync(BlockingCollection<CommunicationRecord> records, int timeout)
    {
        if (records.TryTake(out var record, timeout))
        {
            return Task.FromResult(record);
        }

        throw new AssertFailedException($"{timeout / 1000} 秒内没有收到通信记录。");
    }

    /// <summary>断言失败时把每条记录的状态打出来，不然只知道「有一条不对」，查不下去。</summary>
    private static string Describe(IEnumerable<CommunicationRecord> records) =>
        string.Join(" | ", records.Select(record => $"{record.Signature}={record.Status}"));

    /// <summary>大消息跑起来慢，定时器的余量也要跟着放大，不然测的是超时不是收发。</summary>
    private static ConnectionProfile LargeTransfer(ConnectionProfile profile) => profile with
    {
        T3Seconds = 60,
        T5Seconds = 10,
        T6Seconds = 30,
        T7Seconds = 10,
        T8Seconds = 30
    };

    private static string NewSessionDirectory() =>
        Path.Combine(Path.GetTempPath(), "qodersecs-loopback-tests", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// 会话还没结束时日志仍被写端占着，普通 ReadAllText 会因共享冲突失败；
    /// 这里显式允许读写共享，中途也能读。
    /// </summary>
    private static async Task<string> ReadDetailLogAsync(string directory)
    {
        using var stream = new FileStream(
            Path.Combine(directory, "detail.log"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static void DeleteQuietly(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, true);
        }
    }

    private static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)((i * 7) + 3);
        }

        return bytes;
    }

    private static string SmlOf(byte[] payload)
    {
        using var message = new SecsMessage(6, 11, replyExpected: false) { SecsItem = Item.B(payload) };
        return SmlConverter.ToSml(message);
    }

    private static string HashText(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.TrimEnd())));

    /// <summary>大消息的记录只该带元数据：正文在 sml.log 里，展开时才读。</summary>
    private static void AssertIsFolded(CommunicationRecord record)
    {
        Assert.IsNull(record.Sml, "大消息的正文不该留在记录里。");
        Assert.IsNotNull(record.SmlSequence);
        Assert.IsGreaterThan((long)TranscriptLog.InlineLimit, record.SmlByteLength ?? 0);
        StringAssert.Contains(record.DetailText, "sml.log");
    }

    private static long BlockLength(TranscriptLog log, CommunicationRecord record)
    {
        Assert.IsTrue(log.TryGetSmlLocation(record.SmlSequence!.Value, out var location));
        return location.Length;
    }

    private static async Task<string> ReadBlockAsync(TranscriptLog log, CommunicationRecord record)
    {
        Assert.IsTrue(log.TryGetSmlLocation(record.SmlSequence!.Value, out var location));
        var text = new StringBuilder();
        await using var reader = await log.OpenBlockReaderAsync(location);
        string? page;
        while ((page = await reader.ReadPageAsync()) is not null)
        {
            text.Append(page);
        }

        return text.ToString();
    }

    /// <summary>逐页算哈希，不把整段正文读进内存——10MB 的 B 展开成 SML 有三十兆。</summary>
    private static async Task<string> HashBlockAsync(TranscriptLog log, CommunicationRecord record)
    {
        Assert.IsTrue(log.TryGetSmlLocation(record.SmlSequence!.Value, out var location));
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var reader = await log.OpenBlockReaderAsync(location))
        {
            string? page;
            while ((page = await reader.ReadPageAsync()) is not null)
            {
                hash.AppendData(Encoding.UTF8.GetBytes(page));
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static (int Length, string Hash) TakeReceived(SecsPeer peer)
    {
        if (peer.Received.TryTake(out var received, 300_000))
        {
            return received;
        }

        throw new AssertFailedException("5 分钟内对端没有收到消息。");
    }

    private static async Task WaitFor(string what, Func<bool> condition, Func<string>? detail = null, int steps = 100)
    {
        for (var i = 0; i < steps && !condition(); i++)
        {
            await Task.Delay(50);
        }

        if (!condition())
        {
            throw new AssertFailedException($"等待“{what}”超时。{detail?.Invoke()}");
        }
    }

    private static ConnectionProfile Passive(int port) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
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
        Role = EndpointRole.Host,
        Mode = ConnectionMode.Active
    };

    private static readonly object PortGate = new();
    private static int _nextPort = 41000;

    private static int ReservePort()
    {
        lock (PortGate)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                var port = _nextPort;
                _nextPort = port >= 49000 ? 41000 : port + 1;
                try
                {
                    var listener = new TcpListener(IPAddress.Loopback, port);
                    listener.Start();
                    listener.Stop();
                    return port;
                }
                catch (SocketException)
                {
                    // 落在本机已占用的端口上时顺延到下一个。
                }
            }

            throw new InvalidOperationException("找不到可用的本机回环测试端口。");
        }
    }

    /// <summary>用 Secs4Net 原语模拟对端机台：能主动发，也能按需回复收到的 Primary。</summary>
    private sealed class SecsPeer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly HsmsConnection _connection;
        private readonly SecsGem _gem;

        public BlockingCollection<(int Length, string Hash)> Received { get; } = new();

        private SecsPeer(HsmsConnection connection, SecsGem gem)
        {
            _connection = connection;
            _gem = gem;
        }

        public static async Task<SecsPeer> ConnectAsync(string ip, int port, ushort deviceId = 0)
        {
            var holder = Options.Create(new SecsGemOptions
            {
                IpAddress = ip,
                Port = port,
                DeviceId = deviceId,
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

        /// <summary>把收到的每条 Primary 的正文大小和哈希收下来，用来验证大消息真的完整到了对端。</summary>
        public void StartCollecting() =>
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var request in _gem.GetPrimaryMessageAsync(_cts.Token))
                    {
                        using var primary = request.PrimaryMessage;
                        var bytes = primary.SecsItem!.GetMemory<byte>();
                        Received.Add((bytes.Length, Convert.ToHexString(SHA256.HashData(bytes.Span))));
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
                {
                    // 对端释放时管线结束属于正常路径。
                }
            });

        /// <summary>把收到的每条 Primary 都回一条 Secondary，用来验证本端发出的 W 请求。</summary>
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
