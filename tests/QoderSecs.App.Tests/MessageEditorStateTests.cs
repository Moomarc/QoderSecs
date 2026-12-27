using System.Xml.Linq;
using QoderSecs.App.ViewModels;
using QoderSecs.Core.Messages;

namespace QoderSecs.App.Tests;

[TestClass]
public sealed class MessageEditorStateTests
{
    [TestMethod]
    public void Load_PopulatesFieldsWithoutCommitting()
    {
        var commits = new CommitCounter();
        var state = new MessageEditorState(
            commits.Name,
            commits.Description,
            commits.Header,
            commits.AutoReply);
        var entry = Entry();
        var candidates = new[]
        {
            AutoReplyOptions.None,
            new AutoReplyOption("Target", "S2F3 · Target", IsReplyMatch: true)
        };

        state.Load(entry, candidates);

        Assert.AreEqual("M", state.MessageName);
        Assert.AreEqual("Description", state.MessageDescription);
        Assert.AreEqual("2", state.StreamText);
        Assert.AreEqual("2", state.FunctionText);
        Assert.IsTrue(state.MessageWBit);
        Assert.AreSame(candidates, state.AutoReplyCandidates);
        Assert.AreSame(candidates[1], state.MessageAutoReply);
        Assert.AreEqual(0, commits.Total);
    }

    [TestMethod]
    public void UserEdits_RouteToTheOriginalCommitActions()
    {
        var commits = new CommitCounter();
        var state = new MessageEditorState(
            commits.Name,
            commits.Description,
            commits.Header,
            commits.AutoReply);
        state.Load(null, [AutoReplyOptions.None]);

        state.MessageName = "Renamed";
        state.MessageDescription = "Note";
        state.StreamText = "6";
        state.FunctionText = "11";
        state.MessageWBit = true;
        state.MessageAutoReply = null!;
        Assert.AreEqual(5, commits.Total);
        Assert.AreSame(AutoReplyOptions.None, state.MessageAutoReply);

        var target = new AutoReplyOption("Target", "S6F12 · Target");
        state.MessageAutoReply = target;
        Assert.AreEqual(6, commits.Total);
        Assert.AreEqual(1, commits.NameCount);
        Assert.AreEqual(1, commits.DescriptionCount);
        Assert.AreEqual(3, commits.HeaderCount);
        Assert.AreEqual(1, commits.AutoReplyCount);
    }

    private static MessageEntry Entry()
    {
        var structure = new XElement("Structure", new XElement("A", new XElement("Value", "x")));
        var message = new XElement(
            "Message",
            new XAttribute("Name", "M"),
            new XElement("Stream", 2),
            new XElement("Function", 2),
            new XElement("Description", "Description"),
            structure);
        _ = new XElement("SXML", new XElement("MessageDictionary", message));
        return new MessageEntry(message, "M", "Description", 2, 2, true, "Target", structure, 0);
    }

    private sealed class CommitCounter
    {
        public int NameCount { get; private set; }

        public int DescriptionCount { get; private set; }

        public int HeaderCount { get; private set; }

        public int AutoReplyCount { get; private set; }

        public int Total => NameCount + DescriptionCount + HeaderCount + AutoReplyCount;

        public void Name() => NameCount++;

        public void Description() => DescriptionCount++;

        public void Header() => HeaderCount++;

        public void AutoReply() => AutoReplyCount++;
    }
}
