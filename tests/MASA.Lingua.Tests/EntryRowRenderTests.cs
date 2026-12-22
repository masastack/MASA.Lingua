using System.Net;
using System.Text.RegularExpressions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Publishing;
using MASA.Lingua.Core.Validation;
using MASA.Lingua.Server.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// 拿被测组件实例要用 RenderTreeBuilder.AddComponentReferenceCapture（命名空间 RenderTree 下的框架内部 API），不引入 bUnit 就绕不开。
// 抑制范围限定在本文件，BL0006 提示的是「框架未来可能改这些类型」，风险仅在测试内。
#pragma warning disable BL0006

namespace MASA.Lingua.Tests;

/// <summary>
/// 词条矩阵的一行（<see cref="EntryRow"/>）：渲染内容正确，且只有「这一行用到的输入」变了才重渲染。
/// 页面（Home）每次重渲染都会让这一页上百行重新走一遍参数传递，ShouldRender 是它不至于全量 diff 的关键。
/// 没有 bUnit：渲染内容用官方 <see cref="HtmlRenderer"/> 取 HTML，重渲染次数用自建的最小 <see cref="TestRenderer"/> + 计数子类统计。
/// </summary>
public sealed class EntryRowRenderTests
{
    // MasaBlazor 服务 + NavigationManager + JS 短路桩：与其他组件渲染测试共用（见 BlazorTestSupport）
    private static readonly IServiceProvider Services = BlazorTestSupport.CreateServices();

    private static readonly string[] AllCultures = ["zh-CN", "en-US", "ja-JP"];
    private static readonly string[] Targets = ["en-US", "ja-JP"];

    private static readonly IReadOnlyList<ValidationIssue> NoNotes = [];

    // ---------------------------------------------------------------------
    // 参数构造
    // ---------------------------------------------------------------------

    private static TranslationEntry NewEntry(
        string key = "submit",
        string source = "提交",
        string? namespaceCode = "order",
        params (string Culture, string Text, TranslationStatus Status)[] translations)
    {
        var entry = new TranslationEntry
        {
            Key = key,
            SourceText = source,
            Namespace = namespaceCode is null ? null : new TranslationNamespace { Code = namespaceCode }
        };
        entry.Translations.Add(new TranslationValue { EntryId = entry.Id, Culture = "zh-CN", Text = source, Status = TranslationStatus.Approved });
        foreach (var (culture, text, status) in translations)
        {
            entry.Translations.Add(new TranslationValue { EntryId = entry.Id, Culture = culture, Text = text, Status = status });
        }

        return entry;
    }

    private sealed record RowState(
        TranslationEntry Entry,
        IReadOnlyList<string> Cultures,
        IReadOnlyList<string> TargetCultures,
        IReadOnlyList<IReadOnlyList<ValidationIssue>> Notes,
        string DefaultCulture = "zh-CN",
        bool IsSharedScope = false,
        SharedEntryImpact? Impact = null,
        bool Busy = false,
        EntryRow.AiState Ai = EntryRow.AiState.Idle,
        bool AnyAiBusy = false,
        int DiscardToken = 0)
    {
        public static RowState For(TranslationEntry entry) =>
            new(entry, AllCultures, Targets, [NoNotes, NoNotes, NoNotes]);
    }

    // ---------------------------------------------------------------------
    // 渲染内容
    // ---------------------------------------------------------------------

    /// <summary>渲染并解码 HTML 实体（HtmlRenderer 会把非 ASCII 字符编码成 &#x…;），便于直接按中文文案断言。</summary>
    private static async Task<string> RenderHtmlAsync(RowState s) => WebUtility.HtmlDecode(await RenderRawAsync(s));

