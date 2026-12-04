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

        // 两个切换器：项目、应用，各自是一个 MAutocomplete（根元素同时带 m-autocomplete 与 lingua-scope-select）
        var switchers = Regex.Matches(html, @"class=""[^""]*\bm-autocomplete\b[^""]*\blingua-scope-select\b[^""]*""|class=""[^""]*\blingua-scope-select\b[^""]*\bm-autocomplete\b[^""]*""");
        Assert.Equal(2, switchers.Count);

        Assert.Matches(@">项目</label>", html);
        Assert.Matches(@">应用</label>", html);
    }
}
