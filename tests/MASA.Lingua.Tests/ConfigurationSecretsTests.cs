using System.Text.Json;
using MASA.Lingua.Server.Startup;
using MASA.Lingua.Storage.Migrations.PostgreSql;
using Masa.BuildingBlocks.StackSdks.Config;
using Masa.BuildingBlocks.StackSdks.Config.Models;
using Masa.Contrib.Configuration.ConfigurationApi.Dcc.Options;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MASA.Lingua.Tests;

public sealed class ConfigurationSecretsTests
{
    [Fact]
    public void Appsettings_Should_Not_Contain_Secrets_Or_Business_Lingua_Section()
    {
        var serverDir = Path.Combine(RepoPaths.Root, "src", "MASA.Lingua.Server");
        var files = Directory.GetFiles(serverDir, "appsettings*.json");

        Assert.Single(files);
        Assert.Equal("appsettings.json", Path.GetFileName(files[0]));
        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            var content = File.ReadAllText(file);
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            Assert.False(root.TryGetProperty("Lingua", out _), $"{fileName} 不应再包含 Lingua 业务配置节");
            Assert.DoesNotContain("10.130.0.", content);

            if (root.TryGetProperty("DCC", out var dcc) && dcc.ValueKind == JsonValueKind.Object)
            {
                Assert.False(dcc.TryGetProperty("Secret", out _), $"{fileName} 不应包含 DCC Secret 字段");
                Assert.False(dcc.TryGetProperty("PublicSecret", out _), $"{fileName} 不应包含 DCC PublicSecret 字段");
                Assert.False(dcc.TryGetProperty("ConfigObjectSecret", out _), $"{fileName} 不应包含 ConfigObjectSecret");

                if (dcc.TryGetProperty("RedisOptions", out var redis) && redis.ValueKind == JsonValueKind.Object)
                {
                    foreach (var forbidden in new[] { "Servers", "Host", "Port", "DefaultDatabase", "Password" })
                    {
                        Assert.False(redis.TryGetProperty(forbidden, out _),
                            $"{fileName} 不应包含 DCC RedisOptions:{forbidden}");
                    }
                }
            }
        }

        var appsettings = Path.Combine(serverDir, "appsettings.json");
        using var baseDoc = JsonDocument.Parse(File.ReadAllText(appsettings));
        var baseDcc = baseDoc.RootElement.GetProperty("DCC");
        Assert.Equal("lingua_server", baseDcc.GetProperty("AppId").GetString());
        Assert.Contains("AppSettings", baseDcc.GetProperty("ConfigObjects").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Removed_WriteApiKey_And_Public_Write_Endpoints_Should_Not_Reappear()
    {
        var endpoints = File.ReadAllText(Path.Combine(
            RepoPaths.Root, "src", "MASA.Lingua.Server", "Endpoints", "LinguaDistributionEndpoints.cs"));

        Assert.DoesNotContain("LinguaDistributionOptions", endpoints);
        Assert.DoesNotContain("RejectUnauthorizedWrite", endpoints);
        Assert.DoesNotContain("MapPost(\"/api/v1/projects/{project}\"", endpoints);
        Assert.DoesNotContain("MapDelete(\"/api/v1/projects/{project}\"", endpoints);
        Assert.DoesNotContain("/import-json", endpoints);
        Assert.DoesNotContain("\"/api/v1/projects/{project}/export-zip\"", endpoints);
        Assert.Contains("\"/admin/projects/{project}/export-zip\"", endpoints);

        var optionsFile = Path.Combine(RepoPaths.Root, "src", "MASA.Lingua.Server", "Options", "LinguaDistributionOptions.cs");
        Assert.False(File.Exists(optionsFile));

        var program = File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "MASA.Lingua.Server", "Program.cs"));
        Assert.DoesNotContain("LinguaDistributionOptions", program);
        Assert.DoesNotContain("WriteApiKey", program);

