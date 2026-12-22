using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 词条矩阵的行高是固定的：悬停、聚焦、编辑都不能让它变。
/// <para>
/// 背景：矩阵里曾有三处会让行高随交互跳动，在真实浏览器里量到的是——
/// 鼠标悬停时词条列的「上下文与约束」副行从 <c>max-height:0</c> 展开，一行 35px → 58px，同一行的译文输入框被挤得上下挪；
/// 编辑一格、焦点移走后，输入框下面多出一条「未保存 · 保存 · 撤销」，35px → 67px，下面所有行被推下去；
/// 窄屏下词条列的标签（共享 / 自动上报）折到第二行，一行 57px。
/// 鼠标扫过表格行就一直在抖，读起来很累；这些都不是内容变了，只是「交互效果」改了尺寸。
/// </para>
/// <para>
/// 这里钉住解法的形状，而不是某个数字：悬停 / 聚焦的规则只许改外观（颜色、线型、轮廓），不许碰尺寸；
/// 行高是一个固定的 px 值，并且放得下各格的固定内容；键名行不换行；未保存的工具脱离文档流。
/// 真实浏览器里的行为（所有行等高，悬停 / 聚焦 / 编辑前后逐行比对位置零偏移）在改动时已实测过；
/// 这里守的是规则不被「顺手改回去」。唯一仍随内容变高的是带校验备注 / 待复核标记的格子——那是内容，不是交互效果。
/// </para>
/// </summary>
public sealed class MatrixRowHeightCssTests
{
    /// <summary>悬停 / 聚焦 / 按下时允许改的属性：只「画」、不占位。轮廓与阴影画在盒子外面，不参与布局。</summary>
    private static readonly HashSet<string> PaintOnly = new(StringComparer.Ordinal)
    {
        "color", "background", "background-color",
        "border-color", "border-style",
        "outline", "outline-color", "outline-style", "outline-width", "outline-offset",
        "box-shadow", "opacity", "cursor",
    };

    /// <summary>边框线型换成这几种不改边框宽度；<c>none</c> / <c>hidden</c> 会把边框宽度算成 0，盒子就缩了。</summary>
    private static readonly HashSet<string> VisibleLineStyles = new(StringComparer.Ordinal) { "solid", "dashed", "dotted" };

    private static readonly Regex InteractivePseudoClass = new(@":(hover|active|focus(-within|-visible)?)\b", RegexOptions.Compiled);

    [Fact]
    public void Hover_And_Focus_Rules_Only_Paint_They_Never_Change_Size()
    {
        var interactive = AppStructureCss.Rules()
            .Where(r => r.Selectors.Any(s => InteractivePseudoClass.IsMatch(s)))
            .ToList();

        // 防空转：扫不到悬停 / 聚焦规则（解析坏了、或选择器写法变了）时，下面的循环什么也不检查，测试会白白通过。
        Assert.Contains(interactive, r => r.Selectors.Any(s => s.Contains(":hover", StringComparison.Ordinal)));
        Assert.Contains(interactive, r => r.Selectors.Any(s => s.Contains(":focus", StringComparison.Ordinal)));

        foreach (var rule in interactive)
        {
            var selectors = string.Join(", ", rule.Selectors);
            foreach (var (property, value) in rule.Declarations)
            {
                Assert.True(
                    PaintOnly.Contains(property),
                    $"规则 `{selectors}` 在悬停 / 聚焦时改了 `{property}: {value}`。交互状态只许改外观"
                    + $"（{string.Join(" / ", PaintOnly.Order())}）：改了尺寸或位置，整行乃至下面所有行都会跟着鼠标上下跳。"
                    + "要「显现」一个东西，就让它一直占着位置、只改颜色（参见 `.ctx-input`：静止时边框和占位符是透明的，悬停才染上颜色）。");

                if (property == "border-style")
                {
                    Assert.True(
                        VisibleLineStyles.Contains(value),
                        $"规则 `{selectors}` 把 `border-style` 换成了 `{value}`：none / hidden 会让边框宽度变成 0，盒子随之缩小。只能在 solid / dashed / dotted 之间换。");
                }
            }
        }
    }

    /// <summary>
    /// 行高是一个固定的 px 值（表格行的 height 是最小高度，内容更高才撑开），且放得下各格的固定内容——
    /// 否则「固定」只是写在那里、实际还是内容说了算。
    /// 词条列 = 键名行 + 上下文行（两行都是固定高度），译文格 = 一个输入框，操作列 = 28px 图标按钮，都得在行高之内。
    /// </summary>
    [Fact]
    public void Row_Height_Is_A_Fixed_Value_That_Fits_The_Fixed_Content_Of_Every_Cell()
    {
        var row = Px(".lingua-matrix tbody tr", "height");
        var keyLine = Px(".lingua-key", "min-height");
        var contextLine = Px(".ctx-inline", "height");
        var translationInput = Px(".cell-input", "height");

        Assert.True(
            row >= keyLine + contextLine,
            $"行高 {row}px 放不下词条列的两行（键名行 {keyLine}px + 上下文行 {contextLine}px = {keyLine + contextLine}px）：" +
            "词条列会把这一行撑开，行高又由内容说了算。要么加大行高，要么收小这两行。");
        Assert.True(
            row >= translationInput,
            $"行高 {row}px 放不下译文格的输入框（{translationInput}px）。");
    }

