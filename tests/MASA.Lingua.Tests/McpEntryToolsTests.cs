using System.Text.Json;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Server.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// MCP 工具的鉴权与行为：项目写密钥只能操作自己的项目、查询只返回过滤后的词条、键路径冲突拒绝写入。
/// 仓储用 <see cref="FakeLinguaRepository"/>（写入语义与真实实现对齐）。
/// </summary>
public sealed class McpEntryToolsTests
{
    private const string Project = "shop";
    private const string OtherProject = "crm";

    private sealed class StubHttpContextAccessor(HttpContext context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = context;
    }

    private static async Task<(ServiceProvider Provider, FakeLinguaRepository Repo, StubHttpContextAccessor Accessor, string WriteKey)> CreateAsync()
    {
        var repo = new FakeLinguaRepository();
        var project = await repo.CreateProjectAsync(Project, "zh-CN");
        await repo.CreateProjectAsync(OtherProject, "zh-CN");

        var context = new DefaultHttpContext();
        var accessor = new StubHttpContextAccessor(context);

        var services = new ServiceCollection();
        services.AddSingleton<ILinguaRepository>(repo);
        services.AddSingleton<IProjectCatalog>(repo);
        services.AddSingleton<IEntryCatalog>(repo);
        services.AddSingleton<IHttpContextAccessor>(accessor);
        services.AddScoped<McpProjectAuth>();

        return (services.BuildServiceProvider(), repo, accessor, project.WriteKey!);
    }

    private static JsonElement ToJson(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public async Task Tools_Reject_A_Request_Without_A_Write_Key()
    {
        var (provider, _, _, _) = await CreateAsync();

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            LinguaEntryTools.ListEntries(provider, Project));

        Assert.Contains(WriteKeys.HeaderName, ex.Message);
    }

    [Fact]
    public async Task Tools_Reject_The_Write_Key_Of_Another_Project()
    {
        var (provider, repo, accessor, _) = await CreateAsync();
        var other = await repo.GetProjectWriteAccessAsync(OtherProject);
        accessor.HttpContext!.Request.Headers[WriteKeys.HeaderName] = other!.WriteKey;

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            LinguaEntryTools.ListEntries(provider, Project));

        Assert.Contains("不匹配", ex.Message);
    }

    [Fact]
    public async Task List_Entries_Returns_Only_The_Filtered_Entries()
    {
        var (provider, repo, accessor, writeKey) = await CreateAsync();
        accessor.HttpContext!.Request.Headers[WriteKeys.HeaderName] = writeKey;

        await repo.UpsertEntryAsync(Project, "order", "apply", "应用", "按钮", EntryMaxLengthUpdate.Keep);
        await repo.UpsertEntryAsync(Project, "order", "cancel", "取消", null, EntryMaxLengthUpdate.Keep);
        await repo.UpsertEntryAsync(Project, "user", "name", "姓名", null, EntryMaxLengthUpdate.Keep);

        var byNamespace = ToJson(await LinguaEntryTools.ListEntries(provider, Project, "order"));
        Assert.Equal(2, byNamespace.GetProperty("count").GetInt32());
        Assert.False(byNamespace.GetProperty("truncated").GetBoolean());

        var byKeyword = ToJson(await LinguaEntryTools.ListEntries(provider, Project, keyword: "姓名"));
        Assert.Equal(1, byKeyword.GetProperty("count").GetInt32());
        Assert.Equal("name", byKeyword.GetProperty("entries")[0].GetProperty("Key").GetString());
    }

    [Fact]
    public async Task Get_Entry_Reports_A_Missing_Entry()
    {
        var (provider, _, accessor, writeKey) = await CreateAsync();
        accessor.HttpContext!.Request.Headers[WriteKeys.HeaderName] = writeKey;

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            LinguaEntryTools.GetEntry(provider, Project, "order", "nope"));

        Assert.Contains("不存在", ex.Message);
    }

    [Fact]
    public async Task Upsert_Entry_Creates_An_Entry_That_Can_Be_Read_Back()
    {
        var (provider, _, accessor, writeKey) = await CreateAsync();
        accessor.HttpContext!.Request.Headers[WriteKeys.HeaderName] = writeKey;

        var created = ToJson(await LinguaEntryTools.UpsertEntry(
            provider, Project, "order", "apply", "应用", "本条中的『应用』是动词，译为 Apply", 12));

        Assert.True(created.GetProperty("created").GetBoolean());
        Assert.Equal("应用", created.GetProperty("sourceText").GetString());
        Assert.Equal(12, created.GetProperty("maxLength").GetInt32());

        var fetched = ToJson(await LinguaEntryTools.GetEntry(provider, Project, "order", "apply"));
        Assert.Equal("本条中的『应用』是动词，译为 Apply", fetched.GetProperty("Context").GetString());
    }

    [Fact]
    public async Task Upsert_Entry_Rejects_A_Key_Path_Conflict()
    {
        var (provider, repo, accessor, writeKey) = await CreateAsync();
        accessor.HttpContext!.Request.Headers[WriteKeys.HeaderName] = writeKey;

        // 根裸 key Confirm 与命名空间 Confirm 撞同一条路径
        await repo.UpsertEntryAsync(Project, "", "Confirm", "确认", null, EntryMaxLengthUpdate.Keep);

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            LinguaEntryTools.UpsertEntry(provider, Project, "Confirm", "Title", "标题"));

        Assert.Contains("键路径冲突", ex.Message);
    }
}
