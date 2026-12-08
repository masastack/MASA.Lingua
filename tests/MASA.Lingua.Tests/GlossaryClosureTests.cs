using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Publishing;
using MASA.Lingua.Core.Validation;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>阶段 4：术语库闭环中的纯规则部分 —— 禁用译法 / 可接受变体、不翻译词的词边界、匹配去重、遵循率、共享影响面。</summary>
public sealed class GlossaryClosureTests
{
    private static GlossaryTerm Term(string source, string? en = null, string[]? variants = null, string[]? forbidden = null,
        bool dnt = false, bool caseSensitive = false)
    {
        var t = new GlossaryTerm { SourceTerm = source, DoNotTranslate = dnt, CaseSensitive = caseSensitive };
        if (en is not null) t.TargetTranslations["en-US"] = en;
        if (variants is not null) t.AcceptedVariants["en-US"] = variants.ToList();
        if (forbidden is not null) t.ForbiddenTranslations["en-US"] = forbidden.ToList();
        return t;
    }

    // --- 规则（纯逻辑）-------------------------------------------------------

    [Fact]
    public void Rules_Should_Accept_Standard_Or_Variant_And_Flag_Missing_Standard()
    {
        var term = Term("工作台", "Workspace", variants: ["Work space"]);

        Assert.True(GlossaryRules.Evaluate(term, "en-US", "Open the Workspace").Followed);
        Assert.True(GlossaryRules.Evaluate(term, "en-US", "Open the work space").Followed); // 变体 + 忽略大小写

        var miss = GlossaryRules.Evaluate(term, "en-US", "Open the dashboard");
        Assert.True(miss.Applies);
        var v = Assert.Single(miss.Violations);
        Assert.Equal(GlossaryRules.TermMismatch, v.RuleCode);
        Assert.Contains("Work space", v.Message); // 提示里带出可接受变体

        // 没有该语种的约束：不适用，不计入遵循率
        Assert.False(GlossaryRules.Evaluate(term, "ja-JP", "なんでも").Applies);
    }

    [Fact]
    public void Rules_Should_Flag_Forbidden_Words_Even_With_Standard_Present_Using_Word_Boundary()
    {
        var term = Term("工作台", "Workspace", forbidden: ["Dashboard", "Work"]);

        // 禁用词出现即违规，即使同时含标准译法
        var both = GlossaryRules.Evaluate(term, "en-US", "Workspace dashboard");
        var f = Assert.Single(both.Violations);
        Assert.Equal(GlossaryRules.ForbiddenTerm, f.RuleCode);
        Assert.Equal(IssueSeverity.Error, f.Severity);
        Assert.Equal("Workspace", f.SuggestedFix);

        // 拉丁词按词边界：禁用 "Work" 不误伤 "Workspace"
        Assert.True(GlossaryRules.Evaluate(term, "en-US", "Open Workspace").Followed);
        Assert.False(GlossaryRules.Evaluate(term, "en-US", "Open Workspace to Work").Followed);

        // 只有禁用译法、没有标准译法也成立
        var onlyForbidden = Term("提交", forbidden: ["Commit"]);
        Assert.True(GlossaryRules.Evaluate(onlyForbidden, "en-US", "Submit").Followed);
        Assert.False(GlossaryRules.Evaluate(onlyForbidden, "en-US", "Commit now").Followed);
    }

    [Fact]
    public void Rules_Should_Require_Dnt_Source_Term_And_Mark_Forbidden_As_Blocking()
    {
        var dnt = Term("Lingua", dnt: true);
        Assert.True(GlossaryRules.Evaluate(dnt, "en-US", "Welcome to Lingua").Followed);
        Assert.Equal(GlossaryRules.DntViolation,
            Assert.Single(GlossaryRules.Evaluate(dnt, "en-US", "Welcome").Violations).RuleCode);

        var entry = new TranslationEntry { Namespace = new TranslationNamespace { Code = "n" }, Key = "k", SourceText = "打开工作台" };
        var issues = new DeterministicTranslationValidator()
            .ValidateEntry(entry, "en-US", "Open dashboard", [Term("工作台", "Workspace", forbidden: ["dashboard"])]);
        Assert.Contains(issues, i => i.RuleCode == GlossaryRules.ForbiddenTerm && i.IsBlocking);
        Assert.Contains(issues, i => i.RuleCode == GlossaryRules.TermMismatch && i.IsBlocking); // 术语违规都阻断
    }

    [Fact]
    public void Rules_Should_Match_Dnt_Term_At_Word_Boundary_Only()
    {
        // 整词出现：遵循；不区分大小写时小写也算保留
        var dnt = Term("Lingua", dnt: true);
        Assert.True(GlossaryRules.Evaluate(dnt, "en-US", "Welcome to Lingua").Followed);
        Assert.True(GlossaryRules.Evaluate(dnt, "en-US", "welcome to lingua").Followed);

        // 子串不算保留：LinguaPhone 判违规（与禁用译法同口径）
        Assert.False(GlossaryRules.Evaluate(dnt, "en-US", "Welcome to LinguaPhone").Followed);

        // 区分大小写时，小写不算保留
        var cs = Term("Lingua", dnt: true, caseSensitive: true);
        Assert.False(GlossaryRules.Evaluate(cs, "en-US", "welcome to lingua").Followed);

        // 中日韩 DNT 术语仍按子串匹配
        var cjk = Term("灵格", dnt: true);
        Assert.True(GlossaryRules.Evaluate(cjk, "en-US", "灵格出品").Followed);
    }

