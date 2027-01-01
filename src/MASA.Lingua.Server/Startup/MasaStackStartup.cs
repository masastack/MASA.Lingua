using System.Text.Json;
using Masa.BuildingBlocks.StackSdks.Config;
using Masa.BuildingBlocks.StackSdks.Config.Models;
using Masa.Contrib.Caching.Distributed.StackExchangeRedis;
using Masa.Contrib.Configuration.ConfigurationApi.Dcc;
using Masa.Contrib.Configuration.ConfigurationApi.Dcc.Options;
using Masa.Contrib.StackSdks.Caller;
using Masa.Contrib.StackSdks.Config;
using MASA.Lingua.Server.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MASA.Lingua.Server.Startup;

/// <summary>
/// MASA Stack 启动引导：初始化平台 DCC 配置与 MasaStackConfig，合并 DCC 项目配置与宿主本地配置并回填，
/// 最后解析管理后台 SSO Authority 并注册 PM 客户端。
/// <para>
/// Authority 优先级：<c>Auth:Authority</c> 显式覆盖（仅测试宿主 / 离线调试）→ DCC 公共配置（GetSsoDomain）→ 启动失败。
/// </para>
/// </summary>
public static class MasaStackStartup
{
    /// <summary>显式覆盖键（测试宿主 / 离线调试）。生产留空即走 DCC。</summary>
    private const string OverrideKey = "Auth:Authority";

    /// <summary>DCC 连接段（与 masa.specdoc 的 appsettings 结构一致）。</summary>
    private const string DccSectionName = "DCC";

    /// <summary>DCC 项目配置对象名（内容映射到宿主 <c>Lingua</c> 配置节）。</summary>
    internal const string ProjectConfigObjectName = "AppSettings";

    /// <summary>
    /// 初始化 Masa Stack 配置并返回非空的 SSO 站点根地址（已去掉末尾 <c>/</c>）。缺失即抛出可执行的启动失败异常。
    /// </summary>
    /// <remarks>
    /// <c>AddMasaStackConfigAsync</c> 会把本地配置源迁进 Masa 配置根（<c>Local:</c> 前缀），宿主 <c>builder.Configuration</c>
    /// 原键将读空；因此先快照本地生效配置，初始化后叠加 DCC <c>AppSettings</c>（映射为 <c>Lingua</c> 节）与数据库连接串再回填。
    /// 调用方不得在调用前绑定 <c>Auth:*</c> / <c>Lingua:*</c> 等业务配置。
    /// </remarks>
    public static async Task<string> InitializeAsync(WebApplicationBuilder builder)
    {
        string? overridden = builder.Configuration[OverrideKey];
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return Normalize(overridden);
        }

        DccOptions? dccOptions = builder.Configuration.GetSection(DccSectionName).Get<DccOptions>();
        if (dccOptions is null || string.IsNullOrWhiteSpace(dccOptions.ManageServiceAddress))
        {
            throw new InvalidOperationException(
                $"SSO Authority 未解析：{OverrideKey} 未配置，且 {DccSectionName}:ManageServiceAddress 缺失。"
                + $"管理后台强制 SSO 登录（无匿名模式）。请配置 {DccSectionName} 引导配置"
                + "（ManageServiceAddress / AppId；Redis 与密钥由平台 ConfigMap masastack 的 REDIS / DCC_SECRET 注入），"
                + $"或仅限本地调试时用 {OverrideKey}（环境变量 Auth__Authority）显式覆盖。");
        }

        ApplyPlatformConfiguration(builder.Configuration, dccOptions);

        Dictionary<string, string?> localConfigSnapshot = builder.Configuration.AsEnumerable()
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        // 显式传入 dccOptions 时 SDK 不会使用 project/app 推导 AppId，枚举实参仅作占位（init 默认 false）。
        await builder.Services.AddMasaStackConfigAsync(
            MasaStackProject.TSC, MasaStackApp.WEB, dccOptions: dccOptions);

        IMasaStackConfig masaStackConfig = builder.Services.GetMasaStackConfig();
        IConfiguration dccAppSettingsSection = builder.Services
            .GetMasaConfiguration()
            .ConfigurationApi
            .GetDefault()
            .GetSection(ProjectConfigObjectName);
        string connectionString = ResolveLinguaConnectionString(masaStackConfig);

        // 回填本地生效配置 + DCC 业务配置，保证后续 Auth:* / Lingua:* 绑定读到正确来源；
        // 数据库连接串以 DCC 公共配置为准，在合并末尾写入权威值。
        Dictionary<string, string?> effectiveConfig = BuildEffectiveConfiguration(
            dccAppSettingsSection, localConfigSnapshot, connectionString);
        builder.Configuration.AddInMemoryCollection(effectiveConfig);

        string pmClientId = builder.Configuration["Auth:ClientId"] ?? "MASA_STACK";
        string? ssoDomain = masaStackConfig.GetSsoDomain();
        if (string.IsNullOrWhiteSpace(ssoDomain))
        {
            throw new InvalidOperationException(
                "MasaStackConfig 未提供 SSO 域名（GetSsoDomain 为空）—— 检查 DCC 公共配置"
                + "（$public.DefaultConfig）的 MASA_STACK 清单中 auth 项目的 sso.domain，"
                + $"以及 {DccSectionName}:Environment / Cluster / Secret 是否指向正确环境。");
        }

