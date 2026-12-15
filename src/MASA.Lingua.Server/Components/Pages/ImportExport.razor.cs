using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Localization;
using MASA.Lingua.Core.Publishing;
using MASA.Lingua.Server.Services;

namespace MASA.Lingua.Server.Components.Pages;

public partial class ImportExport
{
    /// <summary>页签：发布（默认）/ 导入 / 历史 / 分发。低频内容不再与主操作平铺在一屏里。</summary>
    private enum ReleaseTab { Publish, Import, History, Distribution }

    private ReleaseTab _tab = ReleaseTab.Publish;

    private bool _policyDrawer;

    /// <summary>项目元数据用轻量概览：页面只需要语种 / 策略 / 最近发布结果，不为读几个字段加载全部词条。</summary>
    private List<ProjectOverview> _projects = [];
    private string _importCulture = "zh-CN";
    private string _previewCulture = "zh-CN";
    private string _previewEtag = "—";
    private string _previewJsonContent = "";
    // 提示状态由 LinguaPageBase 提供（_statusMessage / _statusIsError / ShowStatusError）
    private bool _isBusy;

    // _isLoading（加载骨架标记）来自 LinguaPageBase。

    private bool _publishAfterImport;

    /// <summary>一份已导入完成的结果：展示名（文件名或「粘贴」）+ 服务端返回。</summary>
    private sealed record ImportOutcome(string Name, JsonImportResult Result);

    /// <summary>一次导入里的一份内容：展示名 + 语种 + UTF-8 内容，已按导入顺序排好。</summary>
    private sealed record ImportJob(string Name, string Culture, byte[] Bytes);

    private string _jsonText = "{\n  \"checkout\": {\n    \"couponPlaceholder\": \"请输入优惠券码\",\n    \"payNow\": \"立即支付 {amount} 元\"\n  }\n}";

    private ProjectOverview? Project =>
        Scope.IsShared ? null : _projects.FirstOrDefault(p => p.Code == Scope.ProjectCode);

    /// <summary>页头摘要里的「草稿」状态：尚未发布 / 有新改动 / 与线上一致（检查报告未回来前留空）。</summary>
    private string DraftStateLabel => _diff switch
    {
        null => "—",
        { NeverPublished: true } => "尚未发布过",
        { HasChanges: true } diff => $"比线上新 {diff.ChangedKeyCount} 条",
        _ => "与线上一致"
    };

    private static string GateLabel(PublishCheckReport report) =>
        report.CanPublish ? "门禁通过" : $"阻断 {report.Blockers.Count} 项";

    /// <summary>门禁未过且没有勾选强制发布时不能点发布：直接禁用比让用户点下去再吃一次错误更清楚。</summary>
    private bool PublishDisabled => _isBusy || (_report is { CanPublish: false } && !_forcePublish);

    private string PublishTitle => _report is { CanPublish: false } && !_forcePublish
        ? "未通过发布前检查：到「发布」页签处理阻断问题，或勾选强制发布并填写原因"
        : "过发布门禁后生成各语种语言包，并通过 SSE 通知业务端重新同步";

    /// <summary>
    /// 导入语种下拉里除 ICU 目录外必须可选的代码：项目已支持的语种 + 默认语种。
    /// 这些可能是真实存在但 ICU 不枚举的代码（如 zh-CN），漏了就没法导入到它们名下。
    /// <para>
    /// 缓存为字段、随 <see cref="ReloadAsync"/> 重建：CultureSelect 靠「集合实例是否同一份」判断要不要
    /// 重建约 900 项的候选来源，每次渲染现算现建新集合会让那份缓存永远失效。
    /// </para>
    /// </summary>
    private IReadOnlyCollection<string> _importCultureCandidates = [LinguaCultures.DefaultSourceCulture];

    private IReadOnlyCollection<string> ImportCultureCandidates => _importCultureCandidates;

    // 加载守卫（_loadVersion / _disposed / _isLoading / NextLoadVersion / IsCurrent / EndLoad）来自 LinguaPageBase。

    protected override async Task OnInitializedAsync()
    {
        Scope.Changed += OnScopeChanged;
        try
        {
            await ReloadAsync(resetCultures: true);
        }
        catch (Exception ex)
        {
            ShowStatusError($"加载发布数据失败：{ex.Message}");
        }
    }

    protected override void OnDisposing()
    {
        Scope.Changed -= OnScopeChanged;
    }

    /// <summary>切页签：不重载数据，只有「分发」在首次打开时才去编译预览（见 <see cref="EnsurePreviewAsync"/>）。</summary>
    private async Task SelectTabAsync(ReleaseTab tab)
    {
        _tab = tab;
        _rollbackConfirmId = null;

        if (tab != ReleaseTab.Distribution)
        {
            return;
        }

        // 先把页签切过去再编译产物：否则点击后要等整个 bundle 编译完页面才有反应
        StateHasChanged();
        await EnsurePreviewAsync();
    }

