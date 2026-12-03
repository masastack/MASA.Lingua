using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Storage.EfCore;
using Microsoft.Extensions.DependencyInjection;

namespace MASA.Lingua.Tests;

/// <summary>
/// 每个测试一份独立数据库的仓储：建库迁移 + 播种，结束时删库。
/// 只需要直接调仓储的测试（不经 HTTP、发布器）用它，省掉每个测试类各写一遍建库样板。
/// </summary>
internal sealed class LinguaRepoHarness : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly string _databaseName;

    private LinguaRepoHarness(ServiceProvider provider, string databaseName)
    {
        _provider = provider;
        _databaseName = databaseName;
        Repo = provider.GetRequiredService<ILinguaRepository>();
    }

    public ILinguaRepository Repo { get; }

    public static async Task<LinguaRepoHarness> CreateAsync(string databasePrefix = "lingua_repo")
    {
        var databaseName = PostgresServer.NewDatabaseName(databasePrefix);
        var services = new ServiceCollection();
        services.AddLinguaEfCoreStorage(PostgresServer.NewConnectionString(databaseName));
        var provider = services.BuildServiceProvider();
        await provider.InitializeLinguaDatabaseAsync();
        return new LinguaRepoHarness(provider, databaseName);
    }

    /// <summary>取出一条词条（含译文）；找不到直接让测试失败。</summary>
    public async Task<TranslationEntry> EntryAsync(string projectCode, string namespaceCode, string key)
    {
        var project = await Repo.GetProjectByCodeAsync(projectCode)
            ?? throw new InvalidOperationException($"项目 {projectCode} 不存在。");
        return project.Namespaces
            .Where(n => string.Equals(n.Code, namespaceCode, StringComparison.OrdinalIgnoreCase))
            .SelectMany(n => n.Entries)
            .Single(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        _provider.Dispose();
        PostgresServer.Drop(_databaseName);
    }
}