        // 必须先于 AddPmClient（其默认 TokenGenerater 为 TryAdd，见已注册即跳过）。
        // PM 清单用应用身份（client_credentials）而非用户 token（Blazor 电路无入站头可透传）；
        // 单例保证「未命中单飞」闸门跨作用域生效，且自身不依赖任何 scoped 服务。
        builder.Services.TryAddSingleton<ITokenGenerater>(sp => new PmClientTokenGenerater(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<PmClientTokenGenerater>>(),
            pmClientId,
            ssoDomain,
            ["MasaStack"]));

        // token 请求超时须小于 PM 整链超时（默认 5s），避免 SSO 黑洞把整条 PM 链路拖到默认 100s。
        builder.Services.AddHttpClient(PmClientTokenGenerater.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(3));

        // PM 域名与 SSO 同源解析自 DCC 公共配置，必须在 AddMasaStackConfigAsync 之后注册。
        builder.Services.AddPmClient(
            () => masaStackConfig.GetPmServiceDomain(),
            callerAction: callerBuilder => callerBuilder.UseClientAuthentication(pmClientId, ssoDomain));

        return Normalize(ssoDomain);
    }

    /// <summary>
    /// 使用平台标准 ConfigMap（masastack）注入的 <c>REDIS</c> JSON 和 <c>DCC_SECRET</c> 构建 DCC 引导配置。
    /// </summary>
    internal static void ApplyPlatformConfiguration(IConfiguration configuration, DccOptions dccOptions)
    {
        string? raw = configuration["REDIS"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException(
                "REDIS 环境变量未配置 —— 需在 Deployment 中注入平台标准 ConfigMap masastack。");
        }

        RedisModel redis = JsonSerializer.Deserialize<RedisModel>(raw)
            ?? throw new InvalidOperationException("REDIS 环境变量不是合法的平台 Redis 配置。");

        // 原地更新以保留 DCC 节配置的 SyncTimeout，仅覆盖平台下发的 Redis 坐标与密码。
        RedisConfigurationOptions redisOptions = dccOptions.RedisOptions ??= new RedisConfigurationOptions();
        redisOptions.Servers = [new RedisServerOptions(redis.RedisHost, redis.RedisPort)];
        redisOptions.DefaultDatabase = redis.RedisDb;
        redisOptions.Password = redis.RedisPassword ?? string.Empty;

        string? environment = configuration["MASA_ENVIRONMENT"];
        if (string.IsNullOrWhiteSpace(environment))
        {
            environment = configuration["ASPNETCORE_ENVIRONMENT"];
        }

        if (!string.IsNullOrWhiteSpace(environment))
        {
            dccOptions.Environment = environment;
        }

        dccOptions.ConfigObjectSecret = dccOptions.PublicSecret = configuration["DCC_SECRET"];
    }

    /// <summary>
    /// 从 DCC 公共配置 <c>$public.DefaultConfig</c> 的 <c>CONNECTIONSTRING</c> + <c>SUFFIX_IDENTITY</c>
    /// 获取 Lingua 的 PostgreSQL 连接串（库名 <c>lingua</c> 或 <c>lingua_&lt;suffix&gt;</c>）。
    /// </summary>
    internal static string ResolveLinguaConnectionString(IMasaStackConfig masaStackConfig)
    {
        const string hint =
            "请检查 DCC 公共配置 $public.DefaultConfig 的 CONNECTIONSTRING（PostgreSQL 模型）与 SUFFIX_IDENTITY，"
            + "并确认 DCC:Environment/Cluster 指向正确环境。";

        try
        {
            string? connectionString = masaStackConfig.GetConnectionString("lingua");
            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                return connectionString;
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"解析 Lingua 数据库连接串失败：GetConnectionString 读取或解析 CONNECTIONSTRING 异常。{hint}", ex);
        }

        throw new InvalidOperationException(
            $"解析 Lingua 数据库连接串失败：CONNECTIONSTRING 未配置或 GetConnectionString(\"lingua\") 返回空值。{hint}");
    }

    /// <summary>
    /// 合并 DCC 项目配置对象 <c>AppSettings</c>（映射到 <c>Lingua</c> 节）、宿主本地配置快照与数据库连接串：
    /// DCC 项目配置打底，本地环境变量 / User Secrets 覆盖，数据库连接串以 DCC 公共配置为准。
    /// </summary>
    internal static Dictionary<string, string?> BuildEffectiveConfiguration(
        IConfiguration dccAppSettingsSection,
        IReadOnlyDictionary<string, string?> localConfigSnapshot,
        string databaseConnectionString)
    {
        Dictionary<string, string?> merged = dccAppSettingsSection
            .AsEnumerable(makePathsRelative: true)
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => $"Lingua:{pair.Key}", pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, string?> pair in localConfigSnapshot)
        {
            merged[pair.Key] = pair.Value;
        }

        merged["Lingua:Database:ConnectionString"] = databaseConnectionString;
        return merged;
    }

    private static string Normalize(string authority) => authority.Trim().TrimEnd('/');
}
