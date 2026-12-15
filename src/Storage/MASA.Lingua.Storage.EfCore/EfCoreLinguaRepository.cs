using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Compilation;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Localization;
using MASA.Lingua.Core.Publishing;
using MASA.Lingua.Core.Serialization;
using MASA.Lingua.Core.Validation;
using Microsoft.EntityFrameworkCore;

namespace MASA.Lingua.Storage.EfCore;

public sealed class EfCoreLinguaRepository(IDbContextFactory<LinguaDbContext> dbFactory) : ILinguaRepository
{
    // ------------------------------------------------------------------
    // 读缓存：项目概览 / 影响面 / 共享命名空间 / 全量项目 这些「元数据为主」的读路径
    // 在高延迟数据库链路（内网/VPN）下每个往返都要 20-50ms，重复读取（页面切换、多页共用）集中在这里缓存。
    // 仓储是单例：任何写路径在「提交成功之后」递增版本号让缓存立即失效；TTL 兜底多实例部署时其他副本的写入。
    //
    // 正确性约束（别破坏）：
    // 1. 读路径必须在「发起查询之前」捕获版本号并用它给结果打标：若在查询结束后才取版本号，
    //    一个在写之前开始、写之后结束的读请求会把旧数据盖上新版本号，陈旧数据最多留存一个 TTL。
    // 2. 失效必须发生在事务提交之后：事务内的 SaveChanges 对其他连接还不可见，
    //    此时失效会让并发读把旧数据以新版本号缓存起来（同上）。
    // 3. 缓存里的对象图是共享的只读快照：对外返回的一律是克隆（见 Clone* 方法），
    //    调用方（页面就地更新等）可以随意改返回值，不会污染缓存，也不会与其他电路互相踩踏。
    // 4. 多副本部署时，别的副本写入对本副本最多 <see cref="CacheTtl"/> 后才可见（管理后台读到的是最终一致的元数据），
    //    发布与导出不走这些缓存（见 LoadPublishSourceAsync），不受影响。
    // ------------------------------------------------------------------

    private sealed record DataCache<T>(int Version, DateTimeOffset At, IReadOnlyList<T> Data);

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    private int _dataVersion;
    private DataCache<ProjectOverview>? _overviewCache;
    private DataCache<ProjectImpact>? _impactCache;
    private DataCache<TranslationNamespace>? _sharedNamespaceCache;
    private DataCache<Project>? _allProjectsCache;

    /// <summary>任何写路径（词条/译文/项目配置/发布记录/术语）在提交成功后都要调用：让全部读缓存失效。</summary>
    private void InvalidateDataCache() => Interlocked.Increment(ref _dataVersion);

    /// <summary>读路径发起查询之前调用：返回此刻的数据版本，查询结果用它打标。</summary>
    private int CaptureDataVersion() => Volatile.Read(ref _dataVersion);

    private DataCache<T>? Fresh<T>(DataCache<T>? cache)
    {
        if (cache is null || cache.Version != Volatile.Read(ref _dataVersion) || DateTimeOffset.UtcNow - cache.At > CacheTtl)
        {
            return null;
        }

        return cache;
    }

    /// <summary>共享命名空间的浅克隆：新命名空间壳 + 新 Entries 列表（词条实例只读共享），调用方改列表不会碰缓存。</summary>
    private static List<TranslationNamespace> CloneNamespaces(IEnumerable<TranslationNamespace> source) =>
        source.Select(CloneNamespace).ToList();

    private static TranslationNamespace CloneNamespace(TranslationNamespace n) => new()
    {
        Id = n.Id,
        ProjectId = n.ProjectId,
        Code = n.Code,
        IsShared = n.IsShared,
        Entries = [.. n.Entries]
    };

    private static List<Project> CloneProjects(IEnumerable<Project> source) =>
        source.Select(p => new Project
        {
            Id = p.Id,
            Code = p.Code,
            WriteKey = p.WriteKey,
            DefaultCulture = p.DefaultCulture,
            SupportedCultures = [.. p.SupportedCultures],
            SharedNamespaceCodes = [.. p.SharedNamespaceCodes],
            LastPublishedAt = p.LastPublishedAt,
            LastPublishedVersionHash = p.LastPublishedVersionHash,
            PublishPolicy = p.PublishPolicy.Clone(),
            Namespaces = CloneNamespaces(p.Namespaces),
            GlossaryTerms = [.. p.GlossaryTerms]
        }).ToList();

    private static List<ProjectOverview> CloneOverviews(IEnumerable<ProjectOverview> source) =>
        source.Select(o => o with
        {
            SupportedCultures = [.. o.SupportedCultures],
            PublishPolicy = o.PublishPolicy.Clone()
        }).ToList();

    public async Task<IReadOnlyList<Project>> GetAllProjectsAsync(CancellationToken ct = default)
    {
        var data = await GetAllProjectsReadOnlyAsync(ct);
        return CloneProjects(data);
    }

    /// <summary>
    /// <see cref="IProjectCatalog.GetAllProjectsReadOnlyAsync"/> 的实现：与克隆版共用同一次查询与缓存，
    /// 只是命中缓存时直接交出共享快照（调用方承诺只读）。查询里的实体本就 AsNoTracking，
    /// 仓储自身不会改它们；写入路径提交成功后递增版本号让缓存整体失效，旧快照随之变成孤儿对象。
    /// </summary>
    public async Task<IReadOnlyList<Project>> GetAllProjectsReadOnlyAsync(CancellationToken ct = default)
    {
        if (Fresh(_allProjectsCache) is { } hit)
        {
            return hit.Data; // 免克隆：调用方承诺只读，改了会污染缓存
        }

        var version = CaptureDataVersion();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var data = await db.Projects
            .AsNoTracking()
            .Include(p => p.Namespaces)
                .ThenInclude(n => n.Entries)
                    .ThenInclude(e => e.Translations)
            .Include(p => p.GlossaryTerms)
            .OrderBy(p => p.Code)
            .AsSplitQuery()
            .ToListAsync(ct);
        _allProjectsCache = new DataCache<Project>(version, DateTimeOffset.UtcNow, data);
        return data;
    }

    public async Task<IReadOnlyList<ProjectOverview>> GetProjectOverviewsAsync(CancellationToken ct = default)
    {
        if (Fresh(_overviewCache) is { } overviewHit)
        {
            return CloneOverviews(overviewHit.Data);
        }

        var version = CaptureDataVersion();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var data = await db.Projects
            .AsNoTracking()
            .OrderBy(p => p.Code)
            .Select(p => new ProjectOverview(
                p.Code,
                p.DefaultCulture,
                p.SupportedCultures,
                p.PublishPolicy,
                p.LastPublishedAt,
                p.LastPublishedVersionHash,
                // 项目自有命名空间下有没有任何词条：同一条查询里的 EXISTS 子查询，不加载词条（共享命名空间不属于项目）
                p.Namespaces.Any(n => n.Entries.Any())))
            .ToListAsync(ct);
        _overviewCache = new DataCache<ProjectOverview>(version, DateTimeOffset.UtcNow, data);
        return CloneOverviews(data);
    }

