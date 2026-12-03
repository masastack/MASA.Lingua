using System.Text;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Localization;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 创建项目与导入时直接指定默认语种（词条源文案的语种）的仓储层规则：
/// 新项目直接用指定值；已有项目 / 已有词条时同值是空操作，不同值拒绝且不写入任何数据；语种代码写错在碰库之前就拒绝。
/// </summary>
public sealed class DefaultCultureSelectionTests
{
    private static ReadOnlyMemory<byte> Bytes(string json) => Encoding.UTF8.GetBytes(json);

    // ---------------------------------------------------------------------
    // 创建项目
    // ---------------------------------------------------------------------

    [Fact]
    public async Task CreateProject_Should_Use_The_Requested_Default_Culture_And_List_It_First()
    {
        using var h = await LinguaRepoHarness.CreateAsync();

        var english = await h.Repo.CreateProjectAsync("dc-en", "en-US");
        Assert.Equal("en-US", english.DefaultCulture);
        Assert.Equal(["en-US", "zh-CN", "ja-JP"], english.SupportedCultures);

        // 写法不同（小写）会规范成标准代码；不在默认语种集合里的代码补进列表并排首位
        var korean = await h.Repo.CreateProjectAsync("dc-ko", "ko-kr");
        Assert.Equal("ko-KR", korean.DefaultCulture);
        Assert.Equal(["ko-KR", "zh-CN", "en-US", "ja-JP"], korean.SupportedCultures);

        // 不指定仍是 zh-CN，语种列表保持原样
        var plain = await h.Repo.CreateProjectAsync("dc-plain");
        Assert.Equal("zh-CN", plain.DefaultCulture);
        Assert.Equal(["zh-CN", "en-US", "ja-JP"], plain.SupportedCultures);

        // 读出来的与创建时一致（概览走缓存，创建后必须已失效）
        var overview = (await h.Repo.GetProjectOverviewsAsync()).Single(p => p.Code == "dc-en");
        Assert.Equal("en-US", overview.DefaultCulture);
        Assert.Equal(["en-US", "zh-CN", "ja-JP"], overview.SupportedCultures);
    }

    [Fact]
    public async Task CreateProject_Should_Be_Idempotent_For_The_Same_Default_And_Conflict_For_A_Different_One()
    {
        using var h = await LinguaRepoHarness.CreateAsync();

        var first = await h.Repo.CreateProjectIfAbsentAsync("dc-idem", "en-US");
        Assert.True(first.Created);

        // 同值（写法不同也算）= 空操作；不指定 = 沿用现状
        var same = await h.Repo.CreateProjectIfAbsentAsync("dc-idem", "en_us");
        Assert.False(same.Created);
        Assert.Equal("en-US", same.Project.DefaultCulture);
        var bare = await h.Repo.CreateProjectIfAbsentAsync("dc-idem");
        Assert.False(bare.Created);
        Assert.Equal("en-US", bare.Project.DefaultCulture);

        // 不同值：拒绝，并且告诉调用方现在的默认语种；项目配置没变
        var conflict = await Assert.ThrowsAsync<DefaultCultureConflictException>(() =>
            h.Repo.CreateProjectIfAbsentAsync("dc-idem", "ja-JP"));
        Assert.Equal("en-US", conflict.CurrentDefaultCulture);
        Assert.Contains("en-US", conflict.Message);
        var summary = await h.Repo.GetProjectSummaryAsync("dc-idem");
        Assert.Equal("en-US", summary!.DefaultCulture);
        Assert.Equal(["en-US", "zh-CN", "ja-JP"], summary.SupportedCultures);
    }

    [Fact]
    public async Task CreateProject_Should_Reject_An_Unknown_Default_Culture_Before_Touching_The_Database()
    {
        using var h = await LinguaRepoHarness.CreateAsync();

        // 精确类型 LinguaValidationException：写错语种代码是校验失败，不是「默认语种冲突」
        await Assert.ThrowsAsync<LinguaValidationException>(() => h.Repo.CreateProjectAsync("dc-bad", "xx-YY"));
        await Assert.ThrowsAsync<LinguaValidationException>(() => h.Repo.CreateProjectAsync("dc-bad", "../../x"));
        Assert.Null(await h.Repo.GetProjectSummaryAsync("dc-bad"));

        // 项目已存在时同样先校验代码：调用方不会因为项目恰好存在而得到不同口径的错误
        await h.Repo.CreateProjectAsync("dc-bad-existing");
        await Assert.ThrowsAsync<LinguaValidationException>(() => h.Repo.CreateProjectAsync("dc-bad-existing", "xx-YY"));
    }

    // ---------------------------------------------------------------------
    // 导入时指定默认语种
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Import_Should_Set_The_Default_Culture_On_An_Empty_Project_And_Treat_The_File_As_The_Source()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("dc-import"); // 默认 zh-CN，还没有词条

        var result = await h.Repo.ImportJsonBundleAsync(
            "dc-import", "ko-KR", Bytes("""{ "home": { "title": "홈" } }"""), defaultCulture: "ko-KR");

