using QoderSecs.Core.Localization;

namespace QoderSecs.Core.Connection;
/// <summary>发送操作的状态。已发出后取消等待仍是 Sent；超时和发送失败是 Failed。</summary>
public enum SendStatus
{
    Sent,
    Failed
}

/// <summary>
/// 发送结果的业务状态与界面文案。状态不再从多语言文本前缀反推，
/// <see cref="Text"/> 保持现有三种语言的原文，直接交给状态栏显示。
/// </summary>
public readonly record struct SendResult(SendStatus Status, string Text)
{
    public static SendResult Sent(string text) => new(SendStatus.Sent, text);

    public static SendResult Sent(string zh, string en, string ko) => Sent(Loc.T(zh, en, ko));

    public static SendResult Failed(string text) => new(SendStatus.Failed, text);

    public static SendResult Failed(string zh, string en, string ko) => Failed(Loc.T(zh, en, ko));
}
