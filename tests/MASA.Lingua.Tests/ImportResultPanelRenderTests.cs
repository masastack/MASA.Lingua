using System.Net;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Server.Components.Shared;
using Masa.Blazor;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 导入结果面板（<see cref="ImportResultPanel"/>）：计数、默认语种变更、源文案补齐 / 未知提示，以及键路径冲突与大小写重复的明细。
/// 没有 bUnit：和 <see cref="EntryRowRenderTests"/> 一样用官方 <see cref="HtmlRenderer"/> 取 HTML 断言文案。
/// </summary>
public sealed class ImportResultPanelRenderTests
{
    private static readonly IServiceProvider Services = CreateServices();

    private static IServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMasaBlazor();
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<IJSRuntime>(new StubJs());
        return services.BuildServiceProvider();
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("https://test.localhost/", "https://test.localhost/");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    /// <summary>JS 桩：MAlert 等组件在 AfterRender 阶段可能调 JS；返回非 null 的模块引用，激活类组件才不会 NRE。</summary>
    private sealed class StubJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (typeof(TValue) == typeof(IJSObjectReference) || typeof(TValue) == typeof(IJSInProcessObjectReference))
            {
                return ValueTask.FromResult((TValue)(object)new StubJsObject());
            }

            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private sealed class StubJsObject : IJSObjectReference, IJSInProcessObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public TValue Invoke<TValue>(string identifier, params object?[]? args) => default!;

        void IDisposable.Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>渲染并解码 HTML 实体（HtmlRenderer 会把非 ASCII 字符编码成 &#x…;），便于直接按中文文案断言。</summary>
    private static async Task<string> RenderAsync(JsonImportResult result, string? heading = null)
    {
        await using var renderer = new HtmlRenderer(Services, NullLoggerFactory.Instance);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = new Dictionary<string, object?>
            {
                [nameof(ImportResultPanel.Result)] = result,
                [nameof(ImportResultPanel.Heading)] = heading,
            };
            var root = await renderer.RenderComponentAsync<ImportResultPanel>(ParameterView.FromDictionary(parameters));
            return root.ToHtmlString();
        });
        return WebUtility.HtmlDecode(html);
    }

    private static JsonImportResult Plain() =>
        new("demo", "zh-CN", TotalParsed: 3, AddedEntries: 2, UpdatedTranslations: 1, AffectedNamespaces: ["checkout"])
        {
            DefaultCulture = "zh-CN"
        };

    // ---------------------------------------------------------------------

    [Fact]
    public async Task A_Plain_Import_Should_Show_Only_The_Summary()
    {
        var html = await RenderAsync(Plain());

        Assert.Contains("导入完成：共解析 <b>3</b> 条，新增词条 <b>2</b> 条，更新译文 <b>1</b> 条", html);
        Assert.Contains("<code>checkout</code>", html);

        // 没有额外的提示条
        Assert.DoesNotContain("项目默认语种已设为", html);
        Assert.DoesNotContain("补齐源文案", html);
        Assert.DoesNotContain("暂时没有默认语种", html);
        Assert.DoesNotContain("需重新确认", html);
        Assert.DoesNotContain("校验问题", html);
        Assert.DoesNotContain("键路径冲突", html);
        Assert.DoesNotContain("仅大小写不同", html);
    }

    [Fact]
    public async Task Heading_Should_Render_Only_When_Provided()
    {
        Assert.DoesNotContain("en-US.json", await RenderAsync(Plain()));

        var html = await RenderAsync(Plain(), heading: "en-US.json → en-US");
        Assert.Contains("en-US.json → en-US", html);
    }

    [Fact]
    public async Task A_Changed_Default_Culture_Should_Be_Announced()
    {
        var html = await RenderAsync(Plain() with { DefaultCulture = "ko-KR", DefaultCultureChanged = true });

        Assert.Contains("项目默认语种已设为 <b>ko-KR</b>", html);
    }

    [Fact]
    public async Task A_Late_Source_Fill_Should_Say_Earlier_Translations_Stay_Approved()
    {
        var html = await RenderAsync(Plain() with { SourceFilled = 3 });

        Assert.Contains("<b>3</b> 条词条补齐源文案", html);
        Assert.Contains("保持「已审核」，没有被标成待复核", html);
        Assert.DoesNotContain("需重新确认", html); // 补齐不是改写，不产生「需重新确认」
    }

    [Fact]
    public async Task A_Real_Source_Rewrite_Should_Still_Report_Translations_Needing_Reconfirmation()
    {
        var html = await RenderAsync(Plain() with { StaleMarked = 4 });

        Assert.Contains("源文案变更使 <b>4</b> 条其他语种译文需重新确认", html);
        Assert.DoesNotContain("补齐源文案", html);
    }

    [Fact]
    public async Task Flagged_Issues_Should_Be_Reported_Without_Changing_The_Status_Wording()
    {
        var html = await RenderAsync(Plain() with { FlaggedIssues = 2 });

        Assert.Contains("其中 <b>2</b> 条存在规则/术语校验问题（状态保持「已审核」", html);
    }

    [Fact]
    public async Task Unknown_Sources_Should_Hint_At_Importing_The_Default_Culture_And_Disappear_When_None()
    {
        var hinted = await RenderAsync(Plain() with { Culture = "en-US", SourceUnknownEntries = 2, DefaultCulture = "zh-CN" });
        Assert.Contains("有 <b>2</b> 条词条暂时没有默认语种（<code>zh-CN</code>）的源文案", hinted);
        Assert.Contains("先导入哪个语种都可以", hinted);

        var none = await RenderAsync(Plain() with { SourceUnknownEntries = 0 });
        Assert.DoesNotContain("暂时没有默认语种", none);
    }

    [Fact]
    public async Task Project_Root_Namespace_Should_Have_A_Readable_Label()
    {
        var html = await RenderAsync(Plain() with { AffectedNamespaces = ["", "checkout"] });

        Assert.Contains("（项目根）, checkout", html);
    }

    [Fact]
    public async Task Path_Conflicts_And_Case_Duplicates_Should_List_Details_And_The_Overflow_Count()
    {
        var html = await RenderAsync(Plain() with
        {
            PathConflictCount = 5,
            PathConflicts = ["Confirm 与 Confirm.Title 冲突", "Pay 与 Pay.Now 冲突"],
            CaseDuplicateCount = 3,
            CaseDuplicates = ["Title / title"]
        });

        Assert.Contains("导入的词条存在 5 处键路径冲突", html);
        Assert.Contains("<li>Confirm 与 Confirm.Title 冲突</li>", html);
        Assert.Contains("……另有 3 处，可在「发布前检查」查看。", html);

        Assert.Contains("导入文件里有 3 处仅大小写不同的重复词条", html);
        Assert.Contains("<li>Title / title</li>", html);
        Assert.Contains("……另有 2 处。", html);
    }
}
