using System.Xml.Linq;
using QoderSecs.Core.Messages;

namespace QoderSecs.Tests;

[TestClass]
public sealed class StructureEditorTests
{
    private static MessageLibrary Sample() => MessageLibrary.Load(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "sample-library.sxml")));

    /// <summary>RecipeBody 那条消息的根 L，底下有 PPID、PPBODY、Mask、Flag、Count 五个子项。</summary>
    private static XElement Root(MessageLibrary library) =>
        StructureNode.FromStructure(library.Messages[2].Structure)!.Element;

    // ---------- 添加子项 ----------

    [TestMethod]
    public void AddChild_AppendsAnEmptyListToAList()
    {
        var root = Root(Sample());

        var added = StructureEditor.AddChild(root);

        Assert.IsNotNull(added);
        Assert.AreEqual("L", added!.Name.LocalName);
        Assert.IsEmpty(added.Elements());
        Assert.HasCount(6, root.Elements());
        Assert.AreSame(added, root.Elements().Last());
    }

    [TestMethod]
    public void AddChild_RefusesAnythingThatIsNotAList()
    {
        var root = Root(Sample());
        var count = root.Elements().ElementAt(4);
        Assert.AreEqual("U4", count.Name.LocalName);

        Assert.IsNull(StructureEditor.AddChild(count));
        Assert.IsNull(StructureEditor.AddChild(count.Element("Value")!));
        Assert.IsNull(StructureEditor.AddChild(count.Element("Maps")!));
        Assert.HasCount(5, root.Elements());
    }

    [TestMethod]
    public void AddChild_OnAnEmptyStructureCreatesTheRootItem()
    {
        var structure = Sample().Messages[0].Structure!;
        Assert.IsNull(StructureNode.FromStructure(structure));

        var added = StructureEditor.AddChild(structure);

        Assert.IsNotNull(added);
        Assert.AreSame(added, StructureNode.FromStructure(structure)!.Element);
    }

    [TestMethod]
    public void AddChild_RefusesASecondRootItem()
    {
        var structure = Sample().Messages[1].Structure!;
        Assert.IsNotNull(StructureNode.FromStructure(structure));

        Assert.IsNull(StructureEditor.AddChild(structure));
        Assert.HasCount(1, structure.Elements());
    }

    // ---------- 添加同级 ----------

    [TestMethod]
    public void AddSibling_InsertsRightAfterTheSelectedElement()
    {
        var root = Root(Sample());
        var ppid = root.Elements().First();
        Assert.AreEqual("PPID", ppid.Attribute("Name")!.Value);

        var added = StructureEditor.AddSibling(ppid);

        Assert.IsNotNull(added);
        Assert.AreSame(added, ppid.ElementsAfterSelf().First());
        Assert.HasCount(6, root.Elements());
    }

    [TestMethod]
    public void AddSibling_RefusesTheRootItem()
    {
        var library = Sample();

        Assert.IsNull(StructureEditor.AddSibling(Root(library)));
        Assert.HasCount(1, library.Messages[2].Structure!.Elements());
    }

    // ---------- 删除 ----------

    [TestMethod]
    public void Delete_RemovesTheElementAndItsWholeSubtree()
    {
        var root = Root(Sample());
        var mask = root.Elements().ElementAt(2);
        Assert.AreEqual("Mask", mask.Attribute("Name")!.Value);

        Assert.IsTrue(StructureEditor.Delete(mask));

        Assert.IsNull(mask.Parent);
        Assert.HasCount(4, root.Elements());
        Assert.IsFalse(root.Elements().Any(element => (string?)element.Attribute("Name") == "Mask"));
    }

    [TestMethod]
    public void Delete_OnTheRootItemEmptiesTheStructure()
    {
        var library = Sample();
        var root = Root(library);

        Assert.IsTrue(StructureEditor.Delete(root));

        Assert.IsNull(StructureNode.FromStructure(library.Messages[2].Structure));
        Assert.IsFalse(StructureEditor.Delete(root), "已经脱离树的节点不该再删一次");
    }

    // ---------- 改动落到导出 ----------

    [TestMethod]
    public void Mutations_ReachExportAndLeaveTheRestOfTheLibraryUntouched()
    {
        var library = Sample();
        var before = library.Export();

        StructureEditor.AddChild(Root(library));
        StructureEditor.Delete(library.Messages[1].Structure!.Elements().First());

        var after = library.Export();
        Assert.AreNotEqual(before, after);

        var reloaded = MessageLibrary.Load(after);
        Assert.HasCount(3, reloaded.Messages);
        Assert.AreEqual("S1F1_AreYouThere", reloaded.Messages[0].Name);
        Assert.IsNull(StructureNode.FromStructure(reloaded.Messages[0].Structure));
        Assert.IsNull(StructureNode.FromStructure(reloaded.Messages[1].Structure), "删掉根 L 之后结构就该是空的");
        Assert.HasCount(6, StructureNode.FromStructure(reloaded.Messages[2].Structure)!.Children);

        // 未知元素、注释和多行 Value 都得原样留着
        Assert.AreEqual("keep me", reloaded.Document.Root!.Element("DataDictionary")!.Element("UnknownEntry")!.Value);
        Assert.AreEqual("7", reloaded.Document.Root!.Element("DataDictionary")!.Element("UnknownEntry")!.Attribute("Code")!.Value);
        StringAssert.Contains(after, "注释必须原样保留");
        StringAssert.Contains(after, "ExtraAttr=\"keep\"");
        Assert.AreEqual("[Section1]\nKey1=1\nKey2=two\n", reloaded.Messages[2].Structure!
            .Descendants("A").First(element => (string?)element.Attribute("Name") == "PPBODY")
            .Element("Value")!.Value.Replace("\r\n", "\n"));
    }

    // ---------- 新消息 ----------

    [TestMethod]
    public void NewMessage_AppendsAndReturnsTheNewEntry()
    {
        var library = Sample();

        var entry = library.NewMessage(10, 3, "S10F3");

        Assert.HasCount(4, library.Messages);
        Assert.AreEqual(3, entry.Index);
        Assert.AreSame(entry, library.Messages[^1]);
        Assert.AreEqual(10, entry.Stream);
        Assert.AreEqual(3, entry.Function);
        Assert.AreEqual("S10F3", entry.Name);
        Assert.AreEqual("S10F3", entry.Signature);
        Assert.IsFalse(entry.WBit);
        Assert.IsNull(entry.AutoReply);
        Assert.IsNull(StructureNode.FromStructure(entry.Structure));
    }

    [TestMethod]
    public void NewMessage_SortsIntoTheQueryAndCanBeFilledIn()
    {
        var library = Sample();
        var entry = library.NewMessage(2, 41, "S2F41_HostCommandSend");

        Assert.AreEqual("S2F41_HostCommandSend", library.Query("2 41").Single().Name);
        Assert.AreEqual("S2F41_HostCommandSend", library.Query("S2F41").Single().Name);
        Assert.AreEqual(2, library.Query(null)[2].Stream, "排序后应该落在 S1F2 和 S7F25 之间");

        // 空结构 → 根 L → 子 L，然后能预览成 SML
        Assert.IsNotNull(StructureEditor.AddChild(entry.Structure!));
        Assert.IsNotNull(StructureEditor.AddChild(StructureNode.FromStructure(entry.Structure)!.Element));
        Assert.IsTrue(SmlConverter.TryToSml(library.Messages[entry.Index], out var sml, out var error), error);
        StringAssert.StartsWith(sml, "'S2F41'");
        StringAssert.Contains(sml, "<L [1] ");
    }

    [TestMethod]
    public void NewMessage_WorksOnAnEmptyLibrary()
    {
        var library = MessageLibrary.Empty;
        Assert.IsEmpty(library.Messages);

        var entry = library.NewMessage(1, 1, "S1F1");

        Assert.HasCount(1, library.Messages);
        Assert.AreEqual("S1F1", entry.Name);
        StringAssert.Contains(library.Export(), "<Message Name=\"S1F1\">");
    }

    [TestMethod]
    public void NewMessage_KeepsTheExportLayoutReadable()
    {
        var library = Sample();
        library.NewMessage(10, 3, "S10F3");

        var exported = library.Export();
        var closing = exported.Split('\n').First(line => line.Contains("</MessageDictionary>"));
        Assert.AreEqual("</MessageDictionary>", closing.Trim(), "新消息不该和结尾标签挤在一行");
        StringAssert.Contains(exported, "\n        <Message Name=\"S10F3\">");
    }

    [TestMethod]
    public void NewMessage_RejectsStreamAndFunctionOutOfRange()
    {
        var library = Sample();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => library.NewMessage(0, 1, "x"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => library.NewMessage(256, 1, "x"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => library.NewMessage(1, 300, "x"));
        Assert.HasCount(3, library.Messages);
    }
}
