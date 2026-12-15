using System.Diagnostics;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Localization;
using MASA.Lingua.Core.Publishing;
using MASA.Lingua.Core.Validation;
using MASA.Lingua.Server.Components.Shared;
using MASA.Lingua.Server.Services;
using Microsoft.Extensions.Logging;

namespace MASA.Lingua.Server.Components.Pages;

public partial class Home
{
    private enum MatrixView { Entries, Report }

    private sealed record LegendItem(string Label, int Count, string Color);

    /// <summary>
    /// 数据加载超过这个毫秒数按异常慢处理，升为 Warning（常规加载是 Debug，默认日志不刷屏）。
    /// 内网/VPN 链路冷加载几百毫秒属正常，不设太紧，只兜「数据库或链路真的出问题了」。
    /// </summary>
    private const int SlowLoadWarningMs = 2000;

    /// <summary>当前项目全量（词条树）：按需只加载顶栏选中的项目，不再整库 dump。</summary>
    private Project? _currentProject;

    /// <summary>全部项目的影响面投影（命名空间编码 + 词条 Key，不含文案与译文）：共享词条的继承/覆盖统计用。</summary>
    private List<ProjectImpact> _projectImpacts = [];
    private List<TranslationNamespace> _sharedNamespaces = [];
    private List<GlossaryTerm> _glossaryTerms = [];
    /// <summary>检查报告展示的问题：当前命名空间 / 搜索筛选范围内的词条的问题（由 <see cref="RefreshFilteredIssues"/> 派生）。</summary>
    private List<ValidationIssue> _validationIssues = [];

    /// <summary>当前范围（共享作用域 = 共享命名空间；项目作用域 = 当前项目）全部词条的问题，按词条顺序拼接。</summary>
    private List<ValidationIssue> _projectIssues = [];

    // ------------------------------------------------------------------
    // 校验状态：按词条 Id 存放，单格 / 单条保存后只重算那一条（见 CheckEntry），不再每次保存全量重跑。
    // 全量校验（加载 / 运行检查）才对全部词条算一遍，且在后台线程执行（RunValidationCheckAsync）。
    // ------------------------------------------------------------------

    /// <summary>词条 Id → 该词条全部语种的校验问题（含 EMPTY_TRANSLATION）。</summary>
    private Dictionary<Guid, IReadOnlyList<ValidationIssue>> _issuesByEntry = [];

    /// <summary>词条 Id → 源文案命中的术语：与语种无关，只在源文案 / 术语库变化时重新匹配；遵循率统计复用。</summary>
    private Dictionary<Guid, IReadOnlyList<GlossaryTerm>> _matchedTerms = [];

    /// <summary>
    /// 矩阵单元格的校验备注查表：(词条 Id, 语种) → 非空译文类问题（EMPTY_TRANSLATION 之外）。
    /// 校验时建好，渲染树里查表取用，不再逐格重跑校验器。
    /// </summary>
    private Dictionary<(Guid EntryId, string Culture), List<ValidationIssue>> _issueLookup = [];

    /// <summary>范围内数据（词条树 / 术语库）的修订号：每次就地改动或重载 +1；后台校验据此判断结果是否过期。</summary>
    private int _dataRevision;

    // 加载守卫（_loadVersion / _disposed / _isLoading / NextLoadVersion / IsCurrent / EndLoad）来自 LinguaPageBase。

    // ------------------------------------------------------------------
    // 派生缓存：词条树 / 筛选条件变化时重建一次，渲染树里直接读，不再每次访问都重算 + 排序。
    // ------------------------------------------------------------------
    private List<TranslationNamespace> _currentNamespaces = [];
    private HashSet<Guid> _sharedNamespaceIds = [];
    private IReadOnlyList<string> _targetCultures = [];

    /// <summary>当前范围内全部词条，按（命名空间, Key）有序（Ordinal，与发布产物的排序口径一致）。</summary>
    private List<TranslationEntry> _scopeEntries = [];

    /// <summary>叠加命名空间 / 搜索筛选后的词条（<see cref="_scopeEntries"/> 的有序子集）。</summary>
    private List<TranslationEntry> _filteredEntries = [];
    private string _lede = "";
    private List<CultureCoverage> _coverage = [];
    private List<GlossaryCompliance> _glossaryCompliance = [];
    private int _entryCount;
    private int _blockingCount;

    /// <summary>
    /// 最近一次发布被门禁拦下的报告（null = 没有拦截）。矩阵页就地展示阻断明细与强制发布入口，
    /// 用户不用再去另一个页面找「那 6 处到底是哪 6 处」。发布成功或切换项目时清空。
    /// </summary>
    private PublishCheckReport? _blockedReport;

    /// <summary>
    /// 当前范围内「会真的阻断发布」的校验问题：按项目发布策略筛出的 Error 规则与术语违规，
    /// 且只算即将上线的译文（跳过源语种、空译文、状态不进发布文件的译文）。
    /// <para>
    /// 与门禁的 <see cref="PublishCheckReport.BlockingIssues"/> 同源同口径——页头那个
    /// 「阻断问题 N」统计的是全部译文（含不会上线的），数量本来就该不同，别用它对发布结果下判断。
    /// </para>
    /// </summary>
    private List<ValidationIssue> _gateIssues = [];

    private MatrixView _view = MatrixView.Entries;
    private bool _showAdd;

    /// <summary>语种完成度的「分语种详情」是否展开：默认折叠成一行摘要，把首屏留给矩阵。</summary>
    private bool _showCoverage;
    private string _selectedNamespaceCode = "";
    private string _searchKeyword = "";
    private bool _onlyNeedsReview;

    /// <summary>
    /// 检查报告只显示「会阻断发布」的问题：门禁报几处，这里就列几处。
    /// 用于从发布失败提示 / 导入与发布页跳过来时直接对着这批问题改。
    /// </summary>
    private bool _onlyBlockingIssues;

    // ---- 检查报告分页：与矩阵共用每页条数，页序号独立 ----
    private int _reportPageIndex;

    // ---- 词条分页（只影响矩阵展示；词条总数、检查报告、AI 批量补全仍作用于整个筛选范围） ----
    private static readonly int[] PageSizeOptions = [20, 50, 100, 200];
    private int _pageIndex; // 0 起始；渲染时按 totalPages 截断，越界不会显示空页
    private int _pageSize = 20;

    private void ResetPage()
    {
        _pageIndex = 0;
        ClearJustSaved();
    }

    private void GoToPage(int page)
    {
        _pageIndex = Math.Max(0, page);
        ClearJustSaved();
    }

    /// <summary>
    /// 本次会话刚刚保存的词条：矩阵里临时置顶 + 高亮（「刚保存」标签），直到用户下一次筛选 / 翻页 / 切项目。
    /// 只记 Id——它对应的词条实例会随保存、AI 写回而更换，页面任何时候都按 Id 现取。
    /// </summary>
    private Guid? _justSavedEntryId;

    /// <summary>刚保存的词条还没有滚动进视野：等它真正渲染出来之后（OnAfterRenderAsync）再滚，滚动只做一次。</summary>
    private Guid? _pendingScrollEntryId;

    /// <summary>
    /// 去掉「刚保存」的置顶与高亮。用户一旦自己动了筛选或翻页，就是在按自己的意思看列表，
    /// 这时再把一行强行钉在最上面只会挡路。
    /// </summary>
    private void ClearJustSaved() => _justSavedEntryId = null;
    // 状态提示（_statusText / _statusIsError / _statusMessage / ShowStatusError）来自 LinguaPageBase：
    // 给 _statusMessage 赋值 = 普通提示；失败信息用 ShowStatusError。

    private bool _isBusy;

    // _isLoading（加载骨架标记）来自 LinguaPageBase。

    /// <summary>共享词条影响面的记忆化缓存：(命名空间, Key) → 影响面；随数据重载清空。</summary>
    private readonly Dictionary<(string Namespace, string Key), SharedEntryImpact?> _impactCache = new(LinguaKeys.EntryComparer);

    /// <summary>页面内跳转（发布被拦时把用户带到「导入与发布」的强制发布入口；深链读取 <c>?blocking=1</c>）。</summary>
    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    private string _newNs = "";
    private string _newKey = "";
    private string _newSourceText = "";
    private string? _newContext;
    private int? _newMaxLength;

    /// <summary>
    /// 有未保存编辑的行：矩阵单元格改成「输入只进草稿，Enter / 保存才落库」，页面据此显示总数与「放弃全部」。
    /// 只存 Id，具体文本留在各 <see cref="EntryRow"/> 自己那里（页面对每行的编辑内容不需要感知）。
    /// </summary>
    private readonly HashSet<Guid> _dirtyRowIds = [];

    /// <summary>「放弃全部」时递增：行组件看到它变了就清空本行草稿并复位输入框。</summary>
    private int _discardToken;

    private string SelectedProjectCode => Scope.ProjectCode;

    private bool IsSharedScope => Scope.IsShared;

    private Project? CurrentProject => _currentProject;

    private string ScopeName => IsSharedScope ? "全局共享命名空间" : SelectedProjectCode;

    /// <summary>
    /// 当前项目的语种列（矩阵列顺序、完成度条顺序、校验与 AI 目标语种都用它）：
    /// 默认语种（源文案语种）固定排第一列——它是其余译文的参照，放在中间会被横向滚动挤出去；
    /// 其余语种保持项目里的配置顺序。缓存值，随项目加载 / 语种改动由 <see cref="RebuildActiveCultures"/> 重建。
    /// </summary>
    private IReadOnlyList<string> ActiveCultures => _activeCultures;

    private IReadOnlyList<string> _activeCultures = ["zh-CN", "en-US", "ja-JP"];

    /// <summary>
    /// 「新增语种」下拉的 ExtraCodes：只补默认源语种（ICU 枚举不到 zh-CN，项目一旦移除就选不回来）。
    /// 缓存为字段、随 <see cref="RebuildActiveCultures"/> 重建：CultureSelect 靠「集合实例是否同一份」
    /// 判断要不要重建约 900 项候选，每次渲染现建新集合会让那份缓存永远失效。
    /// </summary>
    private IReadOnlyCollection<string> _addCultureExtraCodes = ["zh-CN"];

