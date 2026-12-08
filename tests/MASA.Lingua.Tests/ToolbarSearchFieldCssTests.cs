using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 词条矩阵工具行的横向稳定：切换「全部 / 仅待复核」时，左边的筛选控件不许跟着挪位。
/// <para>
/// 背景：Masa 的 <c>.m-input</c> 是 <c>flex: 1 1 auto</c>。搜索框单独占一行时这没问题，
/// 但放进工具行后它就是「吃掉整行剩余宽度」的那一项——右侧任何一个兄弟内容变长变短，搜索框都跟着缩放，
/// 紧挨着的命名空间筛选与按钮组被推着左右挪。
/// 切到「仅待复核」筛出 0 条时，右侧那条「点击译文格直接修改…」提示整段不渲染（<c>rows.Count &gt; 0</c> 分支），
/// 有未保存改动时它又换成更短的「N 处修改未保存」——两种情形都会让搜索框宽度跳一次。
/// 真实浏览器实测（600–1400px 逐 4px 扫）：201 个宽度里 158 个会跳，最大 312px。
/// </para>
/// <para>
/// 所以钉住解法的形状：搜索框有固定的基准宽、并且不参与吃剩余空间（<c>flex-grow: 0</c>）；
/// 词条矩阵那一处调用确实带上了这个类。真实浏览器里改前改后的对照已实测过（见上面那组数字），
/// 这里守的是规则不被「顺手简化」回去。
/// </para>
/// </summary>
public sealed class ToolbarSearchFieldCssTests
{
    /// <summary>搜索框的布局类：固定基准宽 + 不生长。</summary>
    private const string SearchFieldClass = ".lingua-search-field";

    /// <summary>
    /// 基准宽必须是不变的 px 值，并且 <c>flex-grow</c> 为 0。写成 <c>flex: 1 1 …</c>（或不写 flex）
    /// 都会让它重新去分剩余宽度，右侧内容一动它就跟着动。
    /// </summary>
    [Fact]
    public void Search_Field_Has_A_Fixed_Basis_And_Does_Not_Grow()
    {
        var declarations = Declarations(SearchFieldClass);
        Assert.True(
            declarations.TryGetValue("flex", out var flex) || declarations.ContainsKey("flex-grow"),
            $"app-structure.css 里没有 {SearchFieldClass} 的 flex / flex-grow：搜索框会回到 Masa 的 `flex: 1 1 auto`，"
            + "吃掉工具行的剩余宽度，右侧提示区一变长变短它就跟着缩放，左边的筛选控件被推着挪位。");

        var parts = (flex ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var grow = declarations.TryGetValue("flex-grow", out var explicitGrow)
            ? explicitGrow
            : parts.Length >= 1 ? parts[0] : "1";

        Assert.True(
            grow == "0",
            $"{SearchFieldClass} 的 flex-grow 是 `{grow}`：只要它大于 0，搜索框就会与 `.spacer` 一起分剩余空间，"
            + "右侧内容一变长变短它就更宽更窄。应写成 `flex: 0 1 <固定宽>px`。");

        var basis = declarations.TryGetValue("flex-basis", out var explicitBasis)
            ? explicitBasis
            : parts.Length >= 3 ? parts[2] : null;
        Assert.True(
            basis is not null && Regex.IsMatch(basis, @"^\d+px$"),
            $"{SearchFieldClass} 的 flex-basis 是 `{basis ?? "(未声明)"}`：必须是固定的 px 值（如 320px），"
            + "auto / % / em 都会让它重新由内容和剩余空间决定宽度。");
    }

    /// <summary>
    /// 基准宽要放得下占位符：placeholder 在 16px 字体下实测 254px，还要再加上搜索图标与内边距。
    /// 太窄会让人看不全「搜索 Key、文案或上下文」——那正是这个框存在的理由。
    /// </summary>
    [Fact]
    public void Search_Field_Is_Wide_Enough_For_Its_Placeholder()
    {
        var declarations = Declarations(SearchFieldClass);
        var basis = declarations.TryGetValue("flex-basis", out var explicitBasis)
            ? explicitBasis
            : declarations["flex"].Split(' ', StringSplitOptions.RemoveEmptyEntries)[2];
        var width = double.Parse(Regex.Match(basis, @"^\d+").Value, CultureInfo.InvariantCulture);

        Assert.True(
            width >= 300,
            $"{SearchFieldClass} 的基准宽是 {width}px：占位符「搜索 Key、文案或上下文，如 {{days}}」在 16px 字体下需要 254px，"
            + "扣掉放大镜图标（约 32px）与内边距（约 24px）后，小于 300px 就会被裁。");
    }

    /// <summary>
    /// 词条矩阵的工具行是唯一把搜索框和「会变长变短的提示区」并排放的地方：那一处必须带上这个类。
    /// 页面渲染要整套服务与数据库，这里直接读 .razor 源码——与 <c>MasaParameterGuardTests</c> / <c>LoadingHintTests</c> 同一手法。
    /// </summary>
    [Fact]
    public void Home_Toolbar_Passes_The_Search_Field_Class_To_Its_Search_Box()
    {
        var source = ReadPage("Home.razor");
        var tag = Regex.Match(source, @"<SearchBox\b[^>]*>", RegexOptions.Singleline).Value;

        Assert.False(string.IsNullOrEmpty(tag), "Home.razor 里找不到 <SearchBox>：工具行的搜索框被换掉或改名了。");
        Assert.True(
            Regex.IsMatch(tag, @"Class=""[^""]*\blingua-search-field\b"),
            "Home.razor 的 <SearchBox> 没有传 `lingua-search-field`：Masa 的 .m-input 是 flex: 1 1 auto，"
            + "它会吃掉整行剩余宽度，切「全部 / 仅待复核」时右侧提示区一变，这个框的宽度就跟着变，"
            + "紧挨着的命名空间筛选与按钮组被推着挪位（见 app-structure.css 里那条规则的说明）。"
            + $"实际写成：{tag}");
    }

    /// <summary>顶层（不在 @media 里）规则里、选择器恰好是 <paramref name="selector"/> 的声明（后写的覆盖先写的）。</summary>
    private static Dictionary<string, string> Declarations(string selector)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rule in AppStructureCss.Rules()
            .Where(r => r.Media is null && r.Selectors.Contains(selector, StringComparer.Ordinal)))
        {
            foreach (var (property, value) in rule.Declarations)
            {
                result[property] = value;
            }
        }

        return result;
    }

    private static string ReadPage(string page) =>
        File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "MASA.Lingua.Server", "Components", "Pages", page));
}