    /// <summary>原始 HTML（保留编码）：用来断言文本确实被转义。</summary>
    private static async Task<string> RenderRawAsync(RowState s)
    {
        await using var renderer = new HtmlRenderer(Services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = new Dictionary<string, object?>
            {
                [nameof(EntryRow.Entry)] = s.Entry,
                [nameof(EntryRow.Cultures)] = s.Cultures,
                [nameof(EntryRow.TargetCultures)] = s.TargetCultures,
                [nameof(EntryRow.DefaultCulture)] = s.DefaultCulture,
                [nameof(EntryRow.Notes)] = s.Notes,
                [nameof(EntryRow.IsSharedScope)] = s.IsSharedScope,
                [nameof(EntryRow.Impact)] = s.Impact,
                [nameof(EntryRow.Busy)] = s.Busy,
                [nameof(EntryRow.Ai)] = s.Ai,
                [nameof(EntryRow.AnyAiBusy)] = s.AnyAiBusy,
                [nameof(EntryRow.DiscardToken)] = s.DiscardToken,
            };
            var root = await renderer.RenderComponentAsync<EntryRow>(ParameterView.FromDictionary(parameters));
            return root.ToHtmlString();
        });
    }

    /// <summary>
    /// 按钮的 aria-label 前缀 → 这个按钮的开始标签（操作列已改成图标按钮，没有正文文字可按，只能按无障碍名称定位）。
    /// 找不到就抛，避免「图标换了名字」时测试悄悄退化成什么都不检查。
    /// </summary>
    private static string ButtonTagByLabel(string html, string ariaLabelPrefix)
    {
        var escaped = Regex.Escape(ariaLabelPrefix);
        var m = Regex.Match(html, $@"<button\b[^>]*aria-label=""{escaped}[^""]*""[^>]*>", RegexOptions.Singleline);
        if (!m.Success)
        {
            throw new Xunit.Sdk.XunitException($"button with aria-label starting '{ariaLabelPrefix}' not found in: {html}");
        }

        return m.Value;
    }

    /// <summary>按 aria-label 前缀找按钮：找不到返回 false（用于断言「这里不该有这个动作」）。</summary>
    private static bool HasButtonLabelled(string html, string ariaLabelPrefix) =>
        Regex.IsMatch(html, $@"<button\b[^>]*aria-label=""{Regex.Escape(ariaLabelPrefix)}[^""]*""", RegexOptions.Singleline);

    private static bool IsDisabledByLabel(string html, string ariaLabelPrefix) =>
        Regex.IsMatch(ButtonTagByLabel(html, ariaLabelPrefix), @"\bdisabled\b");

    /// <summary>按钮标签 → 页面里有没有这样一个按钮（只看 &lt;button&gt; 的正文，不会被 title / 进度提示里的同名文字误导）。</summary>
    private static bool HasButton(string html, string buttonText) =>
        Regex.Matches(html, @"<button(?<attrs>[^>]*)>(?<body>.*?)</button>", RegexOptions.Singleline)
            .Any(m => m.Groups["body"].Value.Contains(buttonText, StringComparison.Ordinal));

    [Fact]
    public async Task Renders_A_Cell_Per_Culture_With_Status_And_Missing_Placeholder()
    {
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);

        var html = await RenderHtmlAsync(RowState.For(entry));

        Assert.Equal(3, Regex.Matches(html, @"<td lang=""").Count);
        Assert.Contains(@"lang=""zh-CN""", html);
        Assert.Contains(@"lang=""en-US""", html);
        Assert.Contains(@"lang=""ja-JP""", html);
        Assert.Contains(@"data-status=""approved""", html);               // zh-CN / en-US
        Assert.Contains(@"data-status=""missing""", html);                // ja-JP 没有译文
        Assert.Contains(@"placeholder=""未翻译""", html);
        Assert.Contains(@"value=""Submit""", html);
        Assert.Contains(@"aria-label=""order.submit · en-US""", html);
    }

    /// <summary>按 aria-label 取出对应 &lt;input&gt; 的开始标签（逐个断言单元格输入框的属性）。</summary>
    private static string InputTag(string html, string ariaLabel)
    {
        foreach (Match m in Regex.Matches(html, @"<input\b[^>]*>"))
        {
            if (m.Value.Contains($@"aria-label=""{ariaLabel}""", StringComparison.Ordinal))
            {
                return m.Value;
            }
        }

        throw new Xunit.Sdk.XunitException($"input with aria-label '{ariaLabel}' not found in: {html}");
    }

    [Fact]
    public async Task Multiline_Translation_Is_ReadOnly_And_Shows_Line_Breaks_As_Return_Marker()
    {
        // 单行 <input> 装不下换行：HTML 会把换行剥掉，行内改一次再保存就静默丢了换行。
        // 所以含换行的格子只读展示（换行画成 ⏎），不提供编辑入口；其余格子照常可编辑。
        var entry = NewEntry(translations:
        [
            ("en-US", "Line one\nLine two", TranslationStatus.Approved),
            ("ja-JP", "一行目\r\n二行目", TranslationStatus.Approved)
        ]);

        var html = await RenderHtmlAsync(RowState.For(entry));

        var en = InputTag(html, "order.submit · en-US");
        Assert.Matches(@"\sreadonly[\s/>=]", en);
        Assert.Contains(@"value=""Line one ⏎ Line two""", en);
        Assert.Contains("只读展示", en); // 悬停说明：为什么只读、要改走导入

        // \r\n 只算一个换行，不会画出两个 ⏎
        var ja = InputTag(html, "order.submit · ja-JP");
        Assert.Contains(@"value=""一行目 ⏎ 二行目""", ja);
        Assert.Matches(@"\sreadonly[\s/>=]", ja);

        // 单行格子（源语言列）可编辑：没有 readonly，也没有多余的 title
        var zh = InputTag(html, "order.submit · zh-CN");
        Assert.DoesNotMatch(@"\sreadonly[\s/>=]", zh);
        Assert.DoesNotContain("title=", zh);
    }

    [Fact]
    public async Task Context_Input_Shares_The_Translation_Cell_Style_And_Always_Occupies_A_Line_Under_The_Key()
    {
        // 词条列的「上下文与约束」与译文格共用同一套类（cell-input）——字体与过渡由同一条 CSS 规则给出，两处不会各自漂移；
        // 尺寸与静止态外观靠 ctx-input 覆写（静止时边框、占位符都是透明的，只露出已填的内容）。
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        entry.Context = "收银台底部主按钮";
        entry.MaxLength = 12;

        var html = await RenderHtmlAsync(RowState.For(entry));

        var ctx = InputTag(html, "order.submit · 上下文与约束");
        Assert.Contains("cell-input", ctx);
        Assert.Contains("ctx-input", ctx);
        Assert.Contains(@"value=""收银台底部主按钮""", ctx);

        // 上下文行紧跟在键名行后面，常驻渲染：不再包在悬停才展开的折叠容器里——
        // 那会让一行随鼠标在 35px / 58px 之间来回变高，同一行的译文输入框跟着上下抖（见 MatrixRowHeightCssTests）。
        Assert.DoesNotContain("lingua-detail", html);
        Assert.Matches(@"</div>\s*<div class=""ctx-inline"">", html);

        // 长度上限与上下文同处这一行、同一套安静样式：前缀「长度 ≤」+ 小输入框（不是 24px 高的 chip）。
        // 有上限时前缀带 has-value 常驻显出（像上下文已填的内容）；没上限时只在悬停 / 聚焦时显现（见 app-structure.css）。
        var limit = InputTag(html, "order.submit · 最大长度");
        Assert.Contains("cell-input", limit);
        Assert.Contains("ctx-input", limit);
        Assert.Contains("ctx-limit-input", limit);
        Assert.Contains(@"value=""12""", limit);
        Assert.Contains(@"placeholder=""不限""", limit);
        Assert.Contains("ctx-limit-label", html);
        Assert.Matches(@"ctx-limit[^""]*has-value", html);
        Assert.DoesNotMatch(@"m-chip[^>]*>[^<]*长度", html);
    }

    [Fact]
    public async Task MaxLength_Input_Is_Always_Rendered_Even_When_There_Is_No_Limit()
    {
        // 没有上限的词条也要能看到入口：输入框常驻、无 value，占位「不限」提示留空 = 不限制；
        // 前缀「长度 ≤」与上下文占位符一样静止时透明，悬停整行或聚焦时才显出（不带 has-value）。
        var html = await RenderHtmlAsync(RowState.For(NewEntry()));

        var limit = InputTag(html, "order.submit · 最大长度");
        Assert.Contains("ctx-limit-input", limit);
        Assert.DoesNotContain("value=", limit);
        Assert.Contains(@"placeholder=""不限""", limit);
        Assert.Contains("ctx-limit-label", html);
        Assert.DoesNotContain("has-value", html);
    }

    [Fact]
    public async Task Key_Cell_Has_The_Same_Two_Lines_Whatever_Context_Or_Tags_The_Entry_Has()
    {
        // 行高固定的前提：词条列永远是「键名 + 标签（一行）」「上下文（一行）」两行，
        // 没有上下文、没有标签的词条也一样——差别只在内容，不在行数，各行的键名因此对得齐。
        var withContext = NewEntry();
        withContext.Context = "收银台底部主按钮";
        withContext.MaxLength = 12;
        var autoReported = NewEntry();
        autoReported.IsAutoReported = true;
        var impact = new SharedEntryImpact(2, 0, []);

        var scenarios = new (string Name, RowState State, string[] Chips)[]
        {
            ("没有上下文、没有标签", RowState.For(NewEntry()), []),
            ("有上下文与长度上限", RowState.For(withContext), []),
            ("共享标签 + 自动上报标签", RowState.For(autoReported) with { Impact = impact }, ["共享 · 2 个项目继承", "自动上报"]),
            ("共享范围里的被继承标签", RowState.For(NewEntry()) with { Impact = impact, IsSharedScope = true }, ["被 2 个项目继承"]),
        };

        foreach (var (name, state, chips) in scenarios)
        {
            var html = await RenderHtmlAsync(state);

            Assert.True(Regex.Matches(html, @"class=""lingua-key""").Count == 1, $"{name}：应恰有一行键名行");
            Assert.True(Regex.Matches(html, @"class=""ctx-inline""").Count == 1, $"{name}：应恰有一行上下文行（没有上下文也要有）");
            _ = InputTag(html, "order.submit · 上下文与约束"); // 上下文输入框常驻，找不到会抛

            var keyLine = html.IndexOf(@"class=""lingua-key""", StringComparison.Ordinal);
            var contextLine = html.IndexOf(@"class=""ctx-inline""", StringComparison.Ordinal);
            Assert.True(keyLine < contextLine, $"{name}：键名行应在上下文行之上");

            // 标签落在键名行里（键名行 flex 单行不换行），而不是挤到上下文行之后
            foreach (var chip in chips)
            {
                var at = html.IndexOf(chip, StringComparison.Ordinal);
                Assert.True(at > keyLine && at < contextLine, $"{name}：标签「{chip}」应在键名行里（位置 {at}，键名行 {keyLine}，上下文行 {contextLine}）");
            }
        }
    }

    [Fact]
    public async Task Unsaved_Cell_Gets_Icon_Tools_On_Top_Of_Its_Input_And_They_Save_And_Revert()
    {
        // 未保存的「保存 / 撤销」是叠在输入框右端的两个图标按钮（.cell-tools，绝对定位、脱离文档流），
        // 不是输入框下面多出的一条——那样一次编辑会让这一行凭空 +32px，把下面所有行推下去。
        // 这里验证渲染树里的标记与接线：出现 / 消失的时机、无障碍名称与说明、点击真的走到组件逻辑。
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        using var harness = await RowHarness.StartAsync(RowState.For(entry));
        const string Save = "保存 order.submit · en-US";
        const string Revert = "撤销 order.submit · en-US";

        // 没有改动：没有工具，也没有旧的按钮栏
        Assert.Null(await harness.FindElementAsync("div", "class", "cell-tools"));
        Assert.Null(await harness.FindElementAsync("button", "aria-label", Save));

        // 失焦（草稿与已存值不同）：工具出现，图标按钮、名称带词条名与语种
        await harness.InvokeAsync(() => harness.Row.SimulateBlur("en-US", "Submit order"));

        var tools = await harness.FindElementAsync("div", "class", "cell-tools");
        Assert.NotNull(tools);
        Assert.Equal("group", tools.Text("role"));
        Assert.Equal("en-US 未保存的修改", tools.Text("aria-label"));
        Assert.Null(await harness.FindElementAsync("div", "class", "cell-actions")); // 旧的按钮栏不复存在

        var save = await harness.FindElementAsync("button", "aria-label", Save);
        var revert = await harness.FindElementAsync("button", "aria-label", Revert);
        Assert.NotNull(save);
        Assert.NotNull(revert);
        Assert.Contains("Enter", save.Text("title"));
        Assert.Equal("撤销（Esc）", revert.Text("title"));
        // 这格是已审核的译文：「会被替换」的提示进了保存按钮的悬停说明（不再是输入框下面的一行灰字）
        Assert.Contains("人工审核过", save.Text("title"));

        // 点保存：以草稿值回调页面，工具随之消失
        await harness.ClickAsync("button", Save);
        Assert.Equal(1, harness.SavedEdits);
        Assert.Equal(new EntryRow.CellEdit("en-US", "Submit order"), harness.LastEdit);
        Assert.Null(await harness.FindElementAsync("div", "class", "cell-tools"));

        // 再改一次、点撤销：不写库，草稿清掉，工具消失
        await harness.InvokeAsync(() => harness.Row.SimulateBlur("en-US", "Submit again"));
        Assert.NotNull(await harness.FindElementAsync("div", "class", "cell-tools"));
        await harness.ClickAsync("button", Revert);
        Assert.Equal(1, harness.SavedEdits);
        Assert.False(harness.Row.PendingReported);
        Assert.Null(await harness.FindElementAsync("div", "class", "cell-tools"));
    }

    [Fact]
    public async Task Save_Tooltip_Only_Warns_About_Overwriting_When_The_Cell_Is_Approved()
    {
        // 「将覆盖已审核译文」：只在这格是人工审核过的非空译文时才出现在保存按钮的悬停说明里。
        var entry = NewEntry(translations:
        [
            ("en-US", "Submit", TranslationStatus.Approved),
            ("ja-JP", "送信", TranslationStatus.AiTranslated)
        ]);
        using var harness = await RowHarness.StartAsync(RowState.For(entry));

        await harness.InvokeAsync(() => harness.Row.SimulateBlur("en-US", "Submit order"));
        await harness.InvokeAsync(() => harness.Row.SimulateBlur("ja-JP", "送信 2"));

        var approved = await harness.FindElementAsync("button", "aria-label", "保存 order.submit · en-US");
        var aiTranslated = await harness.FindElementAsync("button", "aria-label", "保存 order.submit · ja-JP");
        Assert.NotNull(approved);
        Assert.NotNull(aiTranslated);
        Assert.Contains("人工审核过", approved.Text("title"));
        Assert.Equal("保存（Enter）", aiTranslated.Text("title"));
    }

    [Fact]
    public async Task Entry_Text_Is_Html_Encoded()
    {
        var entry = NewEntry(key: "xss", source: "<script>alert(1)</script>",
            translations: [("en-US", "<img src=x onerror=alert(1)>", TranslationStatus.Approved)]);

        var html = await RenderRawAsync(RowState.For(entry));

        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("<img", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("&lt;img", html);
    }

    [Fact]
    public async Task Namespace_Prefix_Shows_Only_For_Namespaced_Entries()
    {
        var namespaced = await RenderHtmlAsync(RowState.For(NewEntry(namespaceCode: "order")));
        Assert.Contains(@"<span class=""text--secondary"">order.</span>", namespaced);

        // 项目根（没有命名空间）：不显示前缀，也不拼出带前导点的 key
        var root = await RenderHtmlAsync(RowState.For(NewEntry(namespaceCode: null)));
        Assert.DoesNotContain(@"<span class=""text--secondary"">", root);
        Assert.Contains(@"aria-label=""submit · zh-CN""", root);
    }

    [Fact]
    public async Task Shows_Review_Stale_And_Validation_Notes()
    {
        var entry = NewEntry(source: "提交 {count}", translations:
        [
            ("en-US", "Submit {count}", TranslationStatus.NeedsReview),
            ("ja-JP", "送信 {count}", TranslationStatus.Approved)
        ]);
        entry.Translations.Single(t => t.Culture == "en-US").ReviewComment = "占位符需要复核";
        entry.Translations.Single(t => t.Culture == "ja-JP").SourceTextHash = "outdated-hash";

        var issue = new ValidationIssue("order.submit", "en-US", "PLACEHOLDER_MISSING", IssueSeverity.Error, "译文遗漏了占位符: {count}");
        var warning = new ValidationIssue("order.submit", "ja-JP", "EMPTY_TRANSLATION", IssueSeverity.Warning, "尚未提供译文");
        var state = RowState.For(entry) with { Notes = [NoNotes, [issue], [warning]] };

        var html = await RenderHtmlAsync(state);

        Assert.Contains("待复核", html);
        // tooltip = 降级原因 + 操作指引（确认 / 直接修改）
        Assert.Contains("占位符需要复核。确认无误点「确认」保留现译文并恢复为已审核", html);
        Assert.Contains("源文案已变更", html);
        // 待复核（en-US）与源文案已变更（ja-JP）的单元格都带「确认」按钮（MButton 的内容 span）
        Assert.Equal(2, Regex.Matches(html, @">\s*确认\s*</span>").Count);
        // 校验备注按级别着色：Masa 没有 error--text / warning--text 工具类，
        // 级别改由 MChip 的 Color（映射到 --m-theme-error / --m-theme-warning）表达。
        Assert.Contains(@"title=""PLACEHOLDER_MISSING""", html);
        Assert.Contains(@"title=""EMPTY_TRANSLATION""", html);
        Assert.Contains("译文遗漏了占位符: {count}", html);
        Assert.Contains("尚未提供译文", html);
        // 备注不再是被 !important 覆盖的裸 span，而是带 Color 的 chip。
        // Masa 把 Color 的值原样放进类名，而 MApp 注入的主题样式表只有小写的 .error / .warning：
        // 写成 Color="Error"（首字母大写）类名对不上，chip 就退回灰色，级别着色整个失效。
        Assert.Matches(@"class=""[^""]*m-chip[^""]*\berror\b", html);
        Assert.Matches(@"class=""[^""]*m-chip[^""]*\bwarning\b", html);
        Assert.DoesNotMatch(@"class=""[^""]*m-chip[^""]*\b(Error|Warning)\b", html);
    }

    [Fact]
    public async Task Confirm_Button_Shows_Only_For_NeedsReview_Or_Stale_Cells()
    {
        // 全部已审核且没有 stale 标记：任何单元格都不出现确认按钮
        var clean = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        var cleanHtml = await RenderHtmlAsync(RowState.For(clean));
        Assert.DoesNotMatch(@">\s*确认\s*</span>", cleanHtml);

        // 仅 en-US 待复核：确认按钮只出现在该语种的单元格
        var review = NewEntry(translations:
        [
            ("en-US", "Submit", TranslationStatus.NeedsReview),
            ("ja-JP", "送信", TranslationStatus.Approved)
        ]);
        var reviewHtml = await RenderHtmlAsync(RowState.For(review));
        Assert.Single(Regex.Matches(reviewHtml, @">\s*确认\s*</span>"));
    }

    [Fact]
    public async Task Actions_Column_Shows_Fill_On_Demand_And_Always_Shows_Retranslate_And_Delete()
    {
        // en-US 已审核、ja-JP 缺失：「AI 补全」只在有事可做时出现，数量走 MBadge；
        // 「AI 重新翻译」「删除」是常驻的图标按钮——不再收进「⋯」菜单（多点一次，还看不见这一格能做什么）。
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        var idle = await RenderHtmlAsync(RowState.For(entry));
        Assert.True(HasButtonLabelled(idle, "AI 补全 1 项"));
        Assert.False(IsDisabledByLabel(idle, "AI 补全 1 项"));
        Assert.False(IsDisabledByLabel(idle, "AI 重新翻译"));
        Assert.False(IsDisabledByLabel(idle, "删除"));

        // 删除是破坏性动作：error 色（与术语库行内的删除一致）；重新翻译是普通的文字按钮。
        // 两个都是图标按钮：没有正文文字可按，按 aria-label 取标签再查颜色类。
        Assert.Contains("error", ButtonTagByLabel(idle, "删除词条"));
        Assert.DoesNotContain("error", ButtonTagByLabel(idle, "AI 重新翻译"));

        // 操作列收成紧凑形态：两个常驻动作是只有图标的按钮（没有正文文字），补全是「图标 + 计数」
        Assert.Contains("mdi-auto-fix", idle);
        Assert.Contains("mdi-translate", idle);
        Assert.Contains("mdi-delete-outline", idle);
        Assert.DoesNotContain(">删除</span>", idle);
        Assert.DoesNotContain("AI 重新翻译</span>", idle);
        // 计数是按钮正文（不是绝对定位的角标：角标会压住相邻按钮）
        Assert.Matches(@"mdi-auto-fix""[^>]*>\s*</i>\s*1\s*</span>", idle);
        Assert.DoesNotContain("m-badge", idle);

        // 整页上百行都是同名的「删除」：无障碍名称带上词条名，读屏时才知道删的是哪一条
        Assert.Contains(@"aria-label=""删除词条 order.submit""", idle);
        Assert.Contains(@"aria-label=""AI 重新翻译 order.submit""", idle);

        // 页面忙碌：三个动作都禁用
        var busy = await RenderHtmlAsync(RowState.For(entry) with { Busy = true });
        Assert.True(IsDisabledByLabel(busy, "AI 补全 1 项"));
        Assert.True(IsDisabledByLabel(busy, "AI 重新翻译"));
        Assert.True(IsDisabledByLabel(busy, "删除"));

        // 别的行正在 AI 翻译：本行补全与重新翻译仍可点（只有删除要禁）
        var otherBusy = await RenderHtmlAsync(RowState.For(entry) with { AnyAiBusy = true });
        Assert.False(IsDisabledByLabel(otherBusy, "AI 补全 1 项"));
        Assert.False(IsDisabledByLabel(otherBusy, "AI 重新翻译"));
        Assert.True(IsDisabledByLabel(otherBusy, "删除"));

        // 这一行正在 AI 翻译：动作整块换成进度提示（AI 随后会写回这条词条，此刻不能再删 / 再译）
        var filling = await RenderHtmlAsync(RowState.For(entry) with { Ai = EntryRow.AiState.Filling, Busy = true, AnyAiBusy = true });
        Assert.Contains("AI 补全中…", filling);
        Assert.False(HasButtonLabelled(filling, "AI 补全"));
        Assert.False(HasButtonLabelled(filling, "AI 重新翻译"));
        Assert.False(HasButtonLabelled(filling, "删除"));
        var retranslating = await RenderHtmlAsync(RowState.For(entry) with { Ai = EntryRow.AiState.Retranslating, Busy = true, AnyAiBusy = true });
        Assert.Contains("AI 重新翻译中…", retranslating);
        Assert.False(HasButtonLabelled(retranslating, "AI 重新翻译"));
        Assert.False(HasButtonLabelled(retranslating, "删除"));

        // 各语种都已就绪：无事可做 → 「补全」按钮整个不渲染（不显示一个禁用的空动作）；重新翻译与删除仍在
        var ready = NewEntry(translations:
        [
            ("en-US", "Submit", TranslationStatus.Approved),
            ("ja-JP", "送信", TranslationStatus.AiTranslated)
        ]);
        var done = await RenderHtmlAsync(RowState.For(ready));
        Assert.False(HasButtonLabelled(done, "AI 补全"));
        Assert.False(IsDisabledByLabel(done, "AI 重新翻译"));
        Assert.False(IsDisabledByLabel(done, "删除"));
    }

    [Fact]
    public async Task Row_Has_Neither_An_Edit_Button_Nor_An_Overflow_Menu()
    {
        // 单行译文直接在格子里改，常驻一个「编辑」按钮只是多余的入口；动作也不再藏进「⋯」菜单。
        // 含换行的译文只读展示（无编辑入口），同样不需要这个按钮。
        var pending = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        var multiline = NewEntry(translations: [("en-US", "Line one\nLine two", TranslationStatus.Approved)]);

        var scenarios = new (string Name, RowState State)[]
        {
            ("有待补全的 AI 项", RowState.For(pending)),
            ("含换行的译文", RowState.For(multiline)),
            ("页面忙碌", RowState.For(pending) with { Busy = true }),
            ("别的行在 AI 翻译", RowState.For(pending) with { AnyAiBusy = true }),
        };

        foreach (var (name, state) in scenarios)
        {
            var html = await RenderHtmlAsync(state);
            Assert.False(HasButton(html, "编辑"), $"{name}：不应再有「编辑」按钮");
            Assert.DoesNotContain("mdi-pencil-outline", html);
            Assert.DoesNotContain("更多操作", html);
            Assert.DoesNotContain("mdi-dots-horizontal", html);
            Assert.True(HasButtonLabelled(html, "AI 重新翻译"), $"{name}：「AI 重新翻译」应直接可见");
            Assert.True(HasButtonLabelled(html, "删除"), $"{name}：「删除」应直接可见");
        }
    }

    [Fact]
    public async Task Retranslate_Is_Not_Offered_Without_Target_Cultures_But_Delete_Stays()
    {
        // 单语种项目：没有非源语种可译，「AI 重新翻译」与「补全」都不渲染；删除照常
        var html = await RenderHtmlAsync(RowState.For(NewEntry()) with { Cultures = ["zh-CN"], TargetCultures = [], Notes = [NoNotes] });

        Assert.False(HasButtonLabelled(html, "AI 重新翻译"));
        Assert.False(HasButtonLabelled(html, "AI 补全"));
        Assert.False(IsDisabledByLabel(html, "删除"));
    }

    [Fact]
    public async Task Retranslate_Tooltip_Names_What_It_Would_Overwrite()
    {
        // 菜单没了，原先写在菜单副标题里的后果改写进按钮的悬停说明：点名会被覆盖的已审核语种与数量
        var withApproved = NewEntry(translations:
        [
            ("en-US", "Submit", TranslationStatus.Approved),
            ("ja-JP", "送信", TranslationStatus.AiTranslated)
        ]);
        var approvedHtml = await RenderHtmlAsync(RowState.For(withApproved));
        Assert.Contains("会覆盖 1 项已人工审核的译文（en-US）", approvedHtml);

        // 没有已审核译文：说明只会覆盖 AI 已译的内容（点下去不弹确认）
        var noneApproved = NewEntry(translations: [("en-US", "Submit", TranslationStatus.AiTranslated)]);
        var noneHtml = await RenderHtmlAsync(RowState.For(noneApproved));
        Assert.Contains("当前没有已人工审核的译文", noneHtml);
    }

    [Fact]
    public async Task Cell_Editing_Shows_Save_Actions_Only_After_Blur_And_Does_Not_Save_On_Typing()
    {
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        using var harness = await RowHarness.StartAsync(RowState.For(entry));
        var row = harness.Row;
        var rendersAfterFirstPaint = harness.Renders;

        // 键击阶段：只记草稿，不重渲染、不回调页面、不出现「未保存」条
        await harness.InvokeAsync(() => row.SimulateInput("en-US", "Submit order"));

        Assert.Equal(rendersAfterFirstPaint, harness.Renders);
        Assert.False(row.PendingReported);
        Assert.Equal(0, harness.SavedEdits);

        // 失焦（onchange）：出现「保存 / 撤销」，依然没有写库
        await harness.InvokeAsync(() => row.SimulateBlur("en-US", "Submit order"));

        Assert.Equal(rendersAfterFirstPaint + 1, harness.Renders);
        Assert.True(row.PendingReported);
        Assert.Equal(0, harness.SavedEdits);

        // 点「保存」：以草稿值回调页面一次
        await harness.InvokeAsync(() => row.SimulateSave("en-US"));

        Assert.Equal(1, harness.SavedEdits);
        Assert.Equal("en-US", harness.LastEdit.Culture);
        Assert.Equal("Submit order", harness.LastEdit.Value);
        Assert.False(row.PendingReported);
    }

    private const string EnCell = "order.submit · en-US";

    [Fact]
    public async Task No_Cell_Carries_A_Click_Handler()
    {
        // 矩阵里所有输入框（译文格 / 上下文 / 最大长度）都只在编辑或失焦时产生一次电路往返，
        // 不再有「点击格子打开编辑抽屉」的入口。
        var entry = NewEntry(translations:
        [
            ("en-US", "Line one\nLine two", TranslationStatus.Approved),
            ("ja-JP", "送信", TranslationStatus.Approved)
        ]);
        using var harness = await RowHarness.StartAsync(RowState.For(entry));

        Assert.False(await harness.HasClickHandlerAsync(EnCell));
        Assert.False(await harness.HasClickHandlerAsync("order.submit · ja-JP"));
        Assert.False(await harness.HasClickHandlerAsync("order.submit · zh-CN"));
        Assert.False(await harness.HasClickHandlerAsync("order.submit · 上下文与约束"));
        Assert.False(await harness.HasClickHandlerAsync("order.submit · 最大长度"));
    }

    [Fact]
    public async Task MaxLength_Edit_Hands_Raw_Text_To_Page_And_Rebuilds_The_Input()
    {
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        entry.MaxLength = 12;
        using var harness = await RowHarness.StartAsync(RowState.For(entry));
        var row = harness.Row;
        var rendersBefore = harness.Renders;

        // 原始文本原样交给页面（解析与校验由页面负责）；提交后行自己重渲染，输入框按版本号换 key 重建
        await harness.InvokeAsync(() => row.SimulateMaxLength("20"));
        Assert.Equal(1, harness.MaxLengthEdits);
        Assert.Equal("20", harness.LastMaxLength);
        Assert.True(harness.Renders > rendersBefore);

        await harness.InvokeAsync(() => row.SimulateMaxLength(""));
        Assert.Equal(2, harness.MaxLengthEdits);
        Assert.Equal(string.Empty, harness.LastMaxLength);
    }

    [Fact]
    public async Task Enter_On_A_Multiline_Cell_Does_Nothing_Instead_Of_Saving()
    {
        var entry = NewEntry(translations:
        [
            ("en-US", "Line one\nLine two", TranslationStatus.Approved),
            ("ja-JP", "送信", TranslationStatus.Approved)
        ]);
        using var harness = await RowHarness.StartAsync(RowState.For(entry));
        var row = harness.Row;

        // 含换行的格子只读、没有草稿可存、也没有编辑入口：Enter 什么都不发生
        await harness.InvokeAsync(() => row.SimulateKeyDown("en-US", "Enter"));
        Assert.Equal(0, harness.SavedEdits);

        // 单行格子：Enter 仍是「保存草稿」
        await harness.InvokeAsync(() => row.SimulateBlur("ja-JP", "送信 2"));
        await harness.InvokeAsync(() => row.SimulateKeyDown("ja-JP", "Enter"));
        Assert.Equal(1, harness.SavedEdits);
        Assert.Equal("ja-JP", harness.LastEdit.Culture);
        Assert.Equal("送信 2", harness.LastEdit.Value);
    }

    [Fact]
    public async Task DiscardToken_Clears_Pending_Drafts()
    {
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        using var harness = await RowHarness.StartAsync(RowState.For(entry));
        var row = harness.Row;

        await harness.InvokeAsync(() => row.SimulateBlur("en-US", "Submit order"));
        Assert.True(row.PendingReported);

        // 页面点「放弃全部」：标记递增，行内草稿清空
        await harness.RerenderParentAsync(RowState.For(entry) with { DiscardToken = 1 });

        Assert.False(row.PendingReported);
        await harness.InvokeAsync(() => row.SimulateSave("en-US"));
        Assert.Equal(0, harness.SavedEdits); // 放弃后再点保存不该写库
    }

    [Fact]
    public async Task Disposing_Row_With_Pending_Draft_Takes_Back_The_Pending_Report()
    {
        // 行带着未保存改动被销毁（翻页 / 换筛选时 @key 换批）：必须带着 false 回调一次，
        // 否则页面的「N 处修改未保存」会挂着一个已经不在屏幕上的行。
        // 这条测试同时钉住 EntryRow 的 IDisposable 声明——少了 @implements IDisposable 时
        // Dispose 不会被框架调用，销毁撤账无从发生（曾出现过这样的回归）。
        var entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]);
        var harness = await RowHarness.StartAsync(RowState.For(entry));

        await harness.InvokeAsync(() => harness.Row.SimulateBlur("en-US", "Submit order"));
        Assert.True(harness.Row.PendingReported);
        Assert.Equal([true], harness.PendingReports);

        harness.Dispose(); // = 渲染器销毁行组件

        Assert.Equal([true, false], harness.PendingReports);
    }

    [Fact]
    public async Task Shared_Impact_Pill_Differs_Between_Project_And_Shared_Scope()
    {
        var entry = NewEntry();
        var impact = new SharedEntryImpact(3, 1, ["auth-web"]);

        var inProject = await RenderHtmlAsync(RowState.For(entry) with { Impact = impact });
        Assert.Contains("共享 · 3 个项目继承、1 个已覆盖", inProject);
        Assert.Contains("已覆盖的项目：auth-web", inProject);

        var inShared = await RenderHtmlAsync(RowState.For(entry) with { Impact = impact, IsSharedScope = true });
        Assert.Contains("被 3 个项目继承、1 个项目已覆盖", inShared);
        Assert.DoesNotContain("共享 · 3 个项目继承", inShared);

        // 没有继承者：不显示
        var none = await RenderHtmlAsync(RowState.For(entry) with { Impact = new SharedEntryImpact(0, 0, []) });
        Assert.DoesNotContain("个项目继承", none);
    }

    // ---------------------------------------------------------------------
    // ShouldRender：只有这一行的输入变了才重渲染
    // ---------------------------------------------------------------------

    /// <summary>计数子类：OnAfterRender 只在真正渲染之后调用，次数 = 实际渲染次数。</summary>
    private sealed class ProbeRow : EntryRow
    {
        public int Renders { get; private set; }

        protected override void OnAfterRender(bool firstRender)
        {
            base.OnAfterRender(firstRender);
            Renders++;
        }
    }

    /// <summary>模拟页面：每次渲染按当前 State 给行传参（回调每次都是新实例，如同页面里的 lambda）。</summary>
    private sealed class Host : ComponentBase
    {
        public RowState State { get; set; } = null!;
        public ProbeRow? Row { get; private set; }

        /// <summary>行内「保存」回调次数与最后一次的编辑内容（用来断言「输入不写库、点保存才写」）。</summary>
        public int SavedEdits { get; private set; }
        public EntryRow.CellEdit LastEdit { get; private set; }

        /// <summary>行组件每次上报的「有没有未保存改动」，按时间序（用来断言翻转时才回调、销毁时撤账）。</summary>
        public List<bool> PendingReports { get; } = [];

        /// <summary>行内改「最大长度」的回调次数与最后一次的原始文本（页面拿到原样字符串自行校验）。</summary>
        public int MaxLengthEdits { get; private set; }
        public string? LastMaxLength { get; private set; }

        public void Refresh() => StateHasChanged();

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var s = State;
            builder.OpenComponent<ProbeRow>(0);
            builder.AddComponentParameter(1, nameof(EntryRow.Entry), s.Entry);
            builder.AddComponentParameter(2, nameof(EntryRow.Cultures), s.Cultures);
            builder.AddComponentParameter(3, nameof(EntryRow.TargetCultures), s.TargetCultures);
            builder.AddComponentParameter(4, nameof(EntryRow.DefaultCulture), s.DefaultCulture);
            builder.AddComponentParameter(5, nameof(EntryRow.Notes), s.Notes);
            builder.AddComponentParameter(6, nameof(EntryRow.IsSharedScope), s.IsSharedScope);
            builder.AddComponentParameter(7, nameof(EntryRow.Impact), s.Impact);
            builder.AddComponentParameter(8, nameof(EntryRow.Busy), s.Busy);
            builder.AddComponentParameter(9, nameof(EntryRow.Ai), s.Ai);
            builder.AddComponentParameter(10, nameof(EntryRow.AnyAiBusy), s.AnyAiBusy);
            builder.AddComponentParameter(11, nameof(EntryRow.DiscardToken), s.DiscardToken);
            builder.AddComponentParameter(12, nameof(EntryRow.OnContextEdited), EventCallback.Factory.Create<string?>(this, _ => { }));
            builder.AddComponentParameter(13, nameof(EntryRow.OnTranslationEdited), EventCallback.Factory.Create<EntryRow.CellEdit>(this, edit =>
            {
                SavedEdits++;
                LastEdit = edit;
            }));
            builder.AddComponentParameter(14, nameof(EntryRow.OnRequestAi), EventCallback.Factory.Create<bool>(this, _ => { }));
            builder.AddComponentParameter(15, nameof(EntryRow.OnRequestDelete), EventCallback.Factory.Create(this, () => { }));
            builder.AddComponentParameter(16, nameof(EntryRow.OnPendingChanged), EventCallback.Factory.Create<bool>(this, p => PendingReports.Add(p)));
            builder.AddComponentParameter(17, nameof(EntryRow.OnMaxLengthEdited), EventCallback.Factory.Create<string?>(this, raw =>
            {
                MaxLengthEdits++;
                LastMaxLength = raw;
            }));
            builder.AddComponentReferenceCapture(18, c => Row = (ProbeRow)c);
            builder.CloseComponent();
        }
    }

    private sealed class RowHarness : IDisposable
    {
        private readonly TestRenderer _renderer = new(Services);
        private readonly Host _host = new();

        private RowHarness(RowState initial) => _host.State = initial;

        public int Renders => _host.Row!.Renders;

        public ProbeRow Row => _host.Row!;

        public int SavedEdits => _host.SavedEdits;

        public EntryRow.CellEdit LastEdit => _host.LastEdit;

        public int MaxLengthEdits => _host.MaxLengthEdits;

        public string? LastMaxLength => _host.LastMaxLength;

        /// <summary>行组件按时间序上报的「有没有未保存改动」。</summary>
        public IReadOnlyList<bool> PendingReports => _host.PendingReports;

        /// <summary>在渲染器上下文里跑一段触发行内逻辑的代码（组件方法里有 StateHasChanged，必须在所属 Dispatcher 上执行）。</summary>
        public Task InvokeAsync(Action action) => _renderer.Dispatcher.InvokeAsync(action);

        public Task InvokeAsync(Func<Task> action) => _renderer.Dispatcher.InvokeAsync(action);

        /// <summary>这个输入框（按 aria-label 找）此刻有没有挂 click 处理器；读渲染树，静态 HTML 里看不到事件。</summary>
        public Task<bool> HasClickHandlerAsync(string ariaLabel) =>
            _renderer.Dispatcher.InvokeAsync(() => _renderer.FindEventHandlerId("input", "aria-label", ariaLabel, "onclick") is not null);

        /// <summary>同上，对象换成任意元素（如图标按钮）：按元素名 + aria-label 找到它，经渲染器事件管线触发 click。</summary>
        public Task ClickAsync(string elementName, string ariaLabel) =>
            _renderer.Dispatcher.InvokeAsync(async () =>
            {
                var id = _renderer.FindEventHandlerId(elementName, "aria-label", ariaLabel, "onclick")
                         ?? throw new Xunit.Sdk.XunitException($"{elementName} '{ariaLabel}' has no click handler");
                await _renderer.DispatchEventAsync(id, null, new MouseEventArgs());
            });

        /// <summary>当前渲染树里带这个属性值的元素（读它的 title / aria-label 等属性，或确认它此刻不在）；没有则 null。</summary>
        public Task<RenderedElement?> FindElementAsync(string elementName, string attributeName, string attributeValue) =>
            _renderer.Dispatcher.InvokeAsync(() => _renderer.FindElement(elementName, attributeName, attributeValue));

        public static async Task<RowHarness> StartAsync(RowState initial)
        {
            var harness = new RowHarness(initial);
            await harness._renderer.RenderRootAsync(harness._host);
            return harness;
        }

        /// <summary>页面重渲染一次（可带新状态）。</summary>
        public Task RerenderParentAsync(RowState? next = null)
        {
            if (next is not null)
            {
                _host.State = next;
            }

            return _renderer.Dispatcher.InvokeAsync(_host.Refresh);
        }

        public void Dispose() => _renderer.Dispose();
    }

    private static RowState Baseline() =>
        RowState.For(NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]));

    [Fact]
    public async Task Parent_Rerenders_With_Unchanged_Inputs_Do_Not_Rerender_The_Row()
    {
        var state = Baseline();
        using var harness = await RowHarness.StartAsync(state);
        Assert.Equal(1, harness.Renders);

        for (var i = 0; i < 5; i++)
        {
            await harness.RerenderParentAsync();
        }

        Assert.Equal(1, harness.Renders);
    }

    [Fact]
    public async Task Row_Rerenders_When_Any_Rendered_Input_Changes()
    {
        var issue = new ValidationIssue("order.submit", "en-US", "PLACEHOLDER_MISSING", IssueSeverity.Error, "msg");
        var mutations = new (string Name, Func<RowState, RowState> Apply)[]
        {
            ("entry replaced", s => s with { Entry = NewEntry(translations: [("en-US", "Submit", TranslationStatus.Approved)]) }),
            ("cultures replaced", s => s with { Cultures = [.. s.Cultures] }),
            ("target cultures replaced", s => s with { TargetCultures = [.. s.TargetCultures] }),
            ("default culture changed", s => s with { DefaultCulture = "en-US" }),
            ("note appears", s => s with { Notes = [NoNotes, [issue], NoNotes] }),
            ("shared scope toggled", s => s with { IsSharedScope = true }),
            ("impact set", s => s with { Impact = new SharedEntryImpact(2, 0, []) }),
            ("busy", s => s with { Busy = true }),
            ("ai state", s => s with { Ai = EntryRow.AiState.Filling }),
            ("any ai busy", s => s with { AnyAiBusy = true }),
        };

        foreach (var (name, apply) in mutations)
        {
            var before = Baseline();
            using var harness = await RowHarness.StartAsync(before);

            var after = apply(before);
            await harness.RerenderParentAsync(after);
            Assert.True(harness.Renders == 2, $"'{name}' should re-render the row (renders={harness.Renders})");

            // 渲染过后输入没再变：继续刷新页面不再重渲染（脏标记已复位）
            await harness.RerenderParentAsync();
            await harness.RerenderParentAsync();
            Assert.True(harness.Renders == 2, $"'{name}': row kept re-rendering with unchanged inputs (renders={harness.Renders})");
        }
    }

    [Fact]
    public async Task Equivalent_Empty_Notes_Do_Not_Rerender_But_Changed_Notes_Do()
    {
        var before = Baseline();
        using var harness = await RowHarness.StartAsync(before);

        // 校验重建后「无备注」换成了新的空列表实例：内容相同，不重渲染
        await harness.RerenderParentAsync(before with { Notes = [[], [], []] });
        Assert.Equal(1, harness.Renders);

        // 有内容的备注换新实例（重新校验的结果）：重渲染
        var issue = new ValidationIssue("order.submit", "en-US", "MAX_LENGTH_EXCEEDED", IssueSeverity.Error, "too long");
        IReadOnlyList<ValidationIssue> withIssue = [issue];
        await harness.RerenderParentAsync(before with { Notes = [NoNotes, withIssue, NoNotes] });
        Assert.Equal(2, harness.Renders);

        // 同一份备注实例再次传入：不重渲染
        await harness.RerenderParentAsync(before with { Notes = [NoNotes, withIssue, NoNotes] });
        Assert.Equal(2, harness.Renders);

        // 备注数量与语种数不一致（语种配置变化中间态）不会越界：按空备注渲染
        await harness.RerenderParentAsync(before with { Notes = [] });
        Assert.Equal(3, harness.Renders);
    }
}
