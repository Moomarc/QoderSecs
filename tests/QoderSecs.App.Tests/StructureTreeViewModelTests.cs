using System.IO;
using System.Xml.Linq;
using QoderSecs.App.ViewModels;
using QoderSecs.Core.Messages;
using QoderSecs.Core.Profiles;

namespace QoderSecs.App.Tests;

[TestClass]
public sealed class StructureTreeViewModelTests
{
    private static MainViewModel CreateOwner() =>
        new(new ConnectionSettingsStore(Path.Combine(AppContext.BaseDirectory, "unused-test-settings.json")));

    private static MessageEntry Entry(XElement structure)
    {
        var message = new XElement(
            "Message",
            new XAttribute("Name", "M"),
            new XElement("Stream", 1),
            new XElement("Function", 1),
            structure);
        _ = new XElement("SXML", new XElement("MessageDictionary", message));
        return new MessageEntry(message, "M", string.Empty, 1, 1, false, null, structure, 0);
    }

    private static XElement Structure(string xml) => XElement.Parse($"<Structure>{xml}</Structure>");

    private static XElement WideStructure()
    {
        var root = new XElement("L");
        for (var branch = 0; branch < 2; branch++)
        {
            var child = new XElement("L");
            for (var index = 0; index < 140; index++)
            {
                child.Add(new XElement("U4", new XElement("Value", index)));
            }

            root.Add(child);
        }

        return new XElement("Structure", root);
    }

    private static XElement DeepStructureWithSibling(out XElement target)
    {
        var root = new XElement("L");
        var branch = new XElement("L");
        root.Add(branch);
        for (var index = 0; index < 280; index++)
        {
            var next = new XElement("L");
            branch.Add(next);
            branch = next;
        }

        target = new XElement("A", new XElement("Value", "target"));
        branch.Add(target);

        var sibling = new XElement("L");
        for (var index = 0; index < 20; index++)
        {
            sibling.Add(new XElement("U4", new XElement("Value", index)));
        }

        root.Add(sibling);
        return new XElement("Structure", root);
    }

    [TestMethod]
    public void LargeTree_CreatesOnlyRootAndFirstLevelUntilExpanded()
    {
        using var owner = CreateOwner();
        owner.SelectedMessage = Entry(WideStructure());

        var root = owner.StructureRootItems.Single();
        Assert.AreEqual(3, root.MaterializedNodeCount);
        Assert.HasCount(2, root.Children);
        Assert.IsFalse(root.Children[0].IsExpanded);
        Assert.IsFalse(root.Children[1].IsExpanded);

        root.Children[0].IsExpanded = true;

        Assert.AreEqual(143, root.MaterializedNodeCount);
        Assert.AreEqual(1, root.Children[1].MaterializedNodeCount);
    }

    [TestMethod]
    public void FindNode_MaterializesOnlyTheXmlAncestorPath()
    {
        using var owner = CreateOwner();
        var structure = DeepStructureWithSibling(out _);
        owner.SelectedMessage = Entry(structure);
        var target = owner.SelectedMessage!.Structure!.Descendants("A").Single(element => element.Value == "target");
        var root = owner.StructureRootItems.Single();
        var sibling = root.Children[1];

        var found = owner.FindNode(target);

        Assert.IsNotNull(found);
        Assert.AreSame(target, found.Element);
        Assert.AreSame(found, owner.FindNode(target));
        Assert.AreEqual("target", found.EditValue);
        Assert.IsFalse(sibling.IsExpanded);
        Assert.AreEqual(1, sibling.MaterializedNodeCount);

        // 第二次从非根的已物化兄弟节点继续展开，覆盖最近祖先而非整棵根路径。
        var siblingTarget = sibling.Element.Descendants("U4").First();
        var siblingFound = owner.FindNode(siblingTarget);
        Assert.IsNotNull(siblingFound);
        Assert.AreSame(siblingTarget, siblingFound.Element);
        Assert.IsTrue(sibling.IsExpanded);
    }

    [TestMethod]
    public void FindNode_DoesNotMatchAnEquivalentElementFromAnotherTree()
    {
        using var owner = CreateOwner();
        owner.SelectedMessage = Entry(Structure("<L><A><Value>target</Value></A></L>"));
        var equivalent = Structure("<L><A><Value>target</Value></A></L>").Element("L")!.Element("A")!;

        Assert.IsNull(owner.FindNode(equivalent));
    }

    [TestMethod]
    public void RefreshSnapshot_KeepsMaterializedRowsAndExpansionState()
    {
        using var owner = CreateOwner();
        owner.SelectedMessage = Entry(Structure("<L><L><A><Value>x</Value></A></L><U4><Value>1</Value></U4></L>"));
        var root = owner.StructureRootItems.Single();
        var child = root.Children[0];
        var grandchild = child.Children[0];
        var childSnapshot = root.Node.Children[0];
        var grandchildSnapshot = child.Node.Children[0];
        child.IsExpanded = false;

        root.EditName = "Renamed";

        Assert.AreEqual("Renamed", root.DisplayName);
        Assert.AreSame(childSnapshot, root.Node.Children[0]);
        Assert.AreSame(grandchildSnapshot, child.Node.Children[0]);
        Assert.AreSame(child, root.Children[0]);
        Assert.AreSame(grandchild, child.Children[0]);
        Assert.IsFalse(child.IsExpanded);
    }

    [TestMethod]
    public void EditValue_InvalidThenValidUpdatesValidationWithoutReplacingTheRow()
    {
        using var owner = CreateOwner();
        owner.SelectedMessage = Entry(Structure("<U4><Value>1</Value></U4>"));
        var row = owner.StructureRootItems.Single();

        row.EditValue = "abc";
        Assert.IsTrue(row.IsInvalid);
        Assert.AreEqual("abc", row.EditValue);

        row.EditValue = "42";
        Assert.IsFalse(row.IsInvalid);
        Assert.AreEqual("42", row.EditValue);
        Assert.AreSame(row, owner.StructureRootItems.Single());
    }
}
