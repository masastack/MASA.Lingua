using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 上下文说明变更 → AI 译文失效。语义由 <see cref="FakeLinguaRepository"/> 承载（它与
/// <c>EfCoreLinguaRepository</c> 的写入语义对齐）；真实仓储没有数据库测试基础设施，端到端仍需手工验证。
/// </summary>
public sealed class ContextInvalidationTests
{
    private const string Project = "shop";
    private const string Ns = "order";
    private const string Key = "apply";

    private static async Task<FakeLinguaRepository> SeedAsync(string context)
    {
        var repo = new FakeLinguaRepository();
        await repo.CreateProjectAsync(Project, "zh-CN");
        await repo.UpsertEntryAsync(
            Project,
            Ns,
            Key,
            "应用",
            context,
            maxLength: EntryMaxLengthUpdate.Keep,
            translations: new Dictionary<string, string>
            {
                ["en-US"] = "Apply",
                ["ja-JP"] = "適用"
            },
            status: TranslationStatus.AiTranslated,
            acknowledgeIssues: true);

        // 日语译文改成「人工已审核」，用来证明上下文变更不会动人工确认过的译文
        await repo.UpsertEntryAsync(
            Project,
            Ns,
            Key,
            "应用",
            context: null,
            maxLength: EntryMaxLengthUpdate.Keep,
            translations: new Dictionary<string, string> { ["ja-JP"] = "適用" },
            status: TranslationStatus.Approved,
            acknowledgeIssues: true);

        return repo;
    }

    private static TranslationValue Value(TranslationEntry entry, string culture) =>
        entry.Translations.Single(t => string.Equals(t.Culture, culture, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task Changing_The_Context_Marks_Ai_Translations_As_NeedsReview_And_Leaves_Approved_Alone()
    {
        var repo = await SeedAsync("本条中的『应用』是动词");

        var saved = await repo.UpsertEntryAsync(Project, Ns, Key, "应用", "本条中的『应用』是动词，译为 Apply", EntryMaxLengthUpdate.Keep);

        var ai = Value(saved, "en-US");
        Assert.Equal(TranslationStatus.NeedsReview, ai.Status);
        Assert.Equal(TranslationReviewComments.StaleContext, ai.ReviewComment);

        var approved = Value(saved, "ja-JP");
        Assert.Equal(TranslationStatus.Approved, approved.Status);
    }

    [Fact]
    public async Task Keeping_The_Context_Does_Not_Touch_Any_Translation()
    {
        var repo = await SeedAsync("本条中的『应用』是动词");

        var saved = await repo.UpsertEntryAsync(Project, Ns, Key, "应用", context: null, maxLength: EntryMaxLengthUpdate.Keep);

        Assert.Equal(TranslationStatus.AiTranslated, Value(saved, "en-US").Status);
        Assert.Equal(TranslationStatus.Approved, Value(saved, "ja-JP").Status);
    }

    [Fact]
    public async Task Clearing_The_Context_Also_Invalidates_Ai_Translations()
    {
        var repo = await SeedAsync("本条中的『应用』是动词");

        var saved = await repo.UpsertEntryAsync(Project, Ns, Key, "应用", context: string.Empty, maxLength: EntryMaxLengthUpdate.Keep);

        Assert.Equal(string.Empty, saved.Context);
        Assert.Equal(TranslationStatus.NeedsReview, Value(saved, "en-US").Status);
        Assert.Equal(TranslationReviewComments.StaleContext, Value(saved, "en-US").ReviewComment);
    }

    [Fact]
    public async Task Ai_Writeback_Never_Overwrites_The_Context()
    {
        var repo = await SeedAsync("本条中的『应用』是动词");
        await repo.UpsertEntryAsync(Project, Ns, Key, "应用", "管理员刚改过的新约束", EntryMaxLengthUpdate.Keep);

        var saved = await repo.UpsertTranslationsBatchAsync(Project, [
            new TranslationUpsertBatchItem(
                Ns,
                Key,
                "应用",
                MaxLength: null,
                Translations: new Dictionary<string, string> { ["en-US"] = "Apply" },
                Status: TranslationStatus.AiTranslated,
                ContextUsed: "本条中的『应用』是动词")
        ]);

        var entry = Assert.Single(saved);
        Assert.Equal("管理员刚改过的新约束", entry.Context);
    }

    [Fact]
    public async Task Ai_Writeback_Based_On_A_Stale_Context_Only_Reaches_NeedsReview()
    {
        var repo = await SeedAsync("本条中的『应用』是动词");
        await repo.UpsertEntryAsync(Project, Ns, Key, "应用", "管理员刚改过的新约束", EntryMaxLengthUpdate.Keep);

        var saved = await repo.UpsertTranslationsBatchAsync(Project, [
            new TranslationUpsertBatchItem(
                Ns,
                Key,
                "应用",
                MaxLength: null,
                Translations: new Dictionary<string, string> { ["en-US"] = "Apply" },
                Status: TranslationStatus.AiTranslated,
                ContextUsed: "本条中的『应用』是动词")
        ]);

        var value = Value(Assert.Single(saved), "en-US");
        Assert.Equal(TranslationStatus.NeedsReview, value.Status);
        Assert.Equal(TranslationReviewComments.StaleContext, value.ReviewComment);
    }

    [Fact]
    public async Task Ai_Writeback_Based_On_The_Current_Context_Stays_Ai_Translated()
    {
        var repo = await SeedAsync("本条中的『应用』是动词");

        var saved = await repo.UpsertTranslationsBatchAsync(Project, [
            new TranslationUpsertBatchItem(
                Ns,
                Key,
                "应用",
                MaxLength: null,
                Translations: new Dictionary<string, string> { ["en-US"] = "Apply" },
                Status: TranslationStatus.AiTranslated,
                ContextUsed: "本条中的『应用』是动词")
        ]);

        Assert.Equal(TranslationStatus.AiTranslated, Value(Assert.Single(saved), "en-US").Status);
    }
}
