namespace MASA.Lingua.Core.Domain;

/// <summary>
/// 译文被置为「待复核」时写入的备注。仓储写入与管理后台展示共用同一份文案，避免两边各写一遍而对不上。
/// </summary>
public static class TranslationReviewComments
{
    /// <summary>源文案变更导致译文过时。</summary>
    public const string StaleSource = "源文案已变更，请重新确认译文";

    /// <summary>上下文说明变更导致 AI 译文不再可信。</summary>
    public const string StaleContext = "上下文说明已变更，请重新确认译文";
}
