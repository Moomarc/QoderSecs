namespace QoderSecs.Core.Localization;

public static class Loc
{
#if UI_LANG_EN
    public const string Language = "en";
#elif UI_LANG_KO
    public const string Language = "ko";
#else
    public const string Language = "zh";
#endif

    public static string T(string zh, string en, string ko) => Language switch
    {
        "en" => en,
        "ko" => ko,
        _ => zh
    };
}