    /// <summary>
    /// 键名行单行不换行：共享 / 自动上报的标签在窄屏下折到第二行，就是这一行 +24px。
    /// flex 子项默认不换行，<c>white-space: nowrap</c> 再管住键名本身；有人加上 <c>flex-wrap: wrap</c> 就破了。
    /// </summary>
    [Fact]
    public void Key_Line_Stays_On_One_Line_Whatever_The_Width()
    {
        Assert.Equal("flex", Declared(".lingua-key", "display"));
        Assert.Equal("nowrap", Declared(".lingua-key", "white-space"));

        var wrapping = AppStructureCss.Rules()
            .Where(r => r.Selectors.Contains(".lingua-key", StringComparer.Ordinal))
            .Where(r => r.Declarations.TryGetValue("flex-wrap", out var wrap) && wrap != "nowrap")
            .ToList();
        Assert.True(wrapping.Count == 0, "`.lingua-key` 不能设 flex-wrap（非 nowrap）：窄屏下标签会折到第二行，把这一行撑高。");
    }

    /// <summary>
    /// 未保存格子的「保存 / 撤销」脱离文档流：它出现与否都不占位。
    /// 以前是输入框下面多出一条按钮栏（+32px），改一格、点别处，下面所有行都被推下去一截。
    /// </summary>
    [Fact]
    public void Unsaved_Cell_Tools_Are_Out_Of_Flow()
    {
        Assert.Equal("absolute", Declared(".cell-tools", "position"));
    }

    /// <summary>
    /// 「长度 ≤」前缀与上下文占位符同一套显隐：静止时只把颜色设为透明（保留占位，不改尺寸），
    /// 悬停整行或聚焦长度输入框时才显出；已有上限（.has-value）与触摸屏常驻显出。
    /// 不能靠 display / visibility 隐藏——那会改变尺寸或让键盘聚焦时看不见。
    /// </summary>
    [Fact]
    public void Length_Limit_Label_Is_Revealed_On_Row_Hover_Or_Focus_Instead_Of_Always_Visible()
    {
        var rules = AppStructureCss.Rules();
        var label = rules.Last(r => r.Media is null && r.Selectors.Contains(".ctx-limit-label", StringComparer.Ordinal));
        Assert.Equal("transparent", label.Declarations["color"]);
        Assert.False(label.Declarations.ContainsKey("display"));
        Assert.False(label.Declarations.ContainsKey("visibility"));

        Assert.Contains(rules, r => r.Media is null
                                    && r.Selectors.Contains(".lingua-matrix tbody tr:hover .ctx-limit-label", StringComparer.Ordinal)
                                    && r.Declarations.GetValueOrDefault("color") is not "transparent");
        Assert.Contains(rules, r => r.Media is null
                                    && r.Selectors.Contains(".lingua-matrix tbody tr .ctx-limit:focus-within .ctx-limit-label", StringComparer.Ordinal)
                                    && r.Declarations.GetValueOrDefault("color") is not "transparent");
        Assert.Contains(rules, r => r.Media is null
                                    && r.Selectors.Contains(".ctx-limit.has-value .ctx-limit-label", StringComparer.Ordinal)
                                    && r.Declarations.GetValueOrDefault("color") is not "transparent");
        Assert.Contains(rules, r => r.Media == "(hover: none)"
                                    && r.Selectors.Contains(".ctx-limit-label", StringComparer.Ordinal)
                                    && r.Declarations.GetValueOrDefault("color") is not "transparent");
    }

    // ------------------------------------------------------------------
    // 取值
    // ------------------------------------------------------------------

    /// <summary>顶层（不在 @media 里）规则里、选择器恰好是 <paramref name="selector"/> 的那些中，最后写了 <paramref name="property"/> 的值（后写的赢）。</summary>
    private static string Declared(string selector, string property)
    {
        var value = AppStructureCss.Rules()
            .Where(r => r.Media is null && r.Selectors.Contains(selector, StringComparer.Ordinal) && r.Declarations.ContainsKey(property))
            .Select(r => r.Declarations[property])
            .LastOrDefault();

        Assert.True(
            value is not null,
            $"app-structure.css 里没有 `{selector}` 的 `{property}`：行高固定所依赖的规则被删了或改了写法。");
        return value!;
    }

    /// <summary>必须是固定的 px 值：auto / % / em / 随内容变的单位，都会让行高重新由内容决定。</summary>
    private static double Px(string selector, string property)
    {
        var value = Declared(selector, property);
        var match = Regex.Match(value, @"^(\d+(?:\.\d+)?)px$");

        Assert.True(match.Success, $"`{selector}` 的 `{property}` 是 `{value}`：必须是固定的 px 值，否则行高又要跟着内容走。");
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }
}
