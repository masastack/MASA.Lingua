using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Server.Components.Layout;
using MASA.Lingua.Server.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 顶栏的「项目」「应用」两个切换器必须是可输入搜索的（MAutocomplete），而不是只能翻着选的纯下拉：
/// PM 里的项目 / 应用动辄几十上百个。用官方 <see cref="HtmlRenderer"/> 渲染真实的 <see cref="MainLayout"/>（依赖换成桩），
/// 防的是有人把它们改回 MSelect，或者其中一个丢了。输入 / 失焦的交互行为见 <see cref="SearchSelectTests"/>。
/// <para>
/// 外壳的几何同样在这里钉住：顶栏高度要容得下 40px 的输入框并留出空隙、切换器的名称是真实的 <c>&lt;label for&gt;</c>
/// 而不是会探出框顶的浮动标签、汉堡按钮与侧栏切成抽屉的断点一致。这几条都是「在浏览器里才看得出来」的缺陷，
/// 代码里只剩这些结构信号可测——具体的像素结果以浏览器实测为准。
/// </para>
/// </summary>
public sealed class MainLayoutScopeSwitcherTests
{
    /// <summary>未登录：布局里的 AuthorizeView 只要有认证状态可取，渲染就走得通。</summary>
    private sealed class AnonymousAuthenticationState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    /// <summary>
    /// 仓储门面的万能桩：布局只用到「项目摘要」（判断该应用在 Lingua 里有没有配置），
    /// 给非空摘要，免得出现「尚无多语言配置」横幅（横幅里还有一个语种选择器，会干扰对切换器的断言）。
    /// 必须是 public：DispatchProxy 要派生出代理类型，访问不到非公开的基类。
    /// </summary>
    public class FakeRepository : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var returnType = targetMethod!.ReturnType;
            if (returnType == typeof(Task<ProjectSummary?>))
            {
                var code = args?.FirstOrDefault() as string ?? "";
                return Task.FromResult<ProjectSummary?>(new ProjectSummary(code, "zh-CN", ["zh-CN"], null, null));
            }

