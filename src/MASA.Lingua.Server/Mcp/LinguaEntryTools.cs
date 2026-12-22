using System.ComponentModel;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MASA.Lingua.Server.Mcp;

/// <summary>
/// 词条的 MCP 工具：在 AI IDE 里直接创建 / 查询词条。
/// <para>
/// 鉴权统一走 <see cref="McpProjectAuth"/>（项目写密钥），所以每个工具都带 <c>project</c> 参数，
/// 且一把密钥只能操作它自己的项目。工具方法用 <see cref="IServiceProvider"/> 取依赖：
/// SDK 会把它绑定到本次请求的服务提供者，不会出现在工具的 JSON schema 里。
/// </para>
/// </summary>
[McpServerToolType]
public static class LinguaEntryTools
{
    /// <summary>list_entries 一次最多返回多少条：词条很多时不把整库塞进模型的上下文。</summary>
    private const int ListLimit = 200;

    [McpServerTool(Name = "list_entries", Title = "查询词条")]
    [Description("按命名空间 / 关键字查询词条及其各语种译文与状态。写之前先查：避免重复造词条，也避免覆盖别人已经翻译好的内容。")]
    public static async Task<object> ListEntries(
        IServiceProvider services,
        [Description("项目编码（必须与请求头里的项目写密钥对应）")] string project,
        [Description("命名空间编码；留空表示不限，项目根命名空间用空串")] string? @namespace = null,
        [Description("关键字：命中 Key、源文案、上下文说明或任一译文（忽略大小写）")] string? keyword = null,
        CancellationToken ct = default)
    {
        var auth = services.GetRequiredService<McpProjectAuth>();
        var entries = services.GetRequiredService<IEntryCatalog>();
        await auth.RequireAsync(project, ct);

        var rows = await entries.QueryEntriesAsync(project, @namespace, key: null, keyword, ListLimit, ct);
        var truncated = rows.Count >= ListLimit;

        return new
        {
            project,
            count = rows.Count,
            truncated,
            hint = truncated ? $"结果达到上限 {ListLimit} 条，可能被截断：请用 namespace 或 keyword 收窄。" : null,
            entries = rows
        };
    }

    [McpServerTool(Name = "get_entry", Title = "查询单条词条")]
    [Description("按 (命名空间, Key) 查询一条词条：源文案、上下文说明、最大长度与各语种译文及状态（含待复核原因）。")]
    public static async Task<object> GetEntry(
        IServiceProvider services,
        [Description("项目编码（必须与请求头里的项目写密钥对应）")] string project,
        [Description("命名空间编码；项目根命名空间用空串")] string @namespace,
        [Description("词条 Key（忽略大小写）")] string key,
        CancellationToken ct = default)
    {
        var auth = services.GetRequiredService<McpProjectAuth>();
        var entries = services.GetRequiredService<IEntryCatalog>();
        await auth.RequireAsync(project, ct);

        var entry = await QueryOneOrNullAsync(entries, project, @namespace, key, ct);
        return entry ?? throw new McpException($"词条「{(@namespace ?? string.Empty).Trim()}.{(key ?? string.Empty).Trim()}」不存在。");
    }

    [McpServerTool(Name = "upsert_entry", Title = "创建或更新词条")]
    [Description("创建或更新一条词条的源文案、上下文说明与最大长度；不会改动任何已有译文。词条已存在时是更新（Key 忽略大小写）。")]
    public static async Task<object> UpsertEntry(
        IServiceProvider services,
        [Description("项目编码（必须与请求头里的项目写密钥对应）")] string project,
        [Description("命名空间编码；项目根命名空间用空串")] string @namespace,
        [Description("词条 Key（忽略大小写）")] string key,
        [Description("源语言文案（项目默认语种的文案）：其余语种译文与 AI 翻译都以它为依据")] string sourceText,
        [Description("上下文说明：AI 翻译的场景与约束补充（如按钮位置、语气限制、专有译法）。留空表示不改，传空串才是清空")] string? context = null,
        [Description("UI 最大字符长度；留空表示不改")] int? maxLength = null,
        CancellationToken ct = default)
    {
        var auth = services.GetRequiredService<McpProjectAuth>();
        var entries = services.GetRequiredService<IEntryCatalog>();
        await auth.RequireAsync(project, ct);

        var ns = (@namespace ?? string.Empty).Trim();
        var entryKey = (key ?? string.Empty).Trim();
        if (entryKey.Length == 0)
        {
            throw new McpException("key 不能为空。");
        }

        if (string.IsNullOrWhiteSpace(sourceText))
        {
            throw new McpException("sourceText 不能为空：它是其余语种译文与 AI 翻译的依据。");
        }

        // 与缺词上报同一口径：不造出发布门禁必然拦截、嵌套 JSON 里必然丢一侧内容的词条
        var conflicts = await entries.FindKeyPathConflictsAsync(project, ns, entryKey, ct);
        if (conflicts.Count > 0)
        {
            throw new McpException(
                "该 (命名空间, Key) 会与现有词条产生键路径冲突，发布文件只能保留一侧，已拒绝写入："
                + string.Join("；", conflicts));
        }

        EntryMaxLengthUpdate maxLengthUpdate;
        if (maxLength is null)
        {
            maxLengthUpdate = EntryMaxLengthUpdate.Keep;
        }
        else if (maxLength is > 0)
        {
            maxLengthUpdate = EntryMaxLengthUpdate.Set(maxLength.Value);
        }
        else
        {
            throw new McpException("maxLength 必须是大于 0 的整数；留空表示不改。");
        }

        var before = await QueryOneOrNullAsync(entries, project, ns, entryKey, ct);
        var saved = await entries.UpsertEntryAsync(project, ns, entryKey, sourceText.Trim(), context, maxLengthUpdate, translations: null, ct: ct);

        return new
        {
            project,
            @namespace = saved.NamespaceCode,
            key = saved.Key,
            created = before is null,
            sourceText = saved.SourceText,
            context = saved.Context,
            maxLength = saved.MaxLength,
            translations = saved.Translations
                .OrderBy(t => t.Culture, StringComparer.OrdinalIgnoreCase)
                .Select(t => new { t.Culture, t.Text, status = t.Status.ToString(), t.ReviewComment }),
            needsReview = saved.Translations
                .Where(t => t.Status is TranslationStatus.NeedsReview)
                .Select(t => new { t.Culture, t.ReviewComment }),
            note = before is null
                ? "词条已创建，各语种译文为缺失；可在管理后台用「AI 批量补全」生成译文。"
                : "词条已更新。改源文案会把其它语种的译文标为待复核；改上下文说明会把 AI 译文标为待复核。"
        };
    }

    private static async Task<EntryQueryResult?> QueryOneOrNullAsync(
        IEntryCatalog entries, string project, string @namespace, string key, CancellationToken ct)
    {
        var rows = await entries.QueryEntriesAsync(project, @namespace, key, keyword: null, limit: 1, ct);
        return rows.Count > 0 ? rows[0] : null;
    }
}
