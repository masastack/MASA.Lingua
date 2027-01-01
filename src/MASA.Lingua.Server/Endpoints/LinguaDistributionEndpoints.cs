using System.Text.Json;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Serialization;
using MASA.Lingua.Server.Services;
using MASA.Lingua.Server.Startup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace MASA.Lingua.Server.Endpoints;

public static class LinguaDistributionEndpoints
{
    /// <summary>SSE 心跳间隔：代理 / 负载均衡会掐掉长时间没有数据的连接，客户端也靠心跳发现断线。</summary>
    public static readonly TimeSpan SseHeartbeatInterval = TimeSpan.FromSeconds(15);

    public static IEndpointRouteBuilder MapLinguaDistributionEndpoints(this IEndpointRouteBuilder app)
    {
        // 1. 核心固定名静态文件端点：GET /i18n/{project}/{culture}.json
        // 支持浏览器 Disk Cache (max-age + stale-while-revalidate) 与 ETag / 304 Not Modified 零流量协商
        app.MapGet("/i18n/{project}/{culture}.json", ServeBundleAsync);

        // 2. 兼容 API 路径：GET /api/v1/bundles/{project}/{culture}
        app.MapGet("/api/v1/bundles/{project}/{culture}", ServeBundleAsync);

        // 2b. 项目发布清单：GET /api/v1/projects/{project}/manifest
        // 一次请求拿到线上版本指纹与各语种的地址 / ETag / 完成度；ETag 由版本指纹决定，一次 304 即知所有语种都没变。
        app.MapGet("/api/v1/projects/{project}/manifest", async (
            string project,
            HttpContext httpContext,
            StaticBundlePublisher publisher,
            AdoptionTracker adoption,
            CancellationToken ct) =>
        {
            var manifest = await publisher.GetManifestAsync(project, ct);
            if (manifest is null)
            {
                return Results.NotFound(new { error = $"Project '{project}' not found or not published yet." });
            }

            adoption.Record(project, httpContext.Request);

            // 必须每次向服务端确认（no-cache），确认的代价只是一次 304
            httpContext.Response.Headers.ETag = manifest.ETag;
            httpContext.Response.Headers.CacheControl = "no-cache";
            httpContext.Response.Headers.Append("Vary", "Origin");

            if (IfNoneMatchContains(httpContext.Request, manifest.ETag))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            return Results.Json(manifest);
        });

        // 2c. 生效术语（只读）：GET /api/v1/projects/{project}/glossary
        // 全局术语与项目术语合并后的结果（同名时项目覆盖全局），供 lingua-sync check 在本地 / CI 做术语检查。
        // 与 manifest 一样只读公开。
        app.MapGet("/api/v1/projects/{project}/glossary", async (
            string project,
            HttpContext httpContext,
            IGlossaryCatalog glossary,
            CancellationToken ct) =>
        {
            var terms = await glossary.GetEffectiveGlossaryByProjectCodeAsync(project, ct);
            if (terms is null)
            {
                return Results.NotFound(new { error = $"Project '{project}' not found." });
            }

            var payload = new
            {
                project,
                terms = terms.Select(t => new
                {
                    sourceTerm = t.SourceTerm,
                    description = t.Description,
                    scope = t.ProjectId is null ? "global" : "project",
                    doNotTranslate = t.DoNotTranslate,
                    caseSensitive = t.CaseSensitive,
                    targets = t.TargetTranslations,
                    acceptedVariants = t.AcceptedVariants,
                    forbidden = t.ForbiddenTranslations
                }).ToList()
            };

            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, LinguaJson.Protocol);
            var etag = $"\"lingua-g-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16].ToLowerInvariant()}\"";
            httpContext.Response.Headers.ETag = etag;
            httpContext.Response.Headers.CacheControl = "no-cache";
            if (IfNoneMatchContains(httpContext.Request, etag))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            return Results.Bytes(bytes, "application/json; charset=utf-8");
        });

