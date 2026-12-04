using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 守卫：写在 Masa 组件上的「大写开头」属性必须是该组件真实存在的参数。
/// <para>
/// 背景：Blazor 对组件上找不到的属性不报错，而是当成未匹配的 HTML 属性透传。
/// 曾经有 20 处 <c>&lt;MButton Variant="Text"&gt;</c>——Masa.Blazor 1.x 根本没有 <c>Variant</c> 参数，
/// 按钮于是按默认样式（灰色实心、带阴影）渲染，整套按钮层级失效，编译期与运行期都没有任何提示。
/// 另有 <c>AriaLabel=</c>（渲染成无效的 <c>arialabel</c>）和 <c>Immediate=</c> 同属这一类。
/// </para>
/// <para>
/// 只检查 <c>M*</c> 组件上大写开头的属性：<c>@attributes</c> / <c>@bind-*</c> / <c>@key</c> 等指令、
/// 小写开头的 HTML 透传（title / aria-* / data-* / lang / role …）都是合法写法，不在范围内。
/// 泛型组件的类型实参（<c>TItem</c> / <c>TValue</c> / <c>TItemValue</c>）按类型参数判定。
/// </para>
/// </summary>
public sealed class MasaParameterGuardTests
{
    /// <summary>
    /// 历史上写成大写的 HTML 透传属性：HTML 属性名大小写不敏感，功能等价于 <c>role</c>，不构成缺陷。
    /// </summary>
    private static readonly HashSet<string> PassThroughAttributes = new(StringComparer.Ordinal) { "Role" };

    private static readonly Regex RazorComment = new(@"@\*.*?\*@", RegexOptions.Singleline);
    private static readonly Regex CodeBlockStart = new(@"^@code\b", RegexOptions.Multiline);

    private static readonly Lazy<IReadOnlyDictionary<string, Type>> MasaComponents = new(LoadMasaComponents);

    [Fact]
    public void Razor_Markup_Should_Only_Pass_Real_Parameters_To_Masa_Components()
    {
        var root = FindRepoRoot();
        var separator = Path.DirectorySeparatorChar;
        var files = Directory
            .EnumerateFiles(Path.Combine(root, "src"), "*.razor", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}obj{separator}") && !f.Contains($"{separator}bin{separator}"))
            .ToList();
        Assert.NotEmpty(files);

        var unknown = files
            .SelectMany(file => FindUnknownParameters(File.ReadAllText(file))
                .Select(u => $"{Path.GetRelativePath(root, file)}: <{u.Component} {u.Attribute}=…>"))
            .Distinct()
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToList();

        Assert.True(
            unknown.Count == 0,
            "下列属性不是对应 Masa 组件的参数，Blazor 会把它们当成无效的 HTML 属性（样式 / 行为都不会生效）：\n"
            + string.Join("\n", unknown));
    }

    [Fact]
    public void Scanner_Should_Flag_Unknown_Parameters()
    {
        // 这条正是曾经漏过去的写法
        var variant = Assert.Single(FindUnknownParameters("<MButton Variant=\"Text\" Small>x</MButton>"));
        Assert.Equal("MButton", variant.Component);
        Assert.Equal("Variant", variant.Attribute);

        var ariaLabel = Assert.Single(
            FindUnknownParameters("<MButton AriaLabel=\"关闭\" Icon><MIcon>mdi-close</MIcon></MButton>"));
        Assert.Equal("MButton", ariaLabel.Component);
        Assert.Equal("AriaLabel", ariaLabel.Attribute);
    }

    [Fact]
    public void Scanner_Should_Accept_Real_Parameters_Directives_And_Html_Passthrough()
    {
        // 属性值里有嵌套引号、大于号与插值字符串：扫描器必须按 C# 语法跳过表达式，而不是在第一个引号处收尾
        const string markup = """
            <MButton Small Text Color="error" LeftIconName="mdi-plus" Class="ml-2" Role="status"
                     OnClick="@(() => Nav.NavigateTo("a>b"))" title="x > y" aria-label="@($"移除 {file.Name}")"
                     data-x='@(a ? "p" : "q")' @attributes="@context.Attrs" />
            <MSelect TItem="A" TItemValue="string" TValue="string" Items="items"
                     ItemText='@(s => $"每页 {s} 条")' ItemValue="s => s" Dense Outlined HideDetails="true" />
            """;

        Assert.Empty(FindUnknownParameters(markup));
    }

