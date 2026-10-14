using System.Xml.Linq;
using QoderSecs.Core.Messages;

namespace QoderSecs.Tests;

[TestClass]
public sealed class MessageLibraryTests
{
    private static string ReadFixture() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "sample-library.sxml"));

    [TestMethod]
    public void Load_ParsesMessagesInDocumentOrder()
    {
        var library = MessageLibrary.Load(ReadFixture());

        Assert.HasCount(3, library.Messages);

        var first = library.Messages[0];
        Assert.AreEqual("S1F1_AreYouThere", first.Name);
        Assert.AreEqual(1, first.Stream);
        Assert.AreEqual(1, first.Function);
        Assert.IsTrue(first.WBit);
        Assert.AreEqual("S1F2_OnlineData", first.AutoReply);
        Assert.IsNotNull(first.Structure);
        Assert.IsFalse(first.Structure!.HasElements);
        Assert.AreEqual("S1F1", first.Signature);

        var second = library.Messages[1];
        Assert.IsFalse(second.WBit);
        Assert.IsNull(second.AutoReply);
        Assert.IsNotNull(second.Structure);

        var third = library.Messages[2];
        Assert.AreEqual(7, third.Stream);
        Assert.AreEqual(25, third.Function);
    }

    [TestMethod]
    public void Export_ReturnsOriginalTextUnchanged()
    {
        var original = ReadFixture();
        var library = MessageLibrary.Load(original);

        // 根元素外换行和空元素写法�?X/> �?<X />）不属于 spec 承诺的保真范�?        Assert.AreEqual(Normalize(original), Normalize(library.Export()));
    }

    private static string Normalize(string xml) =>
        xml.Replace(" />", "/>").TrimEnd('\r', '\n');

    [TestMethod]
    public void RoundTrip_PreservesUnknownAttributesCommentsAndMaps()
    {
        var reloaded = MessageLibrary.Load(MessageLibrary.Load(ReadFixture()).Export());

        var body = reloaded.Messages[2].Structure!
            .Descendants("A")
            .Single(element => element.Attribute("Name")?.Value == "PPBODY");
        Assert.AreEqual("keep", body.Attribute("ExtraAttr")?.Value);
        Assert.AreEqual("[Section1]\nKey1=1\nKey2=two\n", body.Element("Value")!.Value);

        var maps = reloaded.Document.Descendants("Maps").ToList();
        Assert.HasCount(7, maps);
        Assert.IsTrue(maps.All(map => map.Attribute("Type") is not null));

        Assert.IsTrue(reloaded.Document.DescendantNodes().OfType<XComment>().Any());
        Assert.IsNotNull(reloaded.Document.Root!.Element("DataDictionary")!.Element("UnknownEntry"));
    }

    [TestMethod]
    public void Load_RejectsMessageWithoutFunction()
    {
        const string xml = """
            <SXML>
                <MessageDictionary>
                    <Message Name="Broken">
                        <Stream>1</Stream>
                    </Message>
                </MessageDictionary>
            </SXML>
            """;

        Assert.ThrowsExactly<FormatException>(() => MessageLibrary.Load(xml));
    }

    [TestMethod]
    public void Load_RejectsDocumentWithoutMessageDictionary()
    {
        Assert.ThrowsExactly<FormatException>(() => MessageLibrary.Load("<SXML></SXML>"));
    }

    [TestMethod]
    public void Clear_RemovesAllMessages()
    {
        var library = MessageLibrary.Load(ReadFixture());

        library.Clear();

        Assert.IsEmpty(library.Messages);
        Assert.IsNotNull(library.Document.Root!.Element("MessageDictionary"));
    }
}

