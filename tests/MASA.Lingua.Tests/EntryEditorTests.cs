using System.Net;
using System.Text.RegularExpressions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Server.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// 拿被测组件实例要用 RenderTreeBuilder.AddComponentReferenceCapture（命名空间 RenderTree 下的框架内部 API），不引入 bUnit 就绕不开。
// 抑制范围限定在本文件，BL0006 提示的是「框架未来可能改这些类型」，风险仅在测试内。
#pragma warning disable BL0006

namespace MASA.Lingua.Tests;

/// <summary>
/// 词条编辑抽屉：表单规则（哪些算改动、怎样组装保存内容）直接测 <see cref="EntryEditForm"/>，
/// 渲染 / 保存回调 / 「只在关 → 开时重建表单」 / 「收起后不再跟着页面重渲染」都用官方 <see cref="HtmlRenderer"/> 驱动一个模拟页面的宿主来验证。
/// </summary>
public sealed class EntryEditorTests
{
    private static readonly string[] Cultures = ["zh-CN", "en-US", "ja-JP"];

    private static TranslationEntry NewEntry(
        string key = "submit",
        string source = "提交",
        string? context = null,
        int? maxLength = null,
        params (string Culture, string Text, TranslationStatus Status)[] translations)
    {
        var entry = new TranslationEntry
        {
            Key = key,
            SourceText = source,
            Context = context,
            MaxLength = maxLength,
            Namespace = new TranslationNamespace { Code = "order" }
        };
        entry.Translations.Add(new TranslationValue { EntryId = entry.Id, Culture = "zh-CN", Text = source, Status = TranslationStatus.Approved });
        foreach (var (culture, text, status) in translations)
        {
            entry.Translations.Add(new TranslationValue { EntryId = entry.Id, Culture = culture, Text = text, Status = status });
        }

        return entry;
    }

    private static EntryEditForm NewForm(TranslationEntry entry, IReadOnlyDictionary<string, string>? drafts = null) =>
        new(entry, Cultures, "zh-CN", drafts);

    // ---------------------------------------------------------------------
    // 表单规则
    // ---------------------------------------------------------------------

    [Fact]
    public void Fresh_Form_Starts_From_Saved_Texts_With_No_Changes()
    {
        var entry = NewEntry(context: "按钮", translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        var form = NewForm(entry);

        Assert.Equal("提交", form.ValueOf("zh-CN"));
        Assert.Equal("Submit", form.ValueOf("en-US"));
        Assert.Equal("", form.ValueOf("ja-JP")); // 缺失的语种从空开始
        Assert.Equal("按钮", form.Context);
        Assert.Equal(0, form.ChangedCount);

        var result = form.Build();
        Assert.Null(result.Edit); // 没有改动：无需落库
        Assert.Null(result.Error);
    }

    [Fact]
    public void Only_Changed_Cultures_Are_Sent_So_Untouched_Ones_Are_Not_Rewritten()
    {
        var entry = NewEntry(translations:
        [
            ("en-US", "Submit", TranslationStatus.Approved),
            ("ja-JP", "送信", TranslationStatus.NeedsReview)
        ]);
        var form = NewForm(entry);

        form.Set("en-US", "Submit order");

        Assert.Equal(1, form.ChangedCount);
        var result = form.Build();
        Assert.Null(result.Error);
        Assert.NotNull(result.Edit);
        Assert.Null(result.Edit.Context); // 上下文没动 → null（仓储据此保持原值）
        var sent = Assert.Single(result.Edit.Translations);
        Assert.Equal("en-US", sent.Key);
        Assert.Equal("Submit order", sent.Value);
    }

    [Fact]
    public void Reverting_A_Value_To_Its_Saved_Text_Is_Not_A_Change()
    {
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        var form = NewForm(entry);

        form.Set("en-US", "Submit order");
        Assert.Equal(1, form.ChangedCount);

        form.Set("en-US", "Submit");
        Assert.Equal(0, form.ChangedCount);
        Assert.Null(form.Build().Edit);
    }

    [Fact]
    public void Typing_Into_A_Missing_Translation_Counts_As_A_Change_And_Clearing_It_Again_Does_Not()
    {
        var form = NewForm(NewEntry());

        form.Set("ja-JP", "送信");
        Assert.True(form.IsChanged("ja-JP"));
        Assert.Equal("送信", Assert.Single(form.Build().Edit!.Translations).Value);

        form.Set("ja-JP", null); // 组件清空输入时可能传 null：按空串处理，与「缺失」的基线相同
        Assert.False(form.IsChanged("ja-JP"));
        Assert.Null(form.Build().Edit);
    }

    [Fact]
    public void Row_Drafts_Seed_The_Form_And_Count_As_Changes_Against_The_Saved_Text()
    {
        var entry = NewEntry(translations:
        [
            ("en-US", "Submit", TranslationStatus.Approved),
            ("ja-JP", "送信", TranslationStatus.Approved)
        ]);
        // 矩阵里敲到一半的草稿：en-US 与已保存不同；ja-JP 的「草稿」恰好等于已保存文本（不算改动）；语种大小写不敏感
        var drafts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["EN-us"] = "Submit order",
            ["ja-JP"] = "送信"
        };

        var form = NewForm(entry, drafts);

        Assert.Equal("Submit order", form.ValueOf("en-US"));
        Assert.Equal(1, form.ChangedCount);
        var sent = Assert.Single(form.Build().Edit!.Translations);
        Assert.Equal("en-US", sent.Key);
        Assert.Equal("Submit order", sent.Value);

        // 在抽屉里把草稿改回原样 = 放弃那条草稿
        form.Set("en-US", "Submit");
        Assert.Equal(0, form.ChangedCount);
    }

