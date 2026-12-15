using System.Text.RegularExpressions;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Validation;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI.Chat;

namespace MASA.Lingua.AI.Services;

/// <summary>
/// 基于 Microsoft.Extensions.AI (IChatClient) 的专用翻译模型服务：
/// 1. 一条词条 × 一个目标语种一次请求，只发模型官方的翻译指令模板（见 <see cref="TranslationModelPrompts"/>），回复即译文；
/// 2. 只把本条源文案命中的 Glossary 术语与 MaxLength 长度约束写进提示词；
/// 3. 请求之间按 <see cref="LinguaAiOptions.MaxConcurrency"/> 有限并发，任何一条失败即取消其余请求，已完成的结果作为部分结果保留；
/// 4. 译文回来后用 DeterministicTranslationValidator 做占位符、长度、HTML 与术语自检，阻断级问题带着同一套约束让模型重写一次；
/// 5. 请求失败或返回内容无法使用时一律抛出 <see cref="AiTranslationException"/>，不会用任何本地替代内容兜底。
/// </summary>
public sealed class AiTranslationService(
    DeterministicTranslationValidator validator,
    ILogger<AiTranslationService> logger,
    IChatClient chatClient,
    IOptions<LinguaAiOptions> options) : IAiTranslationService
{
    // 部分推理模型会把思考过程以 <think>…</think> 夹在正文里，思考内容里常带 {count} 之类的花括号，必须先剥掉
    private static readonly Regex ThinkBlocks = new("<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex WhitespaceRuns = new(@"\s+");

    private readonly LinguaAiOptions _options = options.Value;

    /// <summary>在途模型请求数的上限（实例级；服务注册为单例，因此限制的是整个站点）。</summary>
    private readonly SemaphoreSlim _requestGate = new(Math.Max(1, options.Value.MaxConcurrency));

    // 注意：刻意不实现 IDisposable。SemaphoreSlim 只有在访问 AvailableWaitHandle 时才会分配等待句柄，这里没有，
    // 所以没有需要释放的非托管资源；而在容器关闭时 Dispose 它，反而会让仍在途的请求在 finally 里的 Release()
    // 抛 ObjectDisposedException（盖掉真正的失败原因）。随服务实例一起被 GC 回收即可。

    public async Task<IReadOnlyList<AiTranslationResultItem>> TranslateBatchAsync(
        string projectCode,
        string sourceCulture,
        IReadOnlyList<string> targetCultures,
        IReadOnlyList<AiTranslationRequestItem> items,
        IReadOnlyList<GlossaryTerm> glossaryTerms,
        CancellationToken ct = default)
    {
        var results = new List<AiTranslationResultItem>();
        if (items.Count == 0 || targetCultures.Count == 0)
        {
            return results;
        }

        // 工作单元 = (目标语种, 一条词条)：专用翻译模型只认单条翻译模板，不会按 id 批量返回。
        // 顺序即「语种声明顺序 × 词条顺序」，结果也按这个顺序汇总。
        var work = new List<(string Culture, AiTranslationRequestItem Item)>();
        foreach (var targetCulture in targetCultures)
        {
            if (string.Equals(sourceCulture, targetCulture, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var item in items)
            {
                work.Add((targetCulture, item));
            }
        }

        // 请求之间有限并发：同一时刻在途的模型请求数受 MaxConcurrency 限制（门是实例级的，服务是单例，
        // 所以限制的是整个站点而不是单次调用，多个管理员同时点批量补全也不会把模型端打爆）。
        // 任何一条失败：不再发起后面的请求，并取消在途请求（服务不可用时继续只会重复失败）；
        // 失败之前已完成的结果照常作为部分结果保留，由调用方写回。
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var outputs = new AiTranslationResultItem?[work.Count];
        var failures = new SortedDictionary<int, AiTranslationException>();
        var failureLock = new object();

        void RecordFailure(int index, Exception? inner, string message)
        {
            lock (failureLock)
            {
                // 取消其余请求之后，别的请求多半是因取消而中止（不记为失败）；只有真正失败的才会走到这里
                failures[index] = new AiTranslationException(message, inner, []);
            }

            stop.Cancel();
        }

        async Task RunAsync(int index)
        {
            var (culture, item) = work[index];
            try
            {
                await _requestGate.WaitAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                return; // 等位期间调用方取消，或前面的请求已失败：这一条不发起
            }

            try
            {
                stop.Token.ThrowIfCancellationRequested();

                var translated = await TranslateOneAsync(culture, item, glossaryTerms, stop.Token);
                if (translated is null)
                {
                    // 模型没给出可用译文：继续请求后面的词条只会重复失败
                    RecordFailure(
                        index,
                        null,
                        $"AI 服务调用失败（{DescribeTarget()}）：模型返回了空内容。请确认模型已加载并能正常回复。");
                    return;
                }

                outputs[index] = translated;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // 调用方取消，或别的请求失败后被取消：不是这一条自己的失败
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "AI 翻译请求失败：项目 {Project}，目标语种 {Culture}", projectCode, culture);
                RecordFailure(index, ex, Describe(ex));
            }
            finally
            {
                _requestGate.Release();
            }
        }

        await Task.WhenAll(Enumerable.Range(0, work.Count).Select(RunAsync));

        ct.ThrowIfCancellationRequested();

        for (var i = 0; i < work.Count; i++)
        {
            if (outputs[i] is { } translated)
            {
                results.Add(translated);
            }
        }

        if (failures.Count > 0)
        {
            // 同时失败多条时报最靠前的那条（与串行执行时第一个遇到的失败一致）
            var first = failures.First().Value;
            throw new AiTranslationException(first.Message, first.InnerException, results);
        }

        return results;
    }

    /// <summary>翻译一条词条的一个目标语种；返回 null 表示模型没给出可用译文（由调用方记为失败）。</summary>
    private async Task<AiTranslationResultItem?> TranslateOneAsync(
        string targetCulture,
        AiTranslationRequestItem item,
        IReadOnlyList<GlossaryTerm> glossaryTerms,
        CancellationToken ct)
    {
        // 只把本条源文案实际命中的术语注入提示词，避免术语库变大后浪费 token、稀释约束
        var relevantTerms = SelectRelevantTerms(item, glossaryTerms);

        var prompt = TranslationModelPrompts.Build(targetCulture, item, relevantTerms);
        var response = await chatClient.GetResponseAsync(prompt, NewChatOptions(), ct);
        var text = CleanTranslation(response.Text, item.SourceText);
        if (text.Length == 0)
        {
            return null;
        }

        // 校验只需要词条属性与命名空间编码（用于问题定位），这里用未跟踪的临时实体承载，不写库
        var tempEntry = new TranslationEntry
        {
            Id = item.EntryId,
            Namespace = new TranslationNamespace { Code = item.Namespace },
            Key = item.Key,
            SourceText = item.SourceText,
            Context = item.Context,
            MaxLength = item.MaxLength
        };

        var issues = validator.ValidateEntry(tempEntry, targetCulture, text, glossaryTerms);
        var draft = new TranslationDraft(item, tempEntry, text, issues);

        // 模型输出违反阻断级规则（占位符 / 长度 / HTML / 术语）时，带着同一套约束与上一版译文让它重写一次
        if (draft.Issues.Any(i => i.IsBlocking))
        {
            await TryRepairAsync(targetCulture, draft, relevantTerms, glossaryTerms, ct);
        }

        return new AiTranslationResultItem(item.EntryId, targetCulture, draft.Text, draft.Issues);
    }

    private sealed class TranslationDraft(
        AiTranslationRequestItem item,
        TranslationEntry entry,
        string text,
        IReadOnlyList<ValidationIssue> issues)
    {
        public AiTranslationRequestItem Item { get; } = item;

        public TranslationEntry Entry { get; } = entry;

        public string Text { get; set; } = text;

        public IReadOnlyList<ValidationIssue> Issues { get; set; } = issues;
    }

    /// <summary>
    /// 修复：同一套约束 + 上一版译文，让模型重写。
    /// 不单独附问题清单：提示词里的约束清单就是校验规则本身，模型不需要听一遍中文的诊断信息。
    /// </summary>
    private async Task TryRepairAsync(
        string targetCulture,
        TranslationDraft draft,
        IReadOnlyList<GlossaryTerm> relevantTerms,
        IReadOnlyList<GlossaryTerm> allTerms,
        CancellationToken ct)
    {
        try
        {
            var prompt = TranslationModelPrompts.Build(targetCulture, draft.Item, relevantTerms, previousTranslation: draft.Text);
            var response = await chatClient.GetResponseAsync(prompt, NewChatOptions(), ct);
            var fixedText = CleanTranslation(response.Text, draft.Item.SourceText);
            if (fixedText.Length == 0)
            {
                return;
            }

            var newIssues = validator.ValidateEntry(draft.Entry, targetCulture, fixedText, allTerms);

            // 仅当修复结果确实更好（阻断问题更少，或阻断数相同但总问题更少）时才采用
            var better = newIssues.Count(i => i.IsBlocking) < draft.Issues.Count(i => i.IsBlocking) ||
                         (newIssues.Count(i => i.IsBlocking) == draft.Issues.Count(i => i.IsBlocking) &&
                          newIssues.Count < draft.Issues.Count);
            if (better)
            {
                draft.Text = fixedText;
                draft.Issues = newIssues;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 修复只是锦上添花：失败时保留模型原本的译文（它是真实的模型输出），带着阻断问题交给调用方标为待复核
            logger.LogWarning(ex, "AI 译文自动修复重试失败，保留原译文并交由人工复核。");
        }
    }

    /// <summary>
    /// 仅挑选在本条源文案中命中的术语（命中判定与规则校验器一致）。
    /// </summary>
    private static IReadOnlyList<GlossaryTerm> SelectRelevantTerms(
        AiTranslationRequestItem item,
        IReadOnlyList<GlossaryTerm> glossaryTerms)
    {
        if (glossaryTerms.Count == 0)
        {
            return glossaryTerms;
        }

        var hit = GlossaryMatcher.FindMatchedTerms(item.SourceText, glossaryTerms);
        return hit.Count == 0 ? [] : glossaryTerms.Where(hit.Contains).ToList();
    }

    /// <summary>
    /// 把翻译模型的回复整理成译文：剥掉 &lt;think&gt; 块与首尾空白；整段被 ``` 围栏包起来时去掉围栏
    /// （源文案本身带围栏时保持原样，它的译文理应也带）。返回空串表示没有可用的译文。
    /// </summary>
    private static string CleanTranslation(string? reply, string source)
    {
        var text = ThinkBlocks.Replace(reply ?? string.Empty, string.Empty).Trim();

        // 思考块被输出上限截断（只有开头、没有结尾）时，剩下的全是思考过程，不能当成译文写进去
        if (text.Contains("<think>", StringComparison.OrdinalIgnoreCase) &&
            !source.Contains("<think>", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (text.Length >= 6 &&
            text.StartsWith("```", StringComparison.Ordinal) &&
            text.EndsWith("```", StringComparison.Ordinal) &&
            !source.Contains("```", StringComparison.Ordinal))
        {
            // 第一行是围栏（可能带语言标记），最后三个字符是收尾围栏
            var firstLineEnd = text.IndexOf('\n');
            if (firstLineEnd > 0)
            {
                text = text[(firstLineEnd + 1)..^3].Trim();
            }
        }

        return text;
    }

    /// <summary>
    /// 每次请求新建 <see cref="ChatOptions"/>：配置项没填时取 Hy-MT3 官方推荐的采样参数。
    /// </summary>
    private ChatOptions NewChatOptions()
    {
        var chatOptions = new ChatOptions
        {
            Temperature = _options.Temperature ?? LinguaAiOptions.DefaultTemperature,
            TopP = _options.TopP ?? LinguaAiOptions.DefaultTopP,
            MaxOutputTokens = _options.MaxOutputTokens ?? LinguaAiOptions.DefaultMaxOutputTokens
        };

        if (_options.TopK is { } topK)
        {
            // Microsoft.Extensions.AI 的 ChatOptions.TopK 不会写进 OpenAI 兼容请求体（适配器没有映射它），
            // 所以通过 RawRepresentationFactory 交一份 SDK 原生选项，用 Patch 给请求体补上 top_k 字段
            chatOptions.RawRepresentationFactory = _ => CreateRawOptionsWithTopK(topK);
        }

        return chatOptions;
    }

#pragma warning disable SCME0001 // JsonPatch 是 System.ClientModel 的实验性 API：这里只用它给请求体补一个字段
    private static ChatCompletionOptions CreateRawOptionsWithTopK(int topK)
    {
        var raw = new ChatCompletionOptions();
        raw.Patch.Set("$.top_k"u8, topK);
        return raw;
    }
#pragma warning restore SCME0001

    /// <summary>把异常变成能直接给用户看的一句话，带上模型与服务地址，方便一眼看出是哪套配置出了问题。</summary>
    private string Describe(Exception ex)
    {
        var reason = ex switch
        {
            // 逐条请求：慢通常是模型端在排队（本地模型常把并发请求串行处理，排队时间也算进超时）或首次加载
            OperationCanceledException =>
                "请求超时，模型响应太慢。可以调大 Lingua:AI:RequestTimeoutSeconds，或把 Lingua:AI:MaxConcurrency 调到 1 后重试。",
            AggregateException { InnerExceptions.Count: > 0 } retried => DescribeRetries(retried),
            _ => Preview(ex.Message, 300)
        };

        return $"AI 服务调用失败（{DescribeTarget()}）：{reason}";
    }

    /// <summary>
    /// OpenAI SDK 的重试策略耗尽后会抛 <see cref="AggregateException"/>，它的 Message 把每次失败的原因逐条拼在一起
    /// （连不上服务时通常是同一句话重复 N 遍）。这里去重，只告诉用户尝试了几次、真正的原因是什么。
    /// </summary>
    private static string DescribeRetries(AggregateException aggregate)
    {
        var attempts = aggregate.Flatten().InnerExceptions;
        var reasons = attempts.Select(e => Preview(e.Message, 200)).Distinct().ToList();
        return $"连续尝试 {attempts.Count} 次均失败：{string.Join("；", reasons)}";
    }

    private string DescribeTarget()
    {
        var model = string.IsNullOrWhiteSpace(_options.ModelId) ? "未指定模型" : _options.ModelId;
        return Uri.TryCreate(_options.Endpoint, UriKind.Absolute, out var uri)
            ? $"{model} @ {uri.Authority}"
            : model;
    }

    private static string Preview(string text, int maxLength = 120)
    {
        var flat = WhitespaceRuns.Replace(text, " ").Trim();
        return flat.Length <= maxLength ? flat : flat[..maxLength] + "…";
    }
}
