using System.Text.RegularExpressions;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// <c>app-structure.css</c> 里 <c>@media (prefers-reduced-motion: reduce)</c> 的兜底规则。
/// <para>
/// 背景：这条规则原先是 <c>*, *::before, *::after { animation-duration: 0.01ms !important }</c>——只压时长、不限次数。
/// 无限循环的动画因此以 0.01ms 一圈永远「在播」，表现为冻在页面加载那一刻的某一帧（每次打开冻的位置还不一样）：
/// Masa 的转圈只剩一段静止的弧线、不确定态进度条停在半路、骨架屏的流光卡在半途。
/// 开了系统「减少动态效果」的用户看到的，就是一个像卡死了的加载提示，而这没有任何编译 / 运行期信号。
/// </para>
/// <para>
/// 所以钉住这条规则的形状：动画压成瞬时的同时必须只播一次；转圈 / 进度条被排除在外（它们是「正在忙」的唯一信号）；
/// 过渡仍然对所有元素压成瞬时。真实浏览器里的行为（转圈、进度条照转，骨架屏静止）在改动时已用
/// <c>prefers-reduced-motion</c> 模拟逐个动画实测过；这里守的是规则本身不被「顺手简化」回去。
/// </para>
/// </summary>
public sealed class ReducedMotionCssTests
{
    /// <summary>必须被排除在动画压缩之外的忙碌指示：Masa 的两个进度组件（MButton 的 Loading 态里放的是前者）。</summary>
    private static readonly string[] Indicators = [".m-progress-circular", ".m-progress-linear"];

    /// <summary>压时长必须同时限次数：否则无限循环的动画会冻在随机一帧。</summary>
    [Fact]
    public void Animation_Collapse_Plays_Exactly_Once()
    {
        foreach (var rule in AnimationRules())
        {
            Assert.Equal("0.01ms !important", rule.Declarations["animation-duration"]);
            Assert.True(
                rule.Declarations.TryGetValue("animation-iteration-count", out var count) && count == "1 !important",
                $"规则 `{string.Join(", ", rule.Selectors)}` 把 animation-duration 压成了 0.01ms，却没有同时写 "
                + "`animation-iteration-count: 1 !important`：无限循环的动画会以 0.01ms 一圈永远「在播」，"
                + "冻在随机一帧（转圈只剩一段静止的弧线、骨架屏的流光卡在半途）。");
        }
    }

    /// <summary>
    /// 转圈 / 进度条是「正在忙」的唯一信号：压缩动画的规则必须把它们连同内部元素（svg、圆环、进度条的 long / short）排除在外。
    /// </summary>
    [Fact]
    public void Progress_Indicators_Are_Excluded_From_The_Animation_Collapse()
    {
        foreach (var selector in AnimationRules().SelectMany(r => r.Selectors))
        {
            var excluded = NotArguments(selector);
            foreach (var indicator in Indicators)
            {
                Assert.True(
                    excluded.Contains(indicator) && excluded.Contains(indicator + " *"),
                    $"选择器 `{selector}` 没有把 `{indicator}` 及其内部元素（`{indicator} *`）排除在动画压缩之外："
                    + "开了系统「减少动态效果」的用户会看到卡死的加载提示。应写成 `*:not(" + string.Join(", ", Indicators.SelectMany(i => new[] { i, i + " *" })) + ")`。");
            }
        }
    }

    /// <summary>伪元素也要压：Masa 骨架屏的流光是 <c>.m-skeleton-loader__bone::after</c> 上的无限动画。</summary>
    [Fact]
    public void Animation_Collapse_Covers_Pseudo_Elements()
    {
        var selectors = AnimationRules().SelectMany(r => r.Selectors).ToList();

        foreach (var pseudo in new[] { "::before", "::after" })
        {
            Assert.True(
                selectors.Any(s => s.EndsWith(pseudo, StringComparison.Ordinal)),
                $"动画压缩没有覆盖 `{pseudo}`：Masa 骨架屏的流光是 `.m-skeleton-loader__bone::after` 上的无限动画，"
                + $"漏掉伪元素它就不受「减少动态效果」约束，流光会一直流动。实际选择器：{string.Join(" | ", selectors)}");
        }
    }

    /// <summary>过渡不受上面的排除影响：仍然对所有元素（含伪元素）压成瞬时。</summary>
    [Fact]
    public void Transitions_Are_Still_Collapsed_For_Every_Element()
    {
        var rule = Assert.Single(Rules(), r => r.Declarations.ContainsKey("transition-duration"));

        Assert.Equal("0.01ms !important", rule.Declarations["transition-duration"]);
        Assert.True(
            rule.Selectors.ToHashSet(StringComparer.Ordinal).SetEquals(["*", "*::before", "*::after"]),
            $"过渡的压缩应作用于 `*, *::before, *::after`，实际是：{string.Join(", ", rule.Selectors)}");
    }

    // ------------------------------------------------------------------
    // 取规则：解析交给共用的 AppStructureCss，这里只挑出 reduced-motion 块里的那几条
    // ------------------------------------------------------------------

    /// <summary>reduced-motion 块里声明了 <c>animation-duration</c> 的规则（至少要有一条）。</summary>
    private static List<CssRule> AnimationRules()
    {
        var rules = Rules().Where(r => r.Declarations.ContainsKey("animation-duration")).ToList();
        Assert.True(rules.Count > 0, "reduced-motion 块里没有压缩 animation-duration 的规则：系统「减少动态效果」不再生效。");
        return rules;
    }

    /// <summary>
    /// <c>@media (prefers-reduced-motion: reduce)</c> 块里的全部规则（至少要有一条）。
    /// 块不存在时规则列表为空，这里直接让测试失败，免得下面的各项断言对着空列表空转通过。
    /// </summary>
    private static List<CssRule> Rules()
    {
        var rules = AppStructureCss.Rules()
            .Where(r => r.Media is not null && Regex.IsMatch(r.Media, @"^\(\s*prefers-reduced-motion\s*:\s*reduce\s*\)$"))
            .ToList();
        Assert.True(rules.Count > 0, "app-structure.css 里找不到 @media (prefers-reduced-motion: reduce) 兜底（或这个块里没有规则）。");
        return rules;
    }

    /// <summary>取出选择器里 <c>:not(…)</c> 括号内的各项（没有 <c>:not(</c> 则为空）。</summary>
    private static List<string> NotArguments(string selector)
    {
        var open = selector.IndexOf(":not(", StringComparison.Ordinal);
        if (open < 0)
        {
            return [];
        }

        var depth = 1;
        var from = open + ":not(".Length;
        var i = from;
        while (i < selector.Length && depth > 0)
        {
            depth += selector[i] switch { '(' => 1, ')' => -1, _ => 0 };
            i++;
        }

        return AppStructureCss.SplitSelectors(selector[from..(i - 1)]);
    }
}
