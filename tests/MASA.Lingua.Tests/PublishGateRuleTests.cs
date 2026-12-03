using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Publishing;
using MASA.Lingua.Core.Validation;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 发布门禁的判定口径：<see cref="PublishChecker.IsBlocking"/> 与 <see cref="PublishChecker.IsLiveTranslation"/>。
/// <para>
/// 这两个方法被发布器与词条矩阵页共用：内联在各处各写一遍时，策略开关一改就会出现
/// 「页面说没问题、发布却被拦」这种无从解释的分歧，所以口径本身要有测试钉住。
/// </para>
/// </summary>
public sealed class PublishGateRuleTests
{
    private static ValidationIssue Issue(string ruleCode, IssueSeverity severity = IssueSeverity.Error) =>
        new("order.payNow", "en-US", ruleCode, severity, "msg");

    [Theory]
    [InlineData("PLACEHOLDER_MISSING")]
    [InlineData("PLACEHOLDER_EXTRA")]
    [InlineData("MAX_LENGTH_EXCEEDED")]
    [InlineData("HTML_TAG_MISMATCH")]
    public void Error_Rules_Block_Only_When_Policy_Blocks_Errors(string ruleCode)
    {
        var issue = Issue(ruleCode);

        Assert.True(PublishChecker.IsBlocking(issue, new PublishPolicy { BlockOnErrors = true }));
        Assert.False(PublishChecker.IsBlocking(issue, new PublishPolicy { BlockOnErrors = false }));
    }

    [Theory]
    [InlineData(GlossaryRules.DntViolation, IssueSeverity.Error)]
    [InlineData(GlossaryRules.TermMismatch, IssueSeverity.Warning)]
    [InlineData(GlossaryRules.ForbiddenTerm, IssueSeverity.Error)]
    public void Glossary_Violations_Are_Governed_By_Their_Own_Switch(string ruleCode, IssueSeverity severity)
    {
        var issue = Issue(ruleCode, severity);
        // 关掉 Error 阻断不影响术语违规；术语自己的开关才决定它拦不拦
        var errorsOff = new PublishPolicy { BlockOnErrors = false, BlockOnGlossaryViolations = true };
        Assert.True(PublishChecker.IsBlocking(issue, errorsOff));

        var glossaryOff = new PublishPolicy { BlockOnErrors = true, BlockOnGlossaryViolations = false };
        Assert.False(PublishChecker.IsBlocking(issue, glossaryOff));
    }

    [Fact]
    public void Warnings_Never_Block()
    {
        // EMPTY_TRANSLATION 是「还没译」而不是「译错了」：它拉低完成度，但不该拦住整次发布
        var empty = Issue("EMPTY_TRANSLATION", IssueSeverity.Warning);
        Assert.False(PublishChecker.IsBlocking(empty, new PublishPolicy()));
    }

    [Theory]
    // 源语种永远不参与门禁
    [InlineData("zh-CN", "zh-CN", "支付 {amount} 元", true, TranslationStatus.Approved, false)]
    // 空译文不算「即将上线」
    [InlineData("en-US", "zh-CN", "   ", true, TranslationStatus.Approved, false)]
    [InlineData("en-US", "zh-CN", null, true, TranslationStatus.Approved, false)]
    // 状态进不了发布文件的不算
    [InlineData("en-US", "zh-CN", "Pay now", true, TranslationStatus.Draft, false)]
    [InlineData("en-US", "zh-CN", "Pay now", true, TranslationStatus.NeedsReview, false)]
    // 已审核 / AI 已译在默认策略下会上线
    [InlineData("en-US", "zh-CN", "Pay now", true, TranslationStatus.Approved, true)]
    [InlineData("en-US", "zh-CN", "Pay now", true, TranslationStatus.AiTranslated, true)]
    public void Live_Translations_Follow_Policy(
        string culture,
        string defaultCulture,
        string? text,
        bool blockErrors,
        TranslationStatus status,
        bool expected)
    {
        var policy = new PublishPolicy { BlockOnErrors = blockErrors };

        Assert.Equal(
            expected,
            PublishChecker.IsLiveTranslation(policy, culture, defaultCulture, text, status));
    }

    [Fact]
    public void All_Content_Policy_Makes_Every_Non_Empty_Translation_Live()
    {
        var policy = new PublishPolicy { Content = PublishContentMode.All };

        Assert.True(PublishChecker.IsLiveTranslation(
            policy, "en-US", "zh-CN", "Review text", TranslationStatus.NeedsReview));
        Assert.False(PublishChecker.IsLiveTranslation(
            policy, "en-US", "zh-CN", "", TranslationStatus.Draft));
    }
}
