using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 分发写端点上的默认语种：创建项目与导入都能直接指定 <c>defaultCulture</c>，
/// 冲突 → 409（带现有默认语种、不写入任何数据），写错语种代码 → 400；导入响应带上顺序陷阱相关的新字段。
/// </summary>
public sealed class DefaultCultureEndpointTests
{
    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private static ILinguaRepository Repo(IsolatedLinguaFactory factory) =>
        factory.Services.GetRequiredService<ILinguaRepository>();

    // ---------------------------------------------------------------------
    // 创建项目：POST /api/v1/projects/{project}?defaultCulture=
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Create_Should_Accept_A_Default_Culture_And_Echo_It()
    {
        await using var factory = new IsolatedLinguaFactory();
        using var client = factory.CreateClient();

        using (var english = await client.PostAsync("/api/v1/projects/ep-en?defaultCulture=en-US", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, english.StatusCode);
            var body = await ReadAsync(english);
            Assert.True(body.GetProperty("created").GetBoolean());
            Assert.Equal("en-US", body.GetProperty("defaultCulture").GetString());
        }

        // 小写写法规范成标准代码
        using (var korean = await client.PostAsync("/api/v1/projects/ep-ko?defaultCulture=ko-kr", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, korean.StatusCode);
            Assert.Equal("ko-KR", (await ReadAsync(korean)).GetProperty("defaultCulture").GetString());
        }

        // 不指定、留空：都是 zh-CN（兼容既有脚本）
        using (var plain = await client.PostAsync("/api/v1/projects/ep-plain", content: null))
        {
            Assert.Equal("zh-CN", (await ReadAsync(plain)).GetProperty("defaultCulture").GetString());
        }
        using (var blank = await client.PostAsync("/api/v1/projects/ep-blank?defaultCulture=", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
            Assert.Equal("zh-CN", (await ReadAsync(blank)).GetProperty("defaultCulture").GetString());
        }

        var repo = Repo(factory);
        var created = await repo.GetProjectSummaryAsync("ep-en");
        Assert.Equal("en-US", created!.DefaultCulture);
        Assert.Equal(["en-US", "zh-CN", "ja-JP"], created.SupportedCultures);
        Assert.Equal("ko-KR", (await repo.GetProjectSummaryAsync("ep-ko"))!.DefaultCulture);
    }

    [Fact]
    public async Task Create_For_An_Existing_Project_Should_Be_Idempotent_For_The_Same_Default_And_409_For_Another()
    {
        await using var factory = new IsolatedLinguaFactory();
        using var client = factory.CreateClient();

        using (var first = await client.PostAsync("/api/v1/projects/ep-idem?defaultCulture=en-US", content: null))
        {
            Assert.True((await ReadAsync(first)).GetProperty("created").GetBoolean());
        }

        // 同值（写法不同）与不指定：200 created:false，不带写密钥
        foreach (var query in new[] { "?defaultCulture=en-us", "" })
        {
            using var again = await client.PostAsync($"/api/v1/projects/ep-idem{query}", content: null);
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            var body = await ReadAsync(again);
            Assert.False(body.GetProperty("created").GetBoolean());
            Assert.Equal("en-US", body.GetProperty("defaultCulture").GetString());
            Assert.False(body.TryGetProperty("writeKey", out _));
        }

        // 不同值：409，响应里带现有默认语种；项目配置没动
        using (var conflict = await client.PostAsync("/api/v1/projects/ep-idem?defaultCulture=ja-JP", content: null))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            var body = await ReadAsync(conflict);
            Assert.Equal("en-US", body.GetProperty("defaultCulture").GetString());
            Assert.Contains("en-US", body.GetProperty("error").GetString());
        }
        Assert.Equal("en-US", (await Repo(factory).GetProjectSummaryAsync("ep-idem"))!.DefaultCulture);
    }

