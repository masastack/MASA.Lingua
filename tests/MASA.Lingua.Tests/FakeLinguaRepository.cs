using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Compilation;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Localization;
using MASA.Lingua.Core.Serialization;
using MASA.Lingua.Core.Validation;
using MASA.Lingua.Server.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MASA.Lingua.Tests;

/// <summary>
/// 内存版 <see cref="ILinguaRepository"/>：页面级渲染测试（词条矩阵 / 布局）不再需要 Testcontainers 真库。
/// <para>
/// 只实现页面加载与发布链路真正用到的成员；没实现的成员一律抛 <see cref="NotSupportedException"/> ——
/// 假实现悄悄返回空数据会让测试测不到真实链路，宁可让测试当场失败提醒补实现。
/// 写入语义与 <c>EfCoreLinguaRepository</c> 对齐：命名空间 / Key 忽略大小写是同一词条、命名空间按需创建、
/// 「已审核 / AI 已译」的译文先过校验、违规降级为待复核（<c>acknowledgeIssues</c> 例外）、
/// 源文案改写把其它语种的已审核译文置为待复核、导入一律按已审核入库。
/// 读方法返回克隆（对象图归调用方所有，调用方改动不回写），与仓储接口的契约一致。
/// </para>
/// </summary>
internal sealed class FakeLinguaRepository : ILinguaRepository
{
    private readonly Dictionary<string, Project> _projects = new(LinguaKeys.Comparer);
    private readonly List<TranslationNamespace> _sharedNamespaces = [];
    private readonly List<GlossaryTerm> _globalGlossary = [];
    private readonly List<PublishSnapshot> _snapshots = [];
    private readonly DeterministicTranslationValidator _validator = new();

    // ------------------------------------------------------------------
    // IProjectCatalog
    // ------------------------------------------------------------------

    public Task<IReadOnlyList<Project>> GetAllProjectsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Project>>(_projects.Values.Select(CloneProject).ToList());

    /// <summary>免克隆只读版：直接返回内部对象图，调用方承诺只读（与仓储契约一致）。</summary>
    public Task<IReadOnlyList<Project>> GetAllProjectsReadOnlyAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Project>>(_projects.Values.ToList());

    public Task<IReadOnlyList<ProjectOverview>> GetProjectOverviewsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ProjectOverview>>(_projects.Values.Select(ToOverview).ToList());

    public Task<IReadOnlyList<ProjectImpact>> GetProjectImpactSummariesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ProjectImpact>>(_projects.Values.Select(p => ToImpact(p, _sharedNamespaces)).ToList());

    public Task<ProjectSummary?> GetProjectSummaryAsync(string projectCode, CancellationToken ct = default)
    {
        var project = FindProject(projectCode);
        return Task.FromResult<ProjectSummary?>(
            project is null
                ? null
                : new ProjectSummary(project.Code, project.DefaultCulture, project.SupportedCultures,
                    project.LastPublishedAt, project.LastPublishedVersionHash));
    }

    public Task<ProjectWriteAccess?> GetProjectWriteAccessAsync(string projectCode, CancellationToken ct = default)
    {
        var project = FindProject(projectCode);
        return Task.FromResult<ProjectWriteAccess?>(
            project is null ? null : new ProjectWriteAccess(project.Code, project.DefaultCulture, project.WriteKey));
    }

    public Task<Project?> GetProjectByCodeAsync(string projectCode, CancellationToken ct = default)
    {
        var project = FindProject(projectCode);
        return Task.FromResult(project is null ? null : CloneProject(project));
    }

    public Task<IReadOnlyList<TranslationNamespace>> GetSharedNamespacesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TranslationNamespace>>(_sharedNamespaces.Select(CloneNamespace).ToList());

    public Task<PublishSource?> LoadPublishSourceAsync(string projectCode, CancellationToken ct = default)
    {
        var project = FindProject(projectCode);
        return Task.FromResult<PublishSource?>(
            project is null ? null : new PublishSource(CloneProject(project), CloneShared()));
    }