    public async Task<IReadOnlyList<ProjectImpact>> GetProjectImpactSummariesAsync(CancellationToken ct = default)
    {
        if (Fresh(_impactCache) is { } impactHit)
        {
            return impactHit.Data;
        }

        var version = CaptureDataVersion();
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // 影响面只关心两件事：每个项目继承了哪些共享命名空间；项目自己的命名空间里有哪些词条与共享词条「同命名空间同 Key」（即覆盖）。
        // 第二件事用库内半连接（EXISTS）只取重叠的行——行数约等于覆盖数，而不是把所有项目的全部词条 Key 拉进内存；
        // 查询量与项目总词条数无关，只与共享词条规模和覆盖数有关。
        var projects = await db.Projects
            .AsNoTracking()
            .OrderBy(p => p.Code)
            .Select(p => new { p.Id, p.Code, p.SharedNamespaceCodes })
            .ToListAsync(ct);

        var overlaps = await db.TranslationEntries
            .AsNoTracking()
            .Where(e => !e.Namespace!.IsShared
                        && e.Namespace.ProjectId != null
                        && db.TranslationEntries.Any(s =>
                            s.Namespace!.IsShared
                            && s.Namespace.Code.ToLower() == e.Namespace.Code.ToLower()
                            && s.Key.ToLower() == e.Key.ToLower()))
            .Select(e => new { e.Namespace!.ProjectId, NamespaceCode = e.Namespace.Code, e.Key })
            .ToListAsync(ct);

        var namespacesByProject = overlaps
            .GroupBy(o => o.ProjectId!.Value)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ImpactNamespace>)g
                    .GroupBy(o => o.NamespaceCode, LinguaKeys.Comparer)
                    .Select(ns => new ImpactNamespace(
                        ns.Key,
                        false,
                        ns.Select(o => o.Key).ToHashSet(LinguaKeys.Comparer)))
                    .ToList());

        var data = projects
            .Select(p => new ProjectImpact(
                p.Code,
                p.SharedNamespaceCodes,
                namespacesByProject.GetValueOrDefault(p.Id, [])))
            .ToList();
        _impactCache = new DataCache<ProjectImpact>(version, DateTimeOffset.UtcNow, data);
        return data;
    }

    public async Task<ProjectSummary?> GetProjectSummaryAsync(string projectCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var p = await db.Projects
            .AsNoTracking()
            .Where(x => x.Code == projectCode)
            .Select(x => new { x.Code, x.DefaultCulture, x.SupportedCultures, x.LastPublishedAt, x.LastPublishedVersionHash })
            .FirstOrDefaultAsync(ct);

        return p is null
            ? null
            : new ProjectSummary(p.Code, p.DefaultCulture, p.SupportedCultures, p.LastPublishedAt, p.LastPublishedVersionHash);
    }

    public async Task<ProjectWriteAccess?> GetProjectWriteAccessAsync(string projectCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Projects
            .AsNoTracking()
            .Where(x => x.Code == projectCode)
            .Select(x => new ProjectWriteAccess(x.Code, x.DefaultCulture, x.WriteKey))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<bool> DeleteProjectAsync(string projectCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Projects.FirstOrDefaultAsync(p => p.Code == projectCode, ct);
        if (entity is null)
        {
            return false;
        }

        // publish_snapshots 对 projects 是 RESTRICT：先清发布历史，再删项目；
        // 命名空间 / 词条 / 译文 / 术语由外键级联清除。两步放同一事务，避免「历史清了项目还在」。
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.PublishSnapshots.Where(s => s.ProjectId == entity.Id).ExecuteDeleteAsync(ct);
        db.Projects.Remove(entity);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        InvalidateDataCache();
        return true;
    }

    public async Task<Project?> GetProjectByCodeAsync(string projectCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // 热路径（页面切换 / 发布检查）：只加载词条树；术语由调用方按需单独加载，少一个拆分查询往返。
        // 只读用途（上下文随即释放，没有人通过它保存），不跟踪：少一份快照与身份映射，大项目材料化更快、内存更省。
        // 导航属性（Entry.Namespace / Translation.Entry 等）由 Include 的结果修复，不依赖跟踪（有测试守住）。
        return await db.Projects
            .AsNoTracking()
            .Include(p => p.Namespaces)
                .ThenInclude(n => n.Entries)
                    .ThenInclude(e => e.Translations)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Code == projectCode, ct);
    }

    public async Task<Project> CreateProjectAsync(
        string projectCode, string? defaultCulture = null, CancellationToken ct = default) =>
        (await CreateProjectIfAbsentAsync(projectCode, defaultCulture, ct)).Project;

    public async Task<ProjectCreationResult> CreateProjectIfAbsentAsync(
        string projectCode, string? defaultCulture = null, CancellationToken ct = default)
    {
        // 编码会用作发布产物目录名（App_Data/i18n/{code}）参与磁盘路径：HTTP 端点与管理后台共用这一入口，
        // 统一在这里拒绝路径穿越写法（/ \ .. 等只可能是恶意构造——PM Identity 不会包含这些字符）
        projectCode = LinguaProjectCodes.EnsureValid(projectCode);

        // 实体默认值即骨架形状：DefaultCulture zh-CN、SupportedCultures zh-CN/en-US/ja-JP、
        // SharedNamespaceCodes ["common"]。项目元数据（名称、描述等）不在本地存储，一律以 PM 为准。
        // 写密钥随创建一并生成：缺词上报端点只接受携带密钥的请求，没有「密钥后补」的匿名窗口期。
        var project = new Project { Code = projectCode, WriteKey = WriteKeys.Generate() };

        // 指定了默认语种就先校验、规范化（zh-cn / en_US 之类的写法映射回标准写法）：非法代码在碰库之前拒绝，
        // 不管项目是否已存在，调用方得到的校验结果一致
        var requestedDefault = string.IsNullOrWhiteSpace(defaultCulture)
            ? null
            : LinguaCultures.Resolve(defaultCulture, project.SupportedCultures);

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var existing = await db.Projects
            .Include(p => p.Namespaces)
                .ThenInclude(n => n.Entries)
                    .ThenInclude(e => e.Translations)
            .Include(p => p.GlossaryTerms)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Code == projectCode, ct);
        if (existing is not null)
        {
            EnsureRequestedDefaultMatches(existing, requestedDefault);
            return new ProjectCreationResult(existing, Created: false);
        }

        if (requestedDefault is not null)
        {
            // 默认语种是源文案语种：排在语种列表首位（矩阵里源语种列最先），并保证列表包含它
            project.DefaultCulture = requestedDefault;
            project.SupportedCultures =
            [
                requestedDefault,
                .. project.SupportedCultures.Where(c => !string.Equals(c, requestedDefault, StringComparison.OrdinalIgnoreCase))
            ];
        }

        db.Projects.Add(project);

        try
        {
            await db.SaveChangesAsync(ct);
            InvalidateDataCache();
        }
        catch (DbUpdateException)
        {
            // Code 唯一索引：两个会话同时点「创建」时后到者撞索引——开新上下文回读已有配置，
            // 不在本上下文重查：失败的 Added 实体还挂在 ChangeTracker 里，会污染回读结果
            await using var freshDb = await dbFactory.CreateDbContextAsync(ct);
            var raced = await freshDb.Projects
                .Include(p => p.Namespaces)
                    .ThenInclude(n => n.Entries)
                        .ThenInclude(e => e.Translations)
                .Include(p => p.GlossaryTerms)
                .AsSplitQuery()
                .FirstOrDefaultAsync(p => p.Code == projectCode, ct);

            if (raced is null)
            {
                throw;
            }

            // 输掉创建竞争：这一行不是本调用方创建的，Created = false（调用方据此不返回写密钥）；
            // 赢家的默认语种与本调用方指定的不一致时同样拒绝，而不是让调用方以为按自己指定的默认语种创建成功了
            EnsureRequestedDefaultMatches(raced, requestedDefault);
            return new ProjectCreationResult(raced, Created: false);
        }

        return new ProjectCreationResult(project, Created: true);
    }

    /// <summary>
    /// 创建项目时显式指定了默认语种、而项目早已存在：默认语种必须与现状一致（忽略大小写），否则拒绝——
    /// 不能悄悄忽略（调用方会以为按自己指定的默认语种建好了），更不能悄悄改掉（已有词条的源文案不会随之迁移）。
    /// </summary>
    private static void EnsureRequestedDefaultMatches(Project existing, string? requestedDefault)
    {
        if (requestedDefault is not null &&
            !string.Equals(existing.DefaultCulture, requestedDefault, StringComparison.OrdinalIgnoreCase))
        {
            throw DefaultCultureConflictException.ForExistingProject(existing.Code, existing.DefaultCulture, requestedDefault);
        }
    }

    public async Task<string?> RegenerateWriteKeyAsync(Guid projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null)
        {
            return null;
        }

        project.WriteKey = WriteKeys.Generate();
        await db.SaveChangesAsync(ct);
        InvalidateDataCache();
        return project.WriteKey;
    }

    public async Task<IReadOnlyList<TranslationNamespace>> GetSharedNamespacesAsync(CancellationToken ct = default)
    {
        if (Fresh(_sharedNamespaceCache) is { } sharedHit)
        {
            return CloneNamespaces(sharedHit.Data);
        }

        var version = CaptureDataVersion();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var data = await db.TranslationNamespaces
            .Where(n => n.IsShared)
            .Include(n => n.Entries)
                .ThenInclude(e => e.Translations)
            .OrderBy(n => n.Code)
            .AsSplitQuery()
            .AsNoTracking()
            .ToListAsync(ct);
        _sharedNamespaceCache = new DataCache<TranslationNamespace>(version, DateTimeOffset.UtcNow, data);
        return CloneNamespaces(data);
    }

    public async Task<PublishSource?> LoadPublishSourceAsync(string projectCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects
            .AsNoTracking()
            .Include(p => p.Namespaces)
                .ThenInclude(n => n.Entries)
                    .ThenInclude(e => e.Translations)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Code == projectCode, ct);
        if (project is null)
        {
            return null;
        }

        var sharedCodes = LinguaKeys.FoldAll(project.SharedNamespaceCodes);
        var shared = sharedCodes.Count == 0
            ? []
            : await db.TranslationNamespaces
                .AsNoTracking()
                .Where(n => n.IsShared && sharedCodes.Contains(n.Code.ToLower()))
                .Include(n => n.Entries)
                    .ThenInclude(e => e.Translations)
                .OrderBy(n => n.Code)
                .AsSplitQuery()
                .ToListAsync(ct);

        return new PublishSource(project, shared);
    }

    public async Task UpdateProjectCulturesAsync(
        string projectCode,
        string defaultCulture,
        IReadOnlyList<string> cultures,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Code == projectCode, ct)
            ?? throw new InvalidOperationException($"Project '{projectCode}' not found.");

        // 语种代码规范化：en-us / zh_CN / ZH-cn 之类写法映射回标准写法；
        // 只接受项目已有语种或可选语种目录（常用清单 + ICU）内的代码，写错的代码直接报错而不是悄悄变成新语种。
        var normalized = new List<string>();
        foreach (var culture in cultures)
        {
            var code = LinguaCultures.Resolve(culture, project.SupportedCultures);
            if (!normalized.Contains(code, StringComparer.OrdinalIgnoreCase))
            {
                normalized.Add(code);
            }
        }

        if (normalized.Count == 0)
        {
            throw new LinguaValidationException("语种列表不能为空：项目至少要保留一个语种。");
        }

        var resolvedDefault = normalized.FirstOrDefault(c => string.Equals(c, defaultCulture, StringComparison.OrdinalIgnoreCase))
            ?? throw new LinguaValidationException($"默认语种 \"{defaultCulture}\" 不在语种列表内，请先在列表中添加它。");

        project.SupportedCultures = normalized;
        project.DefaultCulture = resolvedDefault;
        await SaveAsync(db, ct);
    }

    public async Task<TranslationEntry> UpsertEntryAsync(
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
        // 超深 key 会在发布期让嵌套 JSON 构建的递归爆栈（无法捕获的进程级死亡）：在写入入口拦住
        JsonBundleConverter.EnsureKeySegments(namespaceCode, key);

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // 这个方法内部有多次 SaveChanges（先建命名空间、再写词条与译文）：全部放进同一个事务，
        // 否则中途失败会留下「空壳命名空间」或「词条已建、译文没写」的半成品。
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // 只加载命名空间本身 + 目标这一条词条（带译文）：以前把整个命名空间的全部词条与译文都 Include 进来，
        // 命名空间有几千条词条时，每保存一格都要把它们全读一遍再丢掉（命名空间 → 词条 → 译文是 N+1 倍放大的数据量）。
        TranslationNamespace? ns;
        var namespaceCreated = false;
        Guid? scopeProjectId = null;
        var sourceCulture = LinguaCultures.DefaultSourceCulture;
        if (string.Equals(projectCode, "__shared__", StringComparison.OrdinalIgnoreCase))
        {
            ns = await db.TranslationNamespaces
                .FirstOrDefaultAsync(n => n.IsShared && n.Code.ToLower() == LinguaKeys.Fold(namespaceCode), ct);

            if (ns is null)
            {
                ns = new TranslationNamespace
                {
                    Code = namespaceCode,
                    IsShared = true
                };
                db.TranslationNamespaces.Add(ns);
                await SaveAsync(db, ct);
                namespaceCreated = true;
            }
        }
        else
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Code == projectCode, ct)
                ?? throw new InvalidOperationException($"Project '{projectCode}' does not exist.");
            sourceCulture = project.DefaultCulture;
            scopeProjectId = project.Id;

            ns = await db.TranslationNamespaces
                .FirstOrDefaultAsync(n => n.ProjectId == project.Id && n.Code.ToLower() == LinguaKeys.Fold(namespaceCode), ct);

            if (ns is null)
            {
                ns = new TranslationNamespace
                {
                    ProjectId = project.Id,
                    Code = namespaceCode,
                    IsShared = false
                };
                db.TranslationNamespaces.Add(ns);
                await SaveAsync(db, ct);
                namespaceCreated = true;
            }
        }

        // 刚建的命名空间一定没有词条，省掉一次查询；否则按 (命名空间, Key) 唯一索引取这一条
        // （命名空间已被跟踪，EF 会把读到的词条的 Namespace 导航自动接上）
        var entry = namespaceCreated
            ? null
            : await db.TranslationEntries
                .Include(e => e.Translations)
                .FirstOrDefaultAsync(e => e.NamespaceId == ns.Id && e.Key.ToLower() == LinguaKeys.Fold(key), ct);
        var sourceChange = SourceChange.None;
        var contextChange = ContextChange.None;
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
            db.TranslationEntries.Add(entry);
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
                // 上下文说明是 AI 翻译的约束：改了它，基于旧上下文生成的 AI 译文就得重新确认
                contextChange = string.Equals(entry.Context ?? string.Empty, context, StringComparison.Ordinal)
                    ? ContextChange.None
                    : ContextChange.EntryChanged;
                entry.Context = context;
            }
            if (maxLength.HasValue)
            {
                entry.MaxLength = maxLength;
            }
        }

        IReadOnlyList<GlossaryTerm>? glossary = null;
        async Task<IReadOnlyList<GlossaryTerm>> LoadGlossaryAsync()
        {
            glossary ??= await LoadEffectiveGlossaryAsync(db, scopeProjectId, ct);
            return glossary;
        }

        await ApplyTranslationsAsync(
            entry, sourceCulture, sourceChange, translations, status, acknowledgeIssues,
            LoadGlossaryAsync, val => db.TranslationValues.Add(val), contextChange);

        await SaveAsync(db, ct);
        await transaction.CommitAsync(ct);
        InvalidateDataCache();
        return entry;
    }

    /// <summary>
    /// 一次批量写入多条译文：同一个 DbContext、同一个事务。词条或命名空间不存在时按需创建，
    /// 每条译文过与单条 <see cref="UpsertEntryAsync"/> 完全相同的写入校验与状态降级逻辑。
    /// </summary>
    public async Task<IReadOnlyList<TranslationEntry>> UpsertTranslationsBatchAsync(
        string projectCode,
        IReadOnlyList<TranslationUpsertBatchItem> items,
        CancellationToken ct = default)
    {
        // 超深 key 会在发布期让嵌套 JSON 构建的递归爆栈：AI 写回 / 缺词上报共用此入口，逐条拦在事务之外
        foreach (var item in items)
        {
            JsonBundleConverter.EnsureKeySegments(item.NamespaceCode ?? "", item.Key);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        Guid? scopeProjectId = null;
        var sourceCulture = LinguaCultures.DefaultSourceCulture;
        var sharedScope = string.Equals(projectCode, "__shared__", StringComparison.OrdinalIgnoreCase);
        if (!sharedScope)
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Code == projectCode, ct)
                ?? throw new InvalidOperationException($"Project '{projectCode}' does not exist.");
            sourceCulture = project.DefaultCulture;
            scopeProjectId = project.Id;
        }

        // 每个命名空间只查一次命名空间本身，再只取这批涉及的词条（按 Key 过滤，带译文）；
        // 不存在则按需创建，稍后统一 SaveChanges。不再把整个命名空间的全部词条都读进来。
        // 命名空间编码 / Key 忽略大小写（LinguaKeys）：写法不同的同一词条落在同一条上，库里保留首次创建时的写法
        var namespaces = new Dictionary<string, TranslationNamespace>(LinguaKeys.Comparer);
        var entriesByNamespace = new Dictionary<string, Dictionary<string, TranslationEntry>>(LinguaKeys.Comparer);
        foreach (var group in items.GroupBy(i => i.NamespaceCode ?? "", LinguaKeys.Comparer))
        {
            var code = group.Key;
            var codeFold = LinguaKeys.Fold(code);
            var ns = sharedScope
                ? await db.TranslationNamespaces
                    .FirstOrDefaultAsync(n => n.IsShared && n.Code.ToLower() == codeFold, ct)
                : await db.TranslationNamespaces
                    .FirstOrDefaultAsync(n => n.ProjectId == scopeProjectId && n.Code.ToLower() == codeFold, ct);

            var existing = new Dictionary<string, TranslationEntry>(LinguaKeys.Comparer);
            if (ns is null)
            {
                ns = new TranslationNamespace
                {
                    ProjectId = sharedScope ? null : scopeProjectId,
                    Code = code,
                    IsShared = sharedScope
                };
                db.TranslationNamespaces.Add(ns);
            }
            else
            {
                var namespaceId = ns.Id;
                var wantedKeys = LinguaKeys.FoldAll(group.Select(i => i.Key));
                var loaded = await db.TranslationEntries
                    .Include(e => e.Translations)
                    .Where(e => e.NamespaceId == namespaceId && wantedKeys.Contains(e.Key.ToLower()))
                    .ToListAsync(ct);
                foreach (var e in loaded)
                {
                    existing[e.Key] = e;
                }
            }

            namespaces[code] = ns;
            entriesByNamespace[code] = existing;
        }

        IReadOnlyList<GlossaryTerm>? glossary = null;
        async Task<IReadOnlyList<GlossaryTerm>> LoadGlossaryAsync()
        {
            glossary ??= await LoadEffectiveGlossaryAsync(db, scopeProjectId, ct);
            return glossary;
        }

        var saved = new List<TranslationEntry>(items.Count);
        foreach (var item in items)
        {
            var nsCode = item.NamespaceCode ?? "";
            var ns = namespaces[nsCode];
            var known = entriesByNamespace[nsCode];
            var sourceChange = SourceChange.None;
            var contextChange = ContextChange.None;
            if (!known.TryGetValue(item.Key, out var entry))
            {
                entry = new TranslationEntry
                {
                    NamespaceId = ns.Id,
                    Namespace = ns,
                    Key = item.Key,
                    SourceText = item.SourceText,
                    MaxLength = item.MaxLength
                };
                db.TranslationEntries.Add(entry);
                ns.Entries.Add(entry);
                known[item.Key] = entry; // 同一批里重复出现的 Key 落在同一条词条上
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(item.SourceText))
                {
                    sourceChange = ClassifySourceChange(entry.SourceText, item.SourceText);
                    entry.SourceText = item.SourceText;
                }
                if (item.MaxLength.HasValue)
                {
                    entry.MaxLength = item.MaxLength;
                }
            }

            // 批量写回**不改**词条上下文（见 TranslationUpsertBatchItem）：只比对本次译文是基于哪个上下文生成的，
            // 不一致说明翻译期间上下文被改过——管理员的新约束不会被覆盖回去，本次译文只能进待复核。
            if (!string.Equals(item.ContextUsed ?? string.Empty, entry.Context ?? string.Empty, StringComparison.Ordinal))
            {
                contextChange = ContextChange.TranslationStale;
            }

            await ApplyTranslationsAsync(
                entry, sourceCulture, sourceChange, item.Translations, item.Status, item.AcknowledgeIssues,
                LoadGlossaryAsync, val => db.TranslationValues.Add(val), contextChange);
            saved.Add(entry);
        }

        await SaveAsync(db, ct);
        await transaction.CommitAsync(ct);
        InvalidateDataCache();
        return saved;
    }

    /// <summary>
    /// 把一批译文写入词条——单条 <see cref="UpsertEntryAsync"/> 与批量 <see cref="UpsertTranslationsBatchAsync"/> 共用的核心逻辑。
    /// 统一的写入校验（手工编辑 / AI / API 共用）：要以「已审核 / AI 已译」入库的译文，
    /// 违反占位符 / 长度 / HTML 规则或术语库（含禁用译法）时只能进「待复核」并写明原因；
    /// <paramref name="acknowledgeIssues"/> = true 表示人工已确认（例如术语误报），按请求的状态入库。
    /// 只修改跟踪实体，不提交——由调用方在同一事务里统一 SaveChanges。
    /// </summary>
    private async Task ApplyTranslationsAsync(
        TranslationEntry entry,
        string sourceCulture,
        SourceChange sourceChange,
        IEnumerable<KeyValuePair<string, string>>? translations,
        TranslationStatus? status,
        bool acknowledgeIssues,
        Func<Task<IReadOnlyList<GlossaryTerm>>> loadGlossary,
        Action<TranslationValue> addValue,
        ContextChange contextChange = ContextChange.None)
    {
        var currentHash = SourceTextHasher.Compute(entry.SourceText);
        var providedCultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (translations is not null)
        {
            // 空源文案 = 「源未知」。以前用 SourceText == Key 当哨兵，真实源文案恰好等于 key 时
            // 会被误判成未知而跳过全部校验，脏译文就这样上了线。
            var sourceKnown = !string.IsNullOrWhiteSpace(entry.SourceText);

            foreach (var (culture, text) in translations)
            {
                providedCultures.Add(culture);
                var existingVal = entry.Translations.FirstOrDefault(
                    t => string.Equals(t.Culture, culture, StringComparison.OrdinalIgnoreCase));

                var intended = status ?? TranslationStatus.Approved;
                string? reviewComment = null;
                if (contextChange == ContextChange.TranslationStale)
                {
                    // 本次译文是基于另一版上下文生成的：它没有遵守当前上下文里的约束，只能进待复核
                    intended = TranslationStatus.NeedsReview;
                    reviewComment = StaleContextComment;
                }
                else if (!acknowledgeIssues &&
                    intended is TranslationStatus.Approved or TranslationStatus.AiTranslated &&
                    sourceKnown &&
                    !string.IsNullOrWhiteSpace(text) &&
                    !string.Equals(culture, sourceCulture, StringComparison.OrdinalIgnoreCase))
                {
                    var glossary = await loadGlossary();
                    var blocking = Validator.ValidateEntry(entry, culture, text, glossary).Where(i => i.IsBlocking).ToList();
                    if (blocking.Count > 0)
                    {
                        intended = TranslationStatus.NeedsReview;
                        var summary = string.Join("；", blocking.Select(i => i.Message));
                        reviewComment = summary.Length > 500 ? summary[..500] : summary;
                    }
                }

                if (existingVal is null)
                {
                    var val = new TranslationValue
                    {
                        EntryId = entry.Id,
                        Culture = culture,
                        Text = text,
                        Status = intended,
                        ReviewComment = reviewComment,
                        SourceTextHash = currentHash
                    };
                    entry.Translations.Add(val);
                    addValue(val);
                }
                else
                {
                    existingVal.Text = text;
                    if (status.HasValue || intended == TranslationStatus.NeedsReview && reviewComment is not null)
                    {
                        existingVal.Status = intended;
                    }
                    existingVal.SourceTextHash = currentHash;
                    existingVal.ReviewComment = reviewComment;
                }
            }
        }

        switch (sourceChange)
        {
            case SourceChange.Changed:
                MarkStaleTranslations(entry, sourceCulture, currentHash, providedCultures);
                break;
            case SourceChange.Filled:
                // 先写了其它语种、默认语种文案后到：其它语种译文没有可比对的旧源文案，只对齐基线，不标待复核
                RebaselineTranslations(entry, sourceCulture, currentHash, providedCultures);
                break;
        }

        if (contextChange == ContextChange.EntryChanged)
        {
            MarkStaleContextTranslations(entry, sourceCulture, providedCultures);
        }
    }

    public async Task<bool> DeleteEntryAsync(
        string projectCode,
        string namespaceCode,
        string key,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        TranslationNamespace? ns;
        if (string.Equals(projectCode, "__shared__", StringComparison.OrdinalIgnoreCase))
        {
            ns = await db.TranslationNamespaces
                .FirstOrDefaultAsync(n => n.IsShared && n.Code.ToLower() == LinguaKeys.Fold(namespaceCode), ct);
        }
        else
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Code == projectCode, ct);
            if (project is null)
            {
                return false;
            }
            ns = await db.TranslationNamespaces
                .FirstOrDefaultAsync(n => n.ProjectId == project.Id && n.Code.ToLower() == LinguaKeys.Fold(namespaceCode), ct);
        }

        if (ns is null)
        {
            return false;
        }

        var entry = await db.TranslationEntries
            .FirstOrDefaultAsync(e => e.NamespaceId == ns.Id && e.Key.ToLower() == LinguaKeys.Fold(key), ct);
        if (entry is null)
        {
            return false;
        }

        // 译文对词条配置了级联删除（TranslationValueConfiguration），删词条即清掉全部语种译文
        db.TranslationEntries.Remove(entry);
        await SaveAsync(db, ct);

        // 词条删空后移除空壳命名空间，避免命名空间下拉框里积攒空项；下次写入会按需重建
        if (!await db.TranslationEntries.AnyAsync(e => e.NamespaceId == ns.Id, ct))
        {
            db.TranslationNamespaces.Remove(ns);
            await SaveAsync(db, ct);
        }

        return true;
    }

    /// <summary>
    /// 源文案变更后（对应 gettext msgmerge 的 fuzzy）：其他语种里「已审核 / AI 已译」且不是基于新源文案的译文，
    /// 一律置为「待复核」，避免过时译文静悄悄地继续上线，也不会被 AI 批量补全当成已完成而跳过。
    /// </summary>
    private static int MarkStaleTranslations(
        TranslationEntry entry,
        string sourceCulture,
        string currentHash,
        ISet<string>? skipCultures = null)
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

    /// <summary>
    /// 上下文说明变更后：其它语种里「AI 已译」的译文一律置为「待复核」——它们是在旧上下文下生成的，
    /// 没有遵守当前上下文里的约束。人工已审核的译文不动（默认已认可），草稿与待复核也不动。
    /// </summary>
    private static int MarkStaleContextTranslations(
        TranslationEntry entry,
        string sourceCulture,
        ISet<string>? skipCultures = null)
    {
        var marked = 0;
        foreach (var tr in entry.Translations)
        {
            if (string.Equals(tr.Culture, sourceCulture, StringComparison.OrdinalIgnoreCase) ||
                (skipCultures?.Contains(tr.Culture) ?? false) ||
                tr.Status is not TranslationStatus.AiTranslated)
            {
                continue;
            }

            tr.Status = TranslationStatus.NeedsReview;
            tr.ReviewComment = StaleContextComment;
            marked++;
        }

        return marked;
    }

    /// <summary>本次写入与词条上下文说明的关系：决定哪些译文需要重新确认。</summary>
    private enum ContextChange
    {
        /// <summary>上下文没变。</summary>
        None,

        /// <summary>本次调用改写了词条上下文：已有的 AI 译文打回待复核。</summary>
        EntryChanged,

        /// <summary>本次提交的译文是基于另一版上下文生成的（翻译期间上下文被改过）：本次译文进待复核。</summary>
        TranslationStale
    }

    /// <summary>写入前后词条源文案的变化类型：决定其它语种的译文是被标「待复核」，还是只对齐源文案基线。</summary>
    private enum SourceChange
    {
        /// <summary>源文案没变（或这次写入没有带源文案）。</summary>
        None,

        /// <summary>已有的源文案被改成了另一段文案：其它语种的译文基于旧文案，需要重新确认。</summary>
        Changed,

        /// <summary>
        /// 源文案从「未知」（空白）变成了已知：先导入 / 写入了其它语种，默认语种的文案后到。
        /// 此前没有任何已知文案可供译文「过时」，所以不是「改写」，其它语种的译文只对齐基线。
        /// </summary>
        Filled
    }

    /// <summary>
    /// 判定一次源文案写入属于哪种变化。<paramref name="previous"/> 为空白说明源文案此前未知
    /// （只导入过其它语种的词条在库里就是空串），此时写入真实文案是「补齐」而不是「改写」。
    /// </summary>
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

    /// <summary>
    /// 源文案从「未知」变成「已知」后（<see cref="SourceChange.Filled"/>）：其它语种的译文当初是在没有源文案的情况下写入的，
    /// 谈不上「基于旧文案、已过时」。只把它们记录的源文案哈希对齐到新文案，状态与备注一律不动——
    /// 导入顺序因此不再影响结果，不会把整批已审核译文冤枉成「待复核」。
    /// </summary>
    private static void RebaselineTranslations(
        TranslationEntry entry,
        string sourceCulture,
        string currentHash,
        ISet<string>? skipCultures = null)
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

    /// <summary>
    /// 源文案补齐后，补做「其它语种已有译文」的规则 / 术语校验：返回命中阻断级问题的译文条数。
    /// 这些译文是在源文案未知时入库的（当时没法校验），现在源文案到位了才第一次能校验。
    /// 只统计会上线的译文（已审核 / AI 已译）；不改状态——与导入「按已审核入库、发布门禁把关」的口径一致。
    /// </summary>
    private static int CountBlockingIssues(
        TranslationEntry entry,
        string sourceCulture,
        IReadOnlyList<GlossaryTerm> glossary,
        ISet<string>? skipCultures = null)
    {
        var flagged = 0;
        foreach (var tr in entry.Translations)
        {
            if (string.Equals(tr.Culture, sourceCulture, StringComparison.OrdinalIgnoreCase) ||
                (skipCultures?.Contains(tr.Culture) ?? false) ||
                tr.Status is not (TranslationStatus.Approved or TranslationStatus.AiTranslated) ||
                string.IsNullOrWhiteSpace(tr.Text))
            {
                continue;
            }

            if (Validator.ValidateEntry(entry, tr.Culture, tr.Text, glossary).Any(i => i.IsBlocking))
            {
                flagged++;
            }
        }

        return flagged;
    }

    /// <summary>源文案变更导致译文被置为待复核时写入的备注。</summary>
    public const string StaleSourceComment = TranslationReviewComments.StaleSource;

    /// <summary>上下文说明变更导致译文被置为待复核时写入的备注。</summary>
    public const string StaleContextComment = TranslationReviewComments.StaleContext;

    public async Task<JsonImportResult> ImportJsonBundleAsync(
        string projectCode,
        string culture,
        ReadOnlyMemory<byte> utf8Json,
        string defaultNamespace = "",
        string? defaultCulture = null,
        CancellationToken ct = default)
    {
        var parsedItems = JsonBundleConverter.ParseExistingJson(utf8Json.Span, defaultNamespace);
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var project = await db.Projects.FirstOrDefaultAsync(p => p.Code == projectCode, ct)
            ?? throw new InvalidOperationException($"Project '{projectCode}' not found.");

        // 导入的同时指定默认语种：与现有一致 = 无操作；不一致只有在项目还没有任何词条时才允许改
        // （默认语种是源文案语种，已有词条的源文案不会随之迁移），已有词条就在写任何数据之前拒绝。
        // 先于「导入语种」的解析与 isDefaultCulture 的判定：这次导入就按新默认语种建源文案。
        var defaultCultureChanged = false;
        if (!string.IsNullOrWhiteSpace(defaultCulture))
        {
            var requestedDefault = LinguaCultures.Resolve(defaultCulture, project.SupportedCultures);
            if (!string.Equals(project.DefaultCulture, requestedDefault, StringComparison.OrdinalIgnoreCase))
            {
                if (await db.TranslationEntries.AnyAsync(e => e.Namespace!.ProjectId == project.Id, ct))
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

        // 语种必须是项目已有语种或可选语种目录内的代码；en-us / zh_CN 会被规范为已有的 en-US / zh-CN，而不是悄悄新增语种
        culture = LinguaCultures.Resolve(culture, project.SupportedCultures);
        if (!project.SupportedCultures.Contains(culture, StringComparer.OrdinalIgnoreCase))
        {
            project.SupportedCultures.Add(culture);
        }

        var glossaryRows = await db.GlossaryTerms
            .Where(g => g.ProjectId == null || g.ProjectId == project.Id)
            .ToListAsync(ct);
        var glossary = EffectiveGlossary(glossaryRows);

        bool isDefaultCulture = string.Equals(project.DefaultCulture, culture, StringComparison.OrdinalIgnoreCase);
        int addedEntries = 0;
        int updatedTranslations = 0;
        int flaggedIssues = 0;
        int staleMarked = 0;
        int sourceFilled = 0;
        var affectedNamespaces = new HashSet<string>(LinguaKeys.Comparer);

        // 本次导入碰过的词条（按引用去重）：结束时数「源文案仍未知」的条数
        var touchedEntries = new HashSet<TranslationEntry>(ReferenceEqualityComparer.Instance);

        // 默认语种导入时被写入源文案的已有词条 → 「导入前」的源文案。循环里只记录，循环结束后按「导入前 vs 最终」
        // 一次性判定是「补齐」还是「改写」：文件内仅大小写不同的重复词条后者覆盖前者，不能和同一批里前一次写入的值比较。
        var sourceBeforeImport = new Dictionary<TranslationEntry, string>(ReferenceEqualityComparer.Instance);

        // 导入文件内仅大小写不同的重复词条（"Confirm" 与 "confirm"）：在「命名空间 / Key 忽略大小写」口径下是同一个词条，
        // 后出现的覆盖先出现的。先把它们数出来，随导入结果提示维护者，而不是悄悄吞掉其中一条。
        var fileDuplicates = FindCaseOnlyDuplicates(parsedItems);

        // 只加载本批涉及的命名空间与词条（按编码 / Key 过滤），建字典索引后逐条 O(1) 命中。
        // 以前把整个项目的词条树（全部命名空间 × 词条 × 译文）带跟踪读进内存，再对每条导入做两次线性扫描
        // —— 导入几千条 key 时查询量与内存随「项目规模 × 导入规模」相乘放大，是大 JSON 导入时
        // 内存尖峰与 CPU 打满的元凶。查询模式与 UpsertTranslationsBatchAsync 一致（已验证的按需加载）。
        // 命名空间编码 / Key 忽略大小写：库里是 order.cancel、文件里写 Order.Cancel 会命中同一条词条并更新它，不会另建一条。
        var nsCodes = LinguaKeys.FoldAll(parsedItems.Select(i => i.Namespace));
        var namespaces = (await db.TranslationNamespaces
                .Where(n => n.ProjectId == project.Id && nsCodes.Contains(n.Code.ToLower()))
                .ToListAsync(ct))
            .ToDictionary(n => n.Code, LinguaKeys.Comparer);

        var nsById = namespaces.Values.ToDictionary(n => n.Id);
        var entriesByNs = new Dictionary<string, Dictionary<string, TranslationEntry>>(LinguaKeys.Comparer);
        if (namespaces.Count > 0)
        {
            var namespaceIds = namespaces.Values.Select(n => n.Id).ToList();
            var keys = LinguaKeys.FoldAll(parsedItems.Select(i => i.Key));
            var loaded = await db.TranslationEntries
                .Include(e => e.Translations)
                .Where(e => namespaceIds.Contains(e.NamespaceId) && keys.Contains(e.Key.ToLower()))
                .ToListAsync(ct);
            foreach (var e in loaded)
            {
                // 命名空间本体已被跟踪，EF 关系修正会把 e.Namespace 接上；这里只按编码归组
                var code = nsById[e.NamespaceId].Code;
                if (!entriesByNs.TryGetValue(code, out var dict))
                {
                    dict = entriesByNs[code] = new(LinguaKeys.Comparer);
                }

                dict[e.Key] = e;
            }
        }

        foreach (var (nsCode, key, val) in parsedItems)
        {
            if (!namespaces.TryGetValue(nsCode, out var ns))
            {
                ns = new TranslationNamespace
                {
                    ProjectId = project.Id,
                    Code = nsCode,
                    IsShared = false
                };
                namespaces[nsCode] = ns;
                db.TranslationNamespaces.Add(ns);
            }

            // 以库里（或首次创建时）的写法登记，导入结果里不会因为文件写法不同而把同一命名空间列两次
            affectedNamespaces.Add(ns.Code);

            if (!entriesByNs.TryGetValue(nsCode, out var known))
            {
                known = entriesByNs[nsCode] = new(LinguaKeys.Comparer);
            }

            if (!known.TryGetValue(key, out var entry))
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
                db.TranslationEntries.Add(entry);
                known[key] = entry; // 同一批里重复出现的 Key 落在同一条词条上（与老实现一致）
                addedEntries++;
            }
            else if (isDefaultCulture && !string.IsNullOrWhiteSpace(val))
            {
                sourceBeforeImport.TryAdd(entry, entry.SourceText);
                entry.SourceText = val;
            }

            touchedEntries.Add(entry);
            var currentHash = SourceTextHasher.Compute(entry.SourceText);

            // 导入按「已审核」入库：存量文案默认可信（单人模式，发布即审核），规则/术语校验只做统计提示、不降级状态
            // ——占位符 / 长度 / HTML / 术语违规由发布门禁把关（默认策略下阻断发布，强制发布需填原因）。
            // 只有源文案真实可知（默认语种本身，或词条已有真实源文案）时才能校验。
            var sourceKnown = !string.IsNullOrWhiteSpace(entry.SourceText);
            if (!isDefaultCulture && sourceKnown &&
                Validator.ValidateEntry(entry, culture, val, glossary).Any(i => i.IsBlocking))
            {
                flaggedIssues++;
            }

            var tr = entry.Translations.FirstOrDefault(t => string.Equals(t.Culture, culture, StringComparison.OrdinalIgnoreCase));
            if (tr is null)
            {
                tr = new TranslationValue
                {
                    EntryId = entry.Id,
                    Culture = culture,
                    Text = val,
                    Status = TranslationStatus.Approved,
                    SourceTextHash = currentHash
                };
                entry.Translations.Add(tr);
                db.TranslationValues.Add(tr);
                updatedTranslations++;
            }
            else
            {
                // 文本未变也要更新状态 / 备注 / hash：重新导入同一份 JSON 即可把存量「待复核」批量恢复为已审核，
                // 并清掉「源文案已变更」标记（hash 与当前源文案对齐后 IsStaleFor 不再命中）。
                // 「更新译文」计数仍只统计文本真实变化的行，让结果提示保持诚实。
                var textChanged = !string.Equals(tr.Text, val, StringComparison.Ordinal);
                tr.Text = val;
                tr.Status = TranslationStatus.Approved;
                tr.ReviewComment = null;
                tr.SourceTextHash = currentHash;
                if (textChanged)
                {
                    updatedTranslations++;
                }
            }
        }

        // 默认语种导入对已有词条写入了源文案：按「导入前 vs 最终」区分「补齐」与「改写」。
        //  - 改写（原来就有源文案、现在变了）：其它语种已审核 / AI 译文基于旧文案，置「待复核」；
        //  - 补齐（原来源文案为空，此前只导入过其它语种）：没有可比对的旧文案，其它语种译文只对齐基线、状态不变，
        //    并补做此前无法进行的规则 / 术语校验。导入顺序因此不影响结果，不会把一批已审核译文冤枉成待复核。
        var importedCultureOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { culture };
        foreach (var (sourced, before) in sourceBeforeImport)
        {
            var sourceHash = SourceTextHasher.Compute(sourced.SourceText);
            switch (ClassifySourceChange(before, sourced.SourceText))
            {
                case SourceChange.Changed:
                    staleMarked += MarkStaleTranslations(sourced, project.DefaultCulture, sourceHash, importedCultureOnly);
                    break;
                case SourceChange.Filled:
                    sourceFilled++;
                    RebaselineTranslations(sourced, project.DefaultCulture, sourceHash, importedCultureOnly);
                    flaggedIssues += CountBlockingIssues(sourced, project.DefaultCulture, glossary, importedCultureOnly);
                    break;
            }
        }

        await SaveAsync(db, ct);

        // 导入照常入库，但把「导入当下就产生的键路径冲突」告诉维护者：旧项目的 JSON 常常同时有 "Confirm": "确认"
        // 与 "Confirm": { ... }（或扁平的 Confirm / Confirm.Title），不提示的话要等到发布被门禁拦下才会发现
        var (pathConflicts, pathConflictCount) = await DetectImportPathConflictsAsync(
            db, project.Id, project.SharedNamespaceCodes, parsedItems, ct);
        return new JsonImportResult(
            projectCode,
            culture,
            parsedItems.Count,
            addedEntries,
            updatedTranslations,
            affectedNamespaces.ToList(),
            flaggedIssues,
            staleMarked)
        {
            PathConflicts = pathConflicts,
            PathConflictCount = pathConflictCount,
            CaseDuplicates = fileDuplicates.Take(PublishChecker.PathConflictReportLimit).ToList(),
            CaseDuplicateCount = fileDuplicates.Count,
            SourceFilled = sourceFilled,
            SourceUnknownEntries = touchedEntries.Count(e => string.IsNullOrWhiteSpace(e.SourceText)),
            DefaultCulture = project.DefaultCulture,
            DefaultCultureChanged = defaultCultureChanged
        };
    }

    private static readonly DeterministicTranslationValidator Validator = new();

    private static async Task<List<GlossaryTerm>> LoadEffectiveGlossaryAsync(LinguaDbContext db, Guid? projectId, CancellationToken ct)
    {
        var rows = await db.GlossaryTerms
            .AsNoTracking()
            .Where(g => g.ProjectId == null || g.ProjectId == projectId)
            .ToListAsync(ct);
        return EffectiveGlossary(rows);
    }

    public async Task<IReadOnlyList<GlossaryTerm>?> GetEffectiveGlossaryByProjectCodeAsync(string projectCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var projectId = await db.Projects
            .AsNoTracking()
            .Where(p => p.Code == projectCode)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync(ct);
        return projectId is null ? null : await LoadEffectiveGlossaryAsync(db, projectId, ct);
    }

    /// <summary>全局术语 + 项目术语合并，同名（忽略大小写）时项目术语完整覆盖全局术语。</summary>
    private static List<GlossaryTerm> EffectiveGlossary(IEnumerable<GlossaryTerm> rows)
    {
        var list = rows.ToList();
        var overridden = list
            .Where(g => g.ProjectId is not null)
            .Select(g => g.SourceTerm.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return list
            .Where(g => g.ProjectId is not null || !overridden.Contains(g.SourceTerm.Trim()))
            .OrderBy(g => g.SourceTerm, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<int> RecordMissingKeysAsync(MissingKeyBatchReport report, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // 缺词上报是高频小批量写：只取项目头 + 本批涉及的命名空间 + 本批涉及的 Key，
        // 不再把整个项目的全部命名空间/词条/译文读进内存。
        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.Code == report.ProjectCode)
            .Select(p => new { p.Id, p.DefaultCulture, p.SharedNamespaceCodes })
            .FirstOrDefaultAsync(ct);

        if (project is null)
        {
            return 0;
        }

        // 外部 SDK 上报的命名空间 / Key 可能带首尾空白：入库前统一去空白（发布路径口径本就逐段 Trim，
        // 不处理会得到「库里是 'Confirm '、发布出来是 'Confirm'」的幽灵词条，且与正常词条的唯一性判断对不上）。
        // 空命名空间 = 项目根；Key 为空的上报没有可发布的路径，直接忽略。
        var items = report.Items
            .Select(i => (
                Code: string.IsNullOrWhiteSpace(i.Namespace) ? "" : i.Namespace.Trim(),
                Item: i with { Key = (i.Key ?? string.Empty).Trim() }))
            .Where(t => t.Item.Key.Length > 0)
            .ToList();
        if (items.Count == 0)
        {
            return 0;
        }

        // 超深 key 会在发布期让嵌套 JSON 构建的递归爆栈：缺词上报来自外部 SDK，必须在入口拦住
        foreach (var (code, item) in items)
        {
            JsonBundleConverter.EnsureKeySegments(code, item.Key);
        }

        var projectId = project.Id;
        // 命名空间 / Key 忽略大小写：客户端写成 Order.Cancel、库里是 order.cancel，算「已存在」，不会另建一条
        var codes = LinguaKeys.FoldAll(items.Select(i => i.Code));
        var keys = LinguaKeys.FoldAll(items.Select(i => i.Item.Key));

        var namespaces = (await db.TranslationNamespaces
                .Where(n => n.ProjectId == projectId && codes.Contains(n.Code.ToLower()))
                .ToListAsync(ct))
            .ToDictionary(n => n.Code, LinguaKeys.Comparer);

        // 已存在的 (命名空间, Key)；本批内重复出现的 Key 也靠它去重
        var known = new HashSet<(string Code, string Key)>(LinguaKeys.EntryComparer);
        if (namespaces.Count > 0)
        {
            var namespaceIds = namespaces.Values.Select(n => n.Id).ToList();
            var existing = await db.TranslationEntries
                .AsNoTracking()
                .Where(e => namespaceIds.Contains(e.NamespaceId) && keys.Contains(e.Key.ToLower()))
                .Select(e => new { e.Namespace!.Code, e.Key })
                .ToListAsync(ct);
            foreach (var e in existing)
            {
                known.Add((e.Code, e.Key));
            }
        }

        // 先挑出本批真正要新建的词条（已存在的、本批内重复的都剔掉）；没有新建项就不必再查冲突
        var pending = new List<(string Code, MissingKeyReportItem Item)>();
        foreach (var (nsCode, item) in items)
        {
            if (known.Add((nsCode, item.Key)))
            {
                pending.Add((nsCode, item));
            }
        }

        if (pending.Count == 0)
        {
            return 0;
        }

        // 键路径冲突预检：自动上报只会按「客户端代码里怎么写的」报上来，并不知道项目里已有同名命名空间 / 同路径词条。
        // 典型案例：库里已有命名空间 Confirm，客户端 lingua["Confirm"] 取不到值，上报裸 key「Confirm」→
        // 自动建出根词条 Confirm，与命名空间 Confirm 在发布 JSON 里撞同一个位置。这种词条发布门禁必然拦截、
        // 嵌套 JSON 必然丢内容，所以不创建；上报它的客户端拿到的仍是 key 本身，维护者在后台能看到命名空间里的真实词条。
        var related = await LoadPathRelatedEntriesAsync(
            db, projectId, project.SharedNamespaceCodes,
            pending.Select(p => (p.Code, p.Item.Key)).ToList(), ct);
        var pathIndex = new KeyPathIndex(related);

        int createdCount = 0;
        foreach (var (nsCode, item) in pending)
        {
            if (pathIndex.FindConflict(nsCode, item.Key) is not null)
            {
                continue;
            }

            pathIndex.Add(nsCode, item.Key);

            if (!namespaces.TryGetValue(nsCode, out var ns))
            {
                ns = new TranslationNamespace
                {
                    ProjectId = projectId,
                    Code = nsCode,
                    IsShared = false
                };
                namespaces[nsCode] = ns;
                db.TranslationNamespaces.Add(ns);
            }

            var sourceText = string.IsNullOrWhiteSpace(item.DefaultText) ? string.Empty : item.DefaultText!;
            var entry = new TranslationEntry
            {
                NamespaceId = ns.Id,
                Namespace = ns,
                Key = item.Key,
                SourceText = sourceText,
                Context = item.Context ?? MissingKeyContext(report.Culture),
                IsAutoReported = true
            };

            // 草稿译文只建在项目默认语种上：DefaultText 是业务代码里的「源文案」（缺省就是 key 本身），不是 report.Culture 的译文。
            // 若按上报语种建一行，就等于把源语言文案当成目标语种译文入库，还会被发布策略当成可上线内容。
            // 上报语种只作为线索写进 Context（见 MissingKeyContext），翻译仍走正常的「默认语种 → 目标语种」流程。
            entry.Translations.Add(new TranslationValue
            {
                EntryId = entry.Id,
                Culture = project.DefaultCulture,
                Text = sourceText,
                Status = TranslationStatus.Draft,
                SourceTextHash = SourceTextHasher.Compute(sourceText)
            });

            ns.Entries.Add(entry);
            db.TranslationEntries.Add(entry);
            createdCount++;
        }

        if (createdCount > 0)
        {
            await SaveAsync(db, ct);
        }

        return createdCount;
    }

    public async Task<IReadOnlyList<string>> FindKeyPathConflictsAsync(
        string projectCode,
        string namespaceCode,
        string key,
        CancellationToken ct = default)
    {
        namespaceCode = string.IsNullOrWhiteSpace(namespaceCode) ? "" : namespaceCode.Trim();
        key = (key ?? string.Empty).Trim();
        var segments = JsonBundleConverter.ToPathSegments(namespaceCode, key);
        if (segments.Length == 0)
        {
            return [];
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        Guid? projectId = null;
        List<string> sharedCodes = [];
        if (!string.Equals(projectCode, "__shared__", StringComparison.OrdinalIgnoreCase))
        {
            var project = await db.Projects
                .AsNoTracking()
                .Where(p => p.Code == projectCode)
                .Select(p => new { p.Id, p.SharedNamespaceCodes })
                .FirstOrDefaultAsync(ct);
            if (project is null)
            {
                return [];
            }

            projectId = project.Id;
            sharedCodes = project.SharedNamespaceCodes;
        }

        var related = await LoadPathRelatedEntriesAsync(db, projectId, sharedCodes, [(namespaceCode, key)], ct);
        var conflict = new KeyPathIndex(related).FindConflict(namespaceCode, key);
        return conflict is null ? [] : [PublishChecker.DescribeConflict(conflict)];
    }

    public async Task<IReadOnlyList<EntryQueryResult>> QueryEntriesAsync(
        string projectCode,
        string? namespaceCode = null,
        string? key = null,
        string? keyword = null,
        int limit = 200,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var shared = string.Equals(projectCode, "__shared__", StringComparison.OrdinalIgnoreCase);
        Guid? projectId = null;
        if (!shared)
        {
            projectId = await db.Projects
                .AsNoTracking()
                .Where(p => p.Code == projectCode)
                .Select(p => (Guid?)p.Id)
                .FirstOrDefaultAsync(ct);
            if (projectId is null)
            {
                return [];
            }
        }

        // 命名空间量很小，先整体读出再按编码过滤（忽略大小写，与词条身份口径一致）
        var namespaces = await db.TranslationNamespaces
            .AsNoTracking()
            .Where(n => shared ? n.IsShared : n.ProjectId == projectId)
            .Select(n => new { n.Id, n.Code })
            .ToListAsync(ct);

        if (!string.IsNullOrWhiteSpace(namespaceCode))
        {
            var fold = LinguaKeys.Fold(namespaceCode.Trim());
            namespaces = namespaces.Where(n => n.Code.ToLower() == fold).ToList();
        }

        if (namespaces.Count == 0)
        {
            return [];
        }

        var namespaceIds = namespaces.Select(n => n.Id).ToList();
        var entries = db.TranslationEntries
            .AsNoTracking()
            .Include(e => e.Translations)
            .Where(e => namespaceIds.Contains(e.NamespaceId));

        if (!string.IsNullOrWhiteSpace(key))
        {
            var keyFold = LinguaKeys.Fold(key.Trim());
            entries = entries.Where(e => e.Key.ToLower() == keyFold);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            // 关键字命中 Key、源文案、上下文或任一译文：全部在数据库里过滤，不把整棵词条树拉进内存
            var pattern = $"%{keyword.Trim()}%";
            entries = entries.Where(e =>
                EF.Functions.ILike(e.Key, pattern) ||
                EF.Functions.ILike(e.SourceText, pattern) ||
                (e.Context != null && EF.Functions.ILike(e.Context, pattern)) ||
                e.Translations.Any(t => EF.Functions.ILike(t.Text, pattern)));
        }

        var rows = await entries
            .OrderBy(e => e.Key)
            .Take(Math.Max(1, limit))
            .ToListAsync(ct);

        var codeById = namespaces.ToDictionary(n => n.Id, n => n.Code);
        return rows
            .Select(e => new EntryQueryResult(
                codeById[e.NamespaceId],
                e.Key,
                e.SourceText,
                e.Context,
                e.MaxLength,
                e.Translations
                    .OrderBy(t => t.Culture, StringComparer.OrdinalIgnoreCase)
                    .Select(t => new EntryTranslationResult(t.Culture, t.Text, t.Status, t.ReviewComment))
                    .ToList()))
            .OrderBy(r => r.Namespace, LinguaKeys.Comparer)
            .ThenBy(r => r.Key, LinguaKeys.Comparer)
            .ToList();
    }

    /// <summary>首段个数不超过该值时，按首段逐个精确查询；超过时一次性加载涉及命名空间的全部 Key（比几十次往返更快）。</summary>
    private const int PathSegmentQueryThreshold = 32;

    /// <summary>路径段逐段忽略大小写比较（与 <see cref="LinguaKeys"/> 的口径一致）。</summary>
    private static bool StartsWithSegments(string[] longer, string[] prefix) =>
        longer.Length >= prefix.Length
        && ((ReadOnlySpan<string>)longer.AsSpan(0, prefix.Length)).SequenceEqual(prefix, LinguaKeys.Comparer);

    /// <summary>
    /// 加载可能与候选词条产生键路径冲突的已有词条 (命名空间编码, Key)：
    /// 项目自有命名空间 + 项目继承的共享命名空间（<paramref name="projectId"/> 为 null 时只看共享命名空间池）。
    /// <para>
    /// 命名空间（量很小）先整体读出，再按「命名空间路径」与「候选完整路径」的关系在内存里分流，只对真正可能冲突的部分读词条表：
    /// </para>
    /// <list type="bullet">
    /// <item>命名空间路径是候选路径的前缀（含根命名空间）：只读该命名空间里「与候选同一个下一段」的 Key
    /// （<c>lower(key) = 段 OR lower(key) LIKE '段.%' OR lower(key) LIKE '段:%'</c>，全部忽略大小写），不会把整个命名空间读进内存；</item>
    /// <item>候选路径是命名空间路径的前缀（候选值压在整个命名空间之上，如根 Key <c>Confirm</c> 对命名空间 <c>Confirm</c>）：
    /// 只要该命名空间有词条就冲突，每个命名空间只取一个代表 Key（聚合查询）；</item>
    /// <item>两条路径互不为前缀：不可能冲突，不读。</item>
    /// </list>
    /// </summary>
    private static async Task<List<(string Namespace, string Key)>> LoadPathRelatedEntriesAsync(
        LinguaDbContext db,
        Guid? projectId,
        List<string> sharedCodes,
        IReadOnlyCollection<(string Namespace, string Key)> candidates,
        CancellationToken ct)
    {
        var result = new List<(string Namespace, string Key)>();
        var candidatePaths = candidates
            .Select(c => JsonBundleConverter.ToPathSegments(c.Namespace, c.Key))
            .Where(p => p.Length > 0)
            .ToList();
        if (candidatePaths.Count == 0)
        {
            return result;
        }

        var foldedSharedCodes = LinguaKeys.FoldAll(sharedCodes);
        var namespaceQuery = db.TranslationNamespaces.AsNoTracking();
        namespaceQuery = projectId is { } scopeId
            ? namespaceQuery.Where(n => n.ProjectId == scopeId || (n.IsShared && foldedSharedCodes.Contains(n.Code.ToLower())))
            : namespaceQuery.Where(n => n.ProjectId == null && n.IsShared);
        var namespaceRows = await namespaceQuery
            .Select(n => new { n.Id, n.Code })
            .ToListAsync(ct);

        var codes = new Dictionary<Guid, string>();
        // 命名空间 → 需要读取的「下一段」集合（命名空间路径是候选路径的前缀）
        var nextSegments = new Dictionary<Guid, HashSet<string>>();
        // 候选路径整体压在这些命名空间之上：只需知道它们有没有词条
        var coveredIds = new HashSet<Guid>();

        foreach (var row in namespaceRows)
        {
            var nsPath = JsonBundleConverter.ToPathSegments(row.Code, "");
            codes[row.Id] = row.Code ?? string.Empty;

            foreach (var path in candidatePaths)
            {
                if (StartsWithSegments(nsPath, path))
                {
                    // 候选路径 ≤ 命名空间路径：候选若是一个值，就压在命名空间下所有词条之上
                    coveredIds.Add(row.Id);
                }
                else if (StartsWithSegments(path, nsPath))
                {
                    // 命名空间路径是候选路径的真前缀（根命名空间的 nsPath 为空）：只可能与「下一段相同」的 Key 冲突
                    if (!nextSegments.TryGetValue(row.Id, out var set))
                    {
                        nextSegments[row.Id] = set = new HashSet<string>(LinguaKeys.Comparer);
                    }

                    set.Add(path[nsPath.Length]);
                }
            }
        }

        if (coveredIds.Count > 0)
        {
            var ids = coveredIds.ToList();
            var representatives = await db.TranslationEntries
                .AsNoTracking()
                .Where(e => ids.Contains(e.NamespaceId))
                .GroupBy(e => e.NamespaceId)
                .Select(g => new { NamespaceId = g.Key, Key = g.Min(e => e.Key)! })
                .ToListAsync(ct);
            result.AddRange(representatives.Select(r => (codes[r.NamespaceId], r.Key)));
        }

        if (nextSegments.Count == 0)
        {
            return result;
        }

        var distinctSegments = nextSegments.Values.SelectMany(s => s).Distinct(LinguaKeys.Comparer).ToList();
        if (distinctSegments.Count > PathSegmentQueryThreshold)
        {
            var ids = nextSegments.Keys.ToList();
            var rows = await db.TranslationEntries
                .AsNoTracking()
                .Where(e => ids.Contains(e.NamespaceId))
                .Select(e => new { e.NamespaceId, e.Key })
                .ToListAsync(ct);
            result.AddRange(rows.Select(r => (codes[r.NamespaceId], r.Key)));
            return result;
        }

        foreach (var segment in distinctSegments)
        {
            var ids = nextSegments.Where(kv => kv.Value.Contains(segment)).Select(kv => kv.Key).ToList();
            // 忽略大小写：Key 与段都折成小写再比，才能命中 lower(key) 表达式索引
            var segmentFold = LinguaKeys.Fold(segment);
            var dotPrefix = segmentFold + ".";
            var colonPrefix = segmentFold + ":";
            var rows = await db.TranslationEntries
                .AsNoTracking()
                .Where(e => ids.Contains(e.NamespaceId)
                            && (e.Key.ToLower() == segmentFold
                                || e.Key.ToLower().StartsWith(dotPrefix)
                                || e.Key.ToLower().StartsWith(colonPrefix)))
                .Select(e => new { e.NamespaceId, e.Key })
                .ToListAsync(ct);
            result.AddRange(rows.Select(r => (codes[r.NamespaceId], r.Key)));
        }

        return result;
    }

    /// <summary>
    /// 本次导入涉及的键路径冲突：导入落库后，在与导入词条首段相关的已有词条里找冲突，只保留牵涉到本次导入词条的那些
    /// （存量里与本次导入无关的历史冲突不在导入结果里重复提示，发布门禁自会处理）。
    /// </summary>
    private static async Task<(IReadOnlyList<string> Descriptions, int Total)> DetectImportPathConflictsAsync(
        LinguaDbContext db,
        Guid projectId,
        List<string> sharedCodes,
        IReadOnlyList<(string Namespace, string Key, string Value)> imported,
        CancellationToken ct)
    {
        var candidates = imported.Select(i => (i.Namespace, i.Key)).ToHashSet(LinguaKeys.EntryComparer);
        var related = await LoadPathRelatedEntriesAsync(db, projectId, sharedCodes, candidates, ct);
        var conflicts = JsonBundleConverter.DetectPathConflicts(related)
            .Where(c => c.ValueClaims.Concat(c.BranchClaims).Any(candidates.Contains))
            .ToList();

        return (
            conflicts.Take(PublishChecker.PathConflictReportLimit).Select(PublishChecker.DescribeConflict).ToList(),
            conflicts.Count);
    }

    /// <summary>
    /// 导入文件内「仅大小写不同」的重复词条：(命名空间, Key) 忽略大小写后相同、但写法不同的几项在导入时会合并成同一个词条
    /// （后出现的覆盖先出现的），用一句话列出来，让维护者知道文件里有不一致的写法。完全相同的重复项不在此列。
    /// </summary>
    private static List<string> FindCaseOnlyDuplicates(IReadOnlyList<(string Namespace, string Key, string Value)> parsed)
    {
        var groups = new Dictionary<(string Namespace, string Key), List<string>>(LinguaKeys.EntryComparer);
        foreach (var (ns, key, _) in parsed)
        {
            if (!groups.TryGetValue((ns, key), out var spellings))
            {
                groups[(ns, key)] = spellings = [];
            }

            var spelling = string.IsNullOrEmpty(ns) ? key : $"{ns}.{key}";
            if (!spellings.Contains(spelling, StringComparer.Ordinal))
            {
                spellings.Add(spelling);
            }
        }

        return groups.Values
            .Where(spellings => spellings.Count > 1)
            .Select(spellings => $"{string.Join(" / ", spellings.Select(s => $"\"{s}\""))} 仅大小写不同，按同一个词条导入")
            .ToList();
    }

    /// <summary>
    /// 缺词词条缺省的上下文说明：带上「是哪个语种的请求触发的上报」，让维护者看得出缺词发生在哪个语种。
    /// 语种来自外部请求，只接受形如 <c>en-US</c> 的安全片段（字母 / 数字 / 连字符 / 下划线，长度 ≤ 35），其余一律不写，避免把任意文本落进库。
    /// </summary>
    private static string MissingKeyContext(string? culture)
    {
        const string baseText = "由客户端开发环境自动上报的缺失词条";
        var tag = culture?.Trim();
        return !string.IsNullOrEmpty(tag)
               && tag.Length <= 35
               && tag.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            ? $"{baseText}（请求语种：{tag}）"
            : baseText;
    }

    public async Task<GlossaryTerm> SaveGlossaryTermAsync(GlossaryTerm term, CancellationToken ct = default)
    {
        var sourceTerm = term.SourceTerm?.Trim();
        if (string.IsNullOrEmpty(sourceTerm))
        {
            throw new GlossaryValidationException("源术语不能为空。");
        }

        // 规范化目标译法 / 可接受变体 / 禁用译法：去空白、去空值、去重；DNT 术语不保留任何目标侧约束
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var variants = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var forbidden = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!term.DoNotTranslate)
        {
            foreach (var (culture, text) in term.TargetTranslations)
            {
                if (!string.IsNullOrWhiteSpace(culture) && !string.IsNullOrWhiteSpace(text))
                {
                    targets[culture.Trim()] = text.Trim();
                }
            }

            variants = CleanWordLists(term.AcceptedVariants);
            forbidden = CleanWordLists(term.ForbiddenTranslations);

            if (targets.Count == 0 && forbidden.Count == 0)
            {
                throw new GlossaryValidationException(
                    $"术语 \"{sourceTerm}\" 未勾选「禁止翻译」，请至少填写一个目标语种的标准译法或禁用译法，否则该术语不会产生任何约束。");
            }

            // 可接受变体只在有标准译法的语种里有意义（它是「标准译法的替代写法」）
            foreach (var culture in variants.Keys.Where(c => !targets.ContainsKey(c)).ToList())
            {
                variants.Remove(culture);
            }

            // 禁用译法不能与标准译法 / 变体冲突，否则任何译文都会违规
            foreach (var (culture, banned) in forbidden)
            {
                targets.TryGetValue(culture, out var standard);
                variants.TryGetValue(culture, out var accepted);
                var clash = banned.FirstOrDefault(w =>
                    string.Equals(w, standard, StringComparison.OrdinalIgnoreCase) ||
                    (accepted?.Any(a => string.Equals(a, w, StringComparison.OrdinalIgnoreCase)) ?? false));
                if (clash is not null)
                {
                    throw new GlossaryValidationException(
                        $"[{culture}] 的禁用译法 \"{clash}\" 与标准译法 / 可接受变体相同，请先从其中一边移除。");
                }
            }
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // 同一作用域（全局或同一项目）内 SourceTerm 不允许重复（忽略大小写）
        var sameScope = await db.GlossaryTerms
            .Where(g => g.ProjectId == term.ProjectId && g.Id != term.Id)
            .ToListAsync(ct);
        if (sameScope.Any(g => string.Equals(g.SourceTerm.Trim(), sourceTerm, StringComparison.OrdinalIgnoreCase)))
        {
            throw new GlossaryValidationException(
                $"当前作用域下已存在术语 \"{sourceTerm}\"，请直接编辑已有术语，避免出现相互冲突的译法。");
        }

        term.SourceTerm = sourceTerm;
        term.TargetTranslations = targets;
        term.AcceptedVariants = variants;
        term.ForbiddenTranslations = forbidden;

        var existing = await db.GlossaryTerms.FirstOrDefaultAsync(g => g.Id == term.Id, ct);
        if (existing is null)
        {
            db.GlossaryTerms.Add(term);
        }
        else
        {
            existing.ProjectId = term.ProjectId;
            existing.SourceTerm = term.SourceTerm;
            existing.Description = term.Description;
            existing.DoNotTranslate = term.DoNotTranslate;
            existing.CaseSensitive = term.CaseSensitive;
            existing.TargetTranslations = new Dictionary<string, string>(targets, StringComparer.OrdinalIgnoreCase);
            existing.AcceptedVariants = CopyWordLists(variants);
            existing.ForbiddenTranslations = CopyWordLists(forbidden);
        }

        await SaveAsync(db, ct);
        return existing ?? term;
    }

    private static Dictionary<string, List<string>> CleanWordLists(Dictionary<string, List<string>>? source)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (culture, words) in source ?? [])
        {
            var cleaned = (words ?? [])
                .Select(w => w?.Trim() ?? string.Empty)
                .Where(w => w.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (!string.IsNullOrWhiteSpace(culture) && cleaned.Count > 0)
            {
                result[culture.Trim()] = cleaned;
            }
        }

        return result;
    }

    private static Dictionary<string, List<string>> CopyWordLists(Dictionary<string, List<string>> source) =>
        source.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.OrdinalIgnoreCase);

    public async Task DeleteGlossaryTermAsync(Guid termId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.GlossaryTerms.FirstOrDefaultAsync(g => g.Id == termId, ct);
        if (existing is not null)
        {
            db.GlossaryTerms.Remove(existing);
            await SaveAsync(db, ct);
        }
    }

    public async Task<IReadOnlyList<GlossaryTerm>> GetGlossaryTermsAsync(Guid? projectId = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.GlossaryTerms
            .Where(g => g.ProjectId == null || g.ProjectId == projectId)
            .ToListAsync(ct);

        // 项目术语完整覆盖同名（忽略大小写）的全局术语
        return EffectiveGlossary(rows);
    }

    public async Task<IReadOnlyList<GlossaryTerm>> GetGlossaryTermsByScopeAsync(Guid? projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.GlossaryTerms
            .Where(g => g.ProjectId == projectId)
            .ToListAsync(ct);

        return rows
            .OrderBy(g => g.SourceTerm, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<TranslationLayer>> BuildTranslationLayersAsync(
        string projectCode,
        string targetCulture,
        PublishContentMode? contentMode = null,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects
            .Include(p => p.Namespaces)
                .ThenInclude(n => n.Entries)
                    .ThenInclude(e => e.Translations)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Code == projectCode, ct)
            ?? throw new InvalidOperationException($"Project '{projectCode}' not found.");

        var sharedCodes = LinguaKeys.FoldAll(project.SharedNamespaceCodes);
        var sharedNamespaces = await db.TranslationNamespaces
            .Where(n => n.IsShared && sharedCodes.Contains(n.Code.ToLower()))
            .Include(n => n.Entries)
                .ThenInclude(e => e.Translations)
            .AsSplitQuery()
            .ToListAsync(ct);

        return TranslationLayerBuilder.Build(project, sharedNamespaces, targetCulture, contentMode);
    }

    /// <summary>保留产物内容（可回滚）的最近快照数；更早的快照只保留审计记录。</summary>
    public const int SnapshotContentRetention = 30;

    public async Task<PublishPolicy> SavePublishPolicyAsync(string projectCode, PublishPolicy policy, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Code == projectCode, ct)
            ?? throw new InvalidOperationException($"Project '{projectCode}' not found.");

        project.PublishPolicy = policy.Clone().Normalized();
        await SaveAsync(db, ct);
        return project.PublishPolicy;
    }

    public async Task RecordPublishSnapshotAsync(PublishSnapshot snapshot, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // 快照入库与内容清理必须一起成功：清理失败会让 Content 无界增长，入库失败则丢版本记录
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        snapshot.ContentSize = snapshot.Content?.Length ?? 0;
        db.PublishSnapshots.Add(snapshot);

        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == snapshot.ProjectId, ct);
        if (project is not null)
        {
            project.LastPublishedAt = snapshot.PublishedAt;
            project.LastPublishedVersionHash = snapshot.VersionHash;
        }

        await SaveAsync(db, ct);

        // 只保留最近 N 次快照的产物内容，更早的清空内容（审计记录仍在）
        var stale = await db.PublishSnapshots
            .Where(s => s.ProjectId == snapshot.ProjectId && s.ContentSize > 0)
            .OrderByDescending(s => s.PublishedAt)
            .Skip(SnapshotContentRetention)
            .ToListAsync(ct);
        if (stale.Count > 0)
        {
            foreach (var old in stale)
            {
                old.Content = null;
                old.ContentSize = 0;
            }

            await SaveAsync(db, ct);
        }

        await transaction.CommitAsync(ct);
        InvalidateDataCache();
    }

    public async Task<PublishSnapshotPage> GetPublishSnapshotPageAsync(
        string projectCode, int skip = 0, int take = 20, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var query = db.PublishSnapshots.Where(s => s.Project!.Code == projectCode);

        // 总数与列表分开查：分页器要算页数，不能靠「本页条数 < take」推断是否最后一页
        var total = await query.CountAsync(ct);

        // 不加载 Content 大字段；时间相同时按 Id 兜底排序，保证翻页不漏行、不重复
        var items = await query
            .OrderByDescending(s => s.PublishedAt)
            .ThenByDescending(s => s.Id)
            .Skip(Math.Max(0, skip))
            .Take(Math.Clamp(take, 1, 200))
            .Select(s => new PublishSnapshot
            {
                Id = s.Id,
                ProjectId = s.ProjectId,
                VersionHash = s.VersionHash,
                ReleaseNote = s.ReleaseNote,
                PublishedAt = s.PublishedAt,
                EntryCount = s.EntryCount,
                PublishedCultures = s.PublishedCultures,
                Kind = s.Kind,
                RollbackOfSnapshotId = s.RollbackOfSnapshotId,
                Forced = s.Forced,
                ForceReason = s.ForceReason,
                GateSummary = s.GateSummary,
                ContentSize = s.ContentSize
            })
            .ToListAsync(ct);

        return new PublishSnapshotPage(items, total);
    }

    public async Task<IReadOnlyList<PublishSnapshot>> GetPublishSnapshotsAsync(string projectCode, int take = 30, CancellationToken ct = default) =>
        (await GetPublishSnapshotPageAsync(projectCode, skip: 0, take: take, ct)).Items;

    public async Task<PublishSnapshot?> GetPublishSnapshotAsync(string projectCode, Guid snapshotId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.PublishSnapshots
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Project!.Code == projectCode && s.Id == snapshotId, ct);
    }

    public async Task<PublishSnapshot?> GetLatestPublishSnapshotWithContentAsync(string projectCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.PublishSnapshots
            .AsNoTracking()
            .Where(s => s.Project!.Code == projectCode && s.ContentSize > 0)
            .OrderByDescending(s => s.PublishedAt)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// 统一提交入口：把数据库并发令牌冲突翻译成可直接展示给用户的异常。
    /// 不做自动重试——管理后台写频率低，自动重试只会掩盖真实冲突，且与这里显式开启的事务语义冲突。
    /// 成功提交即让全部读缓存失效（写路径的唯一汇总点）。
    /// <para>
    /// 失效必须发生在「事务提交之后」：存在显式事务时，SaveChanges 的结果对其他连接还不可见，
    /// 此时失效会让并发读把旧数据以新版本号缓存起来。所以显式事务内这里不失效，
    /// 由开启事务的方法在 <c>CommitAsync</c> 之后调用 <see cref="InvalidateDataCache"/>。
    /// </para>
    /// </summary>
    private async Task SaveAsync(LinguaDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            if (db.Database.CurrentTransaction is null)
            {
                InvalidateDataCache();
            }
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new LinguaConcurrencyException("数据已被其他会话修改，请刷新页面后重试。", ex);
        }
    }
}
