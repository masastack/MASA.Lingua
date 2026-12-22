using MASA.Lingua.Core.Domain;

namespace MASA.Lingua.Core.Abstractions;

/// <summary>
/// 批量写入的单条请求，字段与 <see cref="IEntryCatalog.UpsertEntryAsync"/> 的参数一一对应。
/// <paramref name="Translations"/> 通常只含一个目标语种（AI 批量补全按语种分批调用）。
/// <para>
/// 批量写回**不修改**词条上下文：<paramref name="ContextUsed"/> 只声明「本次译文是基于哪个上下文生成的」，
/// 仓储据此与词条当前上下文比对——不一致说明翻译期间上下文被改过，本次译文只能进「待复核」。
/// </para>
/// </summary>
public sealed record TranslationUpsertBatchItem(
    string NamespaceCode,
    string Key,
    string SourceText,
    int? MaxLength,
    IReadOnlyDictionary<string, string> Translations,
    TranslationStatus? Status,
    string? ContextUsed = null,
    bool AcknowledgeIssues = false);

/// <summary>词条查询的轻量投影：只带展示与判断需要的信息，不带实体导航。</summary>
public sealed record EntryQueryResult(
    string Namespace,
    string Key,
    string SourceText,
    string? Context,
    int? MaxLength,
    IReadOnlyList<EntryTranslationResult> Translations);

/// <summary>词条查询结果里的一条译文。</summary>
public sealed record EntryTranslationResult(
    string Culture,
    string Text,
    TranslationStatus Status,
    string? ReviewComment);

/// <summary>
/// 词条「最大长度」的一次写入意图：<see cref="Keep"/> = 不改；<see cref="Clear"/> = 清成不限；
/// <see cref="Set"/> = 设为指定长度（必须为正整数）。
/// <para>
/// 不能直接用 <c>int?</c>：它的 <c>null</c> 已用来表示「不改」，无法区分「清掉已有上限」。
/// </para>
/// </summary>
public readonly record struct EntryMaxLengthUpdate
{
    private EntryMaxLengthUpdate(bool isSpecified, int? value)
    {
        IsSpecified = isSpecified;
        Value = value;
    }

    public static EntryMaxLengthUpdate Keep => default;

    public static EntryMaxLengthUpdate Clear { get; } = new(true, null);

    public static EntryMaxLengthUpdate Set(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
        return new(true, value);
    }

    /// <summary>是否要改：false 表示保持原值（此时 <see cref="Value"/> 恒为 null）。</summary>
    public bool IsSpecified { get; }

    /// <summary>要写入的上限；<see cref="Clear"/> 时为 null。</summary>
    public int? Value { get; }
}

/// <summary>
/// 词条主体：词条写入（手工编辑 / JSON 导入 / 缺失词条上报）与「发布用译文图层」的构建。
/// <para>
/// 切分理由：写入方（管理页、导入、上报端点）只需要改变词条与译文，不该看到发布快照与项目配置；
/// 图层构建是同一主体的读取视图（把共享/项目、回退/目标四类译文合成一条链），与词条强相关，故同置一处。
/// 写入遵循统一校验：要以「已审核 / AI 已译」入库的译文先过占位符 / 长度 / HTML / 术语校验，
/// 违规时降级为待复核并写明原因（<c>acknowledgeIssues = true</c> 表示人工已确认）。
/// </para>
/// <para>
/// 词条身份是 (命名空间编码, Key)，两段都<b>忽略大小写</b>（<see cref="LinguaKeys"/>）：按不同大小写写入（新增 / 更新 / 删除 / 导入 / 缺词上报）
/// 命中的是同一个词条，库里保留首次创建时的写法。实现必须保证这一点——存储层的唯一性与本接口各方法的查找口径一致。
/// </para>
/// </summary>
public interface IEntryCatalog
{
    Task<TranslationEntry> UpsertEntryAsync(
        string projectCode,
        string namespaceCode,
        string key,
        string sourceText,
        string? context,
        EntryMaxLengthUpdate maxLength,
        IDictionary<string, string>? translations = null,
        bool isAutoReported = false,
        TranslationStatus? status = null,
        bool acknowledgeIssues = false,
        CancellationToken ct = default);

