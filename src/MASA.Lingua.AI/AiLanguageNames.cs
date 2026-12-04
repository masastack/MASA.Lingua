using System.Globalization;

namespace MASA.Lingua.AI;

/// <summary>
/// 文化代码 → 英文语言全称。专用翻译模型（Hy-MT3 等）的提示模板要求目标语言写全称（"Chinese"、"Traditional Chinese"），
/// 直接塞 "zh-TW" 这类 BCP-47 代码，模型要么不认，要么把简繁体混在一起。
/// </summary>
public static class AiLanguageNames
{
    // Hy-MT3 官方支持的 102 种语言，按语言子标签给出文档里的叫法（https://huggingface.co/tencent/Hy-MT3-7B 的 Supported Languages）。
    // 不依赖系统数据：.NET 的 EnglishName 随平台（ICU / Windows NLS）变化，同一个 "sw" 一边叫 Swahili、一边叫 Kiswahili，
    // 孟加拉语在 ICU 里是 Bangla、挪威语是 Norwegian Bokmål，都和模型文档对不上；容器里开了 InvariantGlobalization 时更是干脆没有。
    // 中文（简 / 繁）与哈萨克语、蒙古语（文字不同）要看区域 / 文字，单独在 For 里处理。
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        // 主流语种
        ["en"] = "English",
        ["fr"] = "French",
        ["pt"] = "Portuguese",
        ["es"] = "Spanish",
        ["ja"] = "Japanese",
        ["tr"] = "Turkish",
        ["ru"] = "Russian",
        ["ar"] = "Arabic",
        ["ko"] = "Korean",
        ["th"] = "Thai",
        ["it"] = "Italian",
        ["de"] = "German",
        ["vi"] = "Vietnamese",
        ["ms"] = "Malay",
        ["id"] = "Indonesian",
        ["tl"] = "Filipino",
        ["fil"] = "Filipino",
        ["hi"] = "Hindi",
        ["pl"] = "Polish",
        ["cs"] = "Czech",
        ["nl"] = "Dutch",
        ["km"] = "Khmer",
        ["my"] = "Burmese",
        ["fa"] = "Persian",
        ["gu"] = "Gujarati",
        ["ur"] = "Urdu",
        ["te"] = "Telugu",
        ["mr"] = "Marathi",
        ["he"] = "Hebrew",
        ["iw"] = "Hebrew",
        ["bn"] = "Bengali",
        ["ta"] = "Tamil",
        ["uk"] = "Ukrainian",

        // 少数民族语言与方言
        ["bo"] = "Tibetan",
        ["yue"] = "Cantonese",
        ["ug"] = "Uyghur",

        // Hy-MT3 新增语种
        ["el"] = "Greek",
        ["cy"] = "Welsh",
        ["si"] = "Sinhala",
        ["ro"] = "Romanian",
        ["ca"] = "Catalan",
        ["pa"] = "Punjabi",
        ["hu"] = "Hungarian",
        ["gl"] = "Galician",
        ["sd"] = "Sindhi",
        ["bg"] = "Bulgarian",
        ["eu"] = "Basque",
        ["as"] = "Assamese",
        ["sr"] = "Serbian",
        ["af"] = "Afrikaans",
        ["or"] = "Odia",
        ["hr"] = "Croatian",
        ["lb"] = "Luxembourgish",
        ["kn"] = "Kannada",
        ["sk"] = "Slovak",
        ["mt"] = "Maltese",
        ["ml"] = "Malayalam",
        ["sl"] = "Slovenian",
        ["eo"] = "Esperanto",
        ["sa"] = "Sanskrit",
        ["sq"] = "Albanian",
        ["yi"] = "Yiddish",
        ["lo"] = "Lao",
        ["mk"] = "Macedonian",
        ["hy"] = "Armenian",
        ["jv"] = "Javanese",
        ["be"] = "Belarusian",
        ["ka"] = "Georgian",
        ["su"] = "Sundanese",
        ["lt"] = "Lithuanian",
        ["az"] = "Azerbaijani",
        ["ceb"] = "Cebuano",
        ["lv"] = "Latvian",
        ["uz"] = "Uzbek",
        ["war"] = "Waray",
        ["et"] = "Estonian",
        ["ky"] = "Kyrgyz",
        ["sw"] = "Swahili",
        ["fi"] = "Finnish",
        ["tk"] = "Turkmen",
        ["am"] = "Amharic",
        ["sv"] = "Swedish",
        ["tg"] = "Tajik",
        ["so"] = "Somali",
        ["da"] = "Danish",
        ["tt"] = "Tatar",
        ["mg"] = "Malagasy",
        ["nb"] = "Norwegian",
        ["no"] = "Norwegian",
        ["ba"] = "Bashkir",
        ["ht"] = "Haitian Creole",
        ["nn"] = "Norwegian Nynorsk",
        ["ku"] = "Kurdish",
        ["is"] = "Icelandic",
        ["ckb"] = "Central Kurdish",
        ["ga"] = "Irish",
        ["ps"] = "Pashto",
        ["gd"] = "Scottish Gaelic",
        ["ne"] = "Nepali",
    };

    /// <summary>
    /// 返回 <paramref name="culture"/>（如 "zh-TW"、"pt-BR"、"en_US"）对应的英文语言全称。
    /// 中文按文字区分：繁体（zh-TW / zh-HK / zh-MO / 含 Hant）→ "Traditional Chinese"，其余 → "Chinese"；
    /// 哈萨克语、蒙古语按文字区分（默认西里尔文，即 kk-KZ / mn-MN；阿拉伯文 / 传统蒙古文需带 Arab / Mong 或 CN）。
    /// 模型支持列表之外的语种取系统的英文名；系统也不认识时原样返回代码，由模型自行理解。
    /// </summary>
    public static string For(string culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return culture;
        }

        var parts = culture.Trim().Replace('_', '-').Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return culture;
        }

        var language = parts[0];
        if (language.Equals("zh", StringComparison.OrdinalIgnoreCase))
        {
            return HasSubtag(parts, "Hant", "TW", "HK", "MO") ? "Traditional Chinese" : "Chinese";
        }

        if (language.Equals("kk", StringComparison.OrdinalIgnoreCase))
        {
            return HasSubtag(parts, "Arab", "CN") ? "Arabic Kazakh" : "Cyrillic Kazakh";
        }

        if (language.Equals("mn", StringComparison.OrdinalIgnoreCase))
        {
            return HasSubtag(parts, "Mong", "CN") ? "Traditional Mongolian" : "Cyrillic Mongolian";
        }

        if (Known.TryGetValue(language, out var known))
        {
            return known;
        }

        return SystemEnglishName(language) ?? culture.Trim();
    }

    private static bool HasSubtag(string[] parts, params string[] candidates) =>
        parts.Skip(1).Any(part => candidates.Contains(part, StringComparer.OrdinalIgnoreCase));

    private static string? SystemEnglishName(string language)
    {
        try
        {
            var name = CultureInfo.GetCultureInfo(language).EnglishName;

            // 语言名后面可能跟着括号里的地区 / 文字说明
            var paren = name.IndexOf(" (", StringComparison.Ordinal);
            if (paren > 0)
            {
                name = name[..paren];
            }

            // 不认识的代码在不同平台上表现不同：抛异常、空串、"Unknown Language"、"Invariant Language"，
            // 或者干脆把代码本身当名字返回（.NET 会为任意代码造一个自定义文化）
            return string.IsNullOrWhiteSpace(name) ||
                   name.Equals(language, StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("Invariant", StringComparison.OrdinalIgnoreCase)
                ? null
                : name;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }
}