        // 3. 缺失词条自动上报端点：POST /api/v1/telemetry/missing-keys
        // 唯一带鉴权的写端点：要求项目写密钥（X-Lingua-Key 头）。密钥无法安全保管在 MAUI / Vue 等
        // 不可信客户端，客户端 SDK 已移除上报能力——本端点只服务服务端 SDK（见 docs/integration/README.md 访问策略）。
        app.MapPost("/api/v1/telemetry/missing-keys", async (
            MissingKeyBatchReport report,
            HttpContext httpContext,
            IProjectCatalog projects,
            IEntryCatalog entryCatalog,
            CancellationToken ct) =>
        {
            // 鉴权只需要写密钥：轻量投影，不加载整棵词条树（这个端点会被业务服务高频调用）
            var project = await projects.GetProjectWriteAccessAsync(report.ProjectCode, ct);
            if (project is null)
            {
                return Results.NotFound(new { error = $"Project '{report.ProjectCode}' not found." });
            }

            var providedKey = httpContext.Request.Headers[WriteKeys.HeaderName].FirstOrDefault();
            if (string.IsNullOrEmpty(providedKey))
            {
                return Results.Unauthorized();
            }

            // SHA-256 后常量时间比较，避免逐字节比较的时序侧信道泄露密钥信息
            if (!WriteKeys.Matches(project.WriteKey, providedKey))
            {
                // Results.Forbid() 会走认证中间件语义（可能变成 challenge），这里要确定性的 403
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            // addedCount 只统计真正新建的草稿词条：已存在的、本批重复的、以及与现有词条键路径冲突的上报都不计入
            var added = await entryCatalog.RecordMissingKeysAsync(report, ct);
            return Results.Ok(new { project = report.ProjectCode, addedCount = added });
        });

        // 6. 管理后台导出入口：GET /admin/projects/{project}/export-zip
        // 管理后台「下载全语种 ZIP」是浏览器普通导航，走 SSO 保护（未登录 302 到 /login）；
        // 公开的 /api/v1 导出端点已移除，管理员导出统一走这里。
        app.MapGet("/admin/projects/{project}/export-zip", async (
            string project,
            string? format,
            StaticBundlePublisher publisher,
            CancellationToken ct) => await ExportZipAsync(project, format, publisher, ct))
            .RequireAuthorization(AuthRegistration.AdminPolicy);
        // 7. 发布事件实时推送 SSE 端点：GET /api/v1/stream?project=auth-web-staging
        // 每 15 秒发一次心跳注释行（": ping"），避免代理掐断空闲连接，也让客户端能及时发现断线并重连。
        app.MapGet("/api/v1/stream", async (
            string? project,
            HttpContext httpContext,
            LinguaSseBroadcaster broadcaster,
            IProjectCatalog projects,
            CancellationToken ct) =>
        {
            // 必须指定项目：避免一个连接收到所有项目的事件
            if (string.IsNullOrWhiteSpace(project))
            {
                httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                await httpContext.Response.WriteAsJsonAsync(new { error = "缺少 project 参数。" }, ct);
                return;
            }

            // 订阅与补发必须用同一个归一化后的键：
            // 否则 "auth-web-staging " 能通过校验，却因为广播侧的 filter 匹配不上而永远收不到事件。
            var projectKey = project.Trim();

            // 项目必须存在：查不到就拒绝，避免无意义的进程内订阅长期占用
            if (await projects.GetProjectSummaryAsync(projectKey, ct) is null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                await httpContext.Response.WriteAsJsonAsync(new { error = $"项目不存在：{projectKey}" }, ct);
                return;
            }

            httpContext.Response.Headers.ContentType = "text/event-stream";
            httpContext.Response.Headers.CacheControl = "no-cache";
            httpContext.Response.Headers.Connection = "keep-alive";
            httpContext.Response.Headers["X-Accel-Buffering"] = "no";

            var (subId, reader) = broadcaster.Subscribe(projectKey);
            try
            {
                // 建议客户端 3 秒后重连；首个字节立即发出，让客户端确认连接成功
                await httpContext.Response.WriteAsync("retry: 3000\n: connected\n\n", ct);
                await httpContext.Response.Body.FlushAsync(ct);

                // 断线补发：客户端（EventSource 会自动带 Last-Event-ID）上次收到的 id 落后于最近一次发布时，
                // 立刻补发那一条，避免「重连成功但错过了发布」只能等 60s 轮询兜底。
                if (httpContext.Request.Headers.TryGetValue("Last-Event-ID", out var lastIdHeader) &&
                    long.TryParse(lastIdHeader.ToString(), out var lastEventId) &&
                    broadcaster.TryGetLast(projectKey, out var missed) &&
                    missed.EventId > lastEventId)
                {
                    var missedJson = JsonSerializer.Serialize(missed, LinguaJson.Protocol);
                    await httpContext.Response.WriteAsync($"id: {missed.EventId}\ndata: {missedJson}\n\n", ct);
                    await httpContext.Response.Body.FlushAsync(ct);
                }

                while (!ct.IsCancellationRequested)
                {
                    using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    heartbeat.CancelAfter(SseHeartbeatInterval);

                    try
                    {
                        if (!await reader.WaitToReadAsync(heartbeat.Token))
                        {
                            break;
                        }

                        while (reader.TryRead(out var evt))
                        {
                            var json = JsonSerializer.Serialize(evt, LinguaJson.Protocol);
                            await httpContext.Response.WriteAsync($"id: {evt.EventId}\ndata: {json}\n\n", ct);
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await httpContext.Response.WriteAsync(": ping\n\n", ct);
                    }

                    await httpContext.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                // 客户端正常断开
            }
            finally
            {
                broadcaster.Unsubscribe(subId);
            }
        });

        return app;
    }

    private static async Task<IResult> ServeBundleAsync(
        string project,
        string culture,
        string? format,
        HttpContext httpContext,
        StaticBundlePublisher publisher,
        AdoptionTracker adoption,
        CancellationToken ct)
    {
        var bundle = await publisher.GetOrCompileBundleAsync(project, culture, ct);
        if (bundle is null)
        {
            return Results.NotFound(new { error = $"Bundle '{project}/{culture}' not found or not published yet." });
        }

        adoption.Record(project, httpContext.Request);

        bool isFlat = string.Equals(format, "flat", StringComparison.OrdinalIgnoreCase);

        // 两种格式刻意返回同一个 ETag（由同时覆盖嵌套 / 扁平字节的内容指纹派生）：
        // SDK 用 manifest / SSE 事件里的 ETag 与下载响应的 ETag 对账，且 .NET 客户端按扁平格式下载、
        // 嵌套 / 扁平共一个 ETag 才能互相衔接（否则任一格式变更都会让另一格式的对账永远不命中）。
        // HTTP 缓存按完整 URL（含 format 查询参数）分条目，不会把两种格式混进同一个缓存条目。
        var etag = bundle.ETag;
        httpContext.Response.Headers.ETag = etag;
        // 一律 no-cache（每次用前必须用 ETag 重新校验）：1024 字节的 304 很便宜，
        // 换来「发布完成 = 客户端下次请求立即看到新文案」，不再有 max-age/SWR 造成的旧内容窗口。
        httpContext.Response.Headers.CacheControl = "public, no-cache";
        httpContext.Response.Headers.Append("Vary", "Origin");

        if (IfNoneMatchContains(httpContext.Request, etag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        var payload = isFlat ? bundle.FlatJsonUtf8Bytes : bundle.NestedJsonUtf8Bytes;
        return ByteMemoryResult.Create(payload, "application/json; charset=utf-8");
    }

    /// <summary>管理后台 SSO 导出入口的压缩包实现。</summary>
    private static async Task<IResult> ExportZipAsync(
        string project,
        string? format,
        StaticBundlePublisher publisher,
        CancellationToken ct)
    {
        var isFlat = string.Equals(format, "flat", StringComparison.OrdinalIgnoreCase);
        try
        {
            var zipBytes = await publisher.ExportProjectZipAsync(project, isFlat, ct);
            return Results.File(zipBytes, "application/zip", $"{project}-i18n-json.zip");
        }
        catch (InvalidOperationException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
    }

    private static bool IfNoneMatchContains(HttpRequest request, string etag)
    {
        var header = request.Headers.IfNoneMatch.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        // If-None-Match 用弱比较（RFC 9110 §13.1.2）：两边都先去掉 W/ 前缀再逐字比较。
        // 响应压缩中间件会把强 ETag 改成弱的，所以客户端回传的常常是 W/"…"。
        // 只能去掉**恰好一个**前缀 "W/"，不能用 TrimStart('W', '/')——后者会吃掉标签开头任意个 W 或 /。
        var current = StripWeakPrefix(etag);
        return header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(tag => tag == "*" || string.Equals(StripWeakPrefix(tag), current, StringComparison.Ordinal));
    }

    private static string StripWeakPrefix(string tag) =>
        tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag;
}