    /// <summary>
    /// 导入一份语种 JSON（按「已审核」入库）。<b>导入顺序不影响结果</b>：先导入非默认语种时词条源文案为空（源未知），
    /// 之后导入默认语种补齐源文案，已导入的其它语种译文只对齐源文案基线、状态不变，不会被标成「待复核」
    /// （见 <see cref="JsonImportResult.SourceFilled"/>）；只有已知源文案被改写才会触发待复核。
    /// </summary>
    /// <param name="defaultCulture">
    /// 导入的同时指定项目的默认语种（词条源文案的语种），null 或空白 = 不指定。与项目现有默认语种相同时无操作；
    /// 不同则仅当项目还没有任何词条时才会改（并按新默认语种判定本次是不是源语种导入），已有词条时抛
    /// <see cref="MASA.Lingua.Core.Localization.DefaultCultureConflictException"/>，且不写入任何数据。
    /// </param>
    Task<JsonImportResult> ImportJsonBundleAsync(
        string projectCode,
        string culture,
        ReadOnlyMemory<byte> utf8Json,
        string defaultNamespace = "",
        string? defaultCulture = null,
        CancellationToken ct = default);

    /// <summary>
    /// 一次批量写入多条译文（与 <see cref="UpsertEntryAsync"/> 单条语义逐项相同）：
    /// 同一个 DbContext、同一个事务，词条或命名空间不存在时按需创建，
    /// 每条译文过同样的写入校验（违规降级为待复核并写明原因）。
    /// 供 AI 批量补全等一次写多条译文的调用方使用，避免逐条各开一个事务。
    /// </summary>
    Task<IReadOnlyList<TranslationEntry>> UpsertTranslationsBatchAsync(
        string projectCode,
        IReadOnlyList<TranslationUpsertBatchItem> items,
        CancellationToken ct = default);

    /// <summary>
    /// 删除一条词条，连同其全部语种的译文；命名空间因此变空时一并移除空壳。
    /// <paramref name="projectCode"/> 传 <c>__shared__</c> 表示操作共享命名空间里的词条。
    /// 返回是否真的删除了词条（命名空间或 Key 不存在时返回 <c>false</c>，调用方可据此提示）。
    /// </summary>
    Task<bool> DeleteEntryAsync(
        string projectCode,
        string namespaceCode,
        string key,
        CancellationToken ct = default);

    /// <summary>
    /// 缺词上报：为客户端报上来的缺失 (命名空间, Key) 创建草稿词条，返回新建条数。
    /// 已存在的词条不重复创建；与项目现有词条会产生「键路径冲突」的上报（例如已有命名空间 Confirm 时又上报根裸 key Confirm）
    /// 会被忽略 —— 自动上报不能凭空制造一个发布门禁必然拦截、嵌套 JSON 里必然丢内容的词条。
    /// </summary>
    Task<int> RecordMissingKeysAsync(MissingKeyBatchReport report, CancellationToken ct = default);

    /// <summary>
    /// 预检：把 (命名空间, Key) 加入项目（<paramref name="projectCode"/> 传 <c>__shared__</c> 表示共享命名空间池）后，
    /// 会与已有词条产生哪些键路径冲突。返回人话描述，空列表表示没有冲突；该 (命名空间, Key) 已存在时不算冲突。
    /// 供「新增词条」入口在落库前提示，不改任何数据。
    /// </summary>
    Task<IReadOnlyList<string>> FindKeyPathConflictsAsync(
        string projectCode,
        string namespaceCode,
        string key,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// 轻量查询词条（带各语种译文）：过滤条件为空表示不限，<paramref name="keyword"/> 命中 Key、源文案、上下文或任一译文（忽略大小写）。
    /// 过滤在数据库里完成，最多取 <paramref name="limit"/> 条（按 Key 截取），返回前按 (命名空间, Key) 排序——
    /// 调用方拿到满额结果时应提示「结果可能被截断，请用命名空间或关键字收窄」。
    /// <para>
    /// 供 MCP 工具与只读脚本使用：只取命中的词条及其译文，
    /// 不像 <see cref="IProjectCatalog.GetProjectByCodeAsync"/> 那样把整棵词条树拉进内存。
    /// <paramref name="projectCode"/> 传 <c>__shared__</c> 表示共享命名空间池。
    /// </para>
    /// </summary>
    Task<IReadOnlyList<EntryQueryResult>> QueryEntriesAsync(
        string projectCode,
        string? namespaceCode = null,
        string? key = null,
        string? keyword = null,
        int limit = 200,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<EntryQueryResult>>([]);
}
