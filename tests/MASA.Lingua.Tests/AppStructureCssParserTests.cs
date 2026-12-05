using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// <see cref="AppStructureCss"/> 本身的测试：<c>ReducedMotionCssTests</c> / <c>MatrixRowHeightCssTests</c> 都靠它读样式表，
/// 解析漏读几条规则时，那两个守卫会对着少了东西的列表照样通过——所以先钉住解析器读对了。
/// </summary>
public sealed class AppStructureCssParserTests
{
    [Fact]
    public void Media_Blocks_Are_Flattened_And_Keep_Their_Condition()
    {
        var rules = AppStructureCss.Parse("""
            .a { color: red; }
            @media (hover:   none) {
              .b, .c { margin: 0; }
            }
            .d { top: 1px; }
            """);

        Assert.Collection(rules,
            a => { Assert.Null(a.Media); Assert.Equal([".a"], a.Selectors); },
            b => { Assert.Equal("(hover: none)", b.Media); Assert.Equal([".b", ".c"], b.Selectors); },
            d => { Assert.Null(d.Media); Assert.Equal([".d"], d.Selectors); });
    }

    [Fact]
    public void Keyframes_Steps_Are_Not_Mistaken_For_Rules()
    {
        var rules = AppStructureCss.Parse("""
            @keyframes spin { from { opacity: 0; } 50% { opacity: .5; } to { opacity: 1; } }
            .after { color: red; }
            """);

        var rule = Assert.Single(rules);
        Assert.Equal([".after"], rule.Selectors);
    }

    [Fact]
    public void Comments_Are_Stripped_And_Declarations_Normalized()
    {
        var rule = Assert.Single(AppStructureCss.Parse("""
            /* 注释 { 里面有花括号 } */
            .a {
              Color : RED ;
              margin:0   !IMPORTANT;
              /* border: 1px solid; */
              padding: 1px
                       2px;
            }
            """));

        Assert.Equal("RED", rule.Declarations["color"]);
        Assert.Equal("0 !important", rule.Declarations["margin"]);
        Assert.Equal("1px 2px", rule.Declarations["padding"]);
        Assert.False(rule.Declarations.ContainsKey("border"));
    }

    [Fact]
    public void Commas_Inside_Parentheses_Do_Not_Split_A_Selector()
    {
        var rule = Assert.Single(AppStructureCss.Parse("*:not(.a, .b *), .c::after { x: y; }"));

        Assert.Equal(["*:not(.a, .b *)", ".c::after"], rule.Selectors);
    }

    [Fact]
    public void An_Unclosed_Rule_Block_Fails_Loudly_Instead_Of_Being_Skipped()
    {
        Assert.Throws<InvalidOperationException>(() => AppStructureCss.Parse(".a { color: red;"));
    }

    /// <summary>
    /// 对着真实的样式表读一遍：已知的几条规则必须读得到、值读得对。
    /// 防的是「解析器对真实文件悄悄失灵」——此时上面几条小样本照样绿，守卫测试却已经在对着空列表空转。
    /// </summary>
    [Fact]
    public void Real_Stylesheet_Is_Read_Completely_Enough_For_The_Guards()
    {
        var rules = AppStructureCss.Rules();

        // 只验「读得到、读成了 px 值」，不钉具体数字：数字是设计取值，改它不该让解析器的测试失败
        Assert.Matches(@"^\d+px$", Last(".cell-input", "height"));
        Assert.Matches(@"^\d+px$", Last(".lingua-matrix tbody tr", "height"));
        Assert.Contains(rules, r => r.Media == "(hover: none)" && r.Selectors.Contains(".ctx-input"));
        Assert.Contains(rules, r => r.Media == "(prefers-reduced-motion: reduce)" && r.Declarations.ContainsKey("animation-duration"));
        // @keyframes 整块跳过：它的 `to` 不该以规则的身份出现
        Assert.DoesNotContain(rules, r => r.Selectors.Contains("to"));

        string Last(string selector, string property) =>
            rules.Last(r => r.Media is null && r.Selectors.Contains(selector) && r.Declarations.ContainsKey(property)).Declarations[property];
    }
}
