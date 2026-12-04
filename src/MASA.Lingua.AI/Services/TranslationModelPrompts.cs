using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Validation;

namespace MASA.Lingua.AI.Services;

/// <summary>
/// 专用翻译模型（Hy-MT3 等）的提示词。这类模型按固定的翻译指令模板训练、没有默认系统提示词，
/// 也不会遵循「只返回 JSON」之类的格式指令，所以这里只产出模型官方文档公布的三种模板（英文列，目标语言写全称），回复即译文：
/// <list type="bullet">
/// <item><b>Default Translation</b>：没有任何额外约束时；</item>
/// <item><b>Terminology</b>：只有「必须译为」的术语约束时（"X translates to Y"）；</item>
/// <item><b>Personalization</b>：其余约束（上下文、占位符、HTML 标签、长度、禁译 / 禁用译法……）逐条写进 [Translation Tasks]。</item>
/// </list>
/// 模板原文见 https://huggingface.co/tencent/Hy-MT3-7B 的「Hy-MT3 Translation Task Instruction Examples」。
/// 文档里模板文字上的 Markdown 加粗 / 斜体只是排版，不属于提示词本身。
/// 换行统一用 \n：提示词是发给模型的文本，不能随运行平台变化。
/// </summary>
internal static class TranslationModelPrompts
{
    /// <summary>
    /// 为一条词条 × 一个目标语种生成提示词。
    /// <paramref name="previousTranslation"/> 不为空表示这是修复请求：上一版译文违反了校验规则，约束照旧并要求重写。
    /// </summary>
    public static string Build(
        string targetCulture,
        AiTranslationRequestItem item,
        IReadOnlyList<GlossaryTerm> relevantTerms,
        string? previousTranslation = null)
    {
        var language = AiLanguageNames.For(targetCulture);
        var source = item.SourceText;
        var glossary = GlossaryDirectives.From(relevantTerms, targetCulture);

        // 术语里「必须译为」可以单独走 Terminology 模板，所以各类约束先分开收集，最后再决定用哪个模板
        var context = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.Context))
        {
            context.Add($"Take the following context into account: {item.Context.Trim()}");
        }

        var keepAsIs = glossary.Keep
            .Select(term => $"Do not translate \"{term}\"; keep it exactly as \"{term}\".")
            .ToList();

        var forbidden = glossary.Forbidden
            .Select(f => $"Never translate \"{f.Term}\" as {string.Join(", ", f.Banned.Select(w => $"\"{w}\""))}.")
            .ToList();

        var format = new List<string>();
        var placeholders = DeterministicTranslationValidator.ExtractPlaceholders(source)
            .Order(StringComparer.Ordinal)
            .Select(name => $"{{{name}}}")
            .ToList();
        if (placeholders.Count > 0)
        {
            format.Add($"Keep these placeholders exactly as written, without translating or changing them: {string.Join(", ", placeholders)}.");
        }

        var htmlTags = DeterministicTranslationValidator.ExtractHtmlTags(source);
        if (htmlTags.Count > 0)
        {
            format.Add($"Keep these HTML tags exactly as written and in the same order: {string.Join(", ", htmlTags)}.");
        }

        if (item.MaxLength is > 0 and var maxLength)
        {
            format.Add($"The translation must not be longer than {maxLength} characters.");
        }

        var repair = new List<string>();
        if (previousTranslation is not null)
        {
            repair.Add($"A previous translation, \"{previousTranslation}\", broke the requirements above. Write a corrected translation.");
        }

        if (context.Count + keepAsIs.Count + forbidden.Count + format.Count + repair.Count == 0)
        {
            return glossary.Translations.Count == 0
                ? Default(language, source)
                : Terminology(language, source, glossary.Translations);
        }

        var translateAs = glossary.Translations
            .Select(t => $"Translate \"{t.Term}\" as \"{t.Target}\".")
            .ToList();

        // 任务清单的顺序：上下文 → 术语（保留原样 / 必须译为 / 禁用译法）→ 占位符、标签、长度 → 修复说明
        return Personalization(language, source, [.. context, .. keepAsIs, .. translateAs, .. forbidden, .. format, .. repair]);
    }

    /// <summary>官方「Default Translation」模板。</summary>
    internal static string Default(string language, string source) =>
        $"Translate the following text into {language}. " +
        "Note that you should only output the translated result without any additional explanation:\n\n" +
        source;

    /// <summary>官方「Terminology」模板：先列出「X translates to Y」，再给出翻译指令。</summary>
    internal static string Terminology(string language, string source, IReadOnlyList<(string Term, string Target)> translations) =>
        "Reference the following translations:\n" +
        string.Join("\n", translations.Select(t => $"{t.Term} translates to {t.Target}")) +
        "\n\n" +
        $"Translate the following text into {language}. " +
        "Note that you must ONLY output the translated result without any additional explanation:\n\n" +
        source;

    /// <summary>
    /// 官方「Personalization」模板：约束逐条编号写进 [Translation Tasks]，最后一条固定是「把 [Source Text] 翻译成目标语言」。
    /// 官方模板没有「只输出译文」这一句，这里作为一条普通的任务偏好补上，防止小模型在译文前后加说明。
    /// </summary>
    internal static string Personalization(string language, string source, IReadOnlyList<string> tasks)
    {
        var numbered = tasks
            .Append("Only output the translated result without any additional explanation.")
            .Append($"Translate the [Source Text] into {language}.")
            .Select((task, index) => $"{index + 1}. {task}");

        return $"[Source Text]\n{source}\n\n[Translation Tasks]\n{string.Join("\n", numbered)}";
    }

    /// <summary>本词条命中的术语里，对目标语种真正有话可说的那部分。</summary>
    private sealed class GlossaryDirectives
    {
        public List<string> Keep { get; } = [];

        public List<(string Term, string Target)> Translations { get; } = [];

        public List<(string Term, List<string> Banned)> Forbidden { get; } = [];

        public static GlossaryDirectives From(IReadOnlyList<GlossaryTerm> terms, string targetCulture)
        {
            var directives = new GlossaryDirectives();
            foreach (var term in terms)
            {
                if (term.DoNotTranslate)
                {
                    directives.Keep.Add(term.SourceTerm);
                    continue;
                }

                if (term.TargetTranslations.TryGetValue(targetCulture, out var target) && !string.IsNullOrWhiteSpace(target))
                {
                    directives.Translations.Add((term.SourceTerm, target));
                }

                if (term.ForbiddenTranslations.TryGetValue(targetCulture, out var banned))
                {
                    var usable = banned.Where(w => !string.IsNullOrWhiteSpace(w)).ToList();
                    if (usable.Count > 0)
                    {
                        directives.Forbidden.Add((term.SourceTerm, usable));
                    }
                }
            }

            return directives;
        }
    }
}
