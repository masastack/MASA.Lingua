using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using ModelContextProtocol;

namespace MASA.Lingua.Server.Mcp;

/// <summary>
/// MCP 工具的鉴权：复用项目写密钥（<c>X-Lingua-Key</c>），判定口径与缺词上报端点一致
/// （<c>POST /api/v1/telemetry/missing-keys</c>：缺密钥拒绝、密钥与项目不匹配拒绝）。
/// <para>
/// 每个工具都带 <c>project</c> 参数并先过这道校验，因此一把密钥只能操作它自己的项目。
/// 权限范围因此从「只能上报缺词」扩大到「创建 / 更新 / 查询词条」——这是开发阶段复用凭据的有意取舍。
/// </para>
/// </summary>
public sealed class McpProjectAuth(IHttpContextAccessor httpContextAccessor, IProjectCatalog projects)
{
    /// <summary>校验请求头里的项目写密钥，返回该项目的写权限信息；不通过一律抛 <see cref="McpException"/>。</summary>
    public async Task<ProjectWriteAccess> RequireAsync(string project, CancellationToken ct = default)
    {
        var code = (project ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            throw new McpException("project 不能为空。");
        }

        var provided = httpContextAccessor.HttpContext?.Request.Headers[WriteKeys.HeaderName].FirstOrDefault();
        if (string.IsNullOrEmpty(provided))
        {
            throw new McpException(
                $"缺少 {WriteKeys.HeaderName} 请求头：MCP 客户端必须携带项目写密钥（管理后台「接入密钥」面板可查看或重置）。");
        }

        var access = await projects.GetProjectWriteAccessAsync(code, ct);
        if (access is null)
        {
            throw new McpException($"项目 '{code}' 不存在。");
        }

        if (!WriteKeys.Matches(access.WriteKey, provided))
        {
            throw new McpException($"写密钥与项目 '{code}' 不匹配：每把密钥只能操作它自己的项目。");
        }

        return access;
    }
}