    public Task UpdateProjectCulturesAsync(
        string projectCode, string defaultCulture, IReadOnlyList<string> cultures, CancellationToken ct = default)
    {
        var project = RequireProject(projectCode);
        var normalized = cultures
            .Select(c => LinguaCultures.Resolve(c))
            .Where(c => project.SupportedCultures.Contains(c, StringComparer.OrdinalIgnoreCase) ||
                        LinguaCultures.IsKnownCulture(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (normalized.Count == 0)
        {
            throw new LinguaValidationException("语种列表不能为空：项目至少要保留一个语种。");
        }

        var resolvedDefault = normalized.FirstOrDefault(c => string.Equals(c, defaultCulture, StringComparison.OrdinalIgnoreCase))
            ?? throw new LinguaValidationException($"默认语种 \"{defaultCulture}\" 不在语种列表内，请先在列表中添加它。");

        project.SupportedCultures = normalized;
        project.DefaultCulture = resolvedDefault;
        return Task.CompletedTask;
    }

    public Task<PublishPolicy> SavePublishPolicyAsync(string projectCode, PublishPolicy policy, CancellationToken ct = default)
    {
        var project = RequireProject(projectCode);
        project.PublishPolicy = policy.Normalized().Clone();
        return Task.FromResult(project.PublishPolicy);
    }

    public async Task<Project> CreateProjectAsync(string projectCode, string? defaultCulture = null, CancellationToken ct = default) =>
        (await CreateProjectIfAbsentAsync(projectCode, defaultCulture, ct)).Project;

    public Task<ProjectCreationResult> CreateProjectIfAbsentAsync(
        string projectCode, string? defaultCulture = null, CancellationToken ct = default)
    {
        projectCode = LinguaProjectCodes.EnsureValid(projectCode);

        // 骨架默认值与 EfCore 实现一致：zh-CN + 三个语种 + 继承 common + 随创建生成写密钥
        var project = new Project { Code = projectCode, WriteKey = WriteKeys.Generate() };
        var requestedDefault = string.IsNullOrWhiteSpace(defaultCulture)
            ? null
            : LinguaCultures.Resolve(defaultCulture, project.SupportedCultures);

        if (_projects.TryGetValue(projectCode, out var existing))
        {
            EnsureRequestedDefaultMatches(existing, requestedDefault);
            return Task.FromResult(new ProjectCreationResult(CloneProject(existing), Created: false));
        }

        if (requestedDefault is not null)
        {
            project.DefaultCulture = requestedDefault;
            project.SupportedCultures =
            [
                requestedDefault,
                .. project.SupportedCultures.Where(c => !string.Equals(c, requestedDefault, StringComparison.OrdinalIgnoreCase))
            ];
        }

        _projects[projectCode] = project;
        return Task.FromResult(new ProjectCreationResult(CloneProject(project), Created: true));
    }

    public Task<string?> RegenerateWriteKeyAsync(Guid projectId, CancellationToken ct = default)
    {
        var project = _projects.Values.FirstOrDefault(p => p.Id == projectId);
        if (project is null)
        {
            return Task.FromResult<string?>(null);
        }

        project.WriteKey = WriteKeys.Generate();
        return Task.FromResult<string?>(project.WriteKey);
    }

    public Task<bool> DeleteProjectAsync(string projectCode, CancellationToken ct = default)
    {
        var project = FindProject(projectCode);
        if (project is null)
        {
            return Task.FromResult(false);
        }

        _projects.Remove(project.Code);
        _snapshots.RemoveAll(s => s.ProjectId == project.Id);
        return Task.FromResult(true);
    }

    // ------------------------------------------------------------------
    // IEntryCatalog
    // ------------------------------------------------------------------

    public Task<TranslationEntry> UpsertEntryAsync(
        string projectCode,
        string namespaceCode,
        string key,
        string sourceText,
        string? context,
        int? maxLength,
        IDictionary<string, string>? translations = null,
        bool isAutoReported = false,
        TranslationStatus? status = null,
        bool acknowledgeIssues = false,
        CancellationToken ct = default)
    {
        // 超深 key 会在发布期让嵌套 JSON 构建的递归爆栈：与真实实现一样在写入入口拦住
        JsonBundleConverter.EnsureKeySegments(namespaceCode, key);

        string sourceCulture;
        TranslationNamespace ns;
        Guid? scopeProjectId = null;
        if (string.Equals(projectCode, WorkspaceScope.Shared, StringComparison.OrdinalIgnoreCase))
        {
            ns = FindOrCreateSharedNamespace(namespaceCode);
            sourceCulture = LinguaCultures.DefaultSourceCulture;
        }
        else
        {
            var project = RequireProject(projectCode);
            sourceCulture = project.DefaultCulture;
            scopeProjectId = project.Id;
            ns = FindOrCreateProjectNamespace(project, namespaceCode);
        }

        var entry = ns.Entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
        var sourceChange = SourceChange.None;
        if (entry is null)
        {
            entry = new TranslationEntry
            {
                NamespaceId = ns.Id,
                Namespace = ns,
                Key = key,
                SourceText = sourceText,
                Context = context,
                MaxLength = maxLength,
                IsAutoReported = isAutoReported
            };
            ns.Entries.Add(entry);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(sourceText))
            {
                sourceChange = ClassifySourceChange(entry.SourceText, sourceText);
                entry.SourceText = sourceText;
            }
            if (context is not null)
            {
                entry.Context = context;
            }
            if (maxLength.HasValue)
            {
                entry.MaxLength = maxLength;
            }
        }

        ApplyTranslations(entry, sourceCulture, sourceChange, translations, status, acknowledgeIssues, scopeProjectId);
        return Task.FromResult(CloneEntry(entry, ns));
    }

    public Task<JsonImportResult> ImportJsonBundleAsync(
        string projectCode,
        string culture,
        ReadOnlyMemory<byte> utf8Json,
        string defaultNamespace = "",
        string? defaultCulture = null,
        CancellationToken ct = default)
    {
        var parsedItems = JsonBundleConverter.ParseExistingJson(utf8Json.Span, defaultNamespace);
        var project = RequireProject(projectCode);

        // 与真实实现一致：改默认语种只有项目还没有任何词条时才允许
        var defaultCultureChanged = false;
        if (!string.IsNullOrWhiteSpace(defaultCulture))
        {
            var requestedDefault = LinguaCultures.Resolve(defaultCulture, project.SupportedCultures);
            if (!string.Equals(project.DefaultCulture, requestedDefault, StringComparison.OrdinalIgnoreCase))
            {
                if (project.Namespaces.Any(n => n.Entries.Count > 0))
                {
                    throw DefaultCultureConflictException.ForPopulatedProject(
                        project.Code, project.DefaultCulture, requestedDefault);
                }

                if (!project.SupportedCultures.Contains(requestedDefault, StringComparer.OrdinalIgnoreCase))
                {
                    project.SupportedCultures.Add(requestedDefault);
                }

                project.DefaultCulture = requestedDefault;
                defaultCultureChanged = true;
            }
        }

        culture = LinguaCultures.Resolve(culture, project.SupportedCultures);
        if (!project.SupportedCultures.Contains(culture, StringComparer.OrdinalIgnoreCase))
        {
            project.SupportedCultures.Add(culture);
        }

        var glossary = EffectiveGlossary(project.Id);
        var isDefaultCulture = string.Equals(project.DefaultCulture, culture, StringComparison.OrdinalIgnoreCase);
        var addedEntries = 0;
        var updatedTranslations = 0;
        var flaggedIssues = 0;
        var sourceFilled = 0;
        var affectedNamespaces = new HashSet<string>(LinguaKeys.Comparer);

        foreach (var (nsCode, key, val) in parsedItems)
        {
            var ns = FindOrCreateProjectNamespace(project, nsCode);
            affectedNamespaces.Add(ns.Code);

            var entry = ns.Entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                entry = new TranslationEntry
                {
                    NamespaceId = ns.Id,
                    Namespace = ns,
                    Key = key,
                    // 只导入非默认语种时源文案未知：留空，而不是把 key 当成源文案
                    SourceText = isDefaultCulture ? val : string.Empty
                };
                ns.Entries.Add(entry);
                addedEntries++;
            }
            else if (isDefaultCulture && !string.IsNullOrWhiteSpace(val))
            {
                if (string.IsNullOrWhiteSpace(entry.SourceText))
                {
                    sourceFilled++;
                }

                entry.SourceText = val;
            }

            var currentHash = SourceTextHasher.Compute(entry.SourceText);
            var existingValue = entry.Translations.FirstOrDefault(
                t => string.Equals(t.Culture, culture, StringComparison.OrdinalIgnoreCase));
            if (existingValue is null)
            {
                entry.Translations.Add(new TranslationValue
                {
                    EntryId = entry.Id,
                    Culture = culture,
                    Text = val,
                    // 导入一律按「已审核」入库，问题只做统计提示，发布门禁把关
                    Status = TranslationStatus.Approved,
                    SourceTextHash = currentHash
                });
            }
            else
            {
                updatedTranslations++;
                existingValue.Text = val;
                existingValue.SourceTextHash = currentHash;
            }

            // 源文案改写：其它语种基于旧文案的已审核 / AI 译文置为待复核（与真实实现同口径）
            if (isDefaultCulture && entry.Translations.Count > 0 && !string.IsNullOrWhiteSpace(entry.SourceText))
            {
                flaggedIssues += MarkStaleTranslations(entry, project.DefaultCulture, currentHash, [culture]);
            }

            // 非默认语种导入且源文案已知：违规只计数，不降级
            if (!isDefaultCulture && !string.IsNullOrWhiteSpace(entry.SourceText) &&
                _validator.ValidateEntry(entry, culture, val, glossary).Any(i => i.IsBlocking))
            {
                flaggedIssues++;
            }
        }

        var result = new JsonImportResult(
            project.Code,
            culture,
            parsedItems.Count,
            addedEntries,
            updatedTranslations,
            affectedNamespaces.ToList(),
            flaggedIssues)
        {
            SourceFilled = sourceFilled,
            SourceUnknownEntries = parsedItems.Count > 0 && !isDefaultCulture ? addedEntries : 0,
            DefaultCulture = project.DefaultCulture,
            DefaultCultureChanged = defaultCultureChanged
        };
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<TranslationEntry>> UpsertTranslationsBatchAsync(
        string projectCode,
        IReadOnlyList<TranslationUpsertBatchItem> items,
        CancellationToken ct = default)
    {
        var saved = new List<TranslationEntry>();
        foreach (var item in items)
        {
            saved.Add(UpsertEntryAsync(
                projectCode,
                item.NamespaceCode,
                item.Key,
                item.SourceText,
                item.Context,
                item.MaxLength,
                item.Translations.ToDictionary(kv => kv.Key, kv => kv.Value),
                status: item.Status,
                acknowledgeIssues: item.AcknowledgeIssues,
                ct: ct).GetAwaiter().GetResult());
        }

        return Task.FromResult<IReadOnlyList<TranslationEntry>>(saved);
    }

    public Task<bool> DeleteEntryAsync(
        string projectCode, string namespaceCode, string key, CancellationToken ct = default)
    {
        TranslationNamespace? ns;
        if (string.Equals(projectCode, WorkspaceScope.Shared, StringComparison.OrdinalIgnoreCase))
        {
            ns = _sharedNamespaces.FirstOrDefault(n => string.Equals(n.Code, namespaceCode, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            var project = FindProject(projectCode);
            ns = project?.Namespaces.FirstOrDefault(n => string.Equals(n.Code, namespaceCode, StringComparison.OrdinalIgnoreCase));
        }

        var entry = ns?.Entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
        if (ns is null || entry is null)
        {
            return Task.FromResult(false);
        }

        ns.Entries.Remove(entry);
        if (ns.Entries.Count == 0)
        {
            // 词条删空后移除空壳命名空间，与真实实现一致
            if (ns.IsShared)
            {
                _sharedNamespaces.Remove(ns);
            }
            else
            {
                _projects.Values.FirstOrDefault(p => p.Id == ns.ProjectId)?.Namespaces.Remove(ns);
            }
        }

        return Task.FromResult(true);
    }

    public Task<int> RecordMissingKeysAsync(MissingKeyBatchReport report, CancellationToken ct = default) =>
        throw new NotSupportedException("FakeLinguaRepository 未实现缺词上报；需要时请按 EfCoreLinguaRepository 的语义补齐。");

    public Task<IReadOnlyList<TranslationLayer>> BuildTranslationLayersAsync(
        string projectCode,
        string targetCulture,
        PublishContentMode? contentMode = null,
        CancellationToken ct = default)
    {
        var project = RequireProject(projectCode);
        var layers = TranslationLayerBuilder.Build(project, _sharedNamespaces, targetCulture, contentMode);
        return Task.FromResult<IReadOnlyList<TranslationLayer>>(layers);
    }

    // ------------------------------------------------------------------
    // IGlossaryCatalog
    // ------------------------------------------------------------------

    public Task<GlossaryTerm> SaveGlossaryTermAsync(GlossaryTerm term, CancellationToken ct = default) =>
        throw new NotSupportedException("FakeLinguaRepository 未实现术语保存；需要时请按 EfCoreLinguaRepository 的语义补齐。");

    public Task DeleteGlossaryTermAsync(Guid termId, CancellationToken ct = default) =>
        throw new NotSupportedException("FakeLinguaRepository 未实现术语删除；需要时请按 EfCoreLinguaRepository 的语义补齐。");

    public Task<IReadOnlyList<GlossaryTerm>> GetGlossaryTermsAsync(Guid? projectId = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GlossaryTerm>>(EffectiveGlossary(projectId));

    public Task<IReadOnlyList<GlossaryTerm>?> GetEffectiveGlossaryByProjectCodeAsync(string projectCode, CancellationToken ct = default)
    {
        var project = FindProject(projectCode);
        return Task.FromResult<IReadOnlyList<GlossaryTerm>?>(
            project is null ? null : EffectiveGlossary(project.Id));
    }

    public Task<IReadOnlyList<GlossaryTerm>> GetGlossaryTermsByScopeAsync(Guid? projectId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GlossaryTerm>>(
            projectId is null ? _globalGlossary : ProjectTerms(projectId.Value).ToList());

    // ------------------------------------------------------------------
    // IPublishArchive
    // ------------------------------------------------------------------

    public Task RecordPublishSnapshotAsync(PublishSnapshot snapshot, CancellationToken ct = default)
    {
        // 发布器记录后会把自己的实例 Content 置空，必须存克隆，否则快照内容就丢了
        _snapshots.Add(CloneSnapshot(snapshot));
        return Task.CompletedTask;
    }

    public Task<PublishSnapshotPage> GetPublishSnapshotPageAsync(
        string projectCode, int skip = 0, int take = 20, CancellationToken ct = default)
    {
        var items = SnapshotsOf(projectCode);
        var page = items.Skip(skip).Take(take).Select(CloneSnapshot).ToList();
        return Task.FromResult(new PublishSnapshotPage(page, items.Count));
    }

    public Task<IReadOnlyList<PublishSnapshot>> GetPublishSnapshotsAsync(
        string projectCode, int take = 30, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PublishSnapshot>>(SnapshotsOf(projectCode).Take(take).Select(CloneSnapshot).ToList());

    public Task<PublishSnapshot?> GetPublishSnapshotAsync(
        string projectCode, Guid snapshotId, CancellationToken ct = default) =>
        Task.FromResult(SnapshotsOf(projectCode).FirstOrDefault(s => s.Id == snapshotId) is { } snapshot
            ? CloneSnapshot(snapshot)
            : null);

    public Task<PublishSnapshot?> GetLatestPublishSnapshotWithContentAsync(string projectCode, CancellationToken ct = default) =>
        Task.FromResult(SnapshotsOf(projectCode).FirstOrDefault(s => s.Content is { Length: > 0 }) is { } snapshot
            ? CloneSnapshot(snapshot)
            : null);

    // ------------------------------------------------------------------
    // 内部实现
    // ------------------------------------------------------------------

    private Project? FindProject(string projectCode) =>
        _projects.TryGetValue(projectCode, out var project) ? project : null;

    private Project RequireProject(string projectCode) =>
        FindProject(projectCode) ?? throw new InvalidOperationException($"Project '{projectCode}' does not exist.");

    private TranslationNamespace FindOrCreateSharedNamespace(string namespaceCode)
    {
        var ns = _sharedNamespaces.FirstOrDefault(n => string.Equals(n.Code, namespaceCode, StringComparison.OrdinalIgnoreCase));
        if (ns is null)
        {
            ns = new TranslationNamespace { Code = namespaceCode, IsShared = true };
            _sharedNamespaces.Add(ns);
        }

        return ns;
    }

    private static TranslationNamespace FindOrCreateProjectNamespace(Project project, string namespaceCode)
    {
        var ns = project.Namespaces.FirstOrDefault(n => string.Equals(n.Code, namespaceCode, StringComparison.OrdinalIgnoreCase));
        if (ns is null)
        {
            ns = new TranslationNamespace { ProjectId = project.Id, Code = namespaceCode, IsShared = false };
            project.Namespaces.Add(ns);
        }

        return ns;
    }

    private IReadOnlyList<PublishSnapshot> SnapshotsOf(string projectCode)
    {
        var project = FindProject(projectCode);
        return project is null
            ? []
            : _snapshots.Where(s => s.ProjectId == project.Id)
                .OrderByDescending(s => s.PublishedAt).ThenByDescending(s => s.Id)
                .ToList();
    }

    private List<GlossaryTerm> EffectiveGlossary(Guid? projectId)
    {
        // 同名（SourceTerm）时项目术语完整覆盖全局术语
        var merged = new Dictionary<string, GlossaryTerm>(StringComparer.OrdinalIgnoreCase);
        foreach (var term in _globalGlossary)
        {
            merged[term.SourceTerm] = term;
        }

        if (projectId is not null)
        {
            foreach (var term in ProjectTerms(projectId.Value))
            {
                merged[term.SourceTerm] = term;
            }
        }

        return merged.Values.ToList();
    }

    private IEnumerable<GlossaryTerm> ProjectTerms(Guid projectId) =>
        _projects.Values.FirstOrDefault(p => p.Id == projectId)?.GlossaryTerms ?? [];

    private static void EnsureRequestedDefaultMatches(Project existing, string? requestedDefault)
    {
        if (requestedDefault is not null &&
            !string.Equals(existing.DefaultCulture, requestedDefault, StringComparison.OrdinalIgnoreCase))
        {
            throw DefaultCultureConflictException.ForExistingProject(existing.Code, existing.DefaultCulture, requestedDefault);
        }
    }

    private static ProjectOverview ToOverview(Project project) => new(
        project.Code,
        project.DefaultCulture,
        project.SupportedCultures,
        project.PublishPolicy,
        project.LastPublishedAt,
        project.LastPublishedVersionHash,
        project.Namespaces.Any(n => n.Entries.Count > 0));

    private static ProjectImpact ToImpact(Project project, IReadOnlyList<TranslationNamespace> shared)
    {
        static IReadOnlySet<string> Keys(TranslationNamespace ns) =>
            new HashSet<string>(ns.Entries.Select(e => e.Key), LinguaKeys.Comparer);

        var inherited = shared
            .Where(s => project.SharedNamespaceCodes.Contains(s.Code, LinguaKeys.Comparer))
            .Select(s => new ImpactNamespace(s.Code, true, Keys(s)));
        var own = project.Namespaces.Select(n => new ImpactNamespace(n.Code, false, Keys(n)));
        return new ProjectImpact(project.Code, project.SharedNamespaceCodes, inherited.Concat(own).ToList());
    }

    /// <summary>
    /// 译文写入与状态降级，语义对齐 <c>EfCoreLinguaRepository.ApplyTranslationsAsync</c>：
    /// 「已审核 / AI 已译」且非源语种的译文先过校验，有阻断级问题时降级为待复核并记录原因；
    /// <paramref name="acknowledgeIssues"/> 表示人工已确认，不再降级。
    /// </summary>
    private void ApplyTranslations(
        TranslationEntry entry,
        string sourceCulture,
        SourceChange sourceChange,
        IEnumerable<KeyValuePair<string, string>>? translations,
        TranslationStatus? status,
        bool acknowledgeIssues,
        Guid? scopeProjectId)
    {
        var currentHash = SourceTextHasher.Compute(entry.SourceText);
        var providedCultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<GlossaryTerm>? glossary = null;

        if (translations is not null)
        {
            var sourceKnown = !string.IsNullOrWhiteSpace(entry.SourceText);
            foreach (var (culture, text) in translations)
            {
                providedCultures.Add(culture);
                var existingValue = entry.Translations.FirstOrDefault(
                    t => string.Equals(t.Culture, culture, StringComparison.OrdinalIgnoreCase));

                var intended = status ?? TranslationStatus.Approved;
                string? reviewComment = null;
                if (!acknowledgeIssues &&
                    intended is TranslationStatus.Approved or TranslationStatus.AiTranslated &&
                    sourceKnown &&
                    !string.IsNullOrWhiteSpace(text) &&
                    !string.Equals(culture, sourceCulture, StringComparison.OrdinalIgnoreCase))
                {
                    glossary ??= EffectiveGlossary(scopeProjectId);
                    var blocking = _validator.ValidateEntry(entry, culture, text, glossary).Where(i => i.IsBlocking).ToList();
                    if (blocking.Count > 0)
                    {
                        intended = TranslationStatus.NeedsReview;
                        var summary = string.Join("；", blocking.Select(i => i.Message));
                        reviewComment = summary.Length > 500 ? summary[..500] : summary;
                    }
                }

                if (existingValue is null)
                {
                    entry.Translations.Add(new TranslationValue
                    {
                        EntryId = entry.Id,
                        Culture = culture,
                        Text = text,
                        Status = intended,
                        ReviewComment = reviewComment,
                        SourceTextHash = currentHash
                    });
                }
                else
                {
                    existingValue.Text = text;
                    if (status.HasValue || (intended == TranslationStatus.NeedsReview && reviewComment is not null))
                    {
                        existingValue.Status = intended;
                    }
                    existingValue.SourceTextHash = currentHash;
                    existingValue.ReviewComment = reviewComment;
                }
            }
        }

        switch (sourceChange)
        {
            case SourceChange.Changed:
                MarkStaleTranslations(entry, sourceCulture, currentHash, providedCultures);
                break;
            case SourceChange.Filled:
                // 源文案从未知变已知：其它语种译文只对齐基线，状态与备注不动
                RebaselineTranslations(entry, sourceCulture, currentHash, providedCultures);
                break;
        }
    }

    private int MarkStaleTranslations(
        TranslationEntry entry, string sourceCulture, string currentHash, HashSet<string>? skipCultures = null)
    {
        var marked = 0;
        foreach (var tr in entry.Translations)
        {
            if (string.Equals(tr.Culture, sourceCulture, StringComparison.OrdinalIgnoreCase) ||
                (skipCultures?.Contains(tr.Culture) ?? false) ||
                tr.SourceTextHash == currentHash ||
                tr.Status is not (TranslationStatus.Approved or TranslationStatus.AiTranslated))
            {
                continue;
            }

            tr.Status = TranslationStatus.NeedsReview;
            tr.ReviewComment = StaleSourceComment;
            marked++;
        }

        return marked;
    }

    private static void RebaselineTranslations(
        TranslationEntry entry, string sourceCulture, string currentHash, HashSet<string>? skipCultures = null)
    {
        foreach (var tr in entry.Translations)
        {
            if (string.Equals(tr.Culture, sourceCulture, StringComparison.OrdinalIgnoreCase) ||
                (skipCultures?.Contains(tr.Culture) ?? false) ||
                tr.SourceTextHash == currentHash)
            {
                continue;
            }

            tr.SourceTextHash = currentHash;
        }
    }

    private static SourceChange ClassifySourceChange(string? previous, string? next)
    {
        if (string.Equals(previous, next, StringComparison.Ordinal))
        {
            return SourceChange.None;
        }

        if (string.IsNullOrWhiteSpace(previous))
        {
            return string.IsNullOrWhiteSpace(next) ? SourceChange.None : SourceChange.Filled;
        }

        return SourceChange.Changed;
    }

    private const string StaleSourceComment = "源文案已修改，译文基于旧文案，请重新确认。";

    private enum SourceChange
    {
        None,
        Changed,
        Filled
    }

    // ------------------------------------------------------------------
    // 克隆：读方法返回的对象图归调用方所有
    // ------------------------------------------------------------------

    private List<TranslationNamespace> CloneShared() => _sharedNamespaces.Select(CloneNamespace).ToList();

    private static Project CloneProject(Project project)
    {
        var clone = new Project
        {
            Id = project.Id,
            Code = project.Code,
            WriteKey = project.WriteKey,
            DefaultCulture = project.DefaultCulture,
            SupportedCultures = [.. project.SupportedCultures],
            SharedNamespaceCodes = [.. project.SharedNamespaceCodes],
            LastPublishedAt = project.LastPublishedAt,
            LastPublishedVersionHash = project.LastPublishedVersionHash,
            PublishPolicy = project.PublishPolicy.Clone()
        };
        clone.Namespaces.AddRange(project.Namespaces.Select(CloneNamespace));
        return clone;
    }

    private static TranslationNamespace CloneNamespace(TranslationNamespace ns)
    {
        var clone = new TranslationNamespace
        {
            Id = ns.Id,
            ProjectId = ns.ProjectId,
            Code = ns.Code,
            IsShared = ns.IsShared
        };
        clone.Entries.AddRange(ns.Entries.Select(e => CloneEntry(e, clone)));
        return clone;
    }

    private static TranslationEntry CloneEntry(TranslationEntry entry, TranslationNamespace ns)
    {
        var clone = new TranslationEntry
        {
            Id = entry.Id,
            NamespaceId = ns.Id,
            Namespace = ns,
            Key = entry.Key,
            SourceText = entry.SourceText,
            Context = entry.Context,
            MaxLength = entry.MaxLength,
            IsAutoReported = entry.IsAutoReported,
            UpdatedAt = entry.UpdatedAt
        };
        clone.Translations.AddRange(entry.Translations.Select(v => new TranslationValue
        {
            Id = v.Id,
            EntryId = clone.Id,
            Culture = v.Culture,
            Text = v.Text,
            Status = v.Status,
            ReviewComment = v.ReviewComment,
            SourceTextHash = v.SourceTextHash,
            UpdatedAt = v.UpdatedAt
        }));
        return clone;
    }

    private static PublishSnapshot CloneSnapshot(PublishSnapshot snapshot) => new()
    {
        Id = snapshot.Id,
        ProjectId = snapshot.ProjectId,
        VersionHash = snapshot.VersionHash,
        ReleaseNote = snapshot.ReleaseNote,
        PublishedAt = snapshot.PublishedAt,
        EntryCount = snapshot.EntryCount,
        PublishedCultures = [.. snapshot.PublishedCultures],
        Kind = snapshot.Kind,
        RollbackOfSnapshotId = snapshot.RollbackOfSnapshotId,
        Forced = snapshot.Forced,
        ForceReason = snapshot.ForceReason,
        GateSummary = snapshot.GateSummary,
        Content = snapshot.Content is { Length: > 0 } content ? [.. content] : null,
        ContentSize = snapshot.ContentSize
    };
}

internal static class FakeLinguaRepositoryExtensions
{
    /// <summary>
    /// 把内存仓储同时注册为门面与四个主体接口（解析到同一实例，等价于 EfCore 存储的注册方式；
    /// DI 不认接口继承，少注册一个主体接口会让 StaticBundlePublisher / EntryAiTranslator 解析失败）。
    /// </summary>
    public static IServiceCollection AddFakeLinguaRepository(this IServiceCollection services, FakeLinguaRepository repository)
    {
        services.AddSingleton<ILinguaRepository>(repository);
        services.AddSingleton<IProjectCatalog>(repository);
        services.AddSingleton<IEntryCatalog>(repository);
        services.AddSingleton<IGlossaryCatalog>(repository);
        services.AddSingleton<IPublishArchive>(repository);
        return services;
    }
}
