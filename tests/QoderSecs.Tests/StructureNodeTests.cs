using System.Xml.Linq;
using QoderSecs.Core.Messages;

namespace QoderSecs.Tests;

[TestClass]
public sealed class StructureNodeTests
{
    private static StructureNode Node(string xml) => new(XElement.Parse(xml));

    [TestMethod]
    public void TryParse_RecognizesEditableTypesAndRejectsUnknown()
    {
        Assert.IsTrue(SecsItemTypes.TryParse("U4", out var u4));
        Assert.AreEqual(SecsItemType.U4, u4);
        Assert.IsTrue(SecsItemTypes.TryParse("Boolean", out _));
        Assert.IsFalse(SecsItemTypes.TryParse("J", out _));

        var unknown = Node("<J><Value>1</Value></J>");
        Assert.IsFalse(unknown.HasKnownType);
        Assert.IsFalse(unknown.IsEditable);
        StringAssert.Contains(unknown.ValidationError!, "未知元素类型");
    }

    [TestMethod]
    public void Children_ExcludeValueAndMaps()
    {
        var list = Node("""
            <L>
                <U4 Name="Id"><Value>1</Value><Maps Type="64"></Maps></U4>
                <A Name="Text"><Value>x</Value></A>
            </L>
            """);

        Assert.HasCount(2, list.Children);
        Assert.AreEqual("Id", list.Children[0].Name);
        Assert.IsEmpty(list.Children[0].Children);
        Assert.HasCount(1, list.Children[0].Values);
    }

    [TestMethod]
    public void Numeric_ValuesAreRangeChecked()
    {
        Assert.IsNull(Node("<I1><Value>127</Value></I1>").ValidationError);
        StringAssert.Contains(Node("<I1><Value>128</Value></I1>").ValidationError!, "I1");
        StringAssert.Contains(Node("<U1><Value>-1</Value></U1>").ValidationError!, "U1");
        Assert.IsNull(Node("<U4><Value>4294967295</Value></U4>").ValidationError);
        Assert.IsNull(Node("<F4><Value>1.5</Value></F4>").ValidationError);
        StringAssert.Contains(Node("<F4><Value>abc</Value></F4>").ValidationError!, "F4");
        StringAssert.Contains(Node("<U2><Value></Value></U2>").ValidationError!, "不能为空");
    }

    [TestMethod]
    public void Binary_RequiresHexPairs()
    {
        Assert.IsNull(Node("<B><Value>00FF</Value></B>").ValidationError);
        Assert.IsNull(Node("<B><Value></Value></B>").ValidationError);
        StringAssert.Contains(Node("<B><Value>0FF</Value></B>").ValidationError!, "十六进制");
        StringAssert.Contains(Node("<B><Value>ZZ</Value></B>").ValidationError!, "十六进制");
    }

    [TestMethod]
    public void Boolean_AcceptsTrueAndFalseOnly()
    {
        Assert.IsNull(Node("<Boolean><Value>True</Value></Boolean>").ValidationError);
        Assert.IsNull(Node("<Boolean><Value>false</Value></Boolean>").ValidationError);
        StringAssert.Contains(Node("<Boolean><Value>1</Value></Boolean>").ValidationError!, "Boolean");
    }

    [TestMethod]
    public void Array_IsKeptButNotEditable()
    {
        var array = Node("<U4><Value>1</Value><Value>2</Value></U4>");

        Assert.IsTrue(array.IsArray);
        Assert.IsFalse(array.IsEditable);
        StringAssert.Contains(array.ValidationError!, "数值数组");
    }

    [TestMethod]
    public void List_RejectsValueAndAsciiAcceptsAnything()
    {
        StringAssert.Contains(Node("<L><Value>1</Value></L>").ValidationError!, "L 不能带");
        Assert.IsNull(Node("<L></L>").ValidationError);
        Assert.IsNull(Node("<A><Value>line1\nline2\n</Value></A>").ValidationError);
        Assert.IsNull(Node("<A><Value></Value></A>").ValidationError);
    }

    [TestMethod]
    public void Fixture_StructureTreeIsNavigable()
    {
        var library = MessageLibrary.Load(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "sample-library.sxml")));
        var root = StructureNode.FromStructure(library.Messages[2].Structure)!;

        Assert.AreEqual(SecsItemType.List, root.ItemType);
        Assert.HasCount(5, root.Children);
        Assert.AreEqual(SecsItemType.A, root.Children[0].ItemType);
        Assert.AreEqual("PPID", root.Children[0].Name);
        Assert.AreEqual(SecsItemType.B, root.Children[2].ItemType);
        Assert.AreEqual(SecsItemType.Boolean, root.Children[3].ItemType);
        Assert.AreEqual(SecsItemType.U4, root.Children[4].ItemType);
        Assert.IsTrue(root.Children.All(child => child.ValidationError is null));
        Assert.IsNull(StructureNode.FromStructure(library.Messages[0].Structure));
    }
}