    private void OpenPolicyDrawer() => _policyDrawer = true;

    private void ClosePolicyDrawer() => _policyDrawer = false;

    /// <summary>
    /// 顶栏切换项目：先清掉上一个项目的发布状态、立即显示加载骨架，
    /// 数据到位后一次性渲染新项目内容——避免切换期间长时间停留在旧数据上。
    /// fire-and-forget 的事件回调：异常在这里接住并落到状态栏，否则会变成未观察异常静默丢失、页面停在加载态。
    /// </summary>
    private void OnScopeChanged() => _ = InvokeAsync(async () =>
    {
        if (_disposed)
        {
            return;
        }

        _statusMessage = null;
        ClearFiles();
        _forcePublish = false;
        _forceReason = "";
        _policyDrawer = false;
        _tab = ReleaseTab.Publish;
        _report = null;
        _diff = null;
        _history = [];
        _historyTotalCount = 0;
        _historyPageIndex = 0;
        _adoption = AdoptionSummary.Empty;
        _previewEtag = "—";
        _previewJsonContent = "";
        _previewTruncated = false;
        _previewLoaded = false;
        _isLoading = true;
        StateHasChanged();
        try
        {
            await ReloadAsync(resetCultures: true);
        }
        catch (Exception ex)
        {
            ShowStatusError($"加载 {Scope.ProjectCode} 的发布数据失败：{ex.Message}");
            if (!_disposed)
            {
                StateHasChanged();
            }
        }
    });

    /// <summary>项目的默认导入语种与预览语种：导入取项目默认语种；预览优先默认语种，其次第一个支持的语种。</summary>
    private static (string Import, string Preview) CultureDefaults(ProjectOverview? project) =>
        project is null
            ? ("zh-CN", "zh-CN")
            : (project.DefaultCulture,
                project.SupportedCultures.Contains(project.DefaultCulture)
                    ? project.DefaultCulture
                    : project.SupportedCultures.FirstOrDefault() ?? "zh-CN");

    /// <summary>单个导入文件的大小上限。文件内容只留在服务端，不回显进文本框（见 <see cref="PendingImportFile"/>）。</summary>
    private const int MaxImportFileBytes = 5 * 1024 * 1024;

    /// <summary>一次最多选几个文件：每个语种一个文件，实际远用不到这么多；上限只是防止误选整个目录。</summary>
    private const int MaxImportFiles = 30;

    /// <summary>所选文件的总大小上限：文件内容在服务端内存里一直留到导入完成或被清掉，总量要有界。</summary>
    private const int MaxTotalImportBytes = 30 * 1024 * 1024;

    /// <summary>
    /// 文本框粘贴上限（字符）。粘贴的内容失焦时会整段回传服务端，而 SignalR 单条消息有大小上限
    /// （Program.cs 里配置为 1MB）：25 万字符按 UTF-8 最坏 3 字节算也不到 1MB。更大的 JSON 请走文件选择。
    /// </summary>
    private const int PasteMaxChars = 250_000;

    /// <summary>
    /// 已选择的一个文件。内容（UTF-8 字节）只留在服务端：以前读成字符串塞进文本框，最大 5MB 的文本会经 SignalR
    /// 整段下发到浏览器，用户再编辑失焦时又整段回传，超过默认 32KB 的接收上限会直接断开电路。
    /// 现在页面只显示文件名、语种与大小。有文件时导入以文件为准；点「改用文本框」清掉。
    /// </summary>
    /// <param name="name">文件名（展示用）。</param>
    /// <param name="bytes">UTF-8 内容。</param>
    /// <param name="culture">语种：从文件名识别（见 <see cref="ImportFilePlanner.DetectCulture"/>），识别不出来为 null，由用户在列表里选。</param>
    private sealed class PendingImportFile(string name, byte[] bytes, string? culture)
    {
        public string Name { get; } = name;

        public byte[] Bytes { get; } = bytes;

        public string? Culture { get; set; } = culture;
    }

    /// <summary>已选择的文件（选择顺序）；真正的导入顺序见 <see cref="FilePlan"/>。</summary>
    private readonly List<PendingImportFile> _pendingFiles = [];

    /// <summary>InputFile 的重建键：清掉已选文件时换键，强制浏览器端的文件选择框一并复位。</summary>
    private int _fileInputKey;

