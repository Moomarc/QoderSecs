using QoderSecs.Core.Connection;

namespace QoderSecs.Tests;

[TestClass]
public sealed class TranscriptCorrelatorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 15, 9, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void OutboundRequestWithWBitAwaitsSecondary()
    {
        var correlator = new TranscriptCorrelator();
        var record = correlator.RecordOutbound(Header(1, 1, true), 0x11223344, "S1F1", T0);

        Assert.AreEqual(SecsDirection.Out, record.Direction);
        Assert.AreEqual(RecordStatus.AwaitingSecondary, record.Status);
        Assert.AreEqual("等待回复", record.StatusText);
        Assert.IsNull(record.ElapsedMilliseconds);
    }

    [TestMethod]
    public void OutboundMessageWithoutWBitIsJustSent()
    {
        var correlator = new TranscriptCorrelator();
        var record = correlator.RecordOutbound(Header(2, 41, false), 0x1, "S2F41", T0);

        Assert.AreEqual(RecordStatus.Sent, record.Status);
        Assert.AreEqual("已发送", record.StatusText);
    }

    [TestMethod]
    public void SecondaryMatchesRequestBySystemBytesAndRecordsElapsed()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordOutbound(Header(1, 1, true), 0xAA, "S1F1", T0);
        var reply = correlator.RecordInbound(Header(1, 2, false, "S1F2"), 0xAA, "S1F2", T0.AddMilliseconds(123));

        Assert.AreEqual(RecordStatus.SecondaryReceived, request.Status);
        Assert.AreEqual(123, request.ElapsedMilliseconds);
        Assert.AreEqual(RecordStatus.PairedSecondary, reply.Status);
        Assert.AreEqual(0xAA, reply.LinkedSystemBytes);
        Assert.HasCount(2, correlator.Records);
    }

    [TestMethod]
    public void SecondaryWithOtherSystemBytesNeverMatchesTheWaitingRequest()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordOutbound(Header(1, 1, true), 0xAA, "S1F1", T0);
        var orphan = correlator.RecordInbound(Header(1, 2, false), 0xBB, "S1F2", T0.AddSeconds(1));

        Assert.AreEqual(RecordStatus.AwaitingSecondary, request.Status);
        Assert.AreEqual(RecordStatus.OrphanSecondary, orphan.Status);
        Assert.AreEqual("无人等待的回复", orphan.StatusText);
    }

    [TestMethod]
    public void TimeoutKeepsTheRequestAndLateSecondaryIsMarked()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordOutbound(Header(1, 1, true), 0xCC, "S1F1", T0);
        correlator.MarkTimedOut(0xCC, T0.AddSeconds(45));

        Assert.AreEqual(RecordStatus.TimedOut, request.Status);
        Assert.AreEqual("T3 超时", request.StatusText);
        Assert.AreEqual(45000, request.ElapsedMilliseconds);

        var late = correlator.RecordInbound(Header(1, 2, false), 0xCC, "S1F2", T0.AddSeconds(50));

        Assert.AreEqual(RecordStatus.LateSecondary, late.Status);
        Assert.AreEqual("迟到回复", late.StatusText);
        Assert.AreEqual(RecordStatus.TimedOut, request.Status);
    }

    [TestMethod]
    public void MarkTimedOutIgnoresUnknownSystemBytes()
    {
        var correlator = new TranscriptCorrelator();
        correlator.RecordOutbound(Header(1, 1, true), 0xAA, "S1F1", T0);
        correlator.MarkTimedOut(0xBB, T0.AddSeconds(1));

        Assert.AreEqual(RecordStatus.AwaitingSecondary, correlator.Records[0].Status);
    }

    [TestMethod]
    public void InboundRequestWithWBitAwaitsLocalReply()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordInbound(Header(1, 1, true), 0x01, "S1F1", T0);

        Assert.AreEqual(SecsDirection.In, request.Direction);
        Assert.AreEqual(RecordStatus.AwaitingReply, request.Status);
        Assert.AreEqual("待本端回复", request.StatusText);
    }

    [TestMethod]
    public void InboundMessageWithoutWBitIsReceived()
    {
        var correlator = new TranscriptCorrelator();
        var record = correlator.RecordInbound(Header(6, 11, false), 0x02, "S6F11", T0);

        Assert.AreEqual(RecordStatus.Received, record.Status);
        Assert.AreEqual("已收到", record.StatusText);
    }

    [TestMethod]
    public void LocalReplyMarksTheInboundRequestAsAnswered()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordInbound(Header(1, 1, true), 0x03, "S1F1", T0);
        var reply = correlator.RecordOutbound(Header(1, 2, false, "S1F2"), 0x03, "S1F2", T0.AddMilliseconds(5));

        Assert.AreEqual(RecordStatus.Answered, request.Status);
        Assert.AreEqual("已自动回复", request.StatusText);
        Assert.AreEqual(RecordStatus.Sent, reply.Status);
    }

    [TestMethod]
    public void SkippingTheAutoReplyReplacesTheWaitingStatus()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordInbound(Header(1, 1, true), 0x21, "S1F1", T0);

        correlator.MarkAutoReplySkipped(0x21);

        Assert.AreEqual(RecordStatus.AutoReplySkipped, request.Status);
        Assert.AreEqual("未自动回复", request.StatusText);
    }

    [TestMethod]
    public void SkippingDoesNotUndoAReplyThatAlreadyWentOut()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordInbound(Header(1, 1, true), 0x22, "S1F1", T0);
        correlator.RecordOutbound(Header(1, 2, false), 0x22, "S1F2", T0.AddMilliseconds(3));

        correlator.MarkAutoReplySkipped(0x22);

        Assert.AreEqual(RecordStatus.Answered, request.Status);
    }

    [TestMethod]
    public void SkippingAMessageThatNeverExpectedAReplyChangesNothing()
    {
        var correlator = new TranscriptCorrelator();
        var received = correlator.RecordInbound(Header(2, 41, false), 0x23, "S2F41", T0);

        correlator.MarkAutoReplySkipped(0x23);

        Assert.AreEqual(RecordStatus.Received, received.Status);
    }

    [TestMethod]
    public void RecordAddedFiresForEveryMessage()
    {
        var correlator = new TranscriptCorrelator();
        var added = new List<CommunicationRecord>();
        correlator.RecordAdded += record => added.Add(record);

        correlator.RecordOutbound(Header(1, 1, true), 0x04, "S1F1", T0);
        correlator.RecordInbound(Header(1, 2, false), 0x04, "S1F2", T0);

        Assert.HasCount(2, added);
        Assert.AreEqual(0x04, added[1].SystemBytes);
        Assert.AreEqual("00000004", added[1].SystemBytesText);
        Assert.AreEqual("SystemBytes 00000004", added[1].SystemBytesTooltip);
    }

    [TestMethod]
    public void StatusChangesRaisePropertyChangedForTheBoundRow()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordOutbound(Header(1, 1, true), 0x05, "S1F1", T0);
        var changes = new List<string?>();
        request.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        correlator.RecordInbound(Header(1, 2, false), 0x05, "S1F2", T0.AddMilliseconds(10));

        CollectionAssert.Contains(changes, nameof(CommunicationRecord.Status));
        CollectionAssert.Contains(changes, nameof(CommunicationRecord.StatusText));
        CollectionAssert.Contains(changes, nameof(CommunicationRecord.StatusColumnText));
        CollectionAssert.Contains(changes, nameof(CommunicationRecord.ElapsedText));
    }

    /// <summary>
    /// 方向改箭头后，「已发送／已收到／配对回复」在列里是冗余的，留空；
    /// 有信息量的那几种照旧显示，留空的全词必须还能在行提示里查到。
    /// </summary>
    [TestMethod]
    public void OnlyInformativeStatusesOccupyTheColumnAndTheRestStayInTheRowTooltip()
    {
        var correlator = new TranscriptCorrelator();
        var sent = correlator.RecordOutbound(Header(2, 41, false), 0x30, "S2F41", T0);
        var received = correlator.RecordInbound(Header(6, 11, false), 0x31, "S6F11", T0);
        var request = correlator.RecordOutbound(Header(1, 1, true), 0x32, "S1F1", T0);
        var waiting = correlator.RecordInbound(Header(1, 1, true), 0x33, "S1F1", T0);
        var orphan = correlator.RecordInbound(Header(1, 2, false), 0x34, "S1F2", T0);

        Assert.AreEqual(string.Empty, sent.StatusColumnText);
        Assert.AreEqual(string.Empty, received.StatusColumnText);
        Assert.AreEqual("等待回复", request.StatusColumnText);
        Assert.AreEqual("待本端回复", waiting.StatusColumnText);
        Assert.AreEqual("无人等待的回复", orphan.StatusColumnText);

        correlator.RecordInbound(Header(1, 2, false), 0x32, "S1F2", T0.AddMilliseconds(8));

        Assert.AreEqual(string.Empty, request.StatusColumnText);
        Assert.AreEqual("收到回复", request.StatusText);
        StringAssert.Contains(request.RowTooltip, "收到回复");
        StringAssert.Contains(request.RowTooltip, "SystemBytes 00000032");
        Assert.AreEqual("→", sent.DirectionGlyph);
        Assert.AreEqual("←", received.DirectionGlyph);
    }

    /// <summary>
    /// 回复被协议层丢弃时，配对已经发生过、待等表里没这条了，所以改的是那条发出记录本身。
    /// 列里要看得见「回复被丢弃」，不能停在留空的「收到回复」。
    /// </summary>
    [TestMethod]
    public void DiscardedReplyOverwritesThePairedStatusOnTheOutboundRecord()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordOutbound(Header(1, 1, true), 0x40, "S1F1", T0);
        correlator.RecordInbound(Header(1, 2, false), 0x40, "S1F2", T0.AddMilliseconds(12));
        Assert.AreEqual(RecordStatus.SecondaryReceived, request.Status);

        correlator.MarkReplyDiscarded(0x40);

        Assert.AreEqual(RecordStatus.ReplyDiscarded, request.Status);
        Assert.AreEqual("回复被丢弃", request.StatusColumnText);
        StringAssert.Contains(request.RowTooltip, "回复被丢弃");

        // 别的记录不受影响，SystemBytes 对不上时什么都不改。
        var other = correlator.RecordOutbound(Header(1, 1, true), 0x41, "S1F1", T0);
        correlator.MarkReplyDiscarded(0x99);
        Assert.AreEqual(RecordStatus.AwaitingSecondary, other.Status);
    }

    [TestMethod]
    public void ClearPendingForgetsWaitingRequestsButKeepsTheHistory()
    {
        var correlator = new TranscriptCorrelator();
        correlator.RecordOutbound(Header(1, 1, true), 0x06, "S1F1", T0);
        correlator.RecordInbound(Header(1, 1, true), 0x07, "S1F1", T0);
        correlator.ClearPending();

        Assert.HasCount(2, correlator.Records);
        var orphan = correlator.RecordInbound(Header(1, 2, false), 0x06, "S1F2", T0.AddSeconds(1));

        Assert.AreEqual(RecordStatus.OrphanSecondary, orphan.Status);
    }

    [TestMethod]
    public void ClearRemovesEverything()
    {
        var correlator = new TranscriptCorrelator();
        correlator.RecordOutbound(Header(1, 1, true), 0x08, "S1F1", T0);
        correlator.Clear();

        Assert.IsEmpty(correlator.Records);
    }

    [TestMethod]
    public void DetailTextIsTimePlusTheSmlWithoutRepeatingTheListColumns()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordOutbound(Header(1, 1, true, "远程命令"), 0x09, "<S1F1W />", T0);
        correlator.RecordInbound(Header(1, 2, false), 0x09, "S1F2", T0.AddMilliseconds(45));

        var detail = request.DetailText;

        StringAssert.StartsWith(detail, $"时间     {request.TimeText}");
        StringAssert.EndsWith(detail, "<S1F1W />");
        // 方向、消息、SystemBytes、状态列表那一行都有，详情里不重复。
        StringAssert.DoesNotMatch(detail, new System.Text.RegularExpressions.Regex("方向|系统字节|状态"));
    }

    [TestMethod]
    public void DetailTextFoldsTheBodyWhenItOnlyLivesInTheLog()
    {
        var correlator = new TranscriptCorrelator();
        var record = correlator.RecordInbound(Header(6, 11, false), 0x0B, null, T0);
        record.SmlSequence = 7;
        record.SmlByteLength = 20 * 1024 * 1024;

        var detail = record.DetailText;

        StringAssert.Contains(detail, "sml.log");
        StringAssert.Contains(detail, "20.00 MB");
    }

    [TestMethod]
    public void MessageTextFallsBackToTheSignatureWithoutAName()
    {
        var correlator = new TranscriptCorrelator();
        var record = correlator.RecordInbound(Header(2, 41, false), 0x0A, "S2F41", T0);

        Assert.AreEqual("S2F41", record.MessageText);
        Assert.AreEqual("收到", record.DirectionText);
    }

    [TestMethod]
    public void InferredNameUpdatesTheRowWithoutChangingTheWireHeader()
    {
        var correlator = new TranscriptCorrelator();
        var record = correlator.RecordInbound(Header(2, 41, false), 0x0A, "S2F41", T0);
        var changes = new List<string?>();
        record.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        record.SetInferredName("RemoteCommand");

        Assert.AreEqual("S2F41 RemoteCommand", record.MessageText);
        Assert.AreEqual("RemoteCommand", record.DisplayName);
        Assert.IsNull(record.Header.Name);
        Assert.IsTrue(record.HasInferredName);
        StringAssert.Contains(record.RowTooltip, "名称按 SxFy 从本端消息库补全");
        CollectionAssert.Contains(changes, nameof(CommunicationRecord.DisplayName));
        CollectionAssert.Contains(changes, nameof(CommunicationRecord.MessageText));

        record.SetInferredName(null);

        Assert.AreEqual("S2F41", record.MessageText);
        Assert.IsFalse(record.HasInferredName);
    }

    [TestMethod]
    public void InferredNameNeverOverridesANameAlreadyOnTheWire()
    {
        var correlator = new TranscriptCorrelator();
        var record = correlator.RecordInbound(Header(1, 2, false, "WireName"), 0x0B, "S1F2", T0);

        record.SetInferredName("LocalName");

        Assert.AreEqual("WireName", record.DisplayName);
        Assert.IsFalse(record.HasInferredName);
        Assert.AreEqual("S1F2 WireName", record.MessageText);
    }

    /// <summary>断线时还挂着的记录要落到终态，不然界面上永远显示「等待回复」。</summary>
    [TestMethod]
    public void ClearPendingMarksTheStillWaitingRecordsAsLinkClosed()
    {
        var correlator = new TranscriptCorrelator();
        var outbound = correlator.RecordOutbound(Header(1, 1, true), 0x01, "<S1F1W />", T0);
        var inbound = correlator.RecordInbound(Header(2, 41, true), 0x02, "<S2F41W />", T0);
        Assert.AreEqual(RecordStatus.AwaitingSecondary, outbound.Status);
        Assert.AreEqual(RecordStatus.AwaitingReply, inbound.Status);

        correlator.ClearPending();

        Assert.AreEqual(RecordStatus.LinkClosed, outbound.Status);
        Assert.AreEqual("连接已断开", outbound.StatusText);
        Assert.AreEqual(RecordStatus.LinkClosed, inbound.Status);
    }

    /// <summary>同一条请求只认一次迟到回复，第二条要报成无人等待，配对表也不能一直攒着。</summary>
    [TestMethod]
    public void SecondLateSecondaryForTheSameRequestIsAnOrphan()
    {
        var correlator = new TranscriptCorrelator();
        var request = correlator.RecordOutbound(Header(1, 1, true), 0x05, "<S1F1W />", T0);
        correlator.MarkTimedOut(0x05, T0.AddSeconds(1));

        var first = correlator.RecordInbound(Header(1, 2, false), 0x05, "S1F2", T0.AddSeconds(2));
        var second = correlator.RecordInbound(Header(1, 2, false), 0x05, "S1F2", T0.AddSeconds(3));

        Assert.AreEqual(RecordStatus.LateSecondary, first.Status);
        Assert.AreEqual(RecordStatus.OrphanSecondary, second.Status);
        Assert.AreEqual(RecordStatus.TimedOut, request.Status);
    }

    /// <summary>上限是 5000 条；改 DefaultRecordCap 就会撞到这条。</summary>
    [TestMethod]
    public void DefaultCapIsFiveThousandRecords()
    {
        Assert.AreEqual(5000, new TranscriptCorrelator().RecordCap);
    }

    [TestMethod]
    public void CapDropsTheOldestRecordsAndCountsThem()
    {
        var correlator = new TranscriptCorrelator { RecordCap = 3 };
        for (var system = 0x10; system < 0x16; system++)
        {
            correlator.RecordInbound(Header(2, 41, false), system, "S2F41", T0.AddMilliseconds(system));
        }

        Assert.HasCount(3, correlator.Records);
        Assert.AreEqual(3, correlator.DiscardedRecords);
        Assert.AreEqual(0x13, correlator.Records[0].SystemBytes);
        Assert.AreEqual(0x15, correlator.Records[2].SystemBytes);
    }

    [TestMethod]
    public void CapSkipsOverARequestThatIsStillWaiting()
    {
        var correlator = new TranscriptCorrelator { RecordCap = 2 };
        correlator.RecordOutbound(Header(1, 1, true), 0xA1, "S1F1", T0);
        correlator.RecordInbound(Header(2, 41, false), 0xA2, "S2F41", T0);
        correlator.RecordInbound(Header(2, 41, false), 0xA3, "S2F41", T0);

        Assert.HasCount(2, correlator.Records);
        Assert.AreEqual(0xA1, correlator.Records[0].SystemBytes);
        Assert.AreEqual(0xA3, correlator.Records[1].SystemBytes);
        Assert.AreEqual(1, correlator.DiscardedRecords);
    }

    /// <summary>前面全挂着时宁可顶在上限之上，也不能把刚交给调用方那一条挤掉。</summary>
    [TestMethod]
    public void CapGrowsPastTheLimitInsteadOfDroppingTheNewestRecord()
    {
        var correlator = new TranscriptCorrelator { RecordCap = 1 };
        var first = correlator.RecordOutbound(Header(1, 1, true), 0xB1, "S1F1", T0);
        correlator.RecordOutbound(Header(1, 1, true), 0xB2, "S1F1", T0);
        var third = correlator.RecordOutbound(Header(1, 1, true), 0xB3, "S1F1", T0);

        Assert.HasCount(3, correlator.Records);
        Assert.AreEqual(0, correlator.DiscardedRecords);
        Assert.AreEqual(first, correlator.Records[0]);
        Assert.AreEqual(third, correlator.Records[2]);
    }

    [TestMethod]
    public void DroppedRecordComesOutOfRecordsAndFiresRecordRemoved()
    {
        var correlator = new TranscriptCorrelator { RecordCap = 1 };
        var droppedAt = new List<CommunicationRecord>();
        correlator.RecordRemoved += record => droppedAt.Add(record);

        var oldest = correlator.RecordInbound(Header(2, 41, false), 0xC1, "S2F41", T0);
        correlator.RecordInbound(Header(2, 41, false), 0xC2, "S2F41", T0);

        Assert.HasCount(1, droppedAt);
        Assert.AreEqual(oldest, droppedAt[0]);
        Assert.IsFalse(correlator.Records.Contains(oldest));
    }

    [TestMethod]
    public void ZeroCapMeansNoLimit()
    {
        var correlator = new TranscriptCorrelator { RecordCap = 0 };
        for (var system = 0; system < 50; system++)
        {
            correlator.RecordInbound(Header(2, 41, false), system, "S2F41", T0);
        }

        Assert.HasCount(50, correlator.Records);
        Assert.AreEqual(0, correlator.DiscardedRecords);
    }

    [TestMethod]
    public void ClearResetsTheDiscardCounter()
    {
        var correlator = new TranscriptCorrelator { RecordCap = 1 };
        correlator.RecordInbound(Header(2, 41, false), 0xD1, "S2F41", T0);
        correlator.RecordInbound(Header(2, 41, false), 0xD2, "S2F41", T0);
        Assert.AreEqual(1, correlator.DiscardedRecords);

        correlator.Clear();

        Assert.AreEqual(0, correlator.DiscardedRecords);
    }

    /// <summary>
    /// 大正文的记录靠 SmlSequence 去 sml.log 里找正文，所以这个位置必须在记录被看见之前就有了。
    /// 早先是先发出去再补挂，读得快的另一边拿到过一条点开没正文的记录。
    /// </summary>
    [TestMethod]
    public void RecordAddedCarriesTheLogLocationItWasGiven()
    {
        var correlator = new TranscriptCorrelator();
        var delivered = new List<CommunicationRecord>();
        correlator.RecordAdded += delivered.Add;

        correlator.RecordInbound(
            Header(6, 11, false), 0x11223344, null, T0, smlSequence: 7, smlByteLength: 33_000_000);
        correlator.RecordOutbound(
            Header(2, 41, false), 0x55, null, T0, smlSequence: 8, smlByteLength: 120);

        Assert.HasCount(2, delivered);
        Assert.AreEqual(7, delivered[0].SmlSequence);
        Assert.AreEqual(33_000_000, delivered[0].SmlByteLength);
        Assert.AreEqual(8, delivered[1].SmlSequence);
        Assert.AreEqual(120, delivered[1].SmlByteLength);
    }

    /// <summary>
    /// 对端回得快时，回复是在「发出」那条的 RecordAdded 通知还没走完时到的（本机两实例互测实测 1ms）。
    /// 配对表必须在那之前登记好，否则回复会落到「无人等待的回复」，请求还会一直挂着等。
    /// </summary>
    [TestMethod]
    public void SecondaryArrivingDuringTheRecordAddedNotificationStillPairs()
    {
        var correlator = new TranscriptCorrelator();
        CommunicationRecord? reply = null;
        correlator.RecordAdded += record =>
        {
            if (record.Direction == SecsDirection.Out)
            {
                reply = correlator.RecordInbound(
                    Header(1, 2, false), 0x77, "S1F2", T0.AddMilliseconds(1));
            }
        };

        var request = correlator.RecordOutbound(Header(1, 1, true), 0x77, "S1F1", T0);

        Assert.IsNotNull(reply);
        Assert.AreEqual(RecordStatus.PairedSecondary, reply!.Status);
        Assert.AreEqual(RecordStatus.SecondaryReceived, request.Status);
        Assert.AreEqual(1, request.ElapsedMilliseconds);
    }

    private static SecsHeader Header(int stream, int function, bool replyExpected, string? name = null) =>
        new(stream, function, replyExpected, name);
}
