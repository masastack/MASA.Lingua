using System.Globalization;
using MASA.Lingua.AI;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 文化代码 → 英文语言全称：专用翻译模型的提示模板要求 target_lang 写全称，写代码模型会把简繁体混在一起。
/// </summary>
public sealed class AiLanguageNamesTests
{
    /// <summary>
    /// 逐行抄自 Hy-MT3 模型卡 Supported Languages 表的「代码 全称」（https://huggingface.co/tencent/Hy-MT3-7B）。
    /// 与实现里的对照表分开写：对照表抄错一个字，这里就会对不上。
    /// </summary>
    private const string DocumentedLanguageList = """
        zh Chinese
        en English
        fr French
        pt Portuguese
        es Spanish
        ja Japanese
        tr Turkish
        ru Russian
        ar Arabic
        ko Korean
        th Thai
        it Italian
        de German
        vi Vietnamese
        ms Malay
        id Indonesian
        tl Filipino
        hi Hindi
        zh-TW Traditional Chinese
        pl Polish
        cs Czech
        nl Dutch
        km Khmer
        my Burmese
        fa Persian
        gu Gujarati
        ur Urdu
        te Telugu
        mr Marathi
        he Hebrew
        bn Bengali
        ta Tamil
        uk Ukrainian
        bo Tibetan
        mn-Mong Traditional Mongolian
        yue Cantonese
        kk-Arab Arabic Kazakh
        ug Uyghur
        el Greek
        cy Welsh
        si Sinhala
        ro Romanian
        ca Catalan
        pa Punjabi
        hu Hungarian
        gl Galician
        sd Sindhi
        bg Bulgarian
        eu Basque
        as Assamese
        sr Serbian
        af Afrikaans
        or Odia
        hr Croatian
        lb Luxembourgish
        kn Kannada
        sk Slovak
        mt Maltese
        ml Malayalam
        sl Slovenian
        eo Esperanto
        sa Sanskrit
        sq Albanian
        yi Yiddish
        lo Lao
        mk Macedonian
        hy Armenian
        jv Javanese
        be Belarusian
        ka Georgian
        su Sundanese
        lt Lithuanian
        az Azerbaijani
        ceb Cebuano
        lv Latvian
        uz Uzbek
        war Waray
        et Estonian
        ky Kyrgyz
        sw Swahili
        fi Finnish
        tk Turkmen
        am Amharic
        sv Swedish
        tg Tajik
        so Somali
        da Danish
        tt Tatar
        mg Malagasy
        nb Norwegian
        ba Bashkir
        ht Haitian Creole
        nn Norwegian Nynorsk
        ku Kurdish
        kk-Cyrl Cyrillic Kazakh
        is Icelandic
        ckb Central Kurdish
        mn-Cyrl Cyrillic Mongolian
        ga Irish
        ps Pashto
        gd Scottish Gaelic
        ne Nepali
        """;

    public static IEnumerable<object[]> DocumentedLanguages() =>
        DocumentedLanguageList
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line =>
            {
                var space = line.IndexOf(' ');
                return new object[] { line[..space], line[(space + 1)..] };
            });

    [Fact]
    public void The_Documented_List_Covers_All_102_Languages_Of_The_Model()
    {
        // 38 种沿用自 Hy-MT2（含繁体中文与 5 种少数民族语言）+ 64 种新增
        Assert.Equal(102, DocumentedLanguages().Count());
    }

    [Theory]
    [MemberData(nameof(DocumentedLanguages))]
    public void Every_Language_The_Model_Supports_Is_Named_As_The_Model_Documents_It(string culture, string expected) =>
        Assert.Equal(expected, AiLanguageNames.For(culture));

    [Theory]
    [InlineData("zh-CN", "Chinese")]
    [InlineData("zh", "Chinese")]
    [InlineData("zh-Hans", "Chinese")]
    [InlineData("zh-Hans-CN", "Chinese")]
    [InlineData("zh-SG", "Chinese")]
    [InlineData("zh-TW", "Traditional Chinese")]
    [InlineData("zh-HK", "Traditional Chinese")]
    [InlineData("zh-MO", "Traditional Chinese")]
    [InlineData("zh-Hant", "Traditional Chinese")]
    [InlineData("zh-Hant-TW", "Traditional Chinese")]
    [InlineData("zh_TW", "Traditional Chinese")]
    [InlineData("ZH-tw", "Traditional Chinese")]
    public void Chinese_Is_Split_By_Script_Into_Chinese_And_Traditional_Chinese(string culture, string expected) =>
        Assert.Equal(expected, AiLanguageNames.For(culture));

    [Theory]
    [InlineData("en-US", "English")]
    [InlineData("en_GB", "English")]
    [InlineData("pt-BR", "Portuguese")]
    [InlineData("es-MX", "Spanish")]
    [InlineData("fr-CA", "French")]
    [InlineData("fil-PH", "Filipino")] // 区域码不影响语言名
    [InlineData("nb-NO", "Norwegian")]
    [InlineData("no", "Norwegian")]
    [InlineData("nn-NO", "Norwegian Nynorsk")]
    [InlineData("bn-BD", "Bengali")]
    [InlineData("yue-HK", "Cantonese")]
    [InlineData("sw-KE", "Swahili")]
    [InlineData("iw-IL", "Hebrew")]
    public void Region_And_Legacy_Codes_Resolve_To_The_Same_Language_Name(string culture, string expected) =>
        Assert.Equal(expected, AiLanguageNames.For(culture));

    [Theory]
    [InlineData("kk-KZ", "Cyrillic Kazakh")] // 哈萨克斯坦用西里尔文
    [InlineData("kk", "Cyrillic Kazakh")]
    [InlineData("kk-CN", "Arabic Kazakh")] // 中国新疆用阿拉伯文
    [InlineData("mn-MN", "Cyrillic Mongolian")]
    [InlineData("mn", "Cyrillic Mongolian")]
    [InlineData("mn-CN", "Traditional Mongolian")] // 内蒙古用传统蒙古文
    [InlineData("mn-Mong-CN", "Traditional Mongolian")]
    public void Kazakh_And_Mongolian_Are_Named_By_Script(string culture, string expected) =>
        Assert.Equal(expected, AiLanguageNames.For(culture));

    [Fact]
    public void Languages_Outside_The_Model_List_Fall_Back_To_The_System_English_Name()
    {
        if (!HasCultureData("zu"))
        {
            return; // 容器里开了 InvariantGlobalization 时没有语言数据，这条断言无从谈起（兜底行为由下一条用例覆盖）
        }

        // 名字随平台略有差异（ICU 叫 Zulu，Windows 叫 isiZulu），只要认得出是祖鲁语、且不是原始代码即可
        var name = AiLanguageNames.For("zu-ZA");
        Assert.Contains("Zulu", name, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-", name);
    }

    [Theory]
    [InlineData("xx-YY")]
    [InlineData("xx")]
    [InlineData("qaa")]
    public void Unknown_Codes_Are_Returned_As_Written_For_The_Model_To_Interpret(string culture) =>
        Assert.Equal(culture, AiLanguageNames.For(culture));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Blank_Input_Is_Returned_Unchanged(string culture) =>
        Assert.Equal(culture, AiLanguageNames.For(culture));

    private static bool HasCultureData(string language)
    {
        try
        {
            var name = CultureInfo.GetCultureInfo(language).EnglishName;
            return !string.IsNullOrWhiteSpace(name) &&
                   !name.Equals(language, StringComparison.OrdinalIgnoreCase) &&
                   !name.StartsWith("Invariant", StringComparison.OrdinalIgnoreCase);
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }
}
