using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Masa.Blazor.Components.Input;
using MASA.Lingua.Server.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;

// 模拟输入 / 失焦要拿渲染树里的事件处理器编号（RenderTree 下的框架内部 API），不引入 bUnit 就绕不开。
// 抑制范围限定在本文件，BL0006 提示的是「框架未来可能改这些类型」，风险仅在测试内。
#pragma warning disable BL0006

namespace MASA.Lingua.Tests;

/// <summary>
/// 顶栏项目 / 应用切换器用的「可输入搜索的单选框」。
/// <para>
/// 这里钉住的是 Masa 的一个行为：单选 <c>MAutocomplete</c> 把输入框文字删光，等于「删掉当前选中项」，
/// <c>ValueChanged</c> 收到 null。范围不能为空——空值若原样传给页面，项目被清成空、应用下拉随之消失，
/// 而页面内容其实还停在旧应用上（真实出现过）。所以 <see cref="SearchSelect{TItem}"/> 把空值吃掉，
/// 并在用户没选新项就离开输入框时重建组件，让它把当前选中项的文字写回输入框。
/// 升级 Masa.Blazor 后这些用例若失败，先在浏览器里复核「删光文字再点别处」的表现，再决定怎么调。
/// </para>
/// </summary>
public sealed class SearchSelectTests
{
    private sealed record Option(string Value, string Label);

    private static readonly List<Option> Options = [new("a", "项目甲"), new("b", "项目乙"), new("c", "项目丙")];

    /// <summary>扮演页面：持有当前值，收到变化就记下并更新（受控组件的标准用法）。</summary>
    private sealed class Host : ComponentBase
    {
        public string Value { get; private set; } = "a";

        public List<string> Changes { get; } = [];

        public SearchSelect<Option>? Select { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<SearchSelect<Option>>(0);
            builder.AddComponentParameter(1, nameof(SearchSelect<Option>.Items), (IList<Option>)Options);
            builder.AddComponentParameter(2, nameof(SearchSelect<Option>.ItemText), (Func<Option, string>)(o => o.Label));
            builder.AddComponentParameter(3, nameof(SearchSelect<Option>.ItemValue), (Func<Option, string>)(o => o.Value));
            builder.AddComponentParameter(4, nameof(SearchSelect<Option>.Value), Value);
            builder.AddComponentParameter(5, nameof(SearchSelect<Option>.ValueChanged),
                EventCallback.Factory.Create<string>(this, v =>
                {
                    Changes.Add(v);
                    Value = v;
                }));
            builder.AddComponentParameter(6, nameof(SearchSelect<Option>.Label), "项目");
            builder.AddComponentReferenceCapture(7, c => Select = (SearchSelect<Option>)c);
            builder.CloseComponent();
        }
    }

    /// <summary>
    /// 能派发事件的最小渲染器：记下渲染树里最新的 <c>onblur</c> 处理器编号（输入框只有这一个），测试据此模拟失焦。
    /// （输入事件不走 Blazor 事件，Masa 用 JS 监听后回调 <see cref="InputJSModule.OnInput"/>，见 <see cref="Harness.InputAsync"/>。）
    /// </summary>
    private sealed class EventRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        private sealed class TestElementReferenceContext : ElementReferenceContext
        {
        }

        private long _blurHandlerId;

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public ulong BlurHandlerId => (ulong)Interlocked.Read(ref _blurHandlerId);

        protected override void HandleException(Exception exception) => ExceptionDispatchInfo.Capture(exception).Throw();

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            var frames = renderBatch.ReferenceFrames;
            for (var i = 0; i < frames.Count; i++)
            {
                ref readonly var frame = ref frames.Array[i];
                if (frame.FrameType == RenderTreeFrameType.Attribute
                    && frame.AttributeName == "onblur"
                    && frame.AttributeEventHandlerId != 0)
                {
                    Interlocked.Exchange(ref _blurHandlerId, (long)frame.AttributeEventHandlerId);
                }
            }