    [Fact]
    public void Context_Is_Null_When_Untouched_Empty_When_Cleared_And_Text_When_Edited()
    {
        var entry = NewEntry(context: "按钮文案", translations: [("en-US", "Submit", TranslationStatus.Approved)]);

        var untouched = NewForm(entry);
        untouched.Set("en-US", "Submit order");
        Assert.Null(untouched.Build().Edit!.Context);

        var cleared = NewForm(entry);
        cleared.Context = "";
        Assert.True(cleared.ContextChanged);
        var clearedEdit = cleared.Build().Edit!;
        Assert.Equal("", clearedEdit.Context); // 空串 = 清空（null 才是「保持」）
        Assert.Empty(clearedEdit.Translations); // 只改上下文：不带译文

        var edited = NewForm(entry);
        edited.Context = "提交订单的按钮";
        Assert.Equal("提交订单的按钮", edited.Build().Edit!.Context);
        Assert.Equal(1, edited.ChangedCount);

        // 输入框被清空时组件可能把 null 写进来：按空串处理
        var nullContext = NewForm(NewEntry());
        nullContext.Context = null!;
        Assert.Equal("", nullContext.Context);
        Assert.False(nullContext.ContextChanged); // 原本就没有上下文：null → "" 不是改动
    }

    [Fact]
    public void Clearing_The_Source_Text_Is_Rejected_With_A_Reason()
    {
        var form = NewForm(NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]));

        form.Set("zh-CN", "   ");
        form.Set("en-US", "Submit order"); // 即使同时改了别的语种，也不能带着空源文案落库

        var result = form.Build();
        Assert.Null(result.Edit);
        Assert.Contains("源语言文案不能为空", result.Error);

        // 改成别的非空文案则放行，并且源语种的新文本随 Translations 交给页面（页面据此更新 SourceText）
        form.Set("zh-CN", "提交订单");
        var ok = form.Build();
        Assert.Null(ok.Error);
        Assert.Equal("提交订单", ok.Edit!.Translations["zh-CN"]);
    }

    [Fact]
    public void Multiline_Text_Is_Kept_Verbatim()
    {
        // 抽屉存在的核心原因：行内单行输入框会剥掉换行，这里必须原样保留（含 \r\n）
        var form = NewForm(NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]));

        form.Set("en-US", "Line one\nLine two");
        form.Set("ja-JP", "一行目\r\n二行目");

        var sent = form.Build().Edit!.Translations;
        Assert.Equal("Line one\nLine two", sent["en-US"]);
        Assert.Equal("一行目\r\n二行目", sent["ja-JP"]);
    }

    // ---------------------------------------------------------------------
    // 渲染与生命周期
    // ---------------------------------------------------------------------

    private static readonly IServiceProvider Services = BlazorTestSupport.CreateServices();

    private sealed record EditorState(
        bool Open,
        TranslationEntry? Entry,
        IReadOnlyDictionary<string, string>? Drafts = null,
        bool Busy = false,
        string? Error = null);

    /// <summary>计数子类：BuildRenderTree 只在组件真正渲染时调用，次数 = 实际渲染次数（与 Renderer 种类无关）。</summary>
    private sealed class ProbeEditor : EntryEditor
    {
        public int Renders { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            Renders++;
            base.BuildRenderTree(builder);
        }
    }

    /// <summary>模拟页面：按当前 State 给抽屉传参；每次渲染回调都是新实例，如同页面里的 lambda。</summary>
    private sealed class Host : ComponentBase
    {
        /// <summary>初始状态与「实例已创建」回调：HtmlRenderer 自己 new 组件，测试要靠回调拿到实例，之后才能改状态再刷新。</summary>
        [Parameter] public EditorState? Initial { get; set; }
        [Parameter] public Action<Host>? OnCreated { get; set; }

        public EditorState State { get; set; } = null!;
        public ProbeEditor? Editor { get; private set; }
        public int Saved { get; private set; }
        public int Closed { get; private set; }
        public EntryEdit? LastSaved { get; private set; }

        public void Refresh() => StateHasChanged();

        protected override void OnInitialized()
        {
            State ??= Initial!;
            OnCreated?.Invoke(this);
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var s = State;
            builder.OpenComponent<ProbeEditor>(0);
            builder.AddComponentParameter(1, nameof(EntryEditor.Open), s.Open);
            builder.AddComponentParameter(2, nameof(EntryEditor.Entry), s.Entry);
            builder.AddComponentParameter(3, nameof(EntryEditor.Cultures), (IReadOnlyList<string>)Cultures);
            builder.AddComponentParameter(4, nameof(EntryEditor.DefaultCulture), "zh-CN");
            builder.AddComponentParameter(5, nameof(EntryEditor.Drafts), s.Drafts);
            builder.AddComponentParameter(6, nameof(EntryEditor.Busy), s.Busy);
            builder.AddComponentParameter(7, nameof(EntryEditor.Error), s.Error);
            builder.AddComponentParameter(8, nameof(EntryEditor.OnSave), EventCallback.Factory.Create<EntryEdit>(this, edit =>
            {
                Saved++;
                LastSaved = edit;
            }));
            builder.AddComponentParameter(9, nameof(EntryEditor.OnClose), EventCallback.Factory.Create(this, () => Closed++));
            builder.AddComponentReferenceCapture(10, c => Editor = (ProbeEditor)c);
            builder.CloseComponent();
        }
    }

    /// <summary>
    /// 用官方 HtmlRenderer 驱动宿主：能取任意时刻的 HTML，也能像页面那样改状态后重渲染。
    /// 静态渲染不会调用 OnAfterRender，也不会执行 Masa 靠 JS 回填的输入框内容——
    /// 所以输入框里的值要读 <see cref="EntryEditor.Form"/>，重渲染次数靠 <see cref="ProbeEditor"/> 数 BuildRenderTree。
    /// </summary>
    private sealed class HtmlRig : IAsyncDisposable
    {
        private readonly HtmlRenderer _renderer = new(Services, NullLoggerFactory.Instance);
        private Host? _host;
        private HtmlRootComponent _root; // 结构体：StartAsync 里赋值

        public ProbeEditor Editor => _host!.Editor!;

        public int Renders => Editor.Renders;

        public int Saved => _host!.Saved;

        public int Closed => _host!.Closed;

        public EntryEdit? LastSaved => _host!.LastSaved;

        public static async Task<HtmlRig> StartAsync(EditorState initial)
        {
            var rig = new HtmlRig();
            rig._root = await rig._renderer.Dispatcher.InvokeAsync(() =>
                rig._renderer.RenderComponentAsync<Host>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(Host.Initial)] = initial,
                    [nameof(Host.OnCreated)] = (Action<Host>)(host => rig._host = host)
                })));
            return rig;
        }

        /// <summary>页面重渲染一次（可带新状态）。</summary>
        public Task RerenderAsync(EditorState? next = null) =>
            _renderer.Dispatcher.InvokeAsync(() =>
            {
                if (next is not null)
                {
                    _host!.State = next;
                }

                _host!.Refresh();
            });

        /// <summary>在渲染器上下文里跑一段触发组件逻辑的代码（组件方法里有 StateHasChanged，必须在所属 Dispatcher 上执行）。</summary>
        public Task InvokeAsync(Func<Task> action) => _renderer.Dispatcher.InvokeAsync(action);

        /// <summary>当前 HTML（已解码实体，便于直接按中文断言）。取 HTML 必须在渲染器的 Dispatcher 上。</summary>
        public Task<string> GetHtmlAsync() => _renderer.Dispatcher.InvokeAsync(() => WebUtility.HtmlDecode(_root.ToHtmlString()));

        public ValueTask DisposeAsync() => _renderer.DisposeAsync();
    }

    private static bool IsDisabled(string html, string buttonText)
    {
        foreach (Match m in Regex.Matches(html, @"<button(?<attrs>[^>]*)>(?<body>.*?)</button>", RegexOptions.Singleline))
        {
            if (m.Groups["body"].Value.Contains(buttonText, StringComparison.Ordinal))
            {
                return Regex.IsMatch(m.Groups["attrs"].Value, @"\bdisabled\b");
            }
        }

        throw new Xunit.Sdk.XunitException($"button with text '{buttonText}' not found in: {html}");
    }

    [Fact]
    public async Task Open_Editor_Renders_Key_Per_Culture_Textareas_Hints_And_Disabled_Save_Without_Changes()
    {
        var entry = NewEntry(context: "按钮文案", maxLength: 20, translations:
        [
            ("en-US", "Line one\nLine two", TranslationStatus.Approved),
            ("ja-JP", "送信", TranslationStatus.NeedsReview)
        ]);
        entry.Translations.Single(t => t.Culture == "ja-JP").ReviewComment = "占位符需要复核";

        await using var rig = await HtmlRig.StartAsync(new EditorState(true, entry));
        var html = await rig.GetHtmlAsync();

        Assert.Contains("编辑词条", html);
        Assert.Contains("order.submit", html);

        // 每个语种一个多行文本框（带 lang，便于读屏与断字），上下文一个单行输入框
        foreach (var culture in Cultures)
        {
            Assert.Matches($@"<textarea\b[^>]*\blang=""{culture}""", html);
        }

        Assert.Equal(3, Regex.Matches(html, @"<textarea\b").Count);

        // 含换行的译文原样进了表单（行内单行 <input> 做不到这一点）
        Assert.Equal("Line one\nLine two", rig.Editor.Form!.ValueOf("en-US"));
        Assert.Equal("按钮文案", rig.Editor.Form.Context);

        Assert.Contains("长度 ≤ 20", html);               // 最大长度提示
        Assert.Contains("源语言文案：修改后", html);        // 源语言改动的连带影响
        Assert.Contains("待复核：占位符需要复核", html);     // 待复核原因跟着语种展示
        Assert.DoesNotContain("自动上报", html);

        Assert.True(IsDisabled(html, "保存")); // 没有改动：保存禁用
        Assert.Contains("没有修改", html);
    }

    [Fact]
    public async Task Optional_Chips_Only_Show_When_They_Apply()
    {
        // 没有最大长度、非自动上报：不出现这两枚标签；自动上报的词条显示「自动上报」
        var plain = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        await using (var rig = await HtmlRig.StartAsync(new EditorState(true, plain)))
        {
            var html = await rig.GetHtmlAsync();
            Assert.DoesNotContain("长度 ≤", html);
            Assert.DoesNotContain("自动上报", html);
        }

        var reported = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        reported.IsAutoReported = true;
        await using (var rig = await HtmlRig.StartAsync(new EditorState(true, reported)))
        {
            Assert.Contains("自动上报", await rig.GetHtmlAsync());
        }
    }

    [Fact]
    public async Task Row_Drafts_Are_Preloaded_And_Enable_Save()
    {
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        var drafts = new Dictionary<string, string> { ["en-US"] = "Submit order" };

        await using var rig = await HtmlRig.StartAsync(new EditorState(true, entry, drafts));
        var html = await rig.GetHtmlAsync();

        Assert.Equal("Submit order", rig.Editor.Form!.ValueOf("en-US"));
        Assert.False(IsDisabled(html, "保存"));
        Assert.Contains("1 处修改未保存", html);
    }

    [Fact]
    public async Task Busy_Page_Disables_Save_And_Page_Error_Is_Shown_Inside_The_Drawer_Without_Losing_Input()
    {
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        var drafts = new Dictionary<string, string> { ["en-US"] = "Submit order" };

        await using var rig = await HtmlRig.StartAsync(new EditorState(true, entry, drafts));
        Assert.False(IsDisabled(await rig.GetHtmlAsync(), "保存"));
        Assert.DoesNotContain("保存失败", await rig.GetHtmlAsync());

        await rig.RerenderAsync(new EditorState(true, entry, drafts, Busy: true, Error: "保存失败：Key 已存在"));
        var html = await rig.GetHtmlAsync();

        Assert.True(IsDisabled(html, "保存"));
        Assert.Contains("保存失败：Key 已存在", html);                 // 页面状态栏被抽屉遮罩盖着：错误就近显示在抽屉里
        Assert.Equal("Submit order", rig.Editor.Form!.ValueOf("en-US")); // 失败不丢用户输入

        // 点保存也不会重复提交（忙碌期间忽略）
        await rig.InvokeAsync(() => rig.Editor.SimulateSave());
        Assert.Equal(0, rig.Saved);
    }

    [Fact]
    public async Task Save_Sends_Only_Changed_Parts_And_Without_Changes_Just_Closes()
    {
        var entry = NewEntry(context: "按钮", translations:
        [
            ("en-US", "Submit", TranslationStatus.Approved),
            ("ja-JP", "送信", TranslationStatus.Approved)
        ]);
        await using var rig = await HtmlRig.StartAsync(new EditorState(true, entry));

        // 没有任何改动：保存等同关闭，不回调写库
        await rig.InvokeAsync(() => rig.Editor.SimulateSave());
        Assert.Equal(0, rig.Saved);
        Assert.Equal(1, rig.Closed);

        // 只改了 en-US：只带 en-US；上下文没动 → null（页面据此保持原值）
        rig.Editor.Form!.Set("en-US", "Submit order");
        await rig.InvokeAsync(() => rig.Editor.SimulateSave());
        Assert.Equal(1, rig.Saved);
        Assert.Null(rig.LastSaved!.Context);
        var sent = Assert.Single(rig.LastSaved.Translations);
        Assert.Equal("en-US", sent.Key);
        Assert.Equal("Submit order", sent.Value);
    }

    [Fact]
    public async Task Clearing_Source_Text_Shows_The_Reason_In_The_Drawer_And_Does_Not_Save()
    {
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        await using var rig = await HtmlRig.StartAsync(new EditorState(true, entry));

        rig.Editor.Form!.Set("zh-CN", "");
        await rig.InvokeAsync(() => rig.Editor.SimulateSave());

        Assert.Equal(0, rig.Saved);
        Assert.Equal(0, rig.Closed);
        Assert.Contains("源语言文案不能为空", await rig.GetHtmlAsync());
    }

    [Fact]
    public async Task Form_Is_Built_Once_On_Open_And_Not_Reset_By_Later_Page_Rerenders()
    {
        var original = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        var drafts = new Dictionary<string, string> { ["en-US"] = "Submit order" };

        await using var rig = await HtmlRig.StartAsync(new EditorState(true, original, drafts));
        var form = rig.Editor.Form;
        Assert.NotNull(form);
        Assert.Equal("Submit order", form.ValueOf("en-US"));

        // 用户又敲了几个字
        form.Set("en-US", "Submit order now");

        // 抽屉开着时，词条被后台就地替换（新实例、新译文）、草稿参数也变了：用户正在敲的内容不能被冲掉
        var replaced = NewEntry(translations: [("en-US", "Totally different", TranslationStatus.Approved)]);
        await rig.RerenderAsync(new EditorState(true, replaced, new Dictionary<string, string>()));

        Assert.Same(form, rig.Editor.Form);
        Assert.Equal("Submit order now", rig.Editor.Form!.ValueOf("en-US"));

        // 关了再开：按开那一刻的词条与草稿重建
        await rig.RerenderAsync(new EditorState(false, replaced));
        await rig.RerenderAsync(new EditorState(true, replaced, new Dictionary<string, string>()));

        Assert.NotSame(form, rig.Editor.Form);
        Assert.Equal("Totally different", rig.Editor.Form!.ValueOf("en-US"));
        Assert.Equal(0, rig.Editor.Form.ChangedCount);
    }

    [Fact]
    public async Task Closed_Editor_Stops_Following_Page_Rerenders()
    {
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);

        // 首次渲染放行（抽屉要以收起态进 DOM，之后才有滑入动画），收起的抽屉里没有表单
        await using var rig = await HtmlRig.StartAsync(new EditorState(false, entry));
        Assert.Equal(1, rig.Renders);
        Assert.Null(rig.Editor.Form);

        // 页面的每次刷新（搜索框键击、切页签……）都会路过它：收起期间一律不重渲染
        for (var i = 0; i < 5; i++)
        {
            await rig.RerenderAsync();
        }

        Assert.Equal(1, rig.Renders);

        // 打开：渲染一次；开着时页面刷新照常跟随
        await rig.RerenderAsync(new EditorState(true, entry));
        Assert.Equal(2, rig.Renders);
        Assert.NotNull(rig.Editor.Form);
        await rig.RerenderAsync();
        Assert.Equal(3, rig.Renders);

        // 刚收起的那一次放行（抽屉带着完整内容滑出去，而不是先变空），之后又不跟了
        await rig.RerenderAsync(new EditorState(false, entry));
        Assert.Equal(4, rig.Renders);
        Assert.NotNull(rig.Editor.Form); // 内容没被清掉
        for (var i = 0; i < 5; i++)
        {
            await rig.RerenderAsync();
        }

        Assert.Equal(4, rig.Renders);

        // 再次打开：照常渲染
        await rig.RerenderAsync(new EditorState(true, entry));
        Assert.Equal(5, rig.Renders);
    }
}