        Assert.True(result.DefaultCultureChanged);
        Assert.Equal("ko-KR", result.DefaultCulture);
        Assert.Equal(0, result.SourceUnknownEntries); // 这个文件就是默认语种：词条的源文案已知

        var project = (await h.Repo.GetProjectByCodeAsync("dc-import"))!;
        Assert.Equal("ko-KR", project.DefaultCulture);
        Assert.Contains("ko-KR", project.SupportedCultures);
        var entry = project.Namespaces.SelectMany(n => n.Entries).Single();
        Assert.Equal("홈", entry.SourceText);

        // 概览（带缓存）同步看到新的默认语种与「已有词条」
        var overview = (await h.Repo.GetProjectOverviewsAsync()).Single(p => p.Code == "dc-import");
        Assert.Equal("ko-KR", overview.DefaultCulture);
        Assert.True(overview.HasEntries);
    }

    [Fact]
    public async Task Import_Should_Ignore_Shared_Namespace_Entries_When_Deciding_Whether_The_Project_Has_Entries()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("dc-shared"); // 默认继承共享命名空间 common
        await h.Repo.UpsertEntryAsync("__shared__", "common", "greet", "你好", null, null);

        // 共享池里有词条不算项目自己的词条：仍然可以指定默认语种
        var result = await h.Repo.ImportJsonBundleAsync(
            "dc-shared", "en-US", Bytes("""{ "home": { "title": "Home" } }"""), defaultCulture: "en-US");

        Assert.True(result.DefaultCultureChanged);
        Assert.Equal("en-US", (await h.Repo.GetProjectSummaryAsync("dc-shared"))!.DefaultCulture);
    }

    [Fact]
    public async Task Import_Should_Reject_A_Different_Default_Culture_Once_The_Project_Has_Entries_And_Write_Nothing()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("dc-busy");
        await h.Repo.ImportJsonBundleAsync("dc-busy", "zh-CN", Bytes("""{ "home": { "title": "首页" } }"""));

        var conflict = await Assert.ThrowsAsync<DefaultCultureConflictException>(() =>
            h.Repo.ImportJsonBundleAsync(
                "dc-busy", "ko-KR", Bytes("""{ "home": { "title": "홈", "extra": "추가" } }"""), defaultCulture: "ko-KR"));
        Assert.Equal("zh-CN", conflict.CurrentDefaultCulture);

        // 零写入：默认语种、语种列表、词条、译文都没变
        var project = (await h.Repo.GetProjectByCodeAsync("dc-busy"))!;
        Assert.Equal("zh-CN", project.DefaultCulture);
        Assert.DoesNotContain("ko-KR", project.SupportedCultures);
        var entry = Assert.Single(project.Namespaces.SelectMany(n => n.Entries));
        Assert.Equal("首页", entry.SourceText);
        Assert.DoesNotContain(entry.Translations, t => t.Culture == "ko-KR");
    }

    [Fact]
    public async Task Import_With_The_Current_Default_Culture_Should_Be_A_No_Op_Even_For_A_Populated_Project()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("dc-same");
        await h.Repo.ImportJsonBundleAsync("dc-same", "zh-CN", Bytes("""{ "home": { "title": "首页" } }"""));

        // 写法不同（小写）也是同一个值：不报冲突、不标记变更，照常导入
        var result = await h.Repo.ImportJsonBundleAsync(
            "dc-same", "en-US", Bytes("""{ "home": { "title": "Home" } }"""), defaultCulture: "zh-cn");

        Assert.False(result.DefaultCultureChanged);
        Assert.Equal("zh-CN", result.DefaultCulture);
        Assert.Equal(0, result.SourceUnknownEntries);
        Assert.Equal("zh-CN", (await h.Repo.GetProjectSummaryAsync("dc-same"))!.DefaultCulture);
    }

    [Fact]
    public async Task Import_Should_Reject_An_Unknown_Default_Culture_Without_Writing()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("dc-invalid");

        await Assert.ThrowsAsync<LinguaValidationException>(() =>
            h.Repo.ImportJsonBundleAsync(
                "dc-invalid", "en-US", Bytes("""{ "home": { "title": "Home" } }"""), defaultCulture: "xx-YY"));

        var project = (await h.Repo.GetProjectByCodeAsync("dc-invalid"))!;
        Assert.Equal("zh-CN", project.DefaultCulture);
        Assert.Empty(project.Namespaces);
    }

    [Fact]
    public async Task Import_Without_A_Default_Culture_Should_Keep_Working_As_Before()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("dc-none");

        // 不指定 = 沿用项目现有默认语种：以前的调用方式不受影响
        var result = await h.Repo.ImportJsonBundleAsync("dc-none", "zh-CN", Bytes("""{ "home": { "title": "首页" } }"""));
        Assert.False(result.DefaultCultureChanged);
        Assert.Equal("zh-CN", result.DefaultCulture);

        // 空白字符串同样等于「不指定」
        var blank = await h.Repo.ImportJsonBundleAsync(
            "dc-none", "en-US", Bytes("""{ "home": { "title": "Home" } }"""), defaultCulture: "  ");
        Assert.False(blank.DefaultCultureChanged);
    }
}
