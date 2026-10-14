using System.Text;

namespace QoderSecs.Core.Messages;

/// <summary>
/// 消息库的磁盘读写。编码规则照 SecsExpress 自己的 sxml：UTF-8 不带 BOM，
/// 不写 XML 声明（Export 返回的字符串本来就没有），换行交给文件里已有的空白节点决定。
/// </summary>
public static class LibraryFile
{
    private static readonly UTF8Encoding NoBom = new(false);

    public static async Task<MessageLibrary> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        var xml = await File.ReadAllTextAsync(path, cancellationToken);
        return MessageLibrary.Load(xml);
    }

    public static async Task SaveAsync(
        MessageLibrary library,
        string path,
        CancellationToken cancellationToken = default)
    {
        await File.WriteAllTextAsync(path, library.Export(), NoBom, cancellationToken);
    }
}
