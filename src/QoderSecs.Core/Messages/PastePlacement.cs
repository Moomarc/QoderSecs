namespace QoderSecs.Core.Messages;

/// <summary>结构树上的一个落点能不能收粘贴进来的克隆，以什么方式收。</summary>
public enum PastePlacement
{
    /// <summary>这个位置不收：既不能当它的子项，也不能当它的同级。</summary>
    Nowhere,

    /// <summary>成为它的子项。空的 &lt;Structure&gt; 走这一档，插进去的就是根。</summary>
    AsChild,

    /// <summary>成为它的同级，紧跟其后。根元素没有同级，走不到这一档。</summary>
    AsSibling
}
