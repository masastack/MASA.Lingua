using System.Collections.Concurrent;
using System.Net;
using System.Runtime.ExceptionServices;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Server.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// 找内层的 SearchSelect 实例要读渲染树帧（RenderTree 下的框架内部 API），与 SearchSelectTests / TestRenderer 同一手法，不引入 bUnit。
// 抑制范围限定在本文件，BL0006 提示的是「框架未来可能改这些类型」，风险仅在测试内。
#pragma warning disable BL0006

namespace MASA.Lingua.Tests;

/// <summary>
/// 词条矩阵的命名空间筛选：可输入搜索的单选（<see cref="SearchSelect{TItem}"/> 的一层包装）。
/// <para>
/// 钉住两件事。一是选项的约定：「全部命名空间」「（项目根）」固定在最前，其后才是命名空间；
/// 二是取值的转换——<see cref="SearchSelect{TItem}"/> 把空字符串当成「清空输入框」吞掉，而页面里「全部」恰好就是空字符串，
/// 所以选项里用哨兵值，在组件边界与页面的空字符串互转。转换漏了的后果：Value 没映射，输入框显示成空白；
/// 选项取值没换成非空，选「全部命名空间」会被吞掉、没有任何反应。
/// </para>
/// </summary>
public sealed class NamespaceSelectTests
{
    /// <summary>共享、普通、项目根本身（空编码）各一个：空编码不该出现在选项里，项目根是单独的一项。</summary>
    private static readonly TranslationNamespace[] Sample =
    [
        new() { Code = "common", IsShared = true },
        new() { Code = "order" },
        new() { Code = "" },
        new() { Code = "user" },
    ];

    // ------------------------------------------------------------------
    // 选项与取值转换（纯逻辑）
    // ------------------------------------------------------------------

    [Fact]
    public void Options_Pin_All_And_Project_Root_First_Then_List_The_Namespaces_In_Given_Order()
    {
        var options = NamespaceSelect.BuildOptions(Sample);

        (string Value, string Label)[] expected =
        [
            (NamespaceSelect.AllOptionValue, "全部命名空间"),
            (NamespaceSelect.RootValue, "（项目根）"),
            ("common", "common · 共享"),
            ("order", "order"),
            ("user", "user"),
        ];
        Assert.Equal(expected, options.Select(o => (o.Value, o.Label)).ToArray());
    }

    [Fact]
    public void Options_Without_Any_Namespace_Are_Just_The_Two_Pinned_Ones()
    {
        var options = NamespaceSelect.BuildOptions([]);

        Assert.Equal(
            [NamespaceSelect.AllOptionValue, NamespaceSelect.RootValue],
            options.Select(o => o.Value).ToArray());
    }

    [Theory]
    [InlineData("", NamespaceSelect.AllOptionValue)] // 页面的「全部」是空字符串，进组件时换成非空的哨兵值
    [InlineData(NamespaceSelect.RootValue, NamespaceSelect.RootValue)]
    [InlineData("order", "order")]
    public void Page_Value_Becomes_The_Option_Value(string pageValue, string optionValue) =>
        Assert.Equal(optionValue, NamespaceSelect.ToOptionValue(pageValue));

    [Fact]
    public void A_Missing_Page_Value_Means_All()
    {
        Assert.Equal(NamespaceSelect.AllOptionValue, NamespaceSelect.ToOptionValue(null));
    }

    [Theory]
    [InlineData(NamespaceSelect.AllOptionValue, "")] // 出组件时哨兵值还原成页面的空字符串
    [InlineData(NamespaceSelect.RootValue, NamespaceSelect.RootValue)]
    [InlineData("order", "order")]
    public void Option_Value_Becomes_The_Page_Value(string optionValue, string pageValue) =>
        Assert.Equal(pageValue, NamespaceSelect.ToPageValue(optionValue));

    // ------------------------------------------------------------------
    // 渲染（静态 HTML）
    // ------------------------------------------------------------------

    /// <summary>
    /// 必须是可输入搜索的 MAutocomplete（不是纯下拉），且带着页面传进来的宽度类与可见的「命名空间」标签。
    /// 做法同 <c>MainLayoutScopeSwitcherTests</c>：官方 <see cref="HtmlRenderer"/> 渲染真实组件。
    /// </summary>
    [Fact]
    public async Task Renders_A_Searchable_Autocomplete_Labelled_As_Namespace()
    {
        var provider = BlazorTestSupport.CreateServices();
        try
        {
            await using var scope = provider.CreateAsyncScope();
            await using var renderer = new HtmlRenderer(scope.ServiceProvider, NullLoggerFactory.Instance);

            var html = await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var output = await renderer.RenderComponentAsync<NamespaceSelect>(ParameterView.FromDictionary(
                    new Dictionary<string, object?>
                    {
                        [nameof(NamespaceSelect.Namespaces)] = Sample,
                        [nameof(NamespaceSelect.Value)] = "",
                        [nameof(NamespaceSelect.Class)] = "lingua-filter-ns",
                    }));
                return output.ToHtmlString();
            });
            html = WebUtility.HtmlDecode(html);

