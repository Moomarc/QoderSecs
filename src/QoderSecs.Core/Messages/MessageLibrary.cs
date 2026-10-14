using System.Globalization;
using System.Text.RegularExpressions;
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

    public IReadOnlyList<MessageEntry> Query(string? search)
    {
        var sorted = Messages
            .OrderBy(entry => entry.Stream)
            .ThenBy(entry => entry.Function)
            .ThenBy(entry => entry.Index)
            .ToList();

        var query = search?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            return sorted;
        }

        if (TryParseSignature(query, out var stream, out var function))
        {
            return sorted
                .Where(entry => entry.Stream == stream && entry.Function == function)
                .ToList();
        }

        return sorted
            .Where(entry => entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static readonly Regex SignaturePattern = new(
        @"^S?\s*(?<stream>\d{1,3})\s*(?:F|,|\s)\s*(?<function>\d{1,3})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool TryParseSignature(string query, out int stream, out int function)
    {
        stream = 0;
        function = 0;
        var match = SignaturePattern.Match(query);
        if (!match.Success)
        {
            return false;
        }

        return int.TryParse(match.Groups["stream"].Value, out stream)
            && int.TryParse(match.Groups["function"].Value, out function)
            && stream is >= 1 and <= 255
            && function is >= 1 and <= 255;
    }

    public void Clear()
    {
        _document = CreateEmptyDocument();
        Messages = ParseMessages(_document);
    }

    /// <summary>
    /// 在 MessageDictionary 末尾新建一条空消息（没有 WBit，Structure 是空的），返回它在 Messages 里的条目。
    /// 显示顺序由 Query 按 SxFy 排，XML 里的位置不影响。
    /// </summary>
    public MessageEntry NewMessage(int stream, int function, string name)
    {
        if (stream is < 1 or > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(stream), stream, "Stream 必须在 1 到 255 之间。");
        }

        if (function is < 1 or > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(function), function, "Function 必须在 1 到 255 之间。");
        }

        var message = new XElement("Message",
            new XAttribute("Name", name),
            new XElement("Stream", stream.ToString(CultureInfo.InvariantCulture)),
            new XElement("Function", function.ToString(CultureInfo.InvariantCulture)),
            new XElement("Structure"));

        var dictionary = _document.Root!.Element("MessageDictionary")!;
        var last = dictionary.Elements("Message").LastOrDefault();
        if (last?.PreviousNode is XText separator && dictionary.LastNode is XText tail)
        {
            // 沿用文件里已有的换行缩进，否则新消息会和 </MessageDictionary> 挤成一行，
            // 同事拿文本工具比对 SXML 时会看到结尾整片不同。
            tail.AddBeforeSelf(new XText(separator.Value), message);
        }
        else
        {
            dictionary.Add(message);
        }

        Messages = ParseMessages(_document);
        return Messages[^1];
    }

    /// <summary>
    /// 用粘贴进来的 SML 覆盖一条消息的头和结构，其余内容（Name、Description、AutoReply、未知子元素）原样保留。
    /// </summary>
    public MessageEntry ApplySml(MessageEntry entry, ParsedSml parsed)
    {
        var message = entry.Element;
        message.Element("Stream")!.Value = parsed.Stream.ToString(CultureInfo.InvariantCulture);
        var function = message.Element("Function")!;
        function.Value = parsed.Function.ToString(CultureInfo.InvariantCulture);

        var wBit = message.Element("WBit");
        if (parsed.ReplyExpected)
        {
            if (wBit is null)
            {
                function.AddAfterSelf(new XElement("WBit", "1"));
            }
            else
            {
                wBit.Value = "1";
            }
        }
        else
        {
            wBit?.Remove();
        }

        var structure = message.Element("Structure");
        if (structure is null)
        {
            structure = new XElement("Structure");
            message.Add(structure);
        }

        structure.RemoveNodes();
        structure.Add(parsed.Structure.Nodes());

        Messages = ParseMessages(_document);
        return Messages[entry.Index];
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
        var index = 0;
        foreach (var message in dictionary.Elements("Message"))
        {
            entries.Add(ParseMessage(message, index));
            index++;
        }

        return entries;
    }

    private static MessageEntry ParseMessage(XElement message, int index)
    {
        var name = message.Attribute("Name")?.Value ?? string.Empty;
        return new MessageEntry(
            message,
            name,
            ReadInt(message, "Stream", name),
            ReadInt(message, "Function", name),
            message.Element("WBit")?.Value.Trim() == "1",
            message.Element("AutoReply")?.Value,
            message.Element("Structure"),
            index);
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
