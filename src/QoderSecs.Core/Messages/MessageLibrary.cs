using System.Xml.Linq;

namespace QoderSecs.Core.Messages;

public sealed class MessageLibrary
{
    private XDocument _document;

    private MessageLibrary(XDocument document)
    {
        _document = document;
        Messages = ParseMessages(document);
    }

    public IReadOnlyList<MessageEntry> Messages { get; private set; }

    public XDocument Document => _document;

    public static MessageLibrary Empty => new(CreateEmptyDocument());

    public static MessageLibrary Load(string xml)
    {
        return new(XDocument.Parse(xml, LoadOptions.PreserveWhitespace));
    }

    public string Export() => _document.ToString(SaveOptions.DisableFormatting);

    public void Clear()
    {
        _document = CreateEmptyDocument();
        Messages = ParseMessages(_document);
    }

    private static XDocument CreateEmptyDocument() => new(
        new XElement("SXML",
            new XElement("DataDictionary"),
            new XElement("MessageDictionary")));

    private static IReadOnlyList<MessageEntry> ParseMessages(XDocument document)
    {
        var root = document.Root;
        if (root is null || root.Name.LocalName != "SXML")
        {
            throw new FormatException("根元素必须是 <SXML>。");
        }

        var dictionary = root.Element("MessageDictionary");
        if (dictionary is null)
        {
            throw new FormatException("缺少 <MessageDictionary>。");
        }

        var entries = new List<MessageEntry>();
        foreach (var message in dictionary.Elements("Message"))
        {
            entries.Add(ParseMessage(message));
        }

        return entries;
    }

    private static MessageEntry ParseMessage(XElement message)
    {
        var name = message.Attribute("Name")?.Value ?? string.Empty;
        return new MessageEntry(
            message,
            name,
            ReadInt(message, "Stream", name),
            ReadInt(message, "Function", name),
            message.Element("WBit")?.Value.Trim() == "1",
            message.Element("AutoReply")?.Value,
            message.Element("Structure"));
    }

    private static int ReadInt(XElement message, string tag, string name)
    {
        var raw = message.Element(tag)?.Value.Trim();
        if (raw is not null && int.TryParse(raw, out var value))
        {
            return value;
        }

        throw new FormatException($"消息「{name}」缺少有效的 <{tag}>。");
    }
}
