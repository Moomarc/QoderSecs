using QoderSecs.Core.Messages;

namespace QoderSecs.Tests;

[TestClass]
public sealed class MessageLibraryQueryTests
{
    private const string UnsortedXml = """
        <SXML>
            <MessageDictionary>
                <Message Name="Third"><Stream>7</Stream><Function>25</Function><Structure/></Message>
                <Message Name="First"><Stream>1</Stream><Function>13</Function><Structure/></Message>
                <Message Name="SecondA"><Stream>2</Stream><Function>41</Function><Structure/></Message>
                <Message Name="SecondB"><Stream>2</Stream><Function>41</Function><Structure/></Message>
            </MessageDictionary>
        </SXML>
        """;

    private static MessageLibrary Unsorted() => MessageLibrary.Load(UnsortedXml);

    private static MessageLibrary Sample() => MessageLibrary.Load(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "sample-library.sxml")));

    private static string[] Names(IReadOnlyList<MessageEntry> entries) => [.. entries.Select(entry => entry.Name)];

    [TestMethod]
    public void Query_SortsByStreamThenFunctionAndKeepsDocumentOrderOnTies()
    {
        var result = Unsorted().Query(null);

        CollectionAssert.AreEqual(new[] { "First", "SecondA", "SecondB", "Third" }, Names(result));
    }

    [TestMethod]
    public void Query_BlankSearchReturnsEverything()
    {
        var library = Unsorted();

        Assert.HasCount(4, library.Query(null));
        Assert.HasCount(4, library.Query(string.Empty));
        Assert.HasCount(4, library.Query("   "));
    }

    [TestMethod]
    public void Query_AcceptsEverySignatureSpelling()
    {
        var library = Unsorted();

        foreach (var spelling in new[] { "S2F41", "s2f41", "2,41", "2 41", "S2F41 ", " 2f41 " })
        {
            CollectionAssert.AreEqual(new[] { "SecondA", "SecondB" }, Names(library.Query(spelling)), spelling);
        }
    }

    [TestMethod]
    public void Query_MatchesSignatureWithoutLetterPrefix()
    {
        CollectionAssert.AreEqual(new[] { "First" }, Names(Unsorted().Query("1 13")));
    }

    [TestMethod]
    public void Query_SearchesNameIgnoringCase()
    {
        var library = Sample();

        CollectionAssert.AreEqual(new[] { "RecipeBody" }, Names(library.Query("recipe")));
        CollectionAssert.AreEqual(new[] { "S1F2_OnlineData" }, Names(library.Query("ONLINEDATA")));
    }

    [TestMethod]
    public void Query_ReturnsEmptyWhenNothingMatches()
    {
        var library = Sample();

        Assert.IsEmpty(library.Query("S9F9"));
        Assert.IsEmpty(library.Query("不存在的名字"));
        Assert.IsEmpty(library.Query("S300F1"));
    }

    [TestMethod]
    public void FindName_UsesFirstNonEmptyNameForTheSignature()
    {
        var library = MessageLibrary.Load("""
            <SXML>
                <MessageDictionary>
                    <Message Name=""><Stream>2</Stream><Function>41</Function><Structure/></Message>
                    <Message Name="First"><Stream>2</Stream><Function>41</Function><Structure/></Message>
                    <Message Name="Second"><Stream>2</Stream><Function>41</Function><Structure/></Message>
                </MessageDictionary>
            </SXML>
            """);

        Assert.AreEqual("First", library.FindName(2, 41));
        Assert.IsNull(library.FindName(2, 42));
    }

    [TestMethod]
    public void Query_OnClearedLibraryReturnsNothing()
    {
        var library = Sample();

        library.Clear();

        Assert.IsEmpty(library.Query(null));
        Assert.IsEmpty(library.Query("S1F1"));
    }

    [TestMethod]
    public void ColorSlots_AlternateWithinEachFunctionParity()
    {
        var library = MessageLibrary.Load("""
            <SXML>
                <MessageDictionary>
                    <Message Name="S1F3"><Stream>1</Stream><Function>3</Function><Structure/></Message>
                    <Message Name="S1F1"><Stream>1</Stream><Function>1</Function><Structure/></Message>
                    <Message Name="S1F2"><Stream>1</Stream><Function>2</Function><Structure/></Message>
                    <Message Name="S1F4"><Stream>1</Stream><Function>4</Function><Structure/></Message>
                    <Message Name="S1F5"><Stream>1</Stream><Function>5</Function><Structure/></Message>
                    <Message Name="S2F41A"><Stream>2</Stream><Function>41</Function><Structure/></Message>
                    <Message Name="S2F41B"><Stream>2</Stream><Function>41</Function><Structure/></Message>
                    <Message Name="S2F42"><Stream>2</Stream><Function>42</Function><Structure/></Message>
                </MessageDictionary>
            </SXML>
            """);

        var slots = library.Messages.ToDictionary(entry => entry.Name, entry => entry.ColorSlot);

        // 奇数 F 按 SxFy 排序：S1F1 -> 0, S1F3 -> 1, S1F5 -> 0, S2F41 -> 1（两条同 SxFy 同槽）。
        Assert.AreEqual(0, slots["S1F1"]);
        Assert.AreEqual(1, slots["S1F3"]);
        Assert.AreEqual(0, slots["S1F5"]);
        Assert.AreEqual(1, slots["S2F41A"]);
        Assert.AreEqual(1, slots["S2F41B"]);

        // 偶数 F：S1F2 -> 0, S1F4 -> 1, S2F42 -> 0。
        Assert.AreEqual(0, slots["S1F2"]);
        Assert.AreEqual(1, slots["S1F4"]);
        Assert.AreEqual(0, slots["S2F42"]);

        // 搜索过滤只裁列表，不改条目上的槽位。
        Assert.AreEqual(1, library.Query("S2F41")[0].ColorSlot);
    }
}