    /// <summary>
    /// 选择文件（可多选）：读成 UTF-8 字节留在服务端，语种取自文件名。重新选择会替换上一次的选择，与原生文件框一致。
    /// </summary>
    private async Task OnFilesSelectedAsync(InputFileChangeEventArgs e)
    {
        IReadOnlyList<IBrowserFile> picked;
        try
        {
            picked = e.GetMultipleFiles(MaxImportFiles);
        }
        catch (InvalidOperationException)
        {
            // 选的文件数超过上限：GetMultipleFiles 会抛，不接住会让整个电路报错
            ClearFiles();
            ShowStatusError($"一次最多选择 {MaxImportFiles} 个文件，每个语种一个文件即可。");
            return;
        }

        var loaded = new List<PendingImportFile>(picked.Count);
        var totalBytes = 0;
        try
        {
            foreach (var file in picked)
            {
                await using var stream = file.OpenReadStream(maxAllowedSize: MaxImportFileBytes);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var bytes = Encoding.UTF8.GetBytes(await reader.ReadToEndAsync());

                totalBytes += bytes.Length;
                if (totalBytes > MaxTotalImportBytes)
                {
                    throw new IOException($"所选文件合计超过 {MaxTotalImportBytes / 1024 / 1024} MB，请分批导入。");
                }

                // 文件名里带语种时自动识别（如 en-US.json、app.zh-CN.json），识别不出来留空由用户选
                loaded.Add(new PendingImportFile(file.Name, bytes, ImportFilePlanner.DetectCulture(file.Name)));
            }
        }
        catch (IOException ex)
        {
            // 超过大小上限等：OpenReadStream / 读取抛出的 IOException 不接住会让整个电路报错
            ClearFiles();
            ShowStatusError($"读取文件失败：{ex.Message}");
            return;
        }

        _pendingFiles.Clear();
        _pendingFiles.AddRange(loaded);
        _statusMessage = null;
    }

    /// <summary>导入语种下拉：选中即用，不需要额外的「确认」动作。</summary>
    private void OnImportCultureChanged(string culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return;
        }