    [Theory]
    [InlineData("xx-YY")]
    [InlineData("not a culture")]
    public async Task Create_Should_Reject_A_Bad_Default_Culture_With_400_For_New_And_Existing_Projects(string culture)
    {
        await using var factory = new IsolatedLinguaFactory();
        using var client = factory.CreateClient();
        var query = $"?defaultCulture={Uri.EscapeDataString(culture)}";

        // 新项目：400，并且没有创建出项目
        using (var bad = await client.PostAsync($"/api/v1/projects/ep-bad{query}", content: null))
        {
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace((await ReadAsync(bad)).GetProperty("error").GetString()));
        }
        Assert.Null(await Repo(factory).GetProjectSummaryAsync("ep-bad"));

        // 已存在的项目：同样 400（不会因为项目恰好存在而悄悄忽略写错的代码）
        using (var created = await client.PostAsync("/api/v1/projects/ep-bad-existing", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        }
        using (var badExisting = await client.PostAsync($"/api/v1/projects/ep-bad-existing{query}", content: null))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badExisting.StatusCode);
        }
    }

    // ---------------------------------------------------------------------
    // 导入：POST /api/v1/projects/{project}/import-json?culture=&defaultCulture=
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Import_Should_Set_The_Default_Culture_Of_An_Empty_Project()
    {
        await using var factory = new IsolatedLinguaFactory();
        using var client = factory.CreateClient();
        using (var create = await client.PostAsync("/api/v1/projects/ep-import", content: null))
        {
            Assert.Equal("zh-CN", (await ReadAsync(create)).GetProperty("defaultCulture").GetString());
        }

        using var import = await client.PostAsync(
            "/api/v1/projects/ep-import/import-json?culture=ko-KR&defaultCulture=ko-KR",
            Json("""{ "home": { "title": "홈" } }"""));

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        var body = await ReadAsync(import);
        Assert.Equal("ko-KR", body.GetProperty("defaultCulture").GetString());
        Assert.True(body.GetProperty("defaultCultureChanged").GetBoolean());
        Assert.Equal(0, body.GetProperty("sourceUnknownEntries").GetInt32()); // 这个文件就是默认语种，源文案已知
        Assert.Equal("ko-KR", (await Repo(factory).GetProjectSummaryAsync("ep-import"))!.DefaultCulture);
    }

    [Fact]
    public async Task Import_With_A_Different_Default_Culture_Should_Return_409_And_Write_Nothing_When_The_Project_Has_Entries()
    {
        await using var factory = new IsolatedLinguaFactory();
        using var client = factory.CreateClient();
        using (await client.PostAsync("/api/v1/projects/ep-conflict", content: null)) { }
        using (var seeded = await client.PostAsync(
                   "/api/v1/projects/ep-conflict/import-json?culture=zh-CN", Json("""{ "home": { "title": "首页" } }""")))
        {
            Assert.Equal(HttpStatusCode.OK, seeded.StatusCode);
        }

        using var conflict = await client.PostAsync(
            "/api/v1/projects/ep-conflict/import-json?culture=en-US&defaultCulture=en-US",
            Json("""{ "home": { "title": "Home", "extra": "More" } }"""));

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var body = await ReadAsync(conflict);
        Assert.Equal("zh-CN", body.GetProperty("defaultCulture").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));

        // 零写入：默认语种没变，英文译文与 extra 词条都没落库
        var project = (await Repo(factory).GetProjectByCodeAsync("ep-conflict"))!;
        Assert.Equal("zh-CN", project.DefaultCulture);
        var entry = Assert.Single(project.Namespaces.SelectMany(n => n.Entries));
        Assert.DoesNotContain(entry.Translations, t => t.Culture == "en-US");
    }

    [Fact]
    public async Task Import_With_The_Current_Default_Culture_Should_Just_Import()
    {
        await using var factory = new IsolatedLinguaFactory();
        using var client = factory.CreateClient();
        using (await client.PostAsync("/api/v1/projects/ep-same", content: null)) { }
        using (await client.PostAsync(
                   "/api/v1/projects/ep-same/import-json?culture=zh-CN", Json("""{ "home": { "title": "首页" } }"""))) { }

        using var import = await client.PostAsync(
            "/api/v1/projects/ep-same/import-json?culture=en-US&defaultCulture=zh-CN",
            Json("""{ "home": { "title": "Home" } }"""));

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        var body = await ReadAsync(import);
        Assert.False(body.GetProperty("defaultCultureChanged").GetBoolean());
        Assert.Equal("zh-CN", body.GetProperty("defaultCulture").GetString());
        Assert.Equal(0, body.GetProperty("sourceUnknownEntries").GetInt32());
    }

    [Fact]
    public async Task Import_With_A_Bad_Default_Culture_Should_Return_400_And_Write_Nothing()
    {
        await using var factory = new IsolatedLinguaFactory();
        using var client = factory.CreateClient();
        using (await client.PostAsync("/api/v1/projects/ep-import-bad", content: null)) { }

        using var import = await client.PostAsync(
            "/api/v1/projects/ep-import-bad/import-json?culture=en-US&defaultCulture=xx-YY",
            Json("""{ "home": { "title": "Home" } }"""));

        Assert.Equal(HttpStatusCode.BadRequest, import.StatusCode);
        var project = (await Repo(factory).GetProjectByCodeAsync("ep-import-bad"))!;
        Assert.Equal("zh-CN", project.DefaultCulture);
        Assert.Empty(project.Namespaces);
    }

    [Fact]
    public async Task Import_For_A_Missing_Project_Should_Stay_404_Even_With_A_Default_Culture()
    {
        await using var factory = new IsolatedLinguaFactory();
        using var client = factory.CreateClient();

        using var import = await client.PostAsync(
            "/api/v1/projects/ep-missing/import-json?culture=en-US&defaultCulture=en-US",
            Json("""{ "home": { "title": "Home" } }"""));

        Assert.Equal(HttpStatusCode.NotFound, import.StatusCode);
        Assert.Null(await Repo(factory).GetProjectSummaryAsync("ep-missing")); // 导入端点从不隐式建项目
    }

    [Fact]
    public async Task Import_Response_Should_Report_Source_Filled_And_Unknown_Entries_Regardless_Of_Order()
    {
        await using var factory = new IsolatedLinguaFactory();
        using var client = factory.CreateClient();
        using (await client.PostAsync("/api/v1/projects/ep-order", content: null)) { }

        // 非默认语种先导入：词条的源文案是空的，响应如实说明有几条「源文案未知」
        using (var english = await client.PostAsync(
                   "/api/v1/projects/ep-order/import-json?culture=en-US",
                   Json("""{ "checkout": { "pay": "Pay {amount} now", "tip": "Enter coupon" }, "home": { "title": "Home" } }""")))
        {
            Assert.Equal(HttpStatusCode.OK, english.StatusCode);
            var body = await ReadAsync(english);
            Assert.Equal(3, body.GetProperty("sourceUnknownEntries").GetInt32());
            Assert.Equal(0, body.GetProperty("sourceFilled").GetInt32());
            Assert.Equal(0, body.GetProperty("staleMarked").GetInt32());
        }

        // 默认语种后导入：补齐源文案，之前的英文译文不被标成待复核
        using (var chinese = await client.PostAsync(
                   "/api/v1/projects/ep-order/import-json?culture=zh-CN",
                   Json("""{ "checkout": { "pay": "立即支付 {amount} 元", "tip": "请输入优惠券" }, "home": { "title": "首页" } }""")))
        {
            Assert.Equal(HttpStatusCode.OK, chinese.StatusCode);
            var body = await ReadAsync(chinese);
            Assert.Equal(3, body.GetProperty("sourceFilled").GetInt32());
            Assert.Equal(0, body.GetProperty("staleMarked").GetInt32());
            Assert.Equal(0, body.GetProperty("sourceUnknownEntries").GetInt32());
            Assert.Equal(0, body.GetProperty("flaggedIssues").GetInt32());
        }

        var project = (await Repo(factory).GetProjectByCodeAsync("ep-order"))!;
        Assert.All(
            project.Namespaces.SelectMany(n => n.Entries).SelectMany(e => e.Translations),
            t => Assert.Equal(TranslationStatus.Approved, t.Status));
    }
}
