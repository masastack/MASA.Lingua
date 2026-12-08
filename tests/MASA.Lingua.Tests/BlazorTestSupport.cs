using System.Runtime.ExceptionServices;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

// TestRenderer 要直接驱动 Renderer / RenderBatch 才能统计「组件真正重渲染了几次」；不引入 bUnit 就绕不开这些框架内部类型。
// 抑制范围限定在本文件，BL0006 提示的是「框架未来可能改这些类型」，风险仅在测试内。
#pragma warning disable BL0006

namespace MASA.Lingua.Tests;

/// <summary>
/// 最小 Renderer：不输出 DOM，只驱动组件生命周期（含 OnAfterRender）；组件内抛出的异常原样抛给测试。
/// 注意与官方 <c>HtmlRenderer</c> 的分工：HtmlRenderer 是静态渲染，<b>不会调用 OnAfterRender</b>、
/// 也不会执行 Masa 靠 JS 回填的输入值，适合断言 HTML；要统计重渲染次数（靠 OnAfterRender 计数）就得用它。
/// </summary>
internal sealed class TestRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
{
    private int _rootComponentId = -1;

    public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

    protected override void HandleException(Exception exception) => ExceptionDispatchInfo.Capture(exception).Throw();

    protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

    public Task RenderRootAsync(IComponent component)
    {
        // Masa 组件（MNavigationDrawer / MSelect 等）会读取 ElementReference 的 Context 生成选择器：
        // 测试渲染器没有浏览器，给一个空上下文让 GetSelector 走通（选择器内容不参与断言）。
        ElementReferenceContext = new EmptyElementReferenceContext();
        var id = AssignRootComponentId(component);
        _rootComponentId = id;
        return Dispatcher.InvokeAsync(() => RenderRootComponentAsync(id));
    }

    private sealed class EmptyElementReferenceContext : ElementReferenceContext;

    /// <summary>
    /// 在当前渲染树里找「带指定属性值的元素」身上某个事件的处理器 id；没有这个元素、或元素上没挂这个事件时返回 null。
    /// <para>
    /// 静态 HTML 里看不到事件处理器（HtmlRenderer 不输出委托），而「哪些元素挂了 click」恰恰是行为的一部分
    /// （不该挂的地方挂了，每次点击都会白白多一次电路往返）。这里直接读渲染树帧：沿组件帧从根往下找，
    /// 所以不需要事先知道被测组件的 id。取到的 id 可以交给 <see cref="Renderer.DispatchEventAsync(ulong, EventFieldInfo?, EventArgs)"/>
    /// 走真实的事件管线。必须在 <see cref="Dispatcher"/> 上调用。
    /// </para>
    /// </summary>
    public ulong? FindEventHandlerId(string elementName, string attributeName, string attributeValue, string eventName) =>
        FindElement(elementName, attributeName, attributeValue) is { } element && element.EventHandlerIds.TryGetValue(eventName, out var id)
            ? id
            : null;

    /// <summary>
    /// 在当前渲染树里找「带指定属性值的元素」（文档顺序里的第一个），返回它此刻的全部属性与事件处理器；找不到返回 null。
    /// 用来断言「这个元素现在在不在」（例如只有未保存的格子才有的按钮）以及它的 title / aria-label 等属性——
    /// 比 HTML 字符串更能表达「渲染树里此刻有什么」，且能看到 HtmlRenderer 静态输出里没有的交互后状态。
    /// 属性值取原始对象（字符串属性是 string）。必须在 <see cref="Dispatcher"/> 上调用。
    /// </summary>
    public RenderedElement? FindElement(string elementName, string attributeName, string attributeValue) =>
        FindElement(_rootComponentId, elementName, attributeName, attributeValue);

    private RenderedElement? FindElement(int componentId, string elementName, string attributeName, string attributeValue)
    {
        var frames = GetCurrentRenderTreeFrames(componentId);
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames.Array[i];
            if (frame.FrameType == RenderTreeFrameType.Component)
            {
                if (FindElement(frame.ComponentId, elementName, attributeName, attributeValue) is { } nested)
                {
                    return nested;
                }

                continue;
            }

            if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != elementName)
            {
                continue;
            }

            // 元素的属性帧紧跟在元素帧后面，遇到第一个非属性帧为止
            var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
            var handlers = new Dictionary<string, ulong>(StringComparer.Ordinal);
            for (var j = i + 1; j < i + frame.ElementSubtreeLength && frames.Array[j].FrameType == RenderTreeFrameType.Attribute; j++)
            {
                var attribute = frames.Array[j];
                if (attribute.AttributeEventHandlerId > 0)
                {
                    handlers[attribute.AttributeName] = attribute.AttributeEventHandlerId;
                }
                else
                {
                    attributes[attribute.AttributeName] = attribute.AttributeValue;
                }
            }

            if (attributes.TryGetValue(attributeName, out var value) && value as string == attributeValue)
            {
                return new RenderedElement(attributes, handlers);
            }
        }

        return null;
    }
}