    [Fact]
    public void Scanner_Should_Ignore_Razor_Comments_Code_Blocks_And_Non_Masa_Tags()
    {
        const string markup = """
            @* <MButton Variant="Text"> 注释里的写法不算 *@
            <EntryRow Variant="x" />
            <MyThing Variant="x" />
            @code {
                private bool Less(int a, int b) => a <MButton Variant="Text"> b;
            }
            """;

        Assert.Empty(FindUnknownParameters(markup));
    }

    // ------------------------------------------------------------------
    // 主题色名必须小写
    // ------------------------------------------------------------------

    /// <summary>
    /// 守卫：传给 Masa 组件的主题色名必须小写（<c>Color="primary"</c>，不是 <c>Color="Primary"</c>）。
    /// <para>
    /// Masa 把 <c>Color</c> 的值原样当 CSS 类名（<c>Color="Primary"</c> → <c>class="Primary"</c>），
    /// 而 MApp 运行时注入的主题样式表只定义小写的 <c>.primary</c> / <c>.error</c> / <c>.success</c> / <c>.warning</c> / <c>.info</c> …。
    /// 标准模式下 CSS 类选择器区分大小写，首字母大写的类名对不上：主按钮退回白底、错误 / 成功 / 警告 chip 与完成度条退回灰色，
    /// 整套语义色失效，而编译期、运行期都没有任何提示（这条曾经让全站所有 <c>Color="Primary"</c> 悄悄变成中性色）。
    /// </para>
    /// 只扫 UI 层（Components 目录下的 .razor / .cs）：既覆盖 <c>Color="Primary"</c>，也覆盖三元表达式、
    /// 图例等 C# 里拼出来的色名字符串。
    /// </summary>
    [Fact]
    public void Theme_Color_Names_Passed_To_Masa_Components_Should_Be_Lowercase()
    {
        var root = FindRepoRoot();
        var components = Path.Combine(root, "src", "MASA.Lingua.Server", "Components");
        var separator = Path.DirectorySeparatorChar;
        var files = Directory
            .EnumerateFiles(components, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{separator}obj{separator}") && !f.Contains($"{separator}bin{separator}"))
            .ToList();
        Assert.NotEmpty(files);

        var offenders = files
            .SelectMany(file => FindCapitalizedThemeColors(File.ReadAllText(file))
                .Select(token => $"{Path.GetRelativePath(root, file)}: \"{token}\" → \"{token.ToLowerInvariant()}\""))
            .Distinct()
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "下列主题色名首字母大写，Masa 会原样当类名用，对不上主题样式表里小写的 .primary / .error …，颜色不会生效：\n"
            + string.Join("\n", offenders));
    }

    [Fact]
    public void Color_Scanner_Should_Flag_Capitalized_Names_And_Ignore_Lowercase_And_Comments()
    {
        Assert.Equal(["Primary"], FindCapitalizedThemeColors("<MButton Color=\"Primary\">发布</MButton>"));

        // 三元表达式 / 图例里拼出来的色名同样要抓
        Assert.Equal(
            ["Error", "Warning"],
            FindCapitalizedThemeColors("<MChip Color=\"@(x ? \"Error\" : \"Warning\")\" />"));
        Assert.Equal(["Grey"], FindCapitalizedThemeColors("new LegendItem(\"缺失\", n, \"Grey\"),"));

        Assert.Empty(FindCapitalizedThemeColors(
            """
            <MButton Color="primary" Class="ml-2">Primary</MButton>
            <MChip Color="@(ok ? "success" : "error")" />
            @* <MButton Color="Primary"> 注释里的写法不算 *@
            // new LegendItem("x", 1, "Success") 注释里的写法不算
            var level = LogLevel.Warning;
            """));
    }

    private static readonly Regex CapitalizedThemeColor =
        new(@"""(?<name>Primary|Secondary|Accent|Tertiary|Error|Info|Success|Warning|Grey)""", RegexOptions.Compiled);

    private static readonly Regex LineComment = new(@"//.*$", RegexOptions.Multiline | RegexOptions.Compiled);

