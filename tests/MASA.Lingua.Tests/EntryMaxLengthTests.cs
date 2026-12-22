using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 词条「最大长度」的三态写入语义：<see cref="EntryMaxLengthUpdate.Keep"/> 不改 /
/// <see cref="EntryMaxLengthUpdate.Clear"/> 清成不限 / <see cref="EntryMaxLengthUpdate.Set"/> 改值。
/// 语义由 <see cref="FakeLinguaRepository"/> 承载（与 EfCoreLinguaRepository 对齐）：
/// 改长度上限只影响校验，不改写任何译文状态。
/// </summary>
public sealed class EntryMaxLengthTests
{
    private const string Project = "shop";
    private const string Ns = "order";
    private const string Key = "submit";

    private static async Task<FakeLinguaRepository> SeedAsync(int? maxLength)
    {
        var repo = new FakeLinguaRepository();
        await repo.CreateProjectAsync(Project, "zh-CN");
        await repo.UpsertEntryAsync(
            Project,
            Ns,
            Key,
            "提交",
            context: "按钮",
            maxLength is { } limit ? EntryMaxLengthUpdate.Set(limit) : EntryMaxLengthUpdate.Keep,
            translations: new Dictionary<string, string>
            {
                ["en-US"] = "Submit",
                ["ja-JP"] = "送信"
            },
            status: TranslationStatus.AiTranslated,
            acknowledgeIssues: true);

        return repo;
    }

    [Fact]
    public async Task Creating_With_Set_Applies_The_Limit()
    {
        var repo = await SeedAsync(12);

        var project = await repo.GetProjectByCodeAsync(Project);
        var entry = Assert.Single(project!.Namespaces.SelectMany(n => n.Entries));
        Assert.Equal(12, entry.MaxLength);
    }

    [Fact]
    public async Task Keep_Preserves_An_Existing_Limit()
    {
        var repo = await SeedAsync(12);

        var saved = await repo.UpsertEntryAsync(Project, Ns, Key, "提交", context: null, maxLength: EntryMaxLengthUpdate.Keep);

        Assert.Equal(12, saved.MaxLength);
    }

    [Fact]
    public async Task Clear_Removes_An_Existing_Limit()
    {
        var repo = await SeedAsync(12);

        var saved = await repo.UpsertEntryAsync(Project, Ns, Key, "提交", context: null, maxLength: EntryMaxLengthUpdate.Clear);

        Assert.Null(saved.MaxLength);
    }

    [Fact]
    public async Task Clear_On_A_New_Entry_Leaves_No_Limit()
    {
        var repo = new FakeLinguaRepository();
        await repo.CreateProjectAsync(Project, "zh-CN");

        var saved = await repo.UpsertEntryAsync(Project, Ns, Key, "提交", context: null, maxLength: EntryMaxLengthUpdate.Clear);

        Assert.Null(saved.MaxLength);
    }

    [Fact]
    public async Task Changing_The_Limit_Does_Not_Touch_Translation_Statuses()
    {
        var repo = await SeedAsync(20);

        // 上限改小到小于现有译文长度：只影响校验与发布门禁，不把现有译文打回待复核
        var saved = await repo.UpsertEntryAsync(Project, Ns, Key, "提交", context: null, maxLength: EntryMaxLengthUpdate.Set(3));

        Assert.Equal(3, saved.MaxLength);
        Assert.NotEmpty(saved.Translations);
        Assert.All(saved.Translations, t =>
        {
            Assert.Equal(TranslationStatus.AiTranslated, t.Status);
            Assert.Null(t.ReviewComment);
        });
    }

    [Fact]
    public void Set_Rejects_Non_Positive_Values()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EntryMaxLengthUpdate.Set(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => EntryMaxLengthUpdate.Set(-1));
    }
}