        _importCulture = culture;
        _statusMessage = null;
    }

    /// <summary>
    /// 默认语种下拉（项目还没有词条时才能改）：选中即用。
    /// 导入语种（粘贴导入）如果一直跟着默认语种、没被用户改过，就跟着换——最常见的下一步就是导入默认语种的文件。
    /// </summary>
    private void OnImportDefaultCultureChanged(string culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return;
        }

        if (string.Equals(_importCulture, _importDefaultCulture, StringComparison.OrdinalIgnoreCase))
        {
            _importCulture = culture;
        }

        _importDefaultCulture = culture;
        _statusMessage = null;
    }

    /// <summary>列表里改某个文件的语种（文件名识别不出来，或识别错了）。</summary>
    private void OnFileCultureChanged(PendingImportFile file, string culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return;
        }

        file.Culture = culture;
        _statusMessage = null;
    }

    private void RemoveFile(PendingImportFile file)
    {
        if (_pendingFiles.Remove(file))
        {
            // 列表以页面状态为准：让浏览器端的文件选择框一并复位，否则它还显示着原来那批文件，
            // 用户再选同一批文件（比如改完内容重选）时浏览器认为没有变化、不会触发 change
            _fileInputKey++;
        }

        _statusMessage = null;
    }

    /// <summary>清掉所有已选文件（改用文本框 / 切换项目 / 导入完成后释放内存）。</summary>
    private void ClearFiles()
    {
        _pendingFiles.Clear();
        _fileInputKey++;
    }

    private static string FormatSize(int bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1024d / 1024d:0.#} MB" : $"{Math.Max(1, bytes / 1024)} KB";

    /// <summary>
    /// 导入时实际生效的默认语种：项目已有词条就是项目当前的默认语种（只读）；
    /// 还没有词条则是用户在导入页选的 <see cref="_importDefaultCulture"/>，会随第一次导入一起写入项目。
    /// </summary>
    private string EffectiveDefaultCulture =>
        Project is { HasEntries: true } project ? project.DefaultCulture : _importDefaultCulture;

    /// <summary>
    /// 导入页「默认语种」下拉的当前值。切换项目时重置为项目的默认语种；
    /// 项目还没有词条时用户的选择在保存策略 / 失败重试等刷新里保留，有词条后一律以项目为准。
    /// </summary>
    private string _importDefaultCulture = LinguaCultures.DefaultSourceCulture;

    /// <summary>当前选择文件的导入计划（顺序 + 需先解决的问题），随选择与语种改动即时重算（最多 30 项，开销可忽略）。</summary>
    private ImportPlan FilePlan => ImportFilePlanner.Plan(
        [.. _pendingFiles.Select(f => new ImportFileInfo(f.Name, f.Culture))],
        EffectiveDefaultCulture);

    /// <summary>按导入顺序列出已选文件（含 1 起始的序号）：默认语种的文件在最前。</summary>
    private IEnumerable<(PendingImportFile File, int Position)> OrderedPendingFiles =>
        FilePlan.Order.Select((index, position) => (_pendingFiles[index], position + 1));

    private bool IsDefaultFile(PendingImportFile file) =>
        string.Equals(file.Culture, EffectiveDefaultCulture, StringComparison.OrdinalIgnoreCase);

    /// <summary>「导入」按钮能否提交：选了文件就必须语种齐全且不重复；没选文件走文本框，内容为空时点了也只是无事发生。</summary>
    private bool CanSubmitImport => _pendingFiles.Count == 0 || FilePlan.CanImport;

    /// <summary>
    /// 项目还没有词条、而这次导入不含默认语种的内容时的提示：源文案暂时为空，校验会延后到补导入默认语种时。
    /// 已有词条的项目默认语种的文案多半已在库里，不提示。
    /// </summary>
    private string? SourceMissingHint
    {
        get
        {
            if (Project is not { HasEntries: false })
            {
                return null;
            }

            var includesDefault = _pendingFiles.Count > 0
                ? FilePlan.IncludesDefaultCulture
                : string.Equals(_importCulture, _importDefaultCulture, StringComparison.OrdinalIgnoreCase);
            if (includesDefault)
            {
                return null;
            }

            return $"这次导入不含默认语种 {_importDefaultCulture} 的内容：词条的源文案暂时为空，占位符 / 长度 / 术语校验要等补导入 {_importDefaultCulture} 之后才会进行；" +
                   "补导入时已导入的译文保持「已审核」，不会被标成待复核，先导入哪个语种都可以。" +
                   $"如果源语言其实不是 {_importDefaultCulture}，请先在上方改默认语种。";
        }
    }

    /// <summary>按导入顺序整理出要提交的内容：选了文件按计划顺序，否则是文本框里的 JSON。没有可导入内容返回空列表。</summary>
    private List<ImportJob> BuildImportJobs()
    {
        if (_pendingFiles.Count > 0)
        {
            var plan = FilePlan;
            return plan.CanImport
                ? [.. plan.Order.Select(i => new ImportJob(_pendingFiles[i].Name, _pendingFiles[i].Culture!, _pendingFiles[i].Bytes))]
                : [];
        }

        return string.IsNullOrWhiteSpace(_jsonText)
            ? []
            : [new ImportJob("粘贴的 JSON", _importCulture, Encoding.UTF8.GetBytes(_jsonText))];
    }

    /// <summary>
    /// 导入：选了文件按计划顺序（默认语种在最前）逐个导入，否则导入文本框里的 JSON。
    /// <para>
    /// 每个文件是一次独立的服务端导入（各自一次提交）：中途某个文件失败就停下，已导入的保留、
    /// 失败的与之后的留在列表里，修正后可直接再导入；全部成功后才按「导入后立即发布」发布一次。
    /// 顺序不再影响结果（服务端会在补齐源文案时只重置基线、不把已导入的译文标成待复核），
    /// 默认语种排最前只是让其它语种导入时就能用源文案做校验。
    /// </para>
    /// </summary>
    private async Task ImportJsonAsync()
    {
        var project = Project;
        var jobs = BuildImportJobs();
        if (project is null || jobs.Count == 0)
        {
            return;
        }

        _isBusy = true;
        _statusMessage = null;
        var outcomes = new List<ImportOutcome>();
        var allImported = false;
        var shouldReload = false;
        var published = false;
        try
        {
            // 默认语种只随第一份内容提交：之后项目已经有词条，服务端会把相同值当空操作，也没必要再带。
            // 第一份失败（服务端零写入）时不清掉它，重试时会再带上。
            string? defaultCulture = project.HasEntries ? null : EffectiveDefaultCulture;
            try
            {
                foreach (var job in jobs)
                {
                    var result = await Repository.ImportJsonBundleAsync(
                        project.Code, job.Culture, job.Bytes, defaultCulture: defaultCulture);
                    outcomes.Add(new ImportOutcome(job.Name, result));
                    defaultCulture = null;
                }

                allImported = true;
            }
            catch (DefaultCultureConflictException ex)
            {
                // 并发：页面打开后别处已经给这个项目导入了词条。服务端零写入；刷新让默认语种变成只读的当前值
                shouldReload = true;
                ShowStatusError(
                    $"项目已有词条，默认语种是 {ex.CurrentDefaultCulture}，不能在导入时改为 {defaultCulture}（已有词条的源文案不会随之迁移）。" +
                    "页面已刷新为当前默认语种，请确认后重新导入；如需调整默认语种，请到「词条矩阵 → 更多 → 语种设置」。");
            }
            catch (LinguaValidationException ex)
            {
                ShowStatusError(ImportFailureMessage(jobs, outcomes.Count, ex.Message));
            }
            catch (System.Text.Json.JsonException ex)
            {
                ShowStatusError(ImportFailureMessage(jobs, outcomes.Count, $"不是合法的 JSON：{ex.Message}"));
            }

            if (outcomes.Count == 0 && !shouldReload)
            {
                return; // 第一份就失败：服务端零写入，页面状态保持原样供修改后重试
            }

            // 文件来源：成功的从列表里拿掉（失败的与之后的留着重试），并复位浏览器端的文件选择框；
            // 全部成功时列表清空，文件内容也随之从服务端内存释放。
            if (_pendingFiles.Count > 0)
            {
                var imported = outcomes.Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
                if (_pendingFiles.RemoveAll(f => imported.Contains(f.Name)) > 0)
                {
                    _fileInputKey++;
                }
            }
            else if (outcomes.Count > 0)
            {
                _importCulture = outcomes[^1].Result.Culture;
            }

            if (allImported && _publishAfterImport)
            {
                var cultures = string.Join("、", outcomes.Select(o => o.Result.Culture));
                try
                {
                    await Publisher.PublishProjectAsync(
                        project.Code,
                        outcomes.Count == 1 ? $"导入 {cultures}.json 后发布" : $"导入 {cultures} 共 {outcomes.Count} 个文件后发布");
                    published = true;
                }
                catch (PublishBlockedException ex)
                {
                    ShowStatusError($"导入已写入草稿，但没有发布：{ex.Message}。");
                }
            }

            // 导入可能新增了语种、写入了默认语种：重新读取项目，让语种切换器、发布检查与预览同步
            if (outcomes.Count > 0)
            {
                _previewCulture = outcomes[0].Result.Culture;
            }

            _previewLoaded = false;
            await ReloadAsync(resetCultures: false);

            // 结果提示放在刷新之后：Toast 是右下角浮层，不会被页面重渲染顶掉。
            // 中途失败（只导入了前几个文件）不报「导入完成」，顶部状态栏已经说明了哪个文件没导入。
            if (allImported)
            {
                AnnounceImport(outcomes, published);
            }
        }
        finally
        {
            _isBusy = false;
        }
    }

    /// <summary>「草稿尚未发布」这类需要用户多读一眼的提示停留时长（毫秒）。</summary>
    private const int UnpublishedToastLifetimeMs = 6000;

    /// <summary>
    /// 导入成功的结果提示：右下角一行 Toast，自动消失，不在表单下方留常驻面板。
    /// <para>
    /// 明确区分「已发布上线」与「草稿尚未发布」：导入只写草稿，分发端点只对外提供已发布产物，
    /// 不说清楚会让用户以为导入完业务端就已经生效。
    /// </para>
    /// </summary>
    private void AnnounceImport(IReadOnlyList<ImportOutcome> outcomes, bool published)
    {
        if (outcomes.Count == 0)
        {
            return;
        }

        var added = outcomes.Sum(o => o.Result.AddedEntries);
        var updated = outcomes.Sum(o => o.Result.UpdatedTranslations);
        var text = published
            ? $"导入完成：新增 {added} 条，更新 {updated} 条译文，已发布上线。"
            : $"导入完成：新增 {added} 条，更新 {updated} 条译文。草稿尚未发布，点右上角「发布」后才对业务端生效。";

        // 只在计数 > 0 时追加最关键的一句，明细留给「发布前检查」
        var pathConflicts = outcomes.Sum(o => o.Result.PathConflictCount);
        if (pathConflicts > 0)
        {
            text += $"另有 {pathConflicts} 处键路径冲突，详见「发布前检查」。";
        }

        var caseDuplicates = outcomes.Sum(o => o.Result.CaseDuplicateCount);
        if (caseDuplicates > 0)
        {
            text += $"文件内有 {caseDuplicates} 处仅大小写不同的重复词条，已合并。";
        }

        var sourceUnknown = outcomes.Sum(o => o.Result.SourceUnknownEntries);
        if (sourceUnknown > 0)
        {
            text += $"{sourceUnknown} 条词条暂无源文案，校验待补。";
        }

        if (published)
        {
            Toasts.Success(text);
        }
        else
        {
            Toasts.Success(text, UnpublishedToastLifetimeMs);
        }

        // 默认语种变更是项目级状态变化：留在页面上（已有的错误提示优先，不覆盖）
        if (string.IsNullOrEmpty(_statusMessage) && outcomes.Any(o => o.Result.DefaultCultureChanged))
        {
            _statusMessage = $"项目默认语种已设为 {outcomes[^1].Result.DefaultCulture}。";
        }
    }

    /// <summary>多文件导入中途失败的提示：说明是哪个文件、已导入了几个、后面的没有导入。</summary>
    private static string ImportFailureMessage(IReadOnlyList<ImportJob> jobs, int importedCount, string reason)
    {
        if (jobs.Count == 1)
        {
            return reason;
        }

        var failed = jobs[importedCount];
        var remaining = jobs.Count - importedCount - 1;
        return $"导入「{failed.Name}」（{failed.Culture}）失败：{reason}" +
               $"已成功导入 {importedCount} 个文件，失败的文件{(remaining > 0 ? $"与之后的 {remaining} 个文件" : "")}没有导入，修正后可再次点击导入。";
    }

    private async Task SelectPreviewAsync(string culture)
    {
        _previewCulture = culture;
        try
        {
            var preview = await LoadPreviewAsync(Project?.Code, culture);
            if (_disposed)
            {
                return;
            }

            _previewLoaded = true;
            if (string.Equals(culture, _previewCulture, StringComparison.Ordinal))
            {
                ApplyPreview(preview); // 加载期间用户又点了别的语种：这份结果已过期
            }
        }
        catch (Exception ex)
        {
            ShowStatusError($"加载预览失败：{ex.Message}");
        }
    }

    /// <summary>「分发」页签首次打开时才编译预览：未打开时不把 MB 级产物读出来，也不往渲染树里塞 20K 字符。</summary>
    private async Task EnsurePreviewAsync()
    {
        if (_previewLoaded)
        {
            return;
        }

        var projectCode = Project?.Code;
        var culture = _previewCulture;
        try
        {
            var preview = await LoadPreviewAsync(projectCode, culture);
            if (_disposed)
            {
                return;
            }

            // 只有成功取回才记「已加载」：失败时下次切回页签会重试，而不是永远停在空预览
            _previewLoaded = true;
            if (string.Equals(culture, _previewCulture, StringComparison.Ordinal))
            {
                ApplyPreview(preview);
            }
        }
        catch (Exception ex)
        {
            ShowStatusError($"加载预览失败：{ex.Message}");
        }
    }

    private AdoptionSummary _adoption = AdoptionSummary.Empty;

    private void RefreshAdoption()
    {
        if (Project is { } project)
        {
            _adoption = Adoption.GetSummary(project.Code);
        }
    }

    private PublishCheckReport? _report;
    private DraftDiff? _diff;
    private IReadOnlyList<PublishSnapshot> _history = [];
    private bool _forcePublish;
    private string _forceReason = "";
    private Guid? _rollbackConfirmId;

    // ---- 发布历史分页：改页码 / 每页条数只重查历史这一块，不重跑发布概览与预览 ----
    private static readonly int[] HistoryPageSizeOptions = [10, 20, 50];
    private int _historyPageIndex; // 0 起始
    private int _historyPageSize = 20;
    private int _historyTotalCount;

    private int HistoryPageIndex => Math.Min(_historyPageIndex, Math.Max(0, HistoryTotalPages - 1));
    private int HistoryTotalPages => Math.Max(1, (int)Math.Ceiling(_historyTotalCount / (double)_historyPageSize));

    private PublishContentMode _policyContent = PublishContentMode.ApprovedAndAi;
    private int _policyMinCoverage;
    private bool _policyBlockErrors = true;
    private bool _policyBlockGlossary = true;
    private bool _policyBlockPathConflicts = true;

    private static string ContentModeLabel(PublishContentMode mode) => mode switch
    {
        PublishContentMode.ApprovedOnly => "仅已审核",
        PublishContentMode.ApprovedAndAi => "已审核 + AI 已译",
        _ => "全部"
    };

    /// <summary>导入 / 发布 / 回滚 / 保存策略后刷新：保留用户刚操作出的状态（如导入结果与预览语种），不重置语种默认值。</summary>
    private Task RefreshAllAsync() => ReloadAsync(resetCultures: false);

    /// <summary>
    /// 统一加载：轻量概览先到位（决定语种默认值），随后发布概览（检查+差异）、发布历史页、采用情况并行取回。
    /// 发布概览内部只做一次聚合加载（检查与差异共用），不再串行打两轮全量查询。
    /// <para>
    /// 预览不在这里加载：它要编译整个产物，改为切到「分发」页签时按需取（见 <see cref="EnsurePreviewAsync"/>）。
    /// </para>
    /// </summary>
    /// <param name="resetCultures">是否把导入 / 预览语种重置为项目默认值（切换项目时为 true）。</param>
    /// <param name="policyOnly">
    /// 只刷新受发布策略影响的部分（策略字段、发布检查、草稿差异）。保存策略既不产生发布记录也不改线上产物，
    /// 发布历史与线上预览不会变，没必要重新读库并解码一遍。
    /// </param>
    private async Task ReloadAsync(bool resetCultures, bool policyOnly = false)
    {
        var version = NextLoadVersion();
        _isLoading = true;
        try
        {
            // 全部结果先放进局部变量，所有查询返回、确认自己仍是最新一次加载后才一次性赋给页面状态：
            // 连续切换项目时，较早发起的加载不会用旧项目的发布检查 / 历史 / 预览覆盖新项目。
            var projects = (await Repository.GetProjectOverviewsAsync()).ToList();
            var project = Scope.IsShared ? null : projects.FirstOrDefault(p => p.Code == Scope.ProjectCode);
            var projectCode = project?.Code;

            var (importCulture, previewCulture) = resetCultures
                ? CultureDefaults(project)
                : (_importCulture, _previewCulture);

            var historyTask = projectCode is null || policyOnly
                ? Task.FromResult(new PublishSnapshotPage(_history, _historyTotalCount))
                : Repository.GetPublishSnapshotPageAsync(
                    projectCode, HistoryPageIndex * _historyPageSize, _historyPageSize);

            // 发布概览（检查 + 差异）是重活，与历史并行跑
            ReleaseOverview? overview = projectCode is null ? null : await Publisher.GetReleaseOverviewAsync(projectCode);
            var history = await historyTask;
            var adoption = project is { } p ? Adoption.GetSummary(p.Code) : AdoptionSummary.Empty;

            if (!IsCurrent(version))
            {
                return;
            }

            _projects = projects;
            // 导入语种下拉的候选补齐代码跟着项目走（见 _importCultureCandidates 的缓存说明）
            _importCultureCandidates = project is null
                ? [LinguaCultures.DefaultSourceCulture]
                : [.. project.SupportedCultures, project.DefaultCulture];
            _importCulture = importCulture;
            _previewCulture = previewCulture;
            // 导入页「默认语种」下拉：切换项目 / 项目已有词条时以项目为准；项目还没有词条时保留用户刚选的值
            // （保存策略、导入失败后的刷新不该把它冲掉）。
            _importDefaultCulture = project is { HasEntries: false } && !resetCultures
                ? _importDefaultCulture
                : project?.DefaultCulture ?? _importDefaultCulture;
            _history = history.Items;
            _historyTotalCount = history.TotalCount;
            _adoption = adoption;
            _report = overview?.Report;
            _diff = overview?.Diff;

            if (project is { } policyProject)
            {
                var policy = policyProject.PublishPolicy;
                _policyContent = policy.Content;
                _policyMinCoverage = policy.MinCoveragePercent;
                _policyBlockErrors = policy.BlockOnErrors;
                _policyBlockGlossary = policy.BlockOnGlossaryViolations;
                _policyBlockPathConflicts = policy.BlockOnKeyPathConflicts;
            }
        }
        finally
        {
            // 加载态只由最新一次加载结束；被取代的旧加载不动它（新的加载会负责收尾）
            if (IsCurrent(version))
            {
                _isLoading = false;
                _rollbackConfirmId = null;
            }

            if (!_disposed)
            {
                StateHasChanged();
            }
        }
    }

    private Task GoToHistoryPageAsync(int page)
    {
        _historyPageIndex = Math.Clamp(page, 0, Math.Max(0, HistoryTotalPages - 1));
        _rollbackConfirmId = null;
        return LoadHistoryAsync();
    }

    /// <summary>每页条数改回第一页：原来的页码可能已越界，从第 1 页重查最直观。</summary>
    private Task ResetHistoryPageAsync()
    {
        _historyPageIndex = 0;
        return LoadHistoryAsync();
    }

    /// <summary>
    /// 只刷新当前页发布历史：不占用加载代数（否则会把同时在跑的 <see cref="ReloadAsync"/> 判为过期），
    /// 改为比对「发起时的项目与页码」是否仍是当前值，避免快速连点翻页时旧页结果覆盖新页。
    /// </summary>
    private async Task LoadHistoryAsync()
    {
        if (Project is not { } project)
        {
            return;
        }

        var code = project.Code;
        var pageIndex = HistoryPageIndex;
        try
        {
            var page = await Repository.GetPublishSnapshotPageAsync(
                code, pageIndex * _historyPageSize, _historyPageSize);

            if (_disposed || code != Project?.Code || pageIndex != HistoryPageIndex)
            {
                return;
            }

            _history = page.Items;
            _historyTotalCount = page.TotalCount;
            _rollbackConfirmId = null;
        }
        catch (Exception ex)
        {
            // 翻页是页面内的局部动作：失败只提示，不让异常冒到电路上把整个页面打断
            ShowStatusError($"加载发布历史失败：{ex.Message}");
        }
    }

    private async Task SavePolicyAsync()
    {
        var project = Project;
        if (project is null)
        {
            return;
        }

        _isBusy = true;
        try
        {
            await Repository.SavePublishPolicyAsync(project.Code, new PublishPolicy
            {
                Content = _policyContent,
                MinCoveragePercent = _policyMinCoverage,
                BlockOnErrors = _policyBlockErrors,
                BlockOnGlossaryViolations = _policyBlockGlossary,
                BlockOnKeyPathConflicts = _policyBlockPathConflicts
            });
            await ReloadAsync(resetCultures: false, policyOnly: true);
            _policyDrawer = false;
            _statusMessage = "发布策略已保存，已按新策略重新检查。";
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async Task PublishAsync()
    {
        var project = Project;
        if (project is null)
        {
            return;
        }

        _isBusy = true;
        try
        {
            var snapshot = await Publisher.PublishProjectAsync(
                project.Code,
                new PublishRequest("管理后台发布", _forcePublish, _forceReason));

            // 草稿与线上内容完全一致：没有生成新版本（也没写发布历史），线上产物与检查结果都没变，不刷新
            if (snapshot is null)
            {
                _forcePublish = false;
                _forceReason = "";
                var hash = project.LastPublishedVersionHash;
                _statusMessage = string.IsNullOrWhiteSpace(hash)
                    ? $"「{project.Code}」草稿与线上内容一致，没有新内容要发布。"
                    : $"「{project.Code}」草稿与线上内容一致，没有新内容要发布，线上版本指纹仍是 {hash}。";
                return;
            }

            _statusMessage = snapshot.Forced
                ? $"已强制发布「{project.Code}」，版本指纹 {snapshot.VersionHash}，原因已记录。"
                : $"已发布「{project.Code}」，版本指纹 {snapshot.VersionHash}。";
            _forcePublish = false;
            _forceReason = "";
            _historyPageIndex = 0; // 新记录在第 1 页首行，别让用户停留在旧页找它
            _previewLoaded = false;   // 线上产物变了，预览下次打开时重取
            await RefreshAllAsync();
            if (_tab == ReleaseTab.Distribution)
            {
                await EnsurePreviewAsync();
            }
        }
        catch (PublishBlockedException ex)
        {
            // 门禁拦下时把用户带到「发布」页签：强制发布的开关与原因输入都在那里，否则只看到一句报错无从操作
            _tab = ReleaseTab.Publish;
            ShowStatusError(ex.Message);
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async Task RollbackAsync(Guid snapshotId)
    {
        var project = Project;
        if (project is null)
        {
            return;
        }

        _isBusy = true;
        try
        {
            var snapshot = await Publisher.RollbackProjectAsync(project.Code, snapshotId);
            _statusMessage = $"已回滚「{project.Code}」，线上版本恢复为 {snapshot.VersionHash}。草稿词条未改动。";
            _historyPageIndex = 0; // 回滚同样产生一条新快照
            _previewLoaded = false;
            await RefreshAllAsync();
            if (_tab == ReleaseTab.Distribution)
            {
                await EnsurePreviewAsync();
            }
        }
        catch (InvalidOperationException ex)
        {
            ShowStatusError(ex.Message);
        }
        finally
        {
            _isBusy = false;
        }
    }

    /// <summary>预览截断阈值（字符）：整个已发布 bundle 塞进 SignalR 渲染批次会让大项目页面明显变重，完整内容走固定地址下载。</summary>
    private const int PreviewMaxChars = 20_000;

    private bool _previewTruncated;

    /// <summary>当前 <see cref="_previewCulture"/> 的内容是否已取过：切到「分发」页签时才真正加载。</summary>
    private bool _previewLoaded;

    /// <summary>预览加载结果：纯数据，先拿到手、确认没过期再赋给页面状态。</summary>
    private sealed record PreviewData(string Etag, string Content, bool Truncated);

    private static readonly PreviewData EmptyPreview = new("—", "", false);

    private void ApplyPreview(PreviewData preview)
    {
        _previewEtag = preview.Etag;
        _previewJsonContent = preview.Content;
        _previewTruncated = preview.Truncated;
    }

    private async Task<PreviewData> LoadPreviewAsync(string? projectCode, string culture)
    {
        if (projectCode is null)
        {
            return EmptyPreview;
        }

        var bundle = await Publisher.GetOrCompileBundleAsync(projectCode, culture);
        if (bundle is null)
        {
            return new PreviewData("—", "（该语种尚未发布。导入与编辑只写入草稿，在上方「发布」后才会对外生效。）", false);
        }

        // 只解码预览需要的前缀：大项目的 bundle 可能有数 MB，没必要整个转成字符串再截断。
        // UTF-8 每个 UTF-16 字符至多占 3 字节（4 字节的字符占 2 个 UTF-16 字符），所以前 3×上限 个字节至少解出「上限」个字符；
        // 前缀之外还有字节，就说明总字符数一定超限。
        var span = bundle.NestedJsonUtf8Bytes.Span;
        var window = Math.Min(span.Length, PreviewMaxChars * 3);
        var json = Encoding.UTF8.GetString(span[..window]);
        var truncated = span.Length > window || json.Length > PreviewMaxChars;
        if (json.Length > PreviewMaxChars)
        {
            var cut = PreviewMaxChars;
            if (char.IsHighSurrogate(json[cut - 1]))
            {
                cut--; // 别把代理对从中间切开
            }

            json = json[..cut];
        }

        return new PreviewData(bundle.ETag, json, truncated);
    }
}