/// <summary><see cref="TestRenderer.FindElement"/> 找到的元素：普通属性（名 → 值）与挂了处理器的事件（名 → 处理器 id）。</summary>
internal sealed record RenderedElement(
    IReadOnlyDictionary<string, object?> Attributes,
    IReadOnlyDictionary<string, ulong> EventHandlerIds)
{
    /// <summary>字符串属性的值；没有这个属性（或不是字符串）返回 null。</summary>
    public string? Text(string attributeName) => Attributes.TryGetValue(attributeName, out var value) ? value as string : null;
}

/// <summary>
/// AI 翻译桩：页面加载 / 发布门禁只要求翻译入口「存在」，不参与数据；需要返回结果时再扩展。
/// </summary>
internal sealed class StubAiTranslationService : IAiTranslationService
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

/// <summary>
/// IWebHostEnvironment 桩：发布产物目录等路径解析用（ContentRoot 指向调用方给的临时目录，测试结束自行删除）。
/// </summary>
internal sealed class TestWebHostEnvironment(string root) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "MASA.Lingua.Tests";
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = Path.Combine(root, "wwwroot");
    public string EnvironmentName { get; set; } = "Test";
    public string ContentRootPath { get; set; } = root;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

/// <summary>
/// 组件渲染测试共用的服务容器：Masa.Blazor 组件在渲染 / AfterRender 阶段依赖 MasaBlazor 服务、NavigationManager 与 JS 互操作，
/// 这里给出最小可用的一套（JS 全部短路成空实现），让 <c>HtmlRenderer</c> / 自建 Renderer 能在没有浏览器的环境里渲染 Masa 组件。
/// </summary>
internal static class BlazorTestSupport
{
    /// <param name="onModuleCall">
    /// 记录 JS 模块上的每次调用（函数名 + 参数）。传入后，模块调用返回的 <see cref="IJSObjectReference"/> 也是可记录的桩
    /// （Masa 输入框的 <c>init</c> 要拿它回写文字、测试要拿它的 <c>DotNetObjectReference</c> 模拟输入事件）；
    /// 不传则保持原来的最简行为（模块里的调用一律返回空）。
    /// </param>
    /// <param name="configure">在基础注册之后追加 / 覆盖服务（被测组件自己的依赖，例如布局要的范围、PM 目录）。</param>
    public static IServiceProvider CreateServices(
        Action<string, object?[]?>? onModuleCall = null,
        Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // MChip / MButton / MProgressCircular / MIcon / MNavigationDrawer 等需要 MasaBlazor 服务
        services.AddMasaBlazor();
        // MButton / MChip 注入 NavigationManager（Href 处理用）
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        // MButton ripple 等 OnAfterRender 阶段的 JS 调用：测试渲染走短路桩
        services.AddSingleton<IJSRuntime>(new StubJs(onModuleCall));
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// 在渲染线程上轮询条件：既读页面状态，也给加载的续体让出调度机会。
    /// 断言的等待都必须走它，不能 <c>Thread.Sleep</c> 后直接读（会漏掉尚未调度完的加载续体）。
    /// </summary>
    public static async Task<bool> WaitUntilAsync(
        Renderer renderer, Func<bool> condition, TimeSpan timeout, TimeSpan? pollInterval = null)
    {
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(20);
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await renderer.Dispatcher.InvokeAsync(condition))
            {
                return true;
            }

            await Task.Delay(interval);
        }

        return await renderer.Dispatcher.InvokeAsync(condition);
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("https://test.localhost/", "https://test.localhost/");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    /// <summary>
    /// JS 桩：MButton 的 ripple、MMenu 的 activatable 模块都会在 AfterRender 阶段调 JS。
    /// 返回非 null 的 <see cref="IJSObjectReference"/> 是必须的 —— 激活类组件会继续对它调
    /// <c>invokeMethodAsync</c>，给 null 会 NRE（不是「JS 未实现」而是「引用为空」）。
    /// </summary>
    private sealed class StubJs(Action<string, object?[]?>? onModuleCall) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (typeof(TValue) == typeof(IJSObjectReference) || typeof(TValue) == typeof(IJSInProcessObjectReference))
            {
                return ValueTask.FromResult((TValue)(object)new StubJsObject(onModuleCall));
            }

            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    /// <summary>
    /// JS 模块引用桩：所有 invoke 调用都是空实现；传了记录回调时，先记下这次调用，
    /// 且要 <see cref="IJSObjectReference"/> 的调用（如 Masa 的 <c>init</c>）返回另一个同样可记录的桩而不是 null。
    /// </summary>
    private sealed class StubJsObject(Action<string, object?[]?>? onCall = null) : IJSObjectReference, IJSInProcessObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            onCall?.Invoke(identifier, args);
            return onCall is not null && typeof(TValue) == typeof(IJSObjectReference)
                ? ValueTask.FromResult((TValue)(object)new StubJsObject(onCall))
                : ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public TValue Invoke<TValue>(string identifier, params object?[]? args) => default!;

        void IDisposable.Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
