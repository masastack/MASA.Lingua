using MASA.Lingua.Storage.EfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace MASA.Lingua.Storage.Migrations.PostgreSql;

/// <summary>
/// dotnet ef 设计时工厂：以 PostgreSQL 提供程序构建模型（仅生成迁移，不会连接数据库）。
/// 连接串来自 Server 项目的 User Secrets（供设计时/离线调试）或环境变量，不再硬编码。
/// </summary>
public sealed class PostgreSqlDesignTimeFactory : IDesignTimeDbContextFactory<LinguaDbContext>
{
    /// <summary>与 src/MASA.Lingua.Server/MASA.Lingua.Server.csproj 的 UserSecretsId 一致。</summary>
    private const string HostUserSecretsId = "6c56c277-d64d-430e-8ba2-937204242ee2";

    public LinguaDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddUserSecrets(HostUserSecretsId)
            .AddEnvironmentVariables()
            .Build();

        var connectionString = LinguaStorageExtensions.ResolveConnectionString(configuration);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "缺少设计时连接串：请运行 scripts/init-dev-secrets.ps1 写入 Lingua:Database:ConnectionString，"
                + "或设置环境变量 Lingua__Database__ConnectionString / ConnectionStrings__LinguaDb。");
        }

        var builder = new DbContextOptionsBuilder<LinguaDbContext>();
        LinguaStorageExtensions.ConfigureDbContextOptions(builder, connectionString);
        return new LinguaDbContext(builder.Options);
    }
}
