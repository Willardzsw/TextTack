namespace OverTranslate.Services.Ocr;

internal static class OcrLanguageRouter
{
    public static string Normalize(string code) =>
        string.IsNullOrWhiteSpace(code) ? "EN" : code.Trim().ToUpperInvariant();

    public static bool UsesCjkOnnx(string code) => Normalize(code) is "ZH" or "ZH-HANT" or "JA" or "KO";

    public static bool UsesAutomaticLayout(string code) => Normalize(code) == "AUTO";

    /// <summary>
    /// Whether this source is written in Latin letters, so a translation into Chinese, Japanese or
    /// Korean is sized up from its glyph height the way an English one is. TextTack reads English
    /// as its only Latin source.
    /// </summary>
    public static bool IsLatinScript(string code) => Normalize(code) == "EN";

    public static bool IsSupported(string code) =>
        Normalize(code) is "AUTO" or "EN" or "ZH" or "ZH-HANT" or "JA" or "KO" or "TH";

    public static string GetUnsupportedLanguageMessage(string code) =>
        LocalizationService.Format("S.Error.OcrUnsupportedLanguage", Normalize(code));
}