    private void RebuildActiveCultures()
    {
        var source = DefaultCultureOrFallback;
        _addCultureExtraCodes = [source];
        var configured = CurrentProject?.SupportedCultures;
        if (configured is not { Count: > 0 })
        {
            _activeCultures = ["zh-CN", "en-US", "ja-JP"];
            return;
        }

        var ordered = new List<string>(configured.Count);
        var match = configured.FirstOrDefault(c => string.Equals(c, source, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            ordered.Add(match);
        }

        foreach (var culture in configured)
        {
            if (!ordered.Contains(culture, StringComparer.OrdinalIgnoreCase))
            {
                ordered.Add(culture);
            }
        }

        _activeCultures = ordered;
    }

    /// <summary>当前范围的命名空间（共享作用域 = 全部共享命名空间；项目作用域 = 继承的共享命名空间 + 项目自己的）。缓存值，见 <see cref="RebuildScope"/>。</summary>
    private IReadOnlyList<TranslationNamespace> CurrentNamespaces => _currentNamespaces;

    /// <summary>叠加筛选后的有序词条。缓存值：词条树 / 筛选变化时由 <see cref="RebuildFilter"/> 重建，渲染树每次访问是 O(1)。</summary>
    private IReadOnlyList<TranslationEntry> FilteredEntries => _filteredEntries;

    /// <summary>需要翻译的目标语种：项目支持的语种里除源语种之外的全部（缓存值，随项目加载更新）。</summary>
    private IReadOnlyList<string> TargetCultures => _targetCultures;

    /// <summary>
    /// 标题下的一句话：这个范围内现在还差什么（全部由词条与校验结果算出；缓存值，校验结果变化时重建）。
    /// 加载中不显示：切换项目时状态已被清空，此时 <see cref="_lede"/> 只可能是「这个项目还没有词条」，
    /// 与下面的加载骨架互相矛盾（数据还在路上，不是没有）。
    /// </summary>
    private string Lede => _isLoading ? "" : _lede;

    private string BuildLede()
    {
        if (_entryCount == 0)
        {
            return IsSharedScope
                ? "共享命名空间下还没有词条。"
                : "这个项目还没有词条。点击「新增词条」添加第一条，或到「导入与发布」导入现有 JSON。";
        }

        if (_projectIssues.Count == 0)
        {
            return $"{_entryCount} 条词条在 {ActiveCultures.Count} 个语种下都已就绪，没有待处理的问题。";
        }

        var parts = _projectIssues
            .GroupBy(i => i.RuleCode)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Count()} 处{UiText.Rule(g.Key)}");
        return $"{_projectIssues.Count} 项待处理：{string.Join("、", parts)}。";
    }

    /// <summary>
    /// 词条树变化（加载 / 新增 / 删除命名空间 / 语种变更）后重建全部派生缓存：命名空间、语种、有序词条、筛选结果。
    /// 词条文本的就地替换不走这里（顺序与归属都没变，见 <see cref="ReplaceEntriesInPlace"/>）。
    /// </summary>
    private void RebuildScope()
    {
        RebuildActiveCultures();
        RebuildNamespaces();
        _targetCultures = ActiveCultures.Where(c => !IsSourceCulture(c)).ToList();
        RebuildScopeEntries();
    }

    private void RebuildNamespaces()
    {
        _sharedNamespaceIds = _sharedNamespaces.Select(n => n.Id).ToHashSet();

        if (IsSharedScope)
        {
            _currentNamespaces = [.. _sharedNamespaces];
            return;
        }

        var list = new List<TranslationNamespace>();
        if (CurrentProject is not null)
        {
            list.AddRange(_sharedNamespaces.Where(s => CurrentProject.SharedNamespaceCodes.Contains(s.Code, LinguaKeys.Comparer)));
            list.AddRange(CurrentProject.Namespaces);
        }

        _currentNamespaces = list;
    }

    private void RebuildScopeEntries()
    {
        // Ordinal：与发布产物（BundleCompiler）的排序口径一致，且不走区域性比较，排序明显更快
        _scopeEntries = _currentNamespaces
            .SelectMany(n => n.Entries)
            .OrderBy(e => e.NamespaceCode, StringComparer.Ordinal)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .ToList();
        RebuildFilter();
    }

    /// <summary>
    /// 由 <see cref="_scopeEntries"/> + 命名空间 / 搜索条件重建筛选结果，并让检查报告跟着同一个筛选范围走
    /// （矩阵与报告共用这一个出口，不再各自在不同时机刷新而互相不一致）。
    /// </summary>
    private void RebuildFilter()
    {
        IEnumerable<TranslationEntry> query = _scopeEntries;
        // 只在真的选了命名空间时才套谓词：没有筛选时 query 保持与 _scopeEntries 同一引用，
        // 下面那行就不必再拷一份列表，RefreshFilteredIssues 也能走「报告就是全量问题」的快路径。
        if (!string.IsNullOrWhiteSpace(_selectedNamespaceCode))
        {
            query = query.Where(MatchesNamespaceFilter);
        }

        if (!string.IsNullOrWhiteSpace(_searchKeyword))
        {
            // 命中口径（Key / 全 Key / 源文案 / 上下文 / 全部语种译文）统一在 EntryMatrix.MatchesSearch，
            // 与单测钉住的是同一份：源语言为英文时搜中文译文也能命中（MASA-972）
            query = query.Where(e => EntryMatrix.MatchesSearch(e, _searchKeyword));
        }

        if (_onlyNeedsReview)
        {
            query = query.Where(EntryMatrix.HasNeedsReview);
        }

        _filteredEntries = ReferenceEquals(query, _scopeEntries) ? _scopeEntries : query.ToList();
        RefreshFilteredIssues();
    }

    /// <summary>
    /// 命名空间筛选的命中口径（筛选与「保存后解除遮挡」共用一份，避免两处各写一遍而口径漂移）：
    /// 空串 = 全部，<see cref="NamespaceSelect.RootValue"/> = 项目根，其余 = 命名空间编码。
    /// </summary>
    private bool MatchesNamespaceFilter(TranslationEntry entry) =>
        _selectedNamespaceCode == NamespaceSelect.RootValue
            ? string.IsNullOrEmpty(entry.NamespaceCode)
            : string.IsNullOrWhiteSpace(_selectedNamespaceCode) || entry.NamespaceCode == _selectedNamespaceCode;

    /// <summary>
    /// 保存后如果当前筛选会把刚保存的词条挡在列表外，就解除挡住它的那几项，并返回一句说明（null = 筛选没动过）。
    /// <para>
    /// 「保存完看不到」比「筛选被改掉」糟糕得多：用户会以为没保存成功，转头再去搜一遍。
    /// 所以宁可动筛选，也要让刚保存的词条出现在列表里——但必须把改了什么说清楚，不能静默改。
    /// </para>
    /// </summary>
    private string? RelaxFiltersHiding(TranslationEntry saved)
    {
        var relaxed = new List<string>();

        if (!string.IsNullOrWhiteSpace(_searchKeyword) && !EntryMatrix.MatchesSearch(saved, _searchKeyword))
        {
            relaxed.Add($"搜索词「{_searchKeyword}」");
            _searchKeyword = "";
        }

        if (!MatchesNamespaceFilter(saved))
        {
            relaxed.Add(_selectedNamespaceCode == NamespaceSelect.RootValue
                ? "命名空间筛选「（项目根）」"
                : $"命名空间筛选「{_selectedNamespaceCode}」");
            _selectedNamespaceCode = "";
        }

        if (_onlyNeedsReview && !EntryMatrix.HasNeedsReview(saved))
        {
            relaxed.Add("「仅待复核」筛选");
            _onlyNeedsReview = false;
        }

        if (relaxed.Count == 0)
        {
            return null;
        }

        RebuildFilter();
        return $"为显示它已清除{string.Join("、", relaxed)}";
    }

    /// <summary>命名空间下拉变化：回到第一页并重建筛选（报告随之收窄）。</summary>
    private void OnNamespaceChanged()
    {
        ResetPage();
        RebuildFilter();
    }

    /// <summary>
    /// 命名空间筛选器选了另一项：记下新取值再按它筛选。取值约定见 <see cref="NamespaceSelect"/>
    /// （空串 = 全部，<see cref="NamespaceSelect.RootValue"/> = 项目根，其余 = 命名空间编码），与 <c>_selectedNamespaceCode</c> 一致。
    /// </summary>
    private void OnNamespaceSelected(string code)
    {
        _selectedNamespaceCode = code;
        OnNamespaceChanged();
    }

    /// <summary>搜索框（已防抖）确认了新的关键词。</summary>
    private void OnSearchChanged(string keyword)
    {
        if (string.Equals(keyword, _searchKeyword, StringComparison.Ordinal))
        {
            return;
        }

        _searchKeyword = keyword;
        ResetPage();
        RebuildFilter();
    }

    /// <summary>状态筛选切换（全部 / 仅待复核）：回到第一页并重建筛选；报告随之收窄到待复核词条。</summary>
    private void SetNeedsReviewFilter(bool onlyReview)
    {
        if (_onlyNeedsReview == onlyReview)
        {
            return;
        }

        _onlyNeedsReview = onlyReview;
        ResetPage();
        RebuildFilter();
    }

    private bool IsSharedEntry(TranslationEntry entry) => _sharedNamespaceIds.Contains(entry.NamespaceId);

    /// <summary>词条所属的仓储作用域：共享词条走 <c>__shared__</c>，其余走当前项目。</summary>
    private string ScopeOf(TranslationEntry entry) => IsSharedEntry(entry) ? WorkspaceScope.Shared : SelectedProjectCode;

    /// <summary>
    /// 完成度摘要里的四色图例，颜色与分语种堆叠条的分段一一对应（Success / Info / Warning / Grey，都取自主题通道）。
    /// **零值也保留**：一个真实的 0 必须显示为 0，而不是让这一项消失
    /// （消失会让「待复核 0」看起来像「这个指标不存在」）。
    /// </summary>
    private IReadOnlyList<LegendItem> LegendItems =>
    [
        new LegendItem("已审核", _coverage.Sum(c => c.Approved), "success"),
        new LegendItem("AI 已译", _coverage.Sum(c => c.Ai), "info"),
        new LegendItem("待复核", _coverage.Sum(c => c.Review), "warning"),
        new LegendItem("缺失", _coverage.Sum(c => c.Missing), "grey"),
    ];

