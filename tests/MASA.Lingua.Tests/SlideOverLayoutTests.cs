using System.Net;
using System.Text.RegularExpressions;
using MASA.Lingua.Server.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 右侧抽屉（<see cref="SlideOver"/>）的几何：正文是滚动容器（<c>overflow-y:auto</c>，连带裁掉越出上沿的内容），
/// 而抽屉里的第一个字段往往是带浮动标签的 <c>MSelect</c> / <c>MTextField</c>——浮起的标签会探出框顶约 6px。
/// 正文顶部没有内边距时这半截标签就被切掉（发布策略抽屉里「发布文件包含的译文」真实出现过）。
/// 像素结果以浏览器实测为准，这里只钉住「正文顶部必须留内边距」这个结构信号。
/// </summary>
public sealed class SlideOverLayoutTests
{
    private static async Task<string> RenderAsync()
    {
        var provider = BlazorTestSupport.CreateServices();
        await using var scope = ((IServiceProvider)provider).CreateAsyncScope();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, NullLoggerFactory.Instance);

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var body = (RenderFragment)(b => b.AddContent(0, "抽屉里的字段"));
            var output = await renderer.RenderComponentAsync<SlideOver>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Open"] = true,
                    ["Title"] = "抽屉标题",
                    ["ChildContent"] = body,
                }));
            return output.ToHtmlString();
        });

        return WebUtility.HtmlDecode(html);
    }

    [Fact]
    public async Task Body_Has_Top_Padding_So_Floating_Labels_Are_Not_Clipped()
    {
        var html = await RenderAsync();

        Assert.Contains("抽屉里的字段", html);

        var body = Regex.Match(html, @"<div class=""([^""]*\blingua-drawer-body\b[^""]*)""");
        Assert.True(body.Success, "找不到抽屉正文容器 .lingua-drawer-body");

        // pt-2 = 8px 起算够用（浮动标签探出约 6px）；pt-0 / 没有 pt-* 都会把标签切掉
        Assert.Matches(@"\bpt-([2-9]|1\d)\b", body.Groups[1].Value);
    }
}