            Assert.Matches(
                @"class=""[^""]*\bm-autocomplete\b[^""]*\blingua-filter-ns\b[^""]*""|class=""[^""]*\blingua-filter-ns\b[^""]*\bm-autocomplete\b[^""]*""",
                html);
            Assert.Matches(@">命名空间</label>", html);
        }
        finally
        {
            if (provider is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }
    }

    // ------------------------------------------------------------------
    // 与真实 SearchSelect / MAutocomplete 联动（要 AfterRender 与 JS 回填，HtmlRenderer 做不到）
    // ------------------------------------------------------------------

    /// <summary>
    /// 输入框里显示的文字取决于「Value 映射成了哪个选项」：页面的空字符串必须映射到「全部命名空间」，
    /// 否则 MAutocomplete 找不到选中项，输入框是空白的（看起来像没选，而页面其实在显示全部）。
    /// </summary>
    [Theory]
    [InlineData("", "全部命名空间")]
    [InlineData(NamespaceSelect.RootValue, "（项目根）")]
    [InlineData("order", "order")]
    [InlineData("common", "common · 共享")]
    public async Task The_Input_Shows_The_Text_Of_The_Current_Filter(string pageValue, string expectedText)
    {
        await using var harness = await Harness.StartAsync(pageValue);

        Assert.True(
            await harness.WaitUntilAsync(() => harness.TextWrites.Contains(expectedText)),
            $"当前筛选值为 \"{pageValue}\" 时，输入框没有显示「{expectedText}」（实际写入过：{string.Join(" | ", harness.TextWrites.Select(t => t ?? "<null>"))}）");
    }

    /// <summary>选了另一项：页面收到的是页面一侧的取值——「全部」是空字符串，项目根与命名空间原样。</summary>
    [Theory]
    [InlineData("order", NamespaceSelect.AllOptionValue, "")]
    [InlineData("", NamespaceSelect.RootValue, NamespaceSelect.RootValue)]
    [InlineData("", "order", "order")]
    [InlineData("order", "common", "common")]
    public async Task Choosing_Another_Option_Reports_The_Page_Value(string current, string chosenOption, string reported)
    {
        await using var harness = await Harness.StartAsync(current);
        var select = await harness.FindSearchSelectAsync();

        await harness.RunAsync(() => select.OnValueChanged(chosenOption));

        Assert.Equal([reported], harness.Host.Changes);
        Assert.Equal(reported, harness.Host.Value);
    }

    /// <summary>
    /// 当前就是「全部」时再选「全部命名空间」：对页面没有变化，不上报。
    /// 要是 Value 没映射成哨兵值，SearchSelect 会把它当成换了一项而上报，页面白白回到第 1 页并重建一遍筛选。
    /// </summary>
    [Fact]
    public async Task Choosing_The_Current_All_Again_Is_Not_Reported()
    {
        await using var harness = await Harness.StartAsync("");
        var select = await harness.FindSearchSelectAsync();

        await harness.RunAsync(() => select.OnValueChanged(NamespaceSelect.AllOptionValue));

        Assert.Empty(harness.Host.Changes);
    }

    /// <summary>
    /// SearchSelect 要稳定的 Items 实例（每次渲染都 new 一份，它会把过滤结果整个重算）：
    /// 页面重渲染但命名空间还是同一份时，选项实例不变；命名空间换了一份（词条树重载）才重建。
    /// </summary>
    [Fact]
    public async Task Options_Are_Rebuilt_Only_When_The_Namespaces_Instance_Changes()
    {
        await using var harness = await Harness.StartAsync("");
        var first = (await harness.FindSearchSelectAsync()).Items;

        await harness.Host.RerenderAsync();
        Assert.Same(first, (await harness.FindSearchSelectAsync()).Items);

        harness.Host.Namespaces = [.. Sample, new TranslationNamespace { Code = "cart" }];
        await harness.Host.RerenderAsync();
        var rebuilt = (await harness.FindSearchSelectAsync()).Items;

        Assert.NotSame(first, rebuilt);
        Assert.Contains(rebuilt, o => o.Value == "cart");
    }

    /// <summary>扮演页面：持有当前筛选值与命名空间，收到变化就记下并更新（受控组件的标准用法）。</summary>
    private sealed class Host : ComponentBase
    {
        public string Value { get; set; } = "";

        public IReadOnlyList<TranslationNamespace> Namespaces { get; set; } = Sample;

        public List<string> Changes { get; } = [];

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<NamespaceSelect>(0);
            builder.AddComponentParameter(1, nameof(NamespaceSelect.Namespaces), Namespaces);
            builder.AddComponentParameter(2, nameof(NamespaceSelect.Value), Value);
            builder.AddComponentParameter(3, nameof(NamespaceSelect.ValueChanged),
                EventCallback.Factory.Create<string>(this, v =>
                {
                    Changes.Add(v);
                    Value = v;
                }));
            builder.CloseComponent();
        }

        /// <summary>页面因别的原因重渲染了一次（参数对子组件来说是「重新给了一遍」）。</summary>
        public Task RerenderAsync() => InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// 能按组件类型在渲染树里找实例的最小渲染器：跑完整的组件生命周期（含 OnAfterRender，Masa 靠它把输入文字回填给 JS），
    /// 不输出 DOM。找内层 <see cref="SearchSelect{TItem}"/> 是为了直接喂它「用户选了某一项」，而不必在测试里点开下拉列表。
    /// </summary>
    private sealed class FrameRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        private sealed class TestElementReferenceContext : ElementReferenceContext
        {
        }

        private int _rootComponentId = -1;

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        protected override void HandleException(Exception exception) => ExceptionDispatchInfo.Capture(exception).Throw();

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

        public Task RenderRootAsync(IComponent component)
        {
            // Masa 组件会读取 ElementReference 的 Context 生成选择器：测试渲染器没有浏览器，给一个空上下文让它走通
            ElementReferenceContext = new TestElementReferenceContext();
            _rootComponentId = AssignRootComponentId(component);
            var id = _rootComponentId;
            return Dispatcher.InvokeAsync(() => RenderRootComponentAsync(id));
        }

        /// <summary>沿组件帧从根往下找第一个 <typeparamref name="T"/> 类型的组件实例。必须在 <see cref="Dispatcher"/> 上调用。</summary>
        public T? FindComponent<T>() where T : class, IComponent => FindComponent<T>(_rootComponentId);

        private T? FindComponent<T>(int componentId) where T : class, IComponent
        {
            var frames = GetCurrentRenderTreeFrames(componentId);
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames.Array[i];
                if (frame.FrameType != RenderTreeFrameType.Component)
                {
                    continue;
                }

                if (frame.Component is T match)
                {
                    return match;
                }

                if (FindComponent<T>(frame.ComponentId) is { } nested)
                {
                    return nested;
                }
            }

            return null;
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ConcurrentQueue<(string Identifier, object?[]? Args)> _jsCalls = new();
        private readonly IServiceProvider _services;
        private readonly FrameRenderer _renderer;

        private Harness(string value)
        {
            _services = BlazorTestSupport.CreateServices((identifier, args) => _jsCalls.Enqueue((identifier, args)));
            _renderer = new FrameRenderer(_services);
            Host = new Host { Value = value };
        }

        public Host Host { get; }

        /// <summary>写进输入框的文字（Masa 的 <c>setValue</c> 调用的参数）按发生顺序排列。</summary>
        public IReadOnlyList<string?> TextWrites =>
            [.. _jsCalls.Where(c => c.Identifier == "setValue").Select(c => c.Args is { Length: > 0 } ? c.Args[0] as string : null)];

        /// <summary>以页面当前的筛选值为 <paramref name="value"/> 渲染一次。</summary>
        public static async Task<Harness> StartAsync(string value)
        {
            var harness = new Harness(value);
            await harness._renderer.RenderRootAsync(harness.Host);
            return harness;
        }

        /// <summary>内层的 SearchSelect：它的 <c>OnValueChanged</c> 就是用户在列表里选中一项后 MAutocomplete 回调的入口。</summary>
        public Task<SearchSelect<NamespaceSelect.NsOption>> FindSearchSelectAsync() =>
            _renderer.Dispatcher.InvokeAsync(() =>
                _renderer.FindComponent<SearchSelect<NamespaceSelect.NsOption>>()
                ?? throw new InvalidOperationException("渲染树里没有找到 SearchSelect"));

        public Task RunAsync(Func<Task> action) => _renderer.Dispatcher.InvokeAsync(action);

        public async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return true;
                }

                await Task.Delay(20);
            }

            return condition();
        }

        public async ValueTask DisposeAsync()
        {
            _renderer.Dispose();
            if (_services is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }
    }
}