    internal static IReadOnlyList<string> FindCapitalizedThemeColors(string source)
    {
        var text = LineComment.Replace(RazorComment.Replace(source, " "), string.Empty);
        return CapitalizedThemeColor.Matches(text).Select(m => m.Groups["name"].Value).ToList();
    }

    // ------------------------------------------------------------------
    // 扫描
    // ------------------------------------------------------------------

    internal static IReadOnlyList<(string Component, string Attribute)> FindUnknownParameters(string razor)
    {
        var unknown = new List<(string, string)>();
        foreach (var (tag, attribute) in EnumerateAttributes(MarkupOf(razor)))
        {
            if (attribute.Length == 0 || !char.IsAsciiLetterUpper(attribute[0]) || PassThroughAttributes.Contains(attribute))
            {
                continue;
            }

            if (!MasaComponents.Value.TryGetValue(tag, out var type) || IsDeclared(type, attribute))
            {
                continue;
            }

            unknown.Add((tag, attribute));
        }

        return unknown;
    }

    /// <summary>只留标记部分：去掉 Razor 注释，并截掉 <c>@code</c> 块（那里是 C#，不是标记）。</summary>
    private static string MarkupOf(string razor)
    {
        var text = RazorComment.Replace(razor, " ");
        var code = CodeBlockStart.Match(text);
        return code.Success ? text[..code.Index] : text;
    }

