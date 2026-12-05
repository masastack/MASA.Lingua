using System.Text.RegularExpressions;

namespace MASA.Lingua.Tests;

/// <summary>
/// <c>app-structure.css</c> 里的一条样式规则（选择器列表共用同一组声明）。
/// </summary>
/// <param name="Media">所在 <c>@media</c> 的条件（空白已折叠，如 <c>(hover: none)</c>）；顶层规则为 null。</param>
/// <param name="Selectors">逗号拆开后的各个选择器（括号里的逗号不算，<c>:not(a, b)</c> 是一个整体）。</param>
/// <param name="Declarations">属性名（小写）→ 值（空白已折叠，<c>!important</c> 统一写成 <c> !important</c>）；同名属性后写的覆盖先写的。</param>
internal sealed record CssRule(string? Media, IReadOnlyList<string> Selectors, IReadOnlyDictionary<string, string> Declarations);

/// <summary>
/// 守卫测试读 <c>app-structure.css</c> 用的最小解析器：
/// 去注释、把顶层与 <c>@media</c> 里的普通规则摊平成列表，<c>@keyframes</c> / <c>@font-face</c> 之类的块整块跳过。
/// 不是通用 CSS 解析器——只够这份样式表用（没有嵌套规则、没有选择器里的分号），遇到读不懂的结构直接抛，
/// 好过悄悄少读几条规则、让守卫测试空转通过。解析本身由 <c>AppStructureCssParserTests</c> 钉住。
/// </summary>
internal static class AppStructureCss
{
    public static string FilePath { get; } =
        Path.Combine(RepoPaths.Root, "src", "MASA.Lingua.Server", "wwwroot", "app-structure.css");

    public static List<CssRule> Rules() => Parse(File.ReadAllText(FilePath));

    public static List<CssRule> Parse(string css)
    {
        css = Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline);
        var rules = new List<CssRule>();
        var i = 0;
        ReadRules(css, ref i, media: null, rules);
        return rules;
    }

    /// <summary>从 <paramref name="i"/> 读到所在块的结尾（遇到配对的 <c>}</c>）或文件末尾，沿途遇到的普通规则加入 <paramref name="rules"/>。</summary>
    private static void ReadRules(string css, ref int i, string? media, List<CssRule> rules)
    {
        while (i < css.Length)
        {
            var start = i;
            while (i < css.Length && css[i] is not ('{' or ';' or '}'))
            {
                i++;
            }

            if (i >= css.Length)
            {
                return;
            }

            var prelude = Collapse(css[start..i]);
            var terminator = css[i++];

            if (terminator == '}')
            {
                return; // 外层 @media 的结尾
            }

            if (terminator == ';')
            {
                continue; // @import / @charset 之类的单行语句
            }

            if (prelude.StartsWith("@media", StringComparison.OrdinalIgnoreCase))
            {
                ReadRules(css, ref i, Collapse(prelude["@media".Length..]), rules);
            }
            else if (prelude.StartsWith('@'))
            {
                SkipBlock(css, ref i); // @keyframes 里的 from / to / 百分比不是选择器，不能当规则读
            }
            else
            {
                var end = css.IndexOf('}', i);
                if (end < 0)
                {
                    throw new InvalidOperationException($"app-structure.css 里 `{prelude}` 的规则块没有闭合。");
                }

                rules.Add(new CssRule(media, SplitSelectors(prelude), ParseDeclarations(css[i..end])));
                i = end + 1;
            }
        }
    }

    /// <summary><paramref name="i"/> 在块的第一个字符上（<c>{</c> 之后）：跳到与之配对的 <c>}</c> 之后。</summary>
    private static void SkipBlock(string css, ref int i)
    {
        var depth = 1;
        while (i < css.Length && depth > 0)
        {
            depth += css[i] switch { '{' => 1, '}' => -1, _ => 0 };
            i++;
        }
    }

    private static Dictionary<string, string> ParseDeclarations(string block)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var declaration in block.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = declaration.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }

            var name = declaration[..colon].Trim().ToLowerInvariant();
            var value = Collapse(declaration[(colon + 1)..]);
            result[name] = Regex.Replace(value, @"\s*!\s*important\b", " !important", RegexOptions.IgnoreCase);
        }

        return result;
    }

    /// <summary>按逗号拆开选择器列表，但括号里的逗号不算（<c>:not(a, b)</c> 是一个整体）。</summary>
    public static List<string> SplitSelectors(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    break;
                case ',' when depth == 0:
                    parts.Add(Collapse(text[from..i]));
                    from = i + 1;
                    break;
            }
        }

        parts.Add(Collapse(text[from..]));
        return parts.Where(p => p.Length > 0).ToList();
    }

    private static string Collapse(string s) => Regex.Replace(s.Trim(), @"\s+", " ");
}