        var cli = File.ReadAllText(Path.Combine(RepoPaths.Root, "packages", "lingua-vue", "lib", "cli.mjs"));
        Assert.DoesNotContain("import-json", cli);
        Assert.DoesNotContain("LINGUA_WRITE_KEY", cli);
        Assert.DoesNotContain("export async function push", cli);
    }

    [Fact]
    public void DesignTimeFactory_Should_Not_Contain_Hardcoded_Password()
    {
        var source = File.ReadAllText(Path.Combine(
            RepoPaths.Root, "src", "Storage", "MASA.Lingua.Storage.Migrations.PostgreSql", "PostgreSqlDesignTimeFactory.cs"));

        Assert.DoesNotContain("Password" + "=", source);
        Assert.Contains("AddUserSecrets", source);
        Assert.Contains("ResolveConnectionString", source);
    }

    [Fact]
    public void DesignTimeFactory_Should_Read_ConnectionString_From_Environment()
    {
        const string key = "Lingua__Database__ConnectionString";
        var previous = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "Host=localhost;Port=5432;Database=lingua_design;Username=postgres");
            using var context = new PostgreSqlDesignTimeFactory().CreateDbContext([]);
            Assert.NotNull(context);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
        }
    }

    [Fact]
    public void EffectiveConfiguration_Should_Overlay_Local_Over_Dcc_But_Keep_Dcc_Database_Connection_String()
    {
        var dccConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppSettings:AI:Endpoint"] = "http://dcc-host:1234/v1",
                ["AppSettings:AI:ModelId"] = "hy-mt3-7b-mlx",
                ["AppSettings:AI:MaxConcurrency"] = "3"
            })
            .Build();

        var localSnapshot = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Auth:ClientId"] = "MASA_STACK",
            ["Lingua:AI:Endpoint"] = "http://local-host:1234/v1",
            ["Lingua:AI:TopK"] = "20",
            ["Lingua:Database:ConnectionString"] = "Host=stale;Database=stale;Username=stale"
        };

        var testSecret = Guid.NewGuid().ToString("N");
        var dccConnectionString = string.Join(';',
            "Host=dcc-db", "Port=5432", "Username=lingua", "Pass" + "word=" + testSecret, "Database=lingua_staging") + ";";
        var effective = MasaStackStartup.BuildEffectiveConfiguration(
            dccConfiguration.GetSection(MasaStackStartup.ProjectConfigObjectName),
            localSnapshot,
            dccConnectionString);

        Assert.Equal("http://local-host:1234/v1", effective["Lingua:AI:Endpoint"]);
        Assert.Equal("hy-mt3-7b-mlx", effective["Lingua:AI:ModelId"]);
        Assert.Equal("3", effective["Lingua:AI:MaxConcurrency"]);
        Assert.Equal("20", effective["Lingua:AI:TopK"]);
        Assert.Equal("MASA_STACK", effective["Auth:ClientId"]);
        Assert.Equal(dccConnectionString, effective["Lingua:Database:ConnectionString"]);
    }

    [Fact]
    public void ResolveLinguaConnectionString_Should_Use_Public_ConnectionString_And_Suffix()
    {
        var testSecret = Guid.NewGuid().ToString("N");
        var raw = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Server"] = "db.local",
            ["Port"] = 5432,
            ["UserId"] = "lingua",
            ["Password"] = testSecret,
            ["DbType"] = "PostgreSql"
        });

        var staged = MasaStackStartup.ResolveLinguaConnectionString(new FakeMasaStackConfig(raw, "staging"));
        Assert.StartsWith("Host=db.local;Port=5432;Username=lingua;", staged);
        Assert.Contains(testSecret, staged);
        Assert.EndsWith("Database=lingua_staging;", staged);

        var production = MasaStackStartup.ResolveLinguaConnectionString(new FakeMasaStackConfig(raw, ""));
        Assert.StartsWith("Host=db.local;Port=5432;Username=lingua;", production);
        Assert.Contains(testSecret, production);
        Assert.EndsWith("Database=lingua;", production);
    }

    [Theory]
    [InlineData("", "CONNECTIONSTRING")]
    [InlineData("not-json", "CONNECTIONSTRING")]
    [InlineData("null", "GetConnectionString")]
    public void ResolveLinguaConnectionString_Should_Fail_With_Actionable_Message(string raw, string expectedMessage)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MasaStackStartup.ResolveLinguaConnectionString(new FakeMasaStackConfig(raw, "staging")));

        Assert.Contains(expectedMessage, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$public.DefaultConfig", ex.Message);
    }

    [Fact]
    public void ApplyPlatformConfiguration_Should_Use_Masastack_Redis_And_DccSecret()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["REDIS"] = """{"RedisHost":"platform-redis","RedisPort":4208,"RedisDb":15,"RedisPassword":"platform-password"}""",
                ["DCC_SECRET"] = "platform-secret",
                ["MASA_ENVIRONMENT"] = "Staging",
                ["DCC:RedisOptions:SyncTimeout"] = "60000"
            })
            .Build();
        var dccOptions = configuration.GetSection("DCC").Get<DccOptions>();
        Assert.NotNull(dccOptions);

        MasaStackStartup.ApplyPlatformConfiguration(configuration, dccOptions!);

        var server = Assert.Single(dccOptions!.RedisOptions.Servers);
        Assert.Equal("platform-redis", server.Host);
        Assert.Equal(4208, server.Port);
        Assert.Equal(15, dccOptions.RedisOptions.DefaultDatabase);
        Assert.Equal("platform-password", dccOptions.RedisOptions.Password);
        Assert.Equal(60000, dccOptions.RedisOptions.SyncTimeout);
        Assert.Equal("Staging", dccOptions.Environment);
        Assert.Equal("platform-secret", dccOptions.ConfigObjectSecret);
        Assert.Equal("platform-secret", dccOptions.PublicSecret);
    }

    [Fact]
    public void ApplyPlatformConfiguration_Should_Fall_Back_To_AspNetCore_Environment()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["REDIS"] = """{"RedisHost":"platform-redis","RedisPort":4208,"RedisDb":15,"RedisPassword":"platform-password"}""",
                ["ASPNETCORE_ENVIRONMENT"] = "Production"
            })
            .Build();
        var dccOptions = new DccOptions();

        MasaStackStartup.ApplyPlatformConfiguration(configuration, dccOptions);

        Assert.Equal("Production", dccOptions.Environment);
    }

    [Fact]
    public void ApplyPlatformConfiguration_Should_Fail_When_Redis_Is_Missing()
    {
        var configuration = new ConfigurationBuilder().Build();
        var dccOptions = new DccOptions();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MasaStackStartup.ApplyPlatformConfiguration(configuration, dccOptions));

        Assert.Contains("masastack", ex.Message);
    }

    private sealed class FakeMasaStackConfig(string connectionString, string suffixIdentity) : IMasaStackConfig
    {
        public RedisModel RedisModel => throw new NotSupportedException();
        public ElasticModel ElasticModel => throw new NotSupportedException();
        public bool IsDemo => false;
        public string Version => string.Empty;
        public string Environment => "Staging";
        public string Namespace => string.Empty;
        public string Cluster => "Default";
        public string OtlpUrl => string.Empty;
        public string DomainName => string.Empty;
        public string AdminPwd => string.Empty;
        public string DccSecret => string.Empty;
        public string SuffixIdentity => suffixIdentity;

        public List<string> GetProjectList() => [];

        public string GetValue(string key) =>
            string.Equals(key, MasaStackConfigConstant.CONNECTIONSTRING, StringComparison.OrdinalIgnoreCase)
                ? connectionString
                : string.Empty;

        public Dictionary<string, string> GetValues() => new()
        {
            [MasaStackConfigConstant.CONNECTIONSTRING] = connectionString,
            [MasaStackConfigConstant.SUFFIX_IDENTITY] = suffixIdentity
        };
    }
}