            return Task.CompletedTask;
        }

        public Task RenderRootAsync(IComponent component)
        {
            // Masa 组件会读取 ElementReference 的 Context 生成选择器：测试渲染器没有浏览器，给一个空上下文让它走通
            ElementReferenceContext = new TestElementReferenceContext();
            var id = AssignRootComponentId(component);
            return Dispatcher.InvokeAsync(() => RenderRootComponentAsync(id));
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ConcurrentQueue<(string Identifier, object?[]? Args)> _jsCalls = new();
        private readonly ConcurrentQueue<DotNetObjectReference<InputJSModule>> _inputModules = new();
        private readonly IServiceProvider _services;
        private readonly EventRenderer _renderer;

        private Harness()
        {
            _services = BlazorTestSupport.CreateServices(OnJsCall);
            _renderer = new EventRenderer(_services);
        }

        public Host Host { get; } = new();

        /// <summary>输入框的 JS 初始化次数：每个 MAutocomplete 实例初始化一次，所以「组件被重建」= 这个数加一。</summary>
        public int InitCount => _inputModules.Count;

        /// <summary>写进输入框的文字（<c>setValue</c> 调用的参数）按发生顺序排列。</summary>
        public IReadOnlyList<string?> TextWrites =>
            [.. _jsCalls.Where(c => c.Identifier == "setValue").Select(c => c.Args is { Length: > 0 } ? c.Args[0] as string : null)];

        private void OnJsCall(string identifier, object?[]? args)
        {
            _jsCalls.Enqueue((identifier, args));
            if (identifier == "init" && args is { Length: > 0 } && args[0] is DotNetObjectReference<InputJSModule> module)
            {
                _inputModules.Enqueue(module);
            }
        }

        /// <summary>渲染并等到初始状态落定：输入框已初始化，且选中项的文字已写进去。</summary>
        public static async Task<Harness> StartAsync()
        {
            var harness = new Harness();
            await harness._renderer.RenderRootAsync(harness.Host);
            Assert.True(
                await harness.WaitUntilAsync(() =>
                    harness.InitCount == 1 && harness.TextWrites.Contains("项目甲") && harness._renderer.BlurHandlerId != 0),
                "输入框没有完成初始化（没有写入选中项的文字 / 没有失焦处理器）");
            return harness;
        }

        /// <summary>模拟用户在输入框里改成这段文字（Masa 用 JS 监听输入，再回调 .NET）。</summary>
        public Task InputAsync(string text) =>
            _renderer.Dispatcher.InvokeAsync(() => _inputModules.Last().Value.OnInput(new ChangeEventArgs { Value = text }));

        /// <summary>模拟输入框失焦（焦点离开输入框）。</summary>
        public Task BlurAsync() =>
            _renderer.Dispatcher.InvokeAsync(() =>
                _renderer.DispatchEventAsync(_renderer.BlurHandlerId, null, new FocusEventArgs()));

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

    [Fact]
    public async Task Clearing_The_Text_Is_Not_Reported_To_The_Page()
    {
        await using var harness = await Harness.StartAsync();

        await harness.InputAsync("");
        await Task.Delay(200); // 给组件内部的异步收尾留出时间：确认「不通知」不是因为还没来得及

        Assert.Empty(harness.Host.Changes);
        Assert.Equal("a", harness.Host.Value);
    }

    [Fact]
    public async Task Leaving_The_Field_After_Clearing_It_Puts_The_Selected_Text_Back()
    {
        await using var harness = await Harness.StartAsync();
        Assert.Equal(1, harness.InitCount);

        await harness.InputAsync("");
        await harness.BlurAsync();

        // 组件被重建（输入框重新初始化），新实例把选中项「项目甲」的文字写回输入框
        Assert.True(
            await harness.WaitUntilAsync(() => harness.InitCount == 2),
            "删光文字后离开输入框，没有重建组件：输入框会一直空着，而范围其实还是原来的");
        Assert.True(
            await harness.WaitUntilAsync(() => harness.TextWrites.Count(t => t == "项目甲") >= 2),
            "重建后没有把选中项的文字写回输入框");
        Assert.Empty(harness.Host.Changes);
    }

    [Fact]
    public async Task Leaving_The_Field_Without_Clearing_It_Does_Not_Rebuild_It()
    {
        await using var harness = await Harness.StartAsync();

        await harness.BlurAsync();
        await Task.Delay(300);

        Assert.Equal(1, harness.InitCount);
    }

    [Fact]
    public async Task Choosing_Another_Item_After_Clearing_Is_Reported_Once_And_Leaving_Does_Not_Rebuild()
    {
        await using var harness = await Harness.StartAsync();

        await harness.InputAsync("");
        await harness.RunAsync(() => harness.Host.Select!.OnValueChanged("b"));

        Assert.Equal(["b"], harness.Host.Changes);
        Assert.Equal("b", harness.Host.Value);

        await harness.BlurAsync();
        await Task.Delay(300);

        Assert.Equal(1, harness.InitCount); // 已经选了新项，没有什么要恢复的
    }

    [Fact]
    public async Task Choosing_The_Current_Item_Again_Is_Not_Reported()
    {
        await using var harness = await Harness.StartAsync();

        // 清空后又选回原来的那一项：对页面没有变化。项目下拉要是把它当成「换项目」，会把应用重置到该项目的第一个
        await harness.InputAsync("");
        await harness.RunAsync(() => harness.Host.Select!.OnValueChanged("a"));

        Assert.Empty(harness.Host.Changes);
    }

    [Fact]
    public async Task An_Empty_Value_From_The_Component_Is_Never_Reported()
    {
        await using var harness = await Harness.StartAsync();

        await harness.RunAsync(() => harness.Host.Select!.OnValueChanged(null));
        await harness.RunAsync(() => harness.Host.Select!.OnValueChanged(""));

        Assert.Empty(harness.Host.Changes);
    }
}