    protected override async Task OnInitializedAsync()
    {
        Scope.Changed += OnScopeChanged;

        // 从「导入与发布」的阻断提示跳过来时带 ?blocking=1：直接落到检查报告的「会阻断发布」视图，
        // 省掉「先切页签、再自己找筛选」这一步（那正是用户抱怨找不到的地方）
        if (IsBlockingDeepLink())
        {
            _onlyBlockingIssues = true;
            _view = MatrixView.Report;
        }

        try
        {
            await ReloadAndCheckAsync();
        }
        catch (Exception ex)
        {
            ShowStatusError($"加载词条数据失败：{ex.Message}");
            Logger.LogError(ex, "Home 初次加载失败");
        }
    }

    /// <summary>当前 URL 是否带 <c>?blocking=1</c>（只关心这一个参数，其他查询串原样忽略）。</summary>
    private bool IsBlockingDeepLink()
    {
        var uri = Nav.ToAbsoluteUri(Nav.Uri);
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)
            .TryGetValue("blocking", out var value)
            && string.Equals(value.ToString(), "1", StringComparison.Ordinal);
    }

    protected override void OnDisposing() => Scope.Changed -= OnScopeChanged;

    /// <summary>
    /// 刚保存的词条渲染出来之后把它滚进视野（只滚一次）。
    /// 必须在渲染之后做：保存那一刻这一行还不在 DOM 里（挡着它的筛选刚解除、分页刚回到第一页）。
    /// </summary>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_pendingScrollEntryId is not { } entryId)
        {
            return;
        }

        _pendingScrollEntryId = null;
        try
        {
            await JS.InvokeVoidAsync("linguaScrollIntoView", $"tr[data-entry-id='{entryId}']");
        }
        catch (JSDisconnectedException)
        {
            // 电路已断开：没有可滚动的页面，丢弃即可
        }
        catch (ObjectDisposedException)
        {
            // 同上：电路正在销毁
        }
        catch (JSException ex)
        {
            // 脚本没加载到（浏览器还在用旧页面）时不该拖垮这一页：记一条日志，词条照样已经保存
            Logger.LogWarning(ex, "滚动到刚保存的词条失败");
        }
    }

    /// <summary>
    /// 顶栏切换项目：先清掉上一个项目的词条与校验状态、立即显示加载骨架，
    /// 数据到位后再整体渲染——避免切换期间停留在旧项目数据上。
    /// 这是事件回调里的 fire-and-forget：异常必须在这里接住（落到状态栏 + 日志），否则会变成未观察异常静默丢失，页面永远停在加载态。
    /// </summary>
    private void OnScopeChanged() => _ = InvokeAsync(async () =>
    {
        if (_disposed)
        {
            return;
        }

        // 先推进加载代数：本次加载立刻成为「最新一次」，此前还在跑的加载不会再把旧项目数据写回来。
        // 必须用 NextLoadVersion 真正把 _loadVersion +1——只是「_loadVersion + 1」取值而不推进的话，
        // ReloadDataAsync 里的 IsCurrent 永远为 false（结果被当成过期丢弃），EndLoad 也不会结束加载态，
        // 页面就会一直停在「正在加载当前项目的词条数据…」。
        var version = NextLoadVersion();
        try
        {
            _selectedNamespaceCode = "";
            _searchKeyword = "";
            _onlyNeedsReview = false;
            _reportPageIndex = 0;
            _pageIndex = 0;
            _statusMessage = null;
            _pendingOverwrite = null;
            _pendingDelete = null;
            ResetEntryEditor();
            _aiBusy = null;
            _view = MatrixView.Entries;
            ResetLoadedState();
            _isLoading = true;
            StateHasChanged();

            await ReloadAndCheckAsync(version);
        }
        catch (Exception ex)
        {
            // 已被更新的加载取代：不弹旧范围的错误（新加载会自己报）
            if (IsCurrent(version))
            {
                ShowStatusError($"加载 {ScopeName} 的词条数据失败：{ex.Message}");
            }

            Logger.LogError(ex, "Home 切换项目加载失败：{Scope}", Scope.ProjectCode);
        }
        finally
        {
            // 兜底结算：清状态阶段就抛异常时还没走到 ReloadAndCheckAsync 的 EndLoad，页面会永远停在骨架屏。
            // EndLoad 幂等（只有最新一次加载能结束加载态），重复调用无副作用。
            EndLoad(version);
            if (!_disposed)
            {
                StateHasChanged();
            }
        }
    });

    /// <summary>清掉上一个范围的全部词条 / 校验 / 派生状态。</summary>
    private void ResetLoadedState()
    {
        _dataRevision++;
        _currentProject = null;
        _sharedNamespaces = [];
        _projectImpacts = [];
        _glossaryTerms = [];
        _validationIssues = [];
        _projectIssues = [];
        _issuesByEntry = [];
        _matchedTerms = [];
        _issueLookup = [];
        _currentNamespaces = [];
        _sharedNamespaceIds = [];
        _targetCultures = [];
        _scopeEntries = [];
        _filteredEntries = [];
        _coverage = [];
        _glossaryCompliance = [];
        _entryCount = 0;
        _blockingCount = 0;
        _gateIssues = [];
        _blockedReport = null;
        _onlyBlockingIssues = false;
        _lede = BuildLede();
        _impactCache.Clear();
        _dirtyRowIds.Clear();
        ClearJustSaved();
        _pendingScrollEntryId = null;
    }

    /// <summary>
    /// 加载 + 全量校验；加载结果被更新的加载取代时什么都不做（新的加载会负责校验与收尾）。
    /// 加载态由「最新一次加载」负责结束：被取代的旧加载不能提前亮出半成品，最新的加载无论成败都要收尾，页面不会卡在骨架上。
    /// </summary>
    /// <param name="version">调用方已通过 <see cref="NextLoadVersion"/> 取的代数（切换项目时要先拿到它才能判断自己的异常要不要提示）；null 表示本次自己取。</param>
    private async Task ReloadAndCheckAsync(int? version = null)
    {
        var token = version ?? NextLoadVersion();
        try
        {
            if (await ReloadDataAsync(token))
            {
                await RunValidationCheckAsync();
            }
        }
        finally
        {
            EndLoad(token);
        }
    }

    /// <summary>
    /// 并行加载：当前项目全量（词条树）、共享命名空间与影响面投影同时发出；
    /// 术语依赖当前项目的 Id（项目作用域 = 全局 + 项目术语），在项目到位后发起。
    /// 各阶段耗时以 [perf] 前缀记入日志（Debug 级，超过 <see cref="SlowLoadWarningMs"/> 升为 Warning），
    /// 用于定位切换链路慢在哪一段。
    /// <para>
    /// 加载代数守卫：全部数据先装进局部变量，等所有查询都返回、确认自己仍是最新一次加载后才一次性赋给页面状态，
    /// 所以较早发起的加载（例如 PM 清单刚返回就纠正了项目、或用户连续切换项目）不会用旧项目的数据覆盖新项目。
    /// 返回 false 表示本次结果已被丢弃。
    /// </para>
    /// </summary>
    private async Task<bool> ReloadDataAsync(int version)
    {
        var sw = Stopwatch.StartNew();
        var projectCode = Scope.ProjectCode;
        var currentTask = IsSharedScope || string.IsNullOrEmpty(projectCode)
            ? Task.FromResult<Project?>(null)
            : Repository.GetProjectByCodeAsync(projectCode);
        var sharedTask = Repository.GetSharedNamespacesAsync();
        var impactsTask = Repository.GetProjectImpactSummariesAsync();

        var project = await currentTask;
        var projectMs = sw.ElapsedMilliseconds;
        var termsTask = Repository.GetGlossaryTermsAsync(project?.Id);

        var shared = (await sharedTask).ToList();
        var sharedMs = sw.ElapsedMilliseconds;
        var impacts = (await impactsTask).ToList();
        var impactsMs = sw.ElapsedMilliseconds;
        var terms = (await termsTask).ToList();
        var totalMs = sw.ElapsedMilliseconds;

        if (!IsCurrent(version))
        {
            return false;
        }

        _currentProject = project;
        _sharedNamespaces = shared;
        _projectImpacts = impacts;
        _glossaryTerms = terms;
        _impactCache.Clear();
        _dataRevision++;
        RebuildScope();

        // 阶段耗时：项目/共享/影响面并行发出，「各自就绪时刻」即各自耗时；术语在项目就绪后发起、与剩余任务并行，
        // 因此它的值是「项目就绪到全部就绪」的墙钟跨度。常规加载记 Debug（默认日志不刷屏），超过阈值升 Warning。
        var termsMs = totalMs - projectMs;
        Logger.Log(
            totalMs > SlowLoadWarningMs ? LogLevel.Warning : LogLevel.Debug,
            "[perf] Home 数据加载: 项目 {ProjectMs}ms / 共享 {SharedMs}ms / 影响面 {ImpactsMs}ms / 术语 {TermsMs}ms / 总计 {TotalMs}ms（词条 {Entries} 条）",
            projectMs, sharedMs, impactsMs, termsMs, totalMs, project?.Namespaces.Sum(n => n.Entries.Count) ?? 0);
        return true;
    }

    // ------------------------------------------------------------------
    // 项目写密钥（缺词上报鉴权 + MCP 工具鉴权，共用 X-Lingua-Key）
    // ------------------------------------------------------------------

    private bool _revealWriteKey;

    private void RevealWriteKey() => _revealWriteKey = !_revealWriteKey;

    /// <summary>
    /// MCP 端点地址：当前站点根 + <c>/mcp</c>（站点挂在子路径下时 <see cref="NavigationManager.BaseUri"/> 已含该前缀）。
    /// </summary>
    private string McpEndpointUrl => $"{Nav.BaseUri.TrimEnd('/')}/mcp";

    /// <summary>
    /// 给 AI IDE 的 MCP 客户端配置片段。密钥未点「显示」时用占位符：配置片段常驻在页面上，
    /// 明文密钥不该在用户没要求时自己露出来（与「复制」按钮要点过「显示」才可用的口径一致）。
    /// </summary>
    private string McpConfigJson
    {
        get
        {
            var key = _revealWriteKey && CurrentProject?.WriteKey is { Length: > 0 } revealed
                ? revealed
                : "lingua_sk_<项目写密钥>";
            return $$"""
                {
                  "mcpServers": {
                    "masa-lingua": {
                      "url": "{{McpEndpointUrl}}",
                      "headers": { "{{WriteKeys.HeaderName}}": "{{key}}" }
                    }
                  }
                }
                """;
        }
    }

    private async Task CopyMcpConfigAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("navigator.clipboard.writeText", McpConfigJson);
            _statusMessage = "MCP 配置已复制到剪贴板。";
            _statusIsError = false;
        }
        catch (JSException)
        {
            ShowStatusError("复制失败：浏览器未授权剪贴板或页面失去焦点。请点「显示」后手动选中配置复制。");
        }
    }

    private async Task CopyWriteKey()
    {
        if (CurrentProject?.WriteKey is not { } key)
        {
            ShowStatusError("项目还没有写密钥。");
            return;
        }

        // 与版本指纹的复制同理：剪贴板异常不能炸电路（版本指纹现由 PCopyableText 组件接管，
        // 它内部也走同一套 navigator.clipboard 调用，异常同样只会让按钮无效而不断电路）。
        try
        {
            await JS.InvokeVoidAsync("navigator.clipboard.writeText", key);
            _statusMessage = "密钥已复制到剪贴板。";
            _statusIsError = false;
        }
        catch (JSException)
        {
            _statusMessage = "复制失败：浏览器未授权剪贴板或页面失去焦点。密钥已明文显示，请手动选中复制。";
            _statusIsError = true;
        }
    }

    private async Task RegenerateWriteKeyAsync()
    {
        var project = CurrentProject;
        if (project is null)
        {
            return;
        }

        try
        {
            var newKey = await Repository.RegenerateWriteKeyAsync(project.Id);
            if (newKey is null)
            {
                ShowStatusError("项目不存在，无法重置密钥。");
                return;
            }

            // 就地更新内存里的项目实体，避免整表重拉；面板切到明文展示，方便立即复制
            project.WriteKey = newKey;
            _currentProject = project;
            _revealWriteKey = true;
            _statusMessage = "密钥已重置，旧密钥立即失效。请同步更新业务项目配置里的 Lingua:WriteKey。";
        }
        catch (Exception ex)
        {
            ShowStatusError($"重置密钥失败：{ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // 项目语种设置：下拉选中 / 点 × 移除 / 切默认语种都即时落库，不再有「添加」与「保存语种」两步。
    // 为什么不再暂存：暂存版本要用户先理解「添加进了暂存清单但还没保存」这个中间态，
    // 而且同一个面板上「添加」与「保存语种」看起来像同一件事，点哪个都可能不是用户的本意。
    // ------------------------------------------------------------------

    private bool _cultureDrawer;
    private bool _writeKeyDrawer;

    /// <summary>语种写入进行中：抽屉里的控件全部禁用，避免连点造成并发写（每次写入都会整项目重载）。</summary>
    private bool _cultureBusy;

    /// <summary>等待确认移除的语种。</summary>
    private string? _pendingCultureRemove;

    /// <summary>等待确认切换的默认语种（改的是「源语言」语义，值得一次确认）。</summary>
    private string? _pendingDefaultCulture;

    private string CultureDrawerIntro =>
        "改完立即保存。默认语种是源文案语种、也是译文缺失时的回退语种，固定显示在词条矩阵第一列。";

    private string CultureRemoveMessage => _pendingCultureRemove is { } culture
        ? $"将从项目语种中移除 {culture}（{UiText.Locale(culture)}）。该语种已有译文保留在库中，重新添加即可恢复；" +
          "已发布的 " + culture + ".json 会被清理，需要重新发布才能让各端 manifest 生效。"
        : string.Empty;

    private string DefaultCultureConfirmMessage => _pendingDefaultCulture switch
    {
        null => string.Empty,
        var culture when CurrentProject is { } project
            => $"将默认语种从 {project.DefaultCulture} 改为 {culture}。词条的「源语言」列、译文缺失时的回退语种、" +
               "以及新增/导入词条时写入的源文案语种都会随之改变；词条矩阵第一列将改为 " + culture + "。" +
               "注意：已有词条的源文案不会随之迁移，仍是原来的文案（AI 翻译与规则校验都以它为准）；" +
               "所以最好在项目还没有词条时就定好默认语种（创建项目或首次导入时即可指定）。",
        var culture => $"将默认语种改为 {culture}。"
    };

    private void OpenCultureDrawer()
    {
        _cultureDrawer = true;
        _writeKeyDrawer = false;
        _statusMessage = null;
    }

    private void CloseCultureDrawer() => _cultureDrawer = false;

    private void OpenWriteKeyDrawer()
    {
        _writeKeyDrawer = true;
        _cultureDrawer = false;
        _statusMessage = null;
    }

    private void CloseWriteKeyDrawer() => _writeKeyDrawer = false;

    /// <summary>下拉框选中即添加：不做暂存，直接按「现有语种 + 新语种」落库。</summary>
    private async Task AddCultureAsync(string culture)
    {
        // 选回占位项（空值）不是错误，什么都不做
        if (CurrentProject is not { } project || _cultureBusy || string.IsNullOrWhiteSpace(culture))
        {
            return;
        }

        var normalized = LinguaCultures.Normalize(culture);
        if (normalized is null)
        {
            ShowStatusError($"语种代码 \"{culture}\" 格式不合法。");
            return;
        }

        var current = project.SupportedCultures ?? [];
        if (current.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        await PersistCulturesAsync(project.DefaultCulture, [.. current, normalized], removed: []);
    }

    private void RequestRemoveCulture(string culture)
    {
        if (CurrentProject is not { } project)
        {
            return;
        }

        if (string.Equals(culture, project.DefaultCulture, StringComparison.OrdinalIgnoreCase))
        {
            ShowStatusError("默认语种不可直接移除：请先把默认语种改为其他语种。");
            return;
        }

        if ((project.SupportedCultures?.Count ?? 0) <= 1)
        {
            ShowStatusError("项目至少要保留一个语种。");
            return;
        }

        _pendingCultureRemove = culture;
    }

    private async Task ConfirmRemoveCultureAsync()
    {
        if (CurrentProject is not { } project || _pendingCultureRemove is not { } culture)
        {
            _pendingCultureRemove = null;
            return;
        }

        _pendingCultureRemove = null;
        var remaining = (project.SupportedCultures ?? [])
            .Where(c => !string.Equals(c, culture, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // 移除要连同静态产物一起清理：读取端虽按 SupportedCultures 拦截，但磁盘上留着旧文件会让排查者误判
        await PersistCulturesAsync(project.DefaultCulture, remaining, removed: [culture]);
    }

    private void OnDefaultCultureChanged(ChangeEventArgs e)
    {
        var next = e.Value?.ToString();
        if (string.IsNullOrWhiteSpace(next) || CurrentProject is not { } project)
        {
            return;
        }

        if (string.Equals(next, project.DefaultCulture, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _pendingDefaultCulture = next;
    }

    private async Task ConfirmChangeDefaultCultureAsync()
    {
        if (CurrentProject is not { } project || _pendingDefaultCulture is not { } culture)
        {
            _pendingDefaultCulture = null;
            return;
        }

        _pendingDefaultCulture = null;
        await PersistCulturesAsync(culture, [.. (project.SupportedCultures ?? [])], removed: []);
    }

    /// <summary>
    /// 语种配置的唯一写入口：调仓储 → 清理被移除语种的静态产物 → 整项目重载（列顺序、完成度、校验口径全都跟着变）。
    /// 失败时不动内存状态（仓储是事务写，页面这一侧本来就没改），只把原因显示在状态栏。
    /// </summary>
    private async Task PersistCulturesAsync(string defaultCulture, IReadOnlyList<string> cultures, IReadOnlyList<string> removed)
    {
        if (_cultureBusy)
        {
            return;
        }

        _cultureBusy = true;
        try
        {
            await Repository.UpdateProjectCulturesAsync(SelectedProjectCode, defaultCulture, cultures);

            if (removed.Count > 0)
            {
                Publisher.RemovePublishedCultures(SelectedProjectCode, removed);
            }

            await ReloadAndCheckAsync();
            _statusMessage = removed.Count > 0
                ? $"语种已更新（移除了 {string.Join("、", removed)}，其静态产物已清理）。该语种已有译文保留在库中，重新添加即可恢复；请重新发布以刷新各端 manifest。"
                : $"语种已更新为 {string.Join("、", cultures)}，默认语种 {defaultCulture}。新语种词条初始为「缺失」；请重新发布让语种进入各端 manifest。";
        }
        catch (LinguaValidationException ex)
        {
            ShowStatusError(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            ShowStatusError(ex.Message);
        }
        catch (Exception ex)
        {
            ShowStatusError($"保存语种失败：{ex.Message}");
            Logger.LogError(ex, "保存项目语种失败：{Project}", SelectedProjectCode);
        }
        finally
        {
            _cultureBusy = false;
        }
    }

    /// <summary>源语种（项目默认语种）；还没加载到项目时用 zh-CN 兜底。</summary>
    private string DefaultCultureOrFallback => CurrentProject?.DefaultCulture ?? "zh-CN";

    private bool IsSourceCulture(string culture) => EntryTranslations.IsSource(culture, DefaultCultureOrFallback);

    private static string CoverageSummary(CultureCoverage c) =>
        $"{c.Culture}：已审核 {c.Approved}，AI 已译 {c.Ai}，待复核 {c.Review}，缺失 {c.Missing}，共 {c.Total} 条";

    private static string SeverityCss(IssueSeverity severity) => severity switch
    {
        IssueSeverity.Error => "neg",
        IssueSeverity.Warning => "warn",
        _ => ""
    };

    private static string SeverityLabel(IssueSeverity severity) => severity switch
    {
        IssueSeverity.Error => "错误",
        IssueSeverity.Warning => "警告",
        _ => "提示"
    };

    private GlossaryCompliance? GlossaryOf(string culture) =>
        _glossaryCompliance.FirstOrDefault(c => string.Equals(c.Culture, culture, StringComparison.OrdinalIgnoreCase));

    /// <summary>共享词条的影响面：被几个项目继承、几个已覆盖。结果按 (命名空间, Key) 记忆化，避免每次渲染全库扫描。</summary>
    private SharedEntryImpact? SharedImpactOf(TranslationEntry entry)
    {
        if (!IsSharedEntry(entry))
        {
            return null;
        }

        var cacheKey = (entry.NamespaceCode, entry.Key);
        if (_impactCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var impact = SharedImpact.Compute(_projectImpacts, entry.NamespaceCode, entry.Key);
        _impactCache[cacheKey] = impact;
        return impact;
    }

    // ------------------------------------------------------------------
    // 就地更新：仓储写入返回已保存的词条，直接替换内存数据，
    // 单格编辑 / 删除 / 新增 / AI 写回不再整库重拉。
    // ------------------------------------------------------------------

    private IEnumerable<TranslationNamespace> EnumerateNamespaces() =>
        _sharedNamespaces.Concat(_currentProject?.Namespaces ?? []);

    /// <summary>
    /// 按 Id 把已保存词条替换进内存词条树（命名空间的词条列表 + 有序词条缓存），一批只扫一遍。
    /// 只替换实例、不改旧实例：仓储缓存里共享的词条对象图归仓储所有，这里绝不就地修改它们。
    /// 返回找不到的词条（正常不应发生），调用方据此回库重载兜底。
    /// </summary>
    private List<TranslationEntry> ReplaceEntriesInPlace(IReadOnlyCollection<TranslationEntry> saved)
    {
        var byId = new Dictionary<Guid, TranslationEntry>(saved.Count);
        foreach (var entry in saved)
        {
            byId[entry.Id] = entry; // 同一词条多次保存时后者为准
        }

        var found = new HashSet<Guid>();
        foreach (var ns in EnumerateNamespaces())
        {
            for (var i = 0; i < ns.Entries.Count; i++)
            {
                if (byId.TryGetValue(ns.Entries[i].Id, out var replacement))
                {
                    replacement.Namespace = ns;
                    ns.Entries[i] = replacement;
                    found.Add(replacement.Id);
                }
            }
        }

        // 有序词条缓存里的实例也要换（顺序与归属没变，原位替换即可，不用重排）
        for (var i = 0; i < _scopeEntries.Count; i++)
        {
            if (byId.TryGetValue(_scopeEntries[i].Id, out var replacement))
            {
                _scopeEntries[i] = replacement;
            }
        }

        _dataRevision++;
        return byId.Values.Where(e => !found.Contains(e.Id)).ToList();
    }

    /// <summary>按 Id 从内存词条树移除词条；命名空间因此变空时一并移除（与服务端删除行为一致，避免下拉框残留空项）。</summary>
    private void RemoveEntryInPlace(TranslationEntry entry)
    {
        foreach (var ns in EnumerateNamespaces().ToList())
        {
            var idx = ns.Entries.FindIndex(e => e.Id == entry.Id);
            if (idx < 0)
            {
                continue;
            }

            ns.Entries.RemoveAt(idx);
            if (ns.Entries.Count == 0)
            {
                _sharedNamespaces.Remove(ns);
                _currentProject?.Namespaces.Remove(ns);
                RebuildNamespaces();
            }

            var scopeIdx = _scopeEntries.FindIndex(e => e.Id == entry.Id);
            if (scopeIdx >= 0)
            {
                _scopeEntries.RemoveAt(scopeIdx);
            }

            DropEntryChecks(entry);
            _dataRevision++;
            return;
        }
    }

    /// <summary>把新保存的词条挂进内存词条树：归属命名空间已加载就追加进去，否则把新命名空间一并挂上。</summary>
    private void AddEntryInPlace(TranslationEntry saved)
    {
        var savedNs = saved.Namespace;
        if (savedNs is null)
        {
            return;
        }

        TranslationNamespace target;
        if (savedNs.IsShared)
        {
            target = _sharedNamespaces.FirstOrDefault(s => s.Id == savedNs.Id) ?? AppendNamespaceInPlace(savedNs, shared: true);
        }
        else
        {
            target = _currentProject?.Namespaces.FirstOrDefault(n => n.Id == savedNs.Id) ?? AppendNamespaceInPlace(savedNs, shared: false);
        }

        saved.Namespace = target;

        // 「新增或更新」表单：Key 已存在时保存的是更新后的同一词条，要换掉内存里的旧实例而不是留着旧的
        var existingIdx = target.Entries.FindIndex(e => e.Id == saved.Id);
        if (existingIdx >= 0)
        {
            target.Entries[existingIdx] = saved;
        }
        else
        {
            target.Entries.Add(saved);
        }

        _dataRevision++;
        RebuildNamespaces();
        RebuildScopeEntries(); // 新增是低频操作：重排一次有序词条缓存，换来后续所有读取免排序
    }

    private TranslationNamespace AppendNamespaceInPlace(TranslationNamespace ns, bool shared)
    {
        // 仓储返回的命名空间壳可能带着整个命名空间的词条：只保留壳，词条由调用方单独挂上
        var shell = new TranslationNamespace { Id = ns.Id, ProjectId = ns.ProjectId, Code = ns.Code, IsShared = ns.IsShared };
        if (shared)
        {
            _sharedNamespaces.Add(shell);
        }
        else
        {
            _currentProject?.Namespaces.Add(shell);
        }

        return shell;
    }

    private async Task OnTranslationEditedAsync(TranslationEntry entry, string culture, string newValue)
    {
        var targetProj = ScopeOf(entry);
        // 手工编辑即定稿（单人模式，发布即审核）：规则/术语问题不再降级待复核，由单元格校验提示与发布门禁把关。
        // acknowledge 同时覆盖「确认」动作：内容没变而再次保存（或点单元格里的确认按钮）＝人工已确认，
        // 恢复已审核并清掉 AI 违规备注与「源文案已变更」标记。
        var unchanged = string.Equals(EntryTranslations.Text(entry, culture, DefaultCultureOrFallback), newValue, StringComparison.Ordinal);
        TranslationEntry saved;
        try
        {
            saved = await Repository.UpsertEntryAsync(
                targetProj,
                entry.NamespaceCode,
                entry.Key,
                IsSourceCulture(culture) ? newValue : entry.SourceText,
                entry.Context,
                entry.MaxLength,
                new Dictionary<string, string> { [culture] = newValue },
                status: TranslationStatus.Approved,
                acknowledgeIssues: true);
        }
        catch (Exception ex)
        {
            // 单元格的「保存」是显式动作，失败必须说清楚原因；抛出去会让整个电路断掉，用户看不到任何提示
            ShowStatusError($"保存 [{EntryDisplayKey(entry)}] ({culture}) 失败：{ex.Message}");
            Logger.LogError(ex, "保存译文失败：{Entry} / {Culture}", EntryDisplayKey(entry), culture);
            return;
        }

        // 就地替换内存词条（含校验降级 / stale 标记后的完整状态），只重校验这一条词条，不整库重拉、不全量重跑校验
        if (ReplaceEntriesInPlace([saved]).Count > 0)
        {
            await ReloadAndCheckAsync();
        }
        else
        {
            RecheckEntries([saved]);
        }

        _statusMessage = unchanged
            ? $"已确认 [{EntryDisplayKey(entry)}] ({culture})，保留现译文，恢复为已审核，发布后将更新至静态 {culture}.json 文件。"
            : $"已保存 [{EntryDisplayKey(entry)}] ({culture})，发布后将更新至静态 {culture}.json 文件。";
    }

    /// <summary>词条展示名：项目根（空命名空间）的词条不显示前缀，其余为「命名空间.Key」。</summary>
    private static string EntryDisplayKey(TranslationEntry entry) => EntryMatrix.DisplayKey(entry);

    /// <summary>
    /// 行组件报告「这一行有没有未保存改动」：只在翻转时被调用（键击阶段不回调），
    /// 页面据此维护未保存行数与「放弃全部」按钮的可用性。
    /// <para>
    /// 行被销毁时（翻页 / 换筛选 / 换项目）也会带着 false 回调一次，避免计数挂着一个已经不在屏幕上的行。
    /// 那种回调可能发生在页面自己正在销毁的路上，所以先判 <c>_disposed</c> 再刷新界面。
    /// </para>
    /// </summary>
    private void OnRowPendingChanged(TranslationEntry entry, bool hasPending)
    {
        var changed = hasPending ? _dirtyRowIds.Add(entry.Id) : _dirtyRowIds.Remove(entry.Id);
        if (changed && !_disposed)
        {
            StateHasChanged();
        }
    }

    /// <summary>放弃所有未保存编辑：递增标记让行组件清空草稿并复位输入框，随后清掉计数。</summary>
    private void DiscardAllEdits()
    {
        _discardToken++;
        _dirtyRowIds.Clear();
        _statusMessage = "已放弃未保存的修改。";
    }

    /// <summary>
    /// 矩阵里直接编辑「上下文与约束」（词条下方输入框）：内容没变不落库；
    /// UpsertEntryAsync 以 null 表示「未提供、保持原值」，所以清空用空串而不是 null。
    /// </summary>
    private async Task OnContextEditedAsync(TranslationEntry entry, string? newContext)
    {
        var context = newContext ?? string.Empty;
        if (string.Equals(entry.Context ?? string.Empty, context, StringComparison.Ordinal))
        {
            return;
        }

        var targetProj = ScopeOf(entry);
        var saved = await Repository.UpsertEntryAsync(
            targetProj,
            entry.NamespaceCode,
            entry.Key,
            entry.SourceText,
            context,
            entry.MaxLength);

        if (ReplaceEntriesInPlace([saved]).Count > 0)
        {
            await ReloadAndCheckAsync();
        }
        else
        {
            // 上下文变更会把已有的 AI 译文打回待复核，译文状态变了：必须重校验这一条，不能只刷新筛选
            RecheckEntries([saved]);
        }

        var flagged = saved.Translations.Count(
            t => t.Status is TranslationStatus.NeedsReview && t.ReviewComment == TranslationReviewComments.StaleContext);
        _statusMessage = flagged > 0
            ? $"已保存 [{EntryDisplayKey(entry)}] 的上下文与约束；{flagged} 条 AI 译文已标为待复核，请重新确认。"
            : $"已保存 [{EntryDisplayKey(entry)}] 的上下文与约束，将随下次 AI 翻译生效。";
    }

    // ---- 编辑抽屉：一次改一条词条的各语种译文与上下文（含换行的译文只能在这里改） ----
    private TranslationEntry? _editingEntry;
    private IReadOnlyDictionary<string, string>? _editingDrafts;
    private bool _entryEditorOpen;
    private bool _entryEditorBusy;
    private string? _entryEditorError;

    /// <summary>
    /// 抽屉的「会话号」：每次打开 +1。保存是异步的，用户可能在写库期间关掉抽屉又打开另一条词条，
    /// 旧保存收尾时只能处理自己那一次会话，不能把新会话的抽屉关掉或写上旧的错误。
    /// </summary>
    private int _entryEditorSession;

    private void OpenEntryEditor(TranslationEntry entry, IReadOnlyDictionary<string, string> drafts)
    {
        _editingEntry = entry;
        _editingDrafts = drafts;
        _entryEditorError = null;
        _entryEditorSession++;
        _entryEditorOpen = true;
    }

    /// <summary>
    /// 关闭抽屉。保存进行中也照常关：SlideOver 自关（Esc / 遮罩）后必须同步回写 Open，页面若拒绝关闭，
    /// 抽屉已经收起而页面仍认为它开着，之后再点那些格子就打不开了。保存失败时由 <see cref="OnEntryEditedAsync"/> 改走状态栏提示。
    /// </summary>
    private void CloseEntryEditor() => _entryEditorOpen = false;

    /// <summary>清掉抽屉状态：范围切换（换项目 / 共享）后旧词条已不在页面上，抽屉也不该还开着。</summary>
    private void ResetEntryEditor()
    {
        _entryEditorOpen = false;
        _entryEditorBusy = false;
        _entryEditorError = null;
        _editingEntry = null;
        _editingDrafts = null;
        _entryEditorSession++;
    }

    /// <summary>
    /// 抽屉保存：一次写入改过的语种与上下文（单次事务、单次校验），手工编辑即定稿，标记为已审核。
    /// 失败时留在抽屉里显示原因，用户的输入不丢；成功后关闭抽屉并就地替换内存词条（矩阵行随之清空对应草稿）。
    /// </summary>
    private async Task OnEntryEditedAsync(EntryEdit edit)
    {
        if (_editingEntry is not { } opened || _entryEditorBusy)
        {
            return;
        }

        // 抽屉打开期间词条可能已被就地替换（AI 写回、矩阵里别的格子保存……）：以内存里最新的实例为准。
        // 抽屉只提交「改过的语种」，没动的语种不会被打开时的旧快照覆盖。
        var entry = _scopeEntries.FirstOrDefault(e => e.Id == opened.Id) ?? opened;
        var session = _entryEditorSession;
        _entryEditorBusy = true;
        _entryEditorError = null;

        string? newSource = null;
        foreach (var (culture, text) in edit.Translations)
        {
            if (IsSourceCulture(culture))
            {
                newSource = text;
            }
        }

        try
        {
            var saved = await Repository.UpsertEntryAsync(
                ScopeOf(entry),
                entry.NamespaceCode,
                entry.Key,
                newSource ?? entry.SourceText,
                edit.Context, // null = 上下文没改、保持原值；空串 = 清空
                entry.MaxLength,
                edit.Translations.Count > 0 ? new Dictionary<string, string>(edit.Translations, StringComparer.OrdinalIgnoreCase) : null,
                status: TranslationStatus.Approved,
                acknowledgeIssues: true);

            // 就地替换内存词条，只重校验这一条；与矩阵里直接保存同一条路径
            if (ReplaceEntriesInPlace([saved]).Count > 0)
            {
                await ReloadAndCheckAsync();
            }
            else
            {
                RecheckEntries([saved]);
            }

            if (session == _entryEditorSession)
            {
                _entryEditorOpen = false;
            }

            var parts = new List<string>();
            if (edit.Translations.Count > 0)
            {
                parts.Add($"{string.Join("、", edit.Translations.Keys)} 译文");
            }

            if (edit.Context is not null)
            {
                parts.Add("上下文与约束");
            }

            var flagged = edit.Context is null
                ? 0
                : saved.Translations.Count(
                    t => t.Status is TranslationStatus.NeedsReview && t.ReviewComment == TranslationReviewComments.StaleContext);

            _statusMessage = flagged > 0
                ? $"已保存 [{EntryDisplayKey(entry)}] 的{string.Join("、", parts)}；{flagged} 条 AI 译文已标为待复核，请重新确认。"
                : $"已保存 [{EntryDisplayKey(entry)}] 的{string.Join("、", parts)}"
                  + (edit.Translations.Count > 0 ? "，发布后将更新至静态 JSON 文件。" : "，将随下次 AI 翻译生效。");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "编辑词条失败：{Entry}", EntryDisplayKey(entry));
            if (session == _entryEditorSession && _entryEditorOpen)
            {
                // 抽屉还开着：原因就近显示在抽屉里（页面状态栏被抽屉遮罩盖着），输入原样保留，用户可以改了再试
                _entryEditorError = $"保存失败：{ex.Message}";
            }
            else
            {
                ShowStatusError($"保存 [{EntryDisplayKey(entry)}] 失败：{ex.Message}");
            }
        }
        finally
        {
            _entryEditorBusy = false;
        }
    }

    // ---- 删除词条：先弹站内确认；共享词条点名继承项目，让影响面在确认前可见 ----
    private TranslationEntry? _pendingDelete;

    private void RequestDeleteEntry(TranslationEntry entry) => _pendingDelete = entry;

    /// <summary>删除确认文案：说清会连带删除全部语种译文、需重新发布才从分发的 JSON 里消失；共享词条点名继承项目。</summary>
    private string DeleteConfirmMessage
    {
        get
        {
            if (_pendingDelete is not { } entry)
            {
                return string.Empty;
            }

            var baseMessage = $"将删除词条 [{EntryDisplayKey(entry)}] 及其全部语种的译文，删除后不可恢复。";
            var publishNote = "该词条会继续留在已发布的 JSON 里，直到下次发布才会移除。";
            return SharedImpactOf(entry) is { InheritingProjects: > 0 } impact
                ? $"{baseMessage}它属于共享命名空间，{impact.InheritingProjects} 个项目正在继承它，删除后这些项目同样失去这条词条。{publishNote}"
                : $"{baseMessage}{publishNote}";
        }
    }

    private async Task ConfirmDeleteEntryAsync()
    {
        if (_pendingDelete is not { } entry)
        {
            return;
        }

        var targetProj = ScopeOf(entry);
        _pendingDelete = null;
        _isBusy = true;
        try
        {
            var deleted = await Repository.DeleteEntryAsync(targetProj, entry.NamespaceCode, entry.Key);
            if (deleted)
            {
                // 就地移除内存词条（含删空的命名空间），聚合结果（覆盖率 / 问题数）廉价重算，不整库重拉、不重跑校验
                RemoveEntryInPlace(entry);
                RebuildAfterCheck();
                _statusMessage = $"已删除词条 [{EntryDisplayKey(entry)}]；重新发布后将从各语种的 JSON 文件中移除。";
            }
            else
            {
                await ReloadAndCheckAsync();
                ShowStatusError($"词条 [{EntryDisplayKey(entry)}] 不存在或已被删除，请刷新后重试。");
            }
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async Task AddNewEntryAsync()
    {
        if (string.IsNullOrWhiteSpace(_newKey) || string.IsNullOrWhiteSpace(_newSourceText))
        {
            _statusMessage = "请完整填写词条 Key 与源语言文案。";
            return;
        }

        var savedNamespace = _newNs?.Trim() ?? "";
        var savedKey = _newKey.Trim();

        // 保存前先记下这条词条是否已存在：保存后提示「已更新」而不是「已保存」（命名空间与 Key 不区分大小写）
        var existed = _scopeEntries.Any(e =>
            LinguaKeys.EntryComparer.Equals((e.NamespaceCode, e.Key), (savedNamespace, savedKey)));

        // 键路径冲突预检：根裸 key 与同名命名空间、点分 key 与「命名空间 + key」会撞同一个发布 JSON 位置，
        // 嵌套发布文件里只能留下一侧。项目发布策略默认阻断这类冲突（共享命名空间会影响所有继承它的项目，一律不放行），
        // 此时直接在新增入口拦下并说明原因，而不是让维护者保存成功后才在发布门禁处撞墙。
        // 已存在的同一词条（更新）不算冲突；策略放行的项目只做提示。
        string? conflictNote = null;
        var pathConflicts = await Repository.FindKeyPathConflictsAsync(SelectedProjectCode, savedNamespace, savedKey);
        if (pathConflicts.Count > 0)
        {
            var blocked = IsSharedScope || (CurrentProject?.PublishPolicy?.BlockOnKeyPathConflicts ?? true);
            if (blocked)
            {
                ShowStatusError($"未保存：{pathConflicts[0]}。请换一个 Key，或把它放进命名空间里（例如「命名空间/Key」）。");
                return;
            }

            conflictNote = $"注意：{pathConflicts[0]}（当前发布策略已放行，仅按扁平格式取词的客户端两侧都能取到）。";
        }

        var saved = await Repository.UpsertEntryAsync(
            SelectedProjectCode,
            savedNamespace, // 留空 = 项目根
            savedKey,
            _newSourceText.Trim(),
            _newContext,
            _newMaxLength,
            new Dictionary<string, string> { [CurrentProject?.DefaultCulture ?? LinguaCultures.DefaultSourceCulture] = _newSourceText.Trim() });

        // 命名空间 / Key 忽略大小写：写法不同的同一词条走「更新」，库里保留首次创建时的写法。提示一句，免得维护者以为建了两条
        if (!string.Equals(saved.Key, savedKey, StringComparison.Ordinal)
            || !string.Equals(saved.NamespaceCode ?? "", savedNamespace, StringComparison.Ordinal))
        {
            var existingPath = string.IsNullOrEmpty(saved.NamespaceCode) ? saved.Key : $"{saved.NamespaceCode}.{saved.Key}";
            conflictNote = $"已存在大小写不同的词条「{existingPath}」（命名空间与 Key 不区分大小写），已更新该词条而不是新建。" + conflictNote;
        }

        _newKey = "";
        _newSourceText = "";
        _newContext = null;
        _newMaxLength = null;

        // 就地挂进内存词条树（词条可能是新建的，所属命名空间也可能刚创建），只校验这一条
        AddEntryInPlace(saved);
        RecheckEntries([saved]);

        // 保存完必须看得见：挡着它的筛选（搜索词 / 命名空间 / 仅待复核）就地解除，并说明改了什么
        var relaxedNote = RelaxFiltersHiding(saved);

        // 置顶 + 高亮 + 滚动进视野：按字母序它可能落在第几页，保存完还得翻页找
        _justSavedEntryId = saved.Id;
        _pendingScrollEntryId = saved.Id;
        _pageIndex = 0;

        var message = $"{(existed ? "已更新" : "已保存")} [{EntryDisplayKey(saved)}]";
        if (relaxedNote is not null)
        {
            message += $"；{relaxedNote}";
        }

        message += "。可点击「AI 批量补全」自动生成其他语种翻译。" + (conflictNote is null ? "" : conflictNote);
        Toasts.Success(message, SaveFeedbackLifetimeMs);
    }

    /// <summary>保存成功的提示要多停一会儿：它可能带着「为显示它已清除搜索词…」这类需要读一眼的说明。</summary>
    private const int SaveFeedbackLifetimeMs = 6000;

    private async Task OnRunCheckClickedAsync()
    {
        await RunValidationCheckAsync();
        _view = _validationIssues.Count > 0 ? MatrixView.Report : MatrixView.Entries;
    }

    private void GoToReportPage(int page) => _reportPageIndex = Math.Max(0, page);

    /// <summary>从检查报告跳回矩阵，并把命名空间与搜索词定位到该条词条。</summary>
    private void LocateIssue(ValidationIssue issue)
    {
        var dot = issue.EntryKey.IndexOf('.');
        _selectedNamespaceCode = dot > 0 ? issue.EntryKey[..dot] : "";
        _searchKeyword = dot > 0 ? issue.EntryKey[(dot + 1)..] : issue.EntryKey;
        _pageIndex = 0; // 筛选已收窄，回到第一页即可看到目标词条
        ClearJustSaved(); // 用户在按报告定位词条，别把刚保存的那行钉在前面挡路
        _view = MatrixView.Entries;
        RebuildFilter();
    }

    // ------------------------------------------------------------------
    // 校验：全量（加载 / 运行检查，后台线程）与单条增量（保存 / AI 写回后）共用同一套单条校验逻辑；
    // 纯计算在 Core（EntryValidationSet），这里只负责线程调度、过期判断与状态落地。
    // ------------------------------------------------------------------

    /// <summary>词条数不超过这个值时在当前线程直接算（线程切换的开销比计算本身还大）；超过则下沉到线程池，不占用电路的调度线程。</summary>
    private const int InlineCheckThreshold = EntryValidationSet.InlineThreshold;

    /// <summary>
    /// 对当前范围（共享作用域 = 共享命名空间；项目作用域 = 当前项目）的全部词条做一轮校验：
    /// 结果同时供检查报告（按筛选派生）与矩阵单元格（查表）使用，渲染树里不再重复跑校验器。
    /// <para>
    /// 词条多时计算放到线程池里做；期间若词条树又被改动（<see cref="_dataRevision"/> 变化，如保存了某一格），
    /// 这份结果已过期，丢弃后重算一次；仍在被改动就回到当前线程同步算，保证落地的结果与当前数据一致。
    /// </para>
    /// </summary>
    private async Task RunValidationCheckAsync()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var revision = _dataRevision;
            var entries = _scopeEntries.ToArray();
            var cultures = ActiveCultures.ToArray();
            var defaultCulture = CurrentProject?.DefaultCulture ?? LinguaCultures.DefaultSourceCulture;
            var terms = _glossaryTerms;
            var validator = Validator;

            var result = entries.Length <= InlineCheckThreshold
                ? EntryValidationSet.Compute(validator, entries, cultures, defaultCulture, terms)
                : await Task.Run(() => EntryValidationSet.Compute(validator, entries, cultures, defaultCulture, terms));

            if (revision == _dataRevision && !_disposed)
            {
                ApplyCheckResult(result);
                return;
            }
        }

        if (!_disposed)
        {
            ApplyCheckResult(EntryValidationSet.Compute(
                Validator,
                _scopeEntries.ToArray(),
                ActiveCultures.ToArray(),
                CurrentProject?.DefaultCulture ?? LinguaCultures.DefaultSourceCulture,
                _glossaryTerms));
        }
    }

    private void ApplyCheckResult(EntryValidationResult result)
    {
        _matchedTerms = result.MatchedTerms;
        _issuesByEntry = result.IssuesByEntry;
        _issueLookup = result.Lookup;
        RebuildAfterCheck();
    }

    /// <summary>
    /// 增量校验：只重算给定的这几条词条（保存单格 / 新增 / AI 写回后），其余词条的校验结果原样保留；
    /// 然后重建聚合结果（问题总表、覆盖率、术语遵循率、标题语、报告筛选）——这些都是不含正则 / 术语匹配的廉价遍历。
    /// </summary>
    private void RecheckEntries(IReadOnlyCollection<TranslationEntry> entries)
    {
        var cultures = ActiveCultures;
        var defaultCulture = CurrentProject?.DefaultCulture ?? LinguaCultures.DefaultSourceCulture;
        foreach (var entry in entries)
        {
            var (terms, issues) = EntryValidationSet.CheckOne(Validator, entry, cultures, defaultCulture, _glossaryTerms, _issueLookup);
            _matchedTerms[entry.Id] = terms;
            _issuesByEntry[entry.Id] = issues;
        }

        _dataRevision++;
        RebuildAfterCheck();
    }

    /// <summary>词条被删除：清掉它的全部校验痕迹（问题 / 命中术语 / 单元格备注）。</summary>
    private void DropEntryChecks(TranslationEntry entry)
    {
        _issuesByEntry.Remove(entry.Id);
        _matchedTerms.Remove(entry.Id);
        foreach (var culture in ActiveCultures)
        {
            _issueLookup.Remove((entry.Id, culture));
        }
    }

    /// <summary>校验结果或词条集合变化后，重建依赖它们的聚合状态。</summary>
    private void RebuildAfterCheck()
    {
        // 问题总表：按有序词条拼接，随后阻断数 / 标题语 / 报告筛选都由它派生
        var all = new List<ValidationIssue>();
        foreach (var entry in _scopeEntries)
        {
            if (_issuesByEntry.TryGetValue(entry.Id, out var list))
            {
                all.AddRange(list);
            }
        }

        _projectIssues = all;

        // 阻断级问题：Error 规则 + 术语库违规（不限是否会上线，页头那个数字的口径）
        _blockingCount = all.Count(i => i.IsBlocking);

        RebuildGateIssues();

        // 阻断明细面板跟着数据走：问题改完了就别再挂着「这 6 处」——只有「问题类」的拦截会随校验消失，
        // 完成度不足 / 键路径冲突这类结构性拦截没有对应 issue，面板保留不动
        if (_blockedReport is { BlockingIssues.Count: > 0 } && _gateIssues.Count == 0)
        {
            _blockedReport = null;
        }

        ComputeCoverage(_scopeEntries);
        _lede = BuildLede();

        // 词条实例刚被就地替换 / 删除：筛选结果里的旧实例也要换掉，报告随之按新的筛选结果派生
        RebuildFilter();
    }

    /// <summary>
    /// 重建「会真的阻断发布」的问题列表：与发布门禁同一份判定（<see cref="PublishChecker.IsBlocking"/>）
    /// 与同一份上线口径（<see cref="PublishChecker.IsLiveTranslation"/>），只保留即将进入发布文件的译文的问题。
    /// </summary>
    private void RebuildGateIssues()
    {
        if (IsSharedScope || CurrentProject is not { } project)
        {
            _gateIssues = [];
            return;
        }

        var policy = project.PublishPolicy ?? new PublishPolicy();
        var defaultCulture = project.DefaultCulture;
        var list = new List<ValidationIssue>();

        foreach (var entry in _scopeEntries)
        {
            if (!_issuesByEntry.TryGetValue(entry.Id, out var issues) || issues.Count == 0)
            {
                continue;
            }

            foreach (var issue in issues)
            {
                if (!PublishChecker.IsBlocking(issue, policy))
                {
                    continue;
                }

                var value = EntryTranslations.Find(entry, issue.Culture);
                if (value is null
                    || !PublishChecker.IsLiveTranslation(policy, issue.Culture, defaultCulture, value.Text, value.Status))
                {
                    continue;
                }

                list.Add(issue);
            }
        }

        _gateIssues = list;
    }

    /// <summary>矩阵单元格的校验备注：查校验时建好的表，不再在渲染树里重跑校验器。</summary>
    private IReadOnlyList<ValidationIssue> CellNotes(TranslationEntry entry, string culture) =>
        _issueLookup.TryGetValue((entry.Id, culture), out var notes) ? notes : NoNotes;

    /// <summary>「没有备注」共用同一个空列表实例（行组件靠列表实例判断备注有没有变）。</summary>
    private static readonly IReadOnlyList<ValidationIssue> NoNotes = [];

    /// <summary>某一行各语种单元格的校验备注（下标与 <see cref="ActiveCultures"/> 对齐），传给行组件。</summary>
    private IReadOnlyList<IReadOnlyList<ValidationIssue>> NotesFor(TranslationEntry entry)
    {
        var cultures = ActiveCultures;
        var notes = new IReadOnlyList<ValidationIssue>[cultures.Count];
        for (var i = 0; i < notes.Length; i++)
        {
            notes[i] = CellNotes(entry, cultures[i]);
        }

        return notes;
    }

    /// <summary>这一行当前的 AI 状态（决定 AI 列显示按钮还是「进行中」）。</summary>
    private EntryRow.AiState AiStateOf(TranslationEntry entry) =>
        _aiBusy is { } running && running.EntryId == entry.Id
            ? running.Overwrite ? EntryRow.AiState.Retranslating : EntryRow.AiState.Filling
            : EntryRow.AiState.Idle;

    /// <summary>
    /// 检查报告 = 当前命名空间 / 搜索筛选范围内词条的问题：由 <see cref="_filteredEntries"/> 直接派生（按词条 Id 取，只过滤、不重新校验）。
    /// 筛选条件变化走 <see cref="RebuildFilter"/>，校验结果变化走 <see cref="RebuildAfterCheck"/>，两处最后都落到这里，报告与矩阵始终一致。
    /// </summary>
    private void RefreshFilteredIssues()
    {
        if (_projectIssues.Count == 0)
        {
            _validationIssues = [];
        }
        else if (ReferenceEquals(_filteredEntries, _scopeEntries))
        {
            _validationIssues = _projectIssues; // 没有筛选：报告就是全量问题，不用再拷贝一遍
        }
        else
        {
            var filtered = new List<ValidationIssue>();
            foreach (var entry in _filteredEntries)
            {
                if (_issuesByEntry.TryGetValue(entry.Id, out var list))
                {
                    filtered.AddRange(list);
                }
            }

            _validationIssues = filtered;
        }

        if (_onlyBlockingIssues && _validationIssues.Count > 0)
        {
            // 只留「会真的阻断发布」的那批：与门禁同源（见 RebuildGateIssues），
            // 不按规则码现算一遍——策略开关改了以后两边不该出现分歧
            var blocking = new HashSet<(string Key, string Culture, string Rule)>(
                _gateIssues.Select(i => (i.EntryKey, i.Culture, i.RuleCode)));
            _validationIssues = _validationIssues
                .Where(i => blocking.Contains((i.EntryKey, i.Culture, i.RuleCode)))
                .ToList();
        }

        _reportPageIndex = 0;
    }

    /// <summary>
    /// 每个语种的完成度：已审核 / AI 已译 / 待复核（含草稿）/ 缺失。
    /// 口径与发布前检查、manifest 共用 <see cref="CoverageCalculator"/>；
    /// 术语遵循率复用已缓存的源文案命中结果，只做判定、不再重新匹配术语。
    /// </summary>
    private void ComputeCoverage(IReadOnlyCollection<TranslationEntry> entries)
    {
        var defaultCulture = CurrentProject?.DefaultCulture ?? LinguaCultures.DefaultSourceCulture;
        _entryCount = entries.Count;
        _coverage = CoverageCalculator.Compute(entries, ActiveCultures, defaultCulture).ToList();
        _glossaryCompliance = GlossaryComplianceCalculator.Compute(entries, ActiveCultures, defaultCulture, _matchedTerms).ToList();
    }

    private async Task RunAiBatchTranslateAsync()
    {
        _isBusy = true;
        try
        {
            var outcome = await TranslateEntriesAsync(FilteredEntries);

            if (outcome.Failure is not null)
            {
                Toasts.Error($"AI 批量补全未完成：{outcome.Failure}{DescribeSavedPart(outcome)}");
            }
            else if (outcome.Generated == 0)
            {
                Toasts.Success("AI 批量补全完成：当前范围内没有需要补全的译文。");
            }
            else
            {
                Toasts.Success($"AI 批量补全完成：写入 {outcome.Generated} 项译文" +
                               (outcome.NeedsReview > 0 ? $"，其中 {outcome.NeedsReview} 项标为「待复核」" : string.Empty) +
                               $"，跳过 {outcome.Skipped} 项已审核或已通过的译文。");
            }
        }
        finally
        {
            _isBusy = false;
        }
    }

    /// <summary>失败时说明已经落库的部分，让用户知道哪些已完成、不用重复处理。</summary>
    private static string DescribeSavedPart(AiRunOutcome outcome) =>
        outcome.Generated > 0
            ? $" 失败之前已保存 {outcome.Generated} 项译文" + (outcome.NeedsReview > 0 ? $"（其中 {outcome.NeedsReview} 项待复核）。" : "。")
            : " 没有写入任何译文。";

    // 单词条 AI 翻译的界面状态：（行 Id, 是否重译）表示哪一行正在跑哪个动作；PendingOverwrite 表示哪一条在等用户确认覆盖
    private (Guid EntryId, bool Overwrite)? _aiBusy;
    private PendingOverwrite? _pendingOverwrite;

    /// <summary>等待确认的覆盖动作：重新翻译会覆盖这些已人工审核的语种。</summary>
    private sealed record PendingOverwrite(TranslationEntry Entry, IReadOnlyList<string> ApprovedCultures);

    private string OverwriteConfirmMessage => _pendingOverwrite is { } pending
        ? $"「{EntryDisplayKey(pending.Entry)}」的 {string.Join("、", pending.ApprovedCultures)} 译文已人工审核，重新翻译会用 AI 结果覆盖它们，且不可撤销。"
        : string.Empty;

    /// <summary>
    /// 「AI 重新翻译」会覆盖的目标语种：已经人工审核（Approved）且有内容的译文。
    /// 这决定了点下去要不要弹确认框；行上的提示用同一份口径（<see cref="EntryMatrix.ApprovedCultures"/>）。
    /// </summary>
    private IReadOnlyList<string> ApprovedCultures(TranslationEntry entry) =>
        EntryMatrix.ApprovedCultures(entry, TargetCultures);

    /// <summary>
    /// 单条词条的 AI 翻译入口。
    /// 补全（overwrite=false）：只翻译缺失 / 草稿 / 待复核的语种，不会覆盖已审核与 AI 已通过的内容，直接执行；
    /// 重新翻译（overwrite=true）：会覆盖全部非源语种，存在已人工审核的译文时先弹站内确认。
    /// </summary>
    private async Task RequestAiTranslateAsync(TranslationEntry entry, bool overwrite)
    {
        // 双击或确认框还开着时的重复点击一律忽略：一次只允许一个翻译动作或一个待确认请求
        if (_isBusy || _pendingOverwrite is not null)
        {
            return;
        }

        var approved = overwrite ? ApprovedCultures(entry) : [];

        if (approved.Count > 0)
        {
            _pendingOverwrite = new PendingOverwrite(entry, approved);
            return;
        }

        await ExecuteAiTranslateAsync(entry, overwrite);
    }

    private async Task ConfirmOverwriteAsync()
    {
        if (_pendingOverwrite is not { } pending)
        {
            return;
        }

        _pendingOverwrite = null;
        await ExecuteAiTranslateAsync(pending.Entry, overwrite: true);
    }

    private void CancelOverwrite() => _pendingOverwrite = null;

    private async Task ExecuteAiTranslateAsync(TranslationEntry entry, bool overwrite)
    {
        _isBusy = true;
        _aiBusy = (entry.Id, overwrite); // 这一行整列显示「AI 补全中…」或「AI 重新翻译中…」
        try
        {
            var outcome = await TranslateEntriesAsync([entry], overwrite);

            var action = overwrite ? "重新翻译" : "补全";
            if (outcome.Failure is not null)
            {
                Toasts.Error($"「{EntryDisplayKey(entry)}」AI {action}未完成：{outcome.Failure}{DescribeSavedPart(outcome)}");
                return;
            }

            if (outcome.Generated == 0)
            {
                Toasts.Success($"「{EntryDisplayKey(entry)}」各语种译文都已就绪，没有需要{action}的内容。");
                return;
            }

            Toasts.Success($"「{EntryDisplayKey(entry)}」AI 已{action} {outcome.Generated} 项译文" +
                           (outcome.NeedsReview > 0 ? $"，其中 {outcome.NeedsReview} 项违反规则/术语库，已标为「待复核」。" : "。"));
        }
        finally
        {
            _isBusy = false;
            _aiBusy = null;
        }
    }

    /// <summary>
    /// AI 翻译入口：编排（按语种并发、失败隔离、批量写回）在 <see cref="EntryAiTranslator"/>，
    /// 页面只负责把写回结果就地替换进内存词条树，并决定之后是增量校验还是整页重载。
    /// overwrite=false 时只处理「缺失、草稿、待复核」的译文；overwrite=true 时全部非源语种都重新翻译。
    /// </summary>
    private async Task<AiRunOutcome> TranslateEntriesAsync(
        IReadOnlyList<TranslationEntry> entries,
        bool overwrite = false)
    {
        var changed = new Dictionary<Guid, TranslationEntry>(); // 已写回并替换进内存的词条（同一词条多个语种时以最后一次为准）

        var outcome = await AiTranslator.TranslateAsync(
            entries,
            SelectedProjectCode,
            TargetCultures,
            CurrentProject?.DefaultCulture ?? LinguaCultures.DefaultSourceCulture,
            ScopeOf,
            _glossaryTerms,
            overwrite,
            saved => DispatchAsync<IReadOnlyList<TranslationEntry>>(() =>
            {
                // 必须回到电路的同步上下文：ReplaceEntriesInPlace 改的是页面状态（内存词条树 + 有序词条缓存）
                var missing = ReplaceEntriesInPlace(saved);
                if (missing.Count == 0)
                {
                    foreach (var entry in saved)
                    {
                        changed[entry.Id] = entry;
                    }
                }

                return missing;
            }));

        // 无论中途是否失败，已落库并替换进内存的词条都要重新校验，页面状态才与数据一致
        if (outcome.NeedsReload)
        {
            await ReloadAndCheckAsync();
        }
        else if (changed.Count > 0)
        {
            RecheckEntries(changed.Values);
        }

        return outcome;
    }

    private async Task PublishCurrentProjectAsync()
    {
        if (IsSharedScope)
        {
            return;
        }

        _isBusy = true;
        try
        {
            var snapshot = await Publisher.PublishProjectAsync(SelectedProjectCode, "管理后台手动发布");

            // 草稿与线上内容完全一致：发布器没有生成新版本（也不再写发布历史），只提示用户
            if (snapshot is null)
            {
                _blockedReport = null;
                var hash = _currentProject?.LastPublishedVersionHash;
                _statusMessage = string.IsNullOrWhiteSpace(hash)
                    ? "草稿与线上内容一致，没有新内容要发布。"
                    : $"草稿与线上内容一致，没有新内容要发布，线上版本指纹仍是 {hash}。若刚修改了译文请确认：译文状态是否达到发布策略（草稿 / 待复核不进发布文件），或「导入与发布」页发布前检查里的键路径冲突提示。";
                return;
            }

            // 发布只会改项目的「最近发布」两个字段，词条与译文都没变：直接用发布结果更新内存里的项目，
            // 不再为刷新一行文字把整棵词条树 + 共享命名空间 + 影响面 + 术语重新拉一遍
            if (_currentProject is { } published && string.Equals(published.Code, SelectedProjectCode, StringComparison.Ordinal))
            {
                published.LastPublishedAt = snapshot.PublishedAt;
                published.LastPublishedVersionHash = snapshot.VersionHash;
            }

            _blockedReport = null;
            _statusMessage = $"发布成功！已生成 App_Data/i18n/{SelectedProjectCode}/*.json（只经 /i18n 分发端点对外，版本指纹: {snapshot.VersionHash}），并已通过 SSE 通知业务端。";
        }
        catch (PublishBlockedException ex)
        {
            // 门禁拦下是失败，必须走错误样式（给 _statusMessage 赋值会主动清掉错误样式，绿条会让人以为发布成功了）
            _blockedReport = ex.Report;
            ShowStatusError($"{ex.Message}。请先处理下列问题，或到「导入与发布」页填写原因后强制发布。");
        }
        finally
        {
            _isBusy = false;
        }
    }
}