    [Fact]
    public void Matcher_Should_Dedupe_Overlapping_Matches_Longest_First()
    {
        // 等长重叠（中日韩按子串命中）：只有先声明的「工作台设」命中，「台设置」不在该处重复命中
        var equal = new List<GlossaryTerm> { Term("工作台设"), Term("台设置") };
        Assert.Equal(["工作台设"], GlossaryMatcher.FindMatchedTerms("工作台设置", equal).Select(t => t.SourceTerm));

        // 嵌套去重回归：短术语在其它位置的命中不受影响
        var nested = new List<GlossaryTerm> { Term("结算"), Term("结算中心") };
        Assert.Equal(["结算", "结算中心"],
            GlossaryMatcher.FindMatchedTerms("结算中心与结算", nested).Select(t => t.SourceTerm));

        // 跨位置回归：Workspace 只占一处，Work 在前一个位置的命中保留
        var latin = new List<GlossaryTerm> { Term("Work"), Term("Workspace") };
        Assert.Equal(["Work", "Workspace"],
            GlossaryMatcher.FindMatchedTerms("Work Workspace", latin).Select(t => t.SourceTerm));
    }

    // --- 遵循率与共享影响面 -----------------------------------------------------

    private static TranslationEntry Entry(string ns, string key, string source, params (string Culture, string Text)[] tr)
    {
        var e = new TranslationEntry { Namespace = new TranslationNamespace { Code = ns }, Key = key, SourceText = source };
        foreach (var (c, t) in tr)
        {
            e.Translations.Add(new TranslationValue { Culture = c, Text = t, Status = TranslationStatus.Approved });
        }

        return e;
    }

    [Fact]
    public void ComplianceCalculator_Should_Count_Only_Constrained_Hits_With_Translations()
    {
        var glossary = new List<GlossaryTerm> { Term("工作台", "Workspace", variants: ["Work space"], forbidden: ["Dashboard"]) };
        var entries = new[]
        {
            Entry("a", "ok", "打开工作台", ("en-US", "Open Workspace")),
            Entry("a", "variant", "进入工作台", ("en-US", "Enter work space")),
            Entry("a", "bad", "工作台设置", ("en-US", "Dashboard settings")),
            Entry("a", "missing", "返回工作台"),                          // 无译文：不计入
            Entry("a", "unrelated", "确定", ("en-US", "OK")),             // 没命中术语：不计入
        };

        var result = GlossaryComplianceCalculator.Compute(entries, ["zh-CN", "en-US", "ja-JP"], "zh-CN", glossary);

        Assert.DoesNotContain(result, r => r.Culture == "zh-CN"); // 源语种不统计
        var en = Assert.Single(result, r => r.Culture == "en-US");
        Assert.Equal(3, en.Checked);
        Assert.Equal(2, en.Followed);
        Assert.Equal(66, en.Percent);

        var ja = Assert.Single(result, r => r.Culture == "ja-JP");
        Assert.Equal(0, ja.Checked);
        Assert.Null(ja.Percent);
    }

    [Fact]
    public void SharedImpact_Should_Count_Inheriting_And_Overriding_Projects()
    {
        Project Project(string code, string[] shared, params (string Ns, string Key)[] own)
        {
            var p = new Project { Code = code, SharedNamespaceCodes = shared.ToList() };
            foreach (var group in own.GroupBy(o => o.Ns))
            {
                var ns = new TranslationNamespace { Code = group.Key };
                ns.Entries.AddRange(group.Select(o => Entry(o.Ns, o.Key, "x")));
                p.Namespaces.Add(ns);
            }

            return p;
        }

        ProjectImpact Impact(Project p) => new(
            p.Code,
            p.SharedNamespaceCodes,
            p.Namespaces.Select(n => new ImpactNamespace(n.Code, n.IsShared, n.Entries.Select(e => e.Key).ToHashSet(StringComparer.Ordinal))).ToList());

        var projects = new[]
        {
            Project("a", ["common"]),
            Project("b", ["common"], ("common", "ok")),   // 覆盖了 common.ok
            Project("c", ["common"], ("common", "other")), // 同命名空间但不同 Key：没覆盖
            Project("d", ["errors"], ("common", "ok")),    // 没继承 common：不算
        };

        var impact = SharedImpact.Compute(projects.Select(Impact), "common", "ok");
        Assert.Equal(3, impact.InheritingProjects);
        Assert.Equal(1, impact.OverridingProjects);
        Assert.Equal(["b"], impact.OverridingProjectCodes);
    }
}
