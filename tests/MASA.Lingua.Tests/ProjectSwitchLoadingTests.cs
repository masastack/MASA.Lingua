using System.Reflection;
using System.Text;
using System.Text.Json;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Compilation;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Validation;
using MASA.Lingua.Server.Components.Pages;
using MASA.Lingua.Server.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

// 直接驱动 Renderer 跑页面生命周期（经 BlazorTestSupport 的 TestRenderer，不引入 bUnit）。
#pragma warning disable BL0006

namespace MASA.Lingua.Tests;

/// <summary>
/// 顶栏切换项目后页面必须「结束加载骨架并显示新项目的数据」。
/// <para>
/// 这条测试防的是一个真实事故：<c>Home.OnScopeChanged</c> 用 <c>_loadVersion + 1</c> 取值而没有调用
/// <see cref="LinguaPageBase.NextLoadVersion"/>，代数永远追不上自己 → 加载结果被判为过期丢弃、
/// <c>EndLoad</c> 也不会结束加载态，页面永远停在「正在加载当前项目的词条数据…」。
/// </para>
/// </summary>
public sealed class ProjectSwitchLoadingTests
{
    private const string FirstProject = "switch-first";
    private const string SecondProject = "switch-second";

    /// <summary>
    /// 页面宿主：经 RenderTreeBuilder 打开 <see cref="Home"/>，让框架照常做 [Inject] 属性注入
    /// （直接 new 再用 AssignRootComponentId 挂成根组件不会注入服务，页面一初始化就 NRE）。
    /// </summary>
    private sealed class Host : ComponentBase
    {
        public ProbeHome? Page { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<ProbeHome>(0);
            builder.AddComponentReferenceCapture(1, c => Page = (ProbeHome)c);
            builder.CloseComponent();
        }
    }

    /// <summary>探针页面：<c>_isLoading</c> 是基类的 protected 成员，词条列表则只能反射读取（页面私有状态）。</summary>
    private sealed class ProbeHome : Home
    {
        private static readonly FieldInfo FilteredEntries = typeof(Home)
            .GetField("_filteredEntries", BindingFlags.NonPublic | BindingFlags.Instance)!;

        public bool Loading => _isLoading;

        public IReadOnlyList<TranslationEntry> Entries =>
            (IReadOnlyList<TranslationEntry>)FilteredEntries.GetValue(this)!;
    }

    private static byte[] Bundle(params (string Key, string Text)[] items) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(items.ToDictionary(i => i.Key, i => i.Text)));

    private static async Task SeedAsync(FakeLinguaRepository repo, string projectCode, params (string Key, string Text)[] items)
    {
        await repo.CreateProjectAsync(projectCode);
        await repo.ImportJsonBundleAsync(projectCode, "zh-CN", Bundle(items), "page");
    }

    [Fact]
    public async Task Switching_Project_Ends_Loading_And_Shows_New_Project_Entries()
    {
        var repo = new FakeLinguaRepository();
        await SeedAsync(repo, FirstProject, ("onlyInFirst", "第一个项目"));
        await SeedAsync(repo, SecondProject, ("firstOfSecond", "第二个项目"), ("secondOfSecond", "第二个项目第二条"));

        var root = Path.Combine(Path.GetTempPath(), $"lingua_switch_root_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var provider = BlazorTestSupport.CreateServices(configure: services =>
            {
                services.AddFakeLinguaRepository(repo);
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
                services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment(root));
                services.AddSingleton<IAiTranslationService>(new StubAiTranslationService());
                services.AddSingleton<DeterministicTranslationValidator>();
                services.AddSingleton<BundleCompiler>();
                services.AddSingleton<LinguaSseBroadcaster>();
                services.AddSingleton<AdoptionTracker>();
                services.AddSingleton<StaticBundlePublisher>();
                services.AddSingleton<EntryAiTranslator>();
                services.AddScoped<WorkspaceScope>();
                services.AddScoped<ToastService>();
            });

            // Masa 组件（TransitionJSModule 等）只实现 IAsyncDisposable：作用域必须异步释放
            await using var scope = provider.CreateAsyncScope();

            // 先把范围落到第一个项目：初次加载就按它走，随后的变化才是「切换项目」
            scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Select(FirstProject);

            using var renderer = new TestRenderer(scope.ServiceProvider);
            var host = new Host();
            await renderer.RenderRootAsync(host);
            var home = await renderer.Dispatcher.InvokeAsync(() => host.Page!);

            Assert.True(
                await BlazorTestSupport.WaitUntilAsync(renderer, () => !home.Loading, TimeSpan.FromSeconds(20)),
                "初次加载没有结束加载态（页面会一直停在加载骨架）");
            var firstKeys = await renderer.Dispatcher.InvokeAsync(() => home.Entries.Select(e => e.Key).ToArray());
            Assert.Contains("onlyInFirst", firstKeys);
            Assert.DoesNotContain("firstOfSecond", firstKeys);

            // 切换项目：加载必须收尾，并把新项目的词条换进来
            await renderer.Dispatcher.InvokeAsync(() =>
                scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Select(SecondProject));

            Assert.True(
                await BlazorTestSupport.WaitUntilAsync(renderer, () => !home.Loading, TimeSpan.FromSeconds(20)),
                "切换项目后加载态没有结束：页面会永远停在「正在加载当前项目的词条数据…」");

            var keys = await renderer.Dispatcher.InvokeAsync(() => home.Entries.Select(e => e.Key).ToArray());
            Assert.Contains("firstOfSecond", keys);
            Assert.Contains("secondOfSecond", keys);
            Assert.DoesNotContain("onlyInFirst", keys); // 上一个项目的词条不能残留
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
