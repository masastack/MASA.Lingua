using System.Reflection;
using System.Runtime.ExceptionServices;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Compilation;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Publishing;
using MASA.Lingua.Core.Validation;
using MASA.Lingua.Server.Components.Pages;
using MASA.Lingua.Server.Services;
using MASA.Lingua.Storage.EfCore;
using Masa.Blazor;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;

// 直接驱动 Renderer 跑页面生命周期（与 ProjectSwitchLoadingTests 同一手法，不引入 bUnit）。
#pragma warning disable BL0006

namespace MASA.Lingua.Tests;

/// <summary>
/// 词条矩阵页发布被门禁拦下时的反馈：必须是错误样式，并且就地给出「到底是哪几处」。
/// <para>
/// 这条测试钉的是一个真实缺陷：<c>PublishCurrentProjectAsync</c> 的 catch 分支曾用
/// <c>_statusMessage = ...</c> 赋值，而这个赋值会主动清掉错误样式，于是「发布被门禁拦截」
/// 渲染成了绿色成功提示——用户以为发布成功了，然后发现线上没变。
/// </para>
/// </summary>
public sealed class PublishGateFeedbackTests
{
    private const string Project = "gate-feedback";

    /// <summary>页面宿主：经 RenderTreeBuilder 打开 Home，让框架照常做 [Inject] 属性注入。</summary>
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

    /// <summary>探针页面：暴露基类 / 私有状态，测试只读这些字段。</summary>
    private sealed class ProbeHome : Home
    {
        private static readonly FieldInfo GateIssues = typeof(Home)
            .GetField("_gateIssues", BindingFlags.NonPublic | BindingFlags.Instance)!;

        private static readonly FieldInfo BlockedReport = typeof(Home)
            .GetField("_blockedReport", BindingFlags.NonPublic | BindingFlags.Instance)!;

        private static readonly MethodInfo Publish = typeof(Home)
            .GetMethod("PublishCurrentProjectAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        /// <summary>提示条是否以错误样式显示（基类 protected 成员）。</summary>
        public bool StatusIsError => _statusIsError;

        public string? StatusMessage => _statusMessage;

        public bool Loading => _isLoading;

        public IReadOnlyList<ValidationIssue> GateIssueList =>
            (IReadOnlyList<ValidationIssue>)GateIssues.GetValue(this)!;

        public PublishCheckReport? Report => (PublishCheckReport?)BlockedReport.GetValue(this);

        public Task PublishAsync() => (Task)Publish.Invoke(this, null)!;
    }

    private sealed class StubAi : IAiTranslationService
    {
        public Task<IReadOnlyList<AiTranslationResultItem>> TranslateBatchAsync(
            string projectCode,
            string sourceCulture,
            IReadOnlyList<string> targetCultures,
            IReadOnlyList<AiTranslationRequestItem> items,
            IReadOnlyList<GlossaryTerm> glossaryTerms,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AiTranslationResultItem>>([]);
    }

    private sealed class StubJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(InvokeCore<TValue>());

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromResult(InvokeCore<TValue>());

        private static TValue InvokeCore<TValue>() =>
            typeof(TValue) == typeof(IJSObjectReference) ? (TValue)(object)new StubObjectReference() : default!;
    }

    private sealed class StubObjectReference : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://test.localhost/", "https://test.localhost/");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    private sealed class TestEnv(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "MASA.Lingua.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.Combine(root, "wwwroot");
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TestRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        // Masa 组件生成选择器时会读 ElementReference 的 Context：测试环境给一个空上下文
        private sealed class TestElementReferenceContext : ElementReferenceContext
        {
        }

        protected override void HandleException(Exception exception) =>
            ExceptionDispatchInfo.Capture(exception).Throw();

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

        public Task RenderRootAsync(IComponent component)
        {
            ElementReferenceContext = new TestElementReferenceContext();
            var id = AssignRootComponentId(component);
            return Dispatcher.InvokeAsync(() => RenderRootComponentAsync(id));
        }
    }

    /// <summary>在渲染线程上轮询条件：既读页面状态，也给加载续体让出调度机会。</summary>
    private static async Task<bool> WaitAsync(Renderer renderer, Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await renderer.Dispatcher.InvokeAsync(condition))
            {
                return true;
            }

            await Task.Delay(20);
        }

        return await renderer.Dispatcher.InvokeAsync(condition);
    }

    [Fact]
    public async Task Blocked_Publish_Shows_Error_Style_And_Lists_The_Offending_Translation()
    {
        using var db = await RepositoryTestDatabase.CreateAsync("lingua_gate_feedback");
        await db.Repo.CreateProjectAsync(Project);

        // 已审核的英文译文漏了 {amount}：默认策略下这类 Error 级问题会拦下发布
        await db.Repo.UpsertEntryAsync(
            Project, "order", "payNow", "支付 {amount} 元", null, null,
            new Dictionary<string, string> { ["zh-CN"] = "支付 {amount} 元", ["en-US"] = "Pay now" },
            status: TranslationStatus.Approved,
            acknowledgeIssues: true); // 人工确认后才保持「已审核」，否则写入口会降级为待复核

        var root = Path.Combine(Path.GetTempPath(), $"lingua_gate_root_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddLinguaEfCoreStorage(db.ConnectionString);
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestEnv(root));
            services.AddSingleton<IAiTranslationService>(new StubAi());
            services.AddSingleton<IJSRuntime>(new StubJs());
            services.AddSingleton<DeterministicTranslationValidator>();
            services.AddSingleton<BundleCompiler>();
            services.AddSingleton<LinguaSseBroadcaster>();
            services.AddSingleton<AdoptionTracker>();
            services.AddSingleton<StaticBundlePublisher>();
            services.AddSingleton<EntryAiTranslator>();
            services.AddScoped<WorkspaceScope>();
            services.AddScoped<ToastService>();
            services.AddMasaBlazor();
            services.AddSingleton<NavigationManager>(new TestNavigationManager());

            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();

            scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Select(Project);

            using var renderer = new TestRenderer(scope.ServiceProvider);
            var host = new Host();
            await renderer.RenderRootAsync(host);
            var home = await renderer.Dispatcher.InvokeAsync(() => host.Page!);

            Assert.True(
                await WaitAsync(renderer, () => !home.Loading, TimeSpan.FromSeconds(20)),
                "初次加载没有结束加载态（页面会一直停在加载骨架）");

            // 页面自己的校验就该把这条算成「会阻断发布」——与门禁同源同口径
            Assert.Equal(
                "order.payNow",
                Assert.Single(home.GateIssueList).EntryKey);
            Assert.Equal("PLACEHOLDER_MISSING", home.GateIssueList[0].RuleCode);

            // 发布：门禁拦下，必须是错误样式，并且报告里带着这条明细
            await home.PublishAsync();

            Assert.True(home.StatusIsError, "发布被门禁拦截却显示成成功提示（绿条），用户会以为发布成功了");
            Assert.Contains("门禁拦截", home.StatusMessage);
            var report = Assert.IsType<PublishCheckReport>(home.Report);
            Assert.False(report.CanPublish);
            Assert.Contains(report.Blockers, b => b.Code == PublishChecker.ErrorsCode);
            Assert.Contains(report.BlockingIssues, i => i.EntryKey == "order.payNow" && i.Culture == "en-US");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