    private static bool IsDeclared(Type component, string attribute)
    {
        if (component.IsGenericTypeDefinition && component.GetGenericArguments().Any(a => a.Name == attribute))
        {
            return true;
        }

        return component
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy)
            .Any(p => p.Name == attribute);
    }

    private static IReadOnlyDictionary<string, Type> LoadMasaComponents()
    {
        var assembly = typeof(Masa.Blazor.MButton).Assembly;
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).ToArray()!;
        }

        var components = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            if (!type.IsPublic || type.IsAbstract || !typeof(ComponentBase).IsAssignableFrom(type))
            {
                continue;
            }

            var name = type.Name;
            var arity = name.IndexOf('`');
            if (arity >= 0)
            {
                name = name[..arity];
            }

            if (name.Length > 1 && name[0] == 'M' && char.IsAsciiLetterUpper(name[1]))
            {
                components.TryAdd(name, type);
            }
        }

        return components;
    }

    /// <summary>逐个组件标签取出它的属性名（只取名字；属性值按 Razor / C# 语法跳过）。</summary>
    private static IEnumerable<(string Tag, string Attribute)> EnumerateAttributes(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var lt = text.IndexOf('<', i);
            if (lt < 0)
            {
                yield break;
            }

            i = lt + 1;
            if (i + 1 >= text.Length || text[i] != 'M' || !char.IsAsciiLetterUpper(text[i + 1]))
            {
                continue;
            }

            var nameStart = i;
            while (i < text.Length && char.IsAsciiLetterOrDigit(text[i]))
            {
                i++;
            }

            // 标签名后必须是空白、'>' 或 '/'：排除泛型实参、比较运算之类的误判
            if (i >= text.Length || !(char.IsWhiteSpace(text[i]) || text[i] is '>' or '/'))
            {
                continue;
            }

            var tag = text[nameStart..i];

            while (i < text.Length)
            {
                while (i < text.Length && char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                if (i >= text.Length)
                {
                    break;
                }

                if (text[i] == '>')
                {
                    i++;
                    break;
                }

                if (text[i] == '/')
                {
                    i++;
                    continue;
                }

                var nameBegin = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('=' or '>' or '/'))
                {
                    i++;
                }

                if (i == nameBegin)
                {
                    i++; // 孤立的 '='：跳过，保证一定前进
                    continue;
                }

                yield return (tag, text[nameBegin..i]);

                while (i < text.Length && char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                if (i < text.Length && text[i] == '=')
                {
                    i = SkipAttributeValue(text, i + 1);
                }
            }
        }
    }

    private static int SkipAttributeValue(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        if (i >= text.Length)
        {
            return i;
        }

        var quote = text[i];
        if (quote is '"' or '\'')
        {
            i++;
            while (i < text.Length)
            {
                if (text[i] == quote)
                {
                    return i + 1;
                }

                i = text[i] == '@' ? SkipRazorExpression(text, i) : i + 1;
            }

            return i;
        }

        // 无引号的值：到空白或标签结束为止
        while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '>')
        {
            i = text[i] == '@' ? SkipRazorExpression(text, i) : i + 1;
        }

        return i;
    }

    /// <summary>跳过一个 Razor 表达式（<c>text[i] == '@'</c>）：显式 <c>@(…)</c> / <c>@{…}</c> 与隐式 <c>@a.b(c)[d]</c>。</summary>
    private static int SkipRazorExpression(string text, int i)
    {
        var next = i + 1 < text.Length ? text[i + 1] : '\0';
        if (next == '@')
        {
            return i + 2; // 转义的 @@
        }

        if (i > 0 && char.IsAsciiLetterOrDigit(text[i - 1]))
        {
            return i + 1; // a@b 这种邮箱形式是字面量
        }

        if (next == '(')
        {
            return SkipBalanced(text, i + 1, '(', ')');
        }

        if (next == '{')
        {
            return SkipBalanced(text, i + 1, '{', '}');
        }

        if (!(char.IsLetter(next) || next == '_'))
        {
            return i + 1;
        }

        i++;
        while (i < text.Length)
        {
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
            {
                i++;
            }

            if (i < text.Length && text[i] == '(')
            {
                i = SkipBalanced(text, i, '(', ')');
            }
            else if (i < text.Length && text[i] == '[')
            {
                i = SkipBalanced(text, i, '[', ']');
            }

            if (i + 1 < text.Length && text[i] == '.' && (char.IsLetter(text[i + 1]) || text[i + 1] == '_'))
            {
                i++;
                continue;
            }

            break;
        }

        return i;
    }

    /// <summary>从 <c>text[i] == open</c> 起跳到配对的 <paramref name="close"/> 之后；括号内的字符串 / 字符字面量按 C# 语法整体跳过。</summary>
    private static int SkipBalanced(string text, int i, char open, char close)
    {
        var depth = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"')
            {
                i = SkipString(text, i, interpolated: false, verbatim: false);
                continue;
            }

            if ((c == '$' || c == '@') && TryReadStringPrefix(text, i, out var interpolated, out var verbatim, out var quoteIndex))
            {
                i = SkipString(text, quoteIndex, interpolated, verbatim);
                continue;
            }

            if (c == '\'')
            {
                i = SkipCharLiteral(text, i);
                continue;
            }

            if (c == open)
            {
                depth++;
            }
            else if (c == close && --depth == 0)
            {
                return i + 1;
            }

            i++;
        }

        return i;
    }

    /// <summary>识别 <c>$"</c> / <c>@"</c> / <c>$@"</c> / <c>@$"</c> 前缀；返回开引号的位置。</summary>
    private static bool TryReadStringPrefix(string text, int i, out bool interpolated, out bool verbatim, out int quoteIndex)
    {
        interpolated = false;
        verbatim = false;
        quoteIndex = i;

        var j = i;
        while (j < text.Length && j - i < 2 && (text[j] == '$' || text[j] == '@'))
        {
            interpolated |= text[j] == '$';
            verbatim |= text[j] == '@';
            j++;
        }

        if (j < text.Length && text[j] == '"')
        {
            quoteIndex = j;
            return true;
        }

        return false;
    }

    private static int SkipString(string text, int quoteIndex, bool interpolated, bool verbatim)
    {
        var i = quoteIndex + 1;
        while (i < text.Length)
        {
            var c = text[i];
            if (verbatim)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        i += 2; // "" 是转义的引号
                        continue;
                    }

                    return i + 1;
                }
            }
            else
            {
                if (c == '\\')
                {
                    i += 2;
                    continue;
                }

                if (c == '"')
                {
                    return i + 1;
                }
            }

            if (interpolated && c == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    i += 2; // {{ 是转义的花括号
                    continue;
                }

                i = SkipBalanced(text, i, '{', '}');
                continue;
            }

            i++;
        }

        return i;
    }

    private static int SkipCharLiteral(string text, int i)
    {
        i++;
        i += i < text.Length && text[i] == '\\' ? 2 : 1;
        while (i < text.Length && text[i] != '\'')
        {
            i++; // 防御：\u0041 之类的多字符转义
        }

        return Math.Min(i + 1, text.Length);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MASA.Lingua.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("找不到仓库根目录（MASA.Lingua.sln）：守卫测试需要读取 src 下的 .razor 源码。");
    }
}