            if (returnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            return returnType.IsValueType && returnType != typeof(void) ? Activator.CreateInstance(returnType) : null;
        }
    }

    private sealed class FakePmDirectory : IPmProjectDirectory
    {
        public Task<IReadOnlyList<PmProject>> GetProjectsAsync(bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PmProject>>(
            [
                new("masa-auth", "MASA Auth 认证中心",
                [
                    new("auth-web-staging", "Auth Web（预发）"),
                    new("auth-service", "Auth Service"),
                ]),
                new("masa-pm", "MASA PM 项目管理", [new("pm-web", "PM Web")]),
            ]);
    }

    private static async Task<string> RenderLayoutAsync()
    {
        var provider = BlazorTestSupport.CreateServices(configure: services =>
        {
            services.AddScoped<WorkspaceScope>();
            services.AddScoped<ToastService>();
            services.AddSingleton<IPmProjectDirectory, FakePmDirectory>();
            services.AddSingleton(DispatchProxy.Create<ILinguaRepository, FakeRepository>());
            services.Configure<MASA.Lingua.AI.LinguaAiOptions>(o => o.ModelId = "test-model");
            services.AddAuthorizationCore();
            services.AddCascadingAuthenticationState();
            services.AddSingleton<AuthenticationStateProvider, AnonymousAuthenticationState>();
        });

        await using var scope = ((IServiceProvider)provider).CreateAsyncScope();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, NullLoggerFactory.Instance);

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var body = (RenderFragment)(b => b.AddContent(0, "页面内容"));
            var output = await renderer.RenderComponentAsync<MainLayout>(
                ParameterView.FromDictionary(new Dictionary<string, object?> { ["Body"] = body }));
            return output.ToHtmlString();
        });

        return WebUtility.HtmlDecode(html);
    }

    [Fact]
    public async Task Project_And_App_Switchers_Are_Searchable_Autocompletes()
    {
        var html = await RenderLayoutAsync();

        Assert.Contains("页面内容", html); // 范围校验完成后才渲染页面主体

        // 项目、应用各是一个 MAutocomplete（根元素同时带 m-autocomplete 与 lingua-scope-select），
        // 而且各渲染两份：顶栏里一份（≥md 显示）、侧栏抽屉里一份（<md 显示）——窄屏顶栏放不下两个下拉
        var switchers = Regex.Matches(html, @"class=""[^""]*\bm-autocomplete\b[^""]*\blingua-scope-select\b[^""]*""|class=""[^""]*\blingua-scope-select\b[^""]*\bm-autocomplete\b[^""]*""");
        Assert.Equal(4, switchers.Count);
    }

    /// <summary>
    /// 切换器的名称是「外部 <c>&lt;label for&gt;</c> 指向输入框」，而不是 MAutocomplete 自带的浮动标签。
    /// 这是顶栏贴边的修法：浮起的标签会探出框顶约 6px，顶栏里 40px 的框上方只有 4px 余量，标签顶边落在窗口之外（实测 y = -2px）。
    /// 这里钉住两件事：每个 <c>for</c> 都能找到对应 id 的输入框（点名称能聚焦、读屏能报出名称），且页面里没有浮动标签。
    /// </summary>
    [Theory]
    [InlineData("lingua-project-bar", "项目")]
    [InlineData("lingua-app-bar", "应用")]
    [InlineData("lingua-project-drawer", "项目")]
    [InlineData("lingua-app-drawer", "应用")]
    public async Task Switcher_Names_Are_Visible_Labels_Bound_To_Their_Inputs(string inputId, string name)
    {
        var html = await RenderLayoutAsync();

        Assert.Matches($@"<label for=""{inputId}""[^>]*>{name}</label>", html);
        Assert.Matches($@"<input id=""{inputId}""[^>]*>", html);

        // Masa 的浮动标签是 <label class="m-label ...">。布局里不该再有它（否则顶栏又会被探出的标签顶到窗口外）
        Assert.DoesNotMatch(@"<label[^>]*\bm-label\b", html);
    }

    /// <summary>
    /// 顶栏要容得下 40px 的输入框（Masa 的 Dense Outlined 文本框最小高度，再矮只能覆盖 .m-* 样式）并上下留出呼吸空间：
    /// 48px 的顶栏上下各只剩 4px，是用户看到「挨得太近」的原因；56px 上下各 8px。
    /// </summary>
    [Fact]
    public async Task Top_Bar_Leaves_Room_Around_The_40px_Fields()
    {
        var html = await RenderLayoutAsync();

        var header = Regex.Match(html, @"<header[^>]*\bm-app-bar\b[^>]*>");
        Assert.True(header.Success, "找不到顶栏 <header class=\"m-app-bar\">");

        var height = Regex.Match(header.Value, @"height:\s*(\d+)px");
        Assert.True(height.Success, $"顶栏没有显式高度：{header.Value}");
        Assert.True(int.Parse(height.Groups[1].Value) >= 56,
            $"顶栏高度 {height.Groups[1].Value}px 放不下 40px 的输入框 + 上下各 8px 的空隙");
    }

    /// <summary>
    /// 汉堡按钮的出现断点必须与 Masa 把侧栏切成覆盖式抽屉的断点一致：抽屉在 1264px 以下才变成临时抽屉（--is-mobile），
    /// 对应的工具类是 <c>d-lg-none</c>。曾经写成 <c>d-md-none</c>（960px）：960–1263px 之间侧栏已经收起、汉堡又被藏掉，
    /// 整个导航没有任何入口（点不开、也没有别的路径），是比贴边严重得多的功能性缺陷。
    /// </summary>
    [Fact]
    public async Task Nav_Toggle_Is_Shown_Exactly_Where_The_Drawer_Collapses()
    {
        var html = await RenderLayoutAsync();

        var navIcon = Regex.Match(html, @"<button[^>]*\bm-app-bar__nav-icon\b[^>]*>");
        Assert.True(navIcon.Success, "顶栏里没有汉堡按钮");
        Assert.Matches(@"\bd-lg-none\b", navIcon.Value);
        Assert.DoesNotMatch(@"\bd-(sm|md)-none\b", navIcon.Value);
    }

    /// <summary>窄屏（&lt;md）顶栏放不下两个下拉，只留一个只读摘要：项目名在上、应用名在下。</summary>
    [Fact]
    public async Task Narrow_Bar_Shows_A_Read_Only_Scope_Summary()
    {
        var html = await RenderLayoutAsync();

        // 默认范围是 auth-web-staging，属于项目「MASA Auth 认证中心」
        Assert.Matches(@"\blingua-scope-summary\b[\s\S]{0,300}MASA Auth 认证中心[\s\S]{0,300}Auth Web（预发）", html);
    }
}
