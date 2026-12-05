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
/// 页面级加载提示 <see cref="LoadingHint"/>（词条矩阵 / 术语库 / 导入与发布三页共用）。
/// <para>
/// 背景：三页原先各自手写同一段标记。一次「内联样式改工具类」的整理把三处的 <c>justify-center</c> 一并弄丢
/// （<c>py-16</c>、转圈尺寸也被一起缩小），提示缩成贴左的一小行、页面中间一片空白——
/// 这种样式缺失没有编译警告也没有运行期报错，只有人眼能发现。
/// 所以钉两件事：组件自己的外观契约（居中、留白、转圈 + 文字、status 区域）；
/// 三个页面的加载分支确实在用它，而不是又各写各的。
/// </para>
/// </summary>
public sealed class LoadingHintTests
{
    /// <summary>用到页面级加载提示的三个页面。</summary>
    public static TheoryData<string> Pages => new() { "Home.razor", "Glossary.razor", "ImportExport.razor" };

    /// <summary>
    /// 外观契约。<c>justify-center</c> 是这次丢掉的那个类：没有它，提示就贴在页面左上角，右边整片空白。
    /// </summary>
    [Fact]
    public async Task Renders_A_Centered_Status_Region_With_Spinner_And_Text()
    {
        var html = await RenderAsync("正在加载当前项目的词条数据…");

        // 外层：水平 + 垂直居中的 flex 行，上下留足空白，并作为 status 区域被读屏播报
        var root = Regex.Match(html, @"^<div\b[^>]*>").Value;
        Assert.False(string.IsNullOrEmpty(root), $"最外层应是一个 div，实际渲染：{html}");
        AssertHasClasses(
            root,
            "缺 justify-center 时加载提示会贴在页面左上角、右边整片空白；缺 py-16 则与上下内容挤在一起。",
            "d-flex", "align-center", "justify-center", "py-16");
        Assert.Matches(@"\brole=""status""", root);

        // 转圈：Masa 的不确定态圆环，并与文字之间留出间距（工具类 mr-3 = 12px，取代原来的内联 gap）
        var spinner = Regex.Match(html, @"<div\b[^>]*\bclass=""[^""]*\bm-progress-circular\b[^""]*""[^>]*>").Value;
        Assert.False(string.IsNullOrEmpty(spinner), $"应渲染出 MProgressCircular，实际渲染：{html}");
        AssertHasClasses(
            spinner,
            "转圈必须是不确定态（一直转），并且与右边文字之间要有 12px 间距。",
            "m-progress-circular--indeterminate", "mr-3");

        // 文字：紧跟在转圈之后，用正文小号字
        Assert.Matches(@"<span class=""text-body-2"">正在加载当前项目的词条数据…</span>", html);
        Assert.True(
            html.IndexOf("m-progress-circular", StringComparison.Ordinal) < html.IndexOf("正在加载", StringComparison.Ordinal),
            "转圈应在文字前面");
    }

    /// <summary>文字来自参数：每个页面用自己的说法，告诉用户此刻在等什么。</summary>
    [Theory]
    [InlineData("正在加载术语与词条数据…")]
    [InlineData("正在加载当前项目的发布状态…")]
    public async Task Shows_The_Text_It_Is_Given(string text)
    {
        var html = await RenderAsync(text);

        Assert.Contains($">{text}</span>", html);
    }

    /// <summary>
    /// 三个页面的加载分支必须用共享的 <see cref="LoadingHint"/>，不能再各写一段。
    /// 页面渲染要整套服务与数据库，这里直接读 .razor 源码——与 <c>MasaParameterGuardTests</c> 同一手法。
    /// </summary>
    [Theory]
    [MemberData(nameof(Pages))]
    public void Pages_Use_The_Shared_LoadingHint_In_Their_Loading_Branch(string page)
    {
        var path = Path.Combine(RepoPaths.Root, "src", "MASA.Lingua.Server", "Components", "Pages", page);
        var source = File.ReadAllText(path);

        Assert.True(
            Regex.IsMatch(source, @"@if \(_isLoading\)\s*\{\s*<LoadingHint\s+Text="""),
            $"{page} 的 `@if (_isLoading)` 分支应直接是 <LoadingHint Text=\"…\" />。"
            + "不要在页面里再手写一段转圈 + 文字：三份拷贝各自改，改着改着就会有一份丢了居中（这个守卫就是为此而设）。");
    }

    private static async Task<string> RenderAsync(string text)
    {
        var provider = BlazorTestSupport.CreateServices();
        try
        {
            await using var scope = provider.CreateAsyncScope();
            await using var renderer = new HtmlRenderer(scope.ServiceProvider, NullLoggerFactory.Instance);

            var html = await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var output = await renderer.RenderComponentAsync<LoadingHint>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { [nameof(LoadingHint.Text)] = text }));
                return output.ToHtmlString();
            });

            // HtmlRenderer 会把中文转成数字实体，解码后才好按原文断言
            return WebUtility.HtmlDecode(html).Trim();
        }
        finally
        {
            if (provider is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }
    }

    /// <summary>断言开始标签的 class 里有这些类；缺哪个就点名哪个，并带上缺了会怎样。</summary>
    private static void AssertHasClasses(string openingTag, string consequence, params string[] expected)
    {
        var match = Regex.Match(openingTag, @"\bclass=""([^""]*)""");
        var actual = match.Success
            ? match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            : [];

        var missing = expected.Except(actual, StringComparer.Ordinal).ToArray();
        Assert.True(
            missing.Length == 0,
            $"缺少样式类：{string.Join("、", missing)}（实际 class=\"{string.Join(' ', actual)}\"）。{consequence}");
    }
}
