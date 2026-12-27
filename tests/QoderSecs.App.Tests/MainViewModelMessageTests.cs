using System.IO;
using System.Xml.Linq;
using QoderSecs.App.ViewModels;
using QoderSecs.Core.Profiles;

namespace QoderSecs.App.Tests;

[TestClass]
public sealed class MainViewModelMessageTests
{
    [TestMethod]
    public async Task ImportEditAndSearch_UpdateSnapshotsAndKeepSelection()
    {
        using var owner = CreateOwner();
        var path = CreateLibraryFile();
        try
        {
            await owner.ImportDroppedFileAsync(path, droppedCount: 1);
            owner.SelectedMessage = owner.Messages.Single();

            owner.MessageName = "Renamed";
            owner.MessageDescription = "  Note  ";
            owner.SearchText = "Renamed";

            Assert.AreEqual("Renamed", owner.SelectedMessage?.Name);
            Assert.AreEqual("Note", owner.SelectedMessage?.Description);
            Assert.AreEqual("Renamed", owner.MessageName);
            Assert.AreEqual("Note", owner.MessageDescription);
            Assert.AreEqual(owner.SelectedMessage, owner.Messages.Single());
            Assert.AreEqual("消息库 1", owner.LibraryHeader);
            Assert.IsFalse(owner.StatusIsError);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task HeaderEdit_InvalidThenValid_RevertsThenCommits()
    {
        using var owner = CreateOwner();
        var path = CreateLibraryFile();
        try
        {
            await owner.ImportDroppedFileAsync(path, droppedCount: 1);
            owner.SelectedMessage = owner.Messages.Single();

            owner.StreamText = "0";
            Assert.AreEqual("1", owner.StreamText);
            Assert.IsTrue(owner.StatusIsError);

            owner.StreamText = "6";
            owner.FunctionText = "11";
            owner.MessageWBit = true;

            Assert.AreEqual("S6F11", owner.SelectedMessage?.Signature);
            Assert.IsTrue(owner.SelectedMessage?.WBit);
            Assert.AreEqual("6", owner.StreamText);
            Assert.AreEqual("11", owner.FunctionText);
            Assert.IsFalse(owner.StatusIsError);
            StringAssert.Contains(owner.SmlPreviewText, "S6F11");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void NewAndDuplicateCommands_CreateDistinctNamesAndSelectCopy()
    {
        using var owner = CreateOwner();

        owner.NewMessageCommand.Execute(null);
        Assert.AreEqual("NewMessage", owner.SelectedMessage?.Name);
        var original = owner.SelectedMessage;

        owner.DuplicateMessageCommand.Execute(null);

        Assert.HasCount(2, owner.Messages);
        Assert.AreEqual("NewMessage Copy", owner.SelectedMessage?.Name);
        Assert.AreNotSame(original, owner.SelectedMessage);
        Assert.IsFalse(owner.StatusIsError);
    }

    private static MainViewModel CreateOwner() =>
        new(new ConnectionSettingsStore(Path.Combine(AppContext.BaseDirectory, "unused-editor-settings.json")));

    private static string CreateLibraryFile()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"editor-{Guid.NewGuid():N}.sxml");
        var structure = new XElement("Structure", new XElement("A", new XElement("Value", "x")));
        var message = new XElement(
            "Message",
            new XAttribute("Name", "M"),
            new XAttribute("Description", string.Empty),
            new XElement("Stream", 1),
            new XElement("Function", 1),
            structure);
        new XElement("SXML", new XElement("MessageDictionary", message)).Save(path);
        return path;
    }
}
