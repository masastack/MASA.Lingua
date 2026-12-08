using System.Text;
using MASA.Lingua.AI;
using MASA.Lingua.AI.Services;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Compilation;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Serialization;
using MASA.Lingua.Core.Validation;
using MASA.Lingua.Storage.EfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MASA.Lingua.Tests;

public sealed class LinguaPlatformTests
{
    [Fact]
    public void JsonBundleConverter_Should_Parse_Nested_And_Flat_Json_And_RoundTrip()
    {
        var nestedVueJson = """
        {
          "common": {
            "ok": "确定",
            "cancel": "取消"
          },
          "order": {
            "btn": {
              "submit": "提交订单 ({count})"
            }
          }
        }
        """;

        var parsed = JsonBundleConverter.ParseExistingJson(Encoding.UTF8.GetBytes(nestedVueJson));
        Assert.Equal(3, parsed.Count);
        Assert.Contains(parsed, x => x.Namespace == "common" && x.Key == "ok" && x.Value == "确定");
        Assert.Contains(parsed, x => x.Namespace == "order" && x.Key == "btn.submit" && x.Value == "提交订单 ({count})");

        var reSerializedBytes = JsonBundleConverter.ToNestedJsonUtf8Bytes(parsed);
        var lookup = JsonBundleConverter.FlattenToLookupDictionary(reSerializedBytes);

        // 同时支持 Vue 的 "." 与 .NET 的 ":" 路径查找
        Assert.Equal("提交订单 ({count})", lookup["order.btn.submit"]);
        Assert.Equal("提交订单 ({count})", lookup["order:btn:submit"]);
        Assert.Equal("确定", lookup["common.ok"]);

        // 项目根（空命名空间）：顶层扁平 Key 发布为 JSON 根级裸 Key，客户端按裸 Key 直查，无任何前缀
        var flatJson = """{"RoleNotExist":"当前角色不存在","UserFrozen":"当前用户已被冻结"}""";
        var flatParsed = JsonBundleConverter.ParseExistingJson(Encoding.UTF8.GetBytes(flatJson)); // defaultNamespace 缺省 = 项目根
        Assert.All(flatParsed, x => Assert.Equal("", x.Namespace));
        var flatLookup = JsonBundleConverter.FlattenToLookupDictionary(JsonBundleConverter.ToNestedJsonUtf8Bytes(flatParsed));
        Assert.Equal("当前角色不存在", flatLookup["RoleNotExist"]);
        Assert.Equal("当前用户已被冻结", flatLookup["UserFrozen"]);
    }

    [Fact]
    public void BundleCompiler_Should_Merge_Shared_Namespace_Fallback_And_Project_Override()
    {
        var compiler = new BundleCompiler();

        var layers = new[]
        {
            // 1. 公共共享命名空间默认语种 (zh-CN)
            new TranslationLayer("Shared:zh-CN", [
                new TranslationItem("common", "ok", "确定"),
                new TranslationItem("common", "onlyInZh", "仅中文提示")
            ]),
            // 2. 公共共享命名空间目标语种 (en-US)
            new TranslationLayer("Shared:en-US", [
                new TranslationItem("common", "ok", "OK")
            ]),
            // 3. 子项目覆盖公共命名空间同名 Key，并定义自有命名空间
            new TranslationLayer("Project:en-US", [
                new TranslationItem("common", "ok", "Confirm Order"),
                new TranslationItem("order", "pay", "Pay Now")
            ])
        };

        var bundle = compiler.Compile("shop-vue", "en-US", layers);

        Assert.StartsWith("\"lingua-", bundle.ETag);
        Assert.Equal("Confirm Order", bundle.LookupEntries["common.ok"]); // 子项目 Override 公共词条
        Assert.Equal("仅中文提示", bundle.LookupEntries["common.onlyInZh"]); // 未翻译词条自动回退到默认语言
        Assert.Equal("Pay Now", bundle.LookupEntries["order.pay"]);
    }

    [Fact]
    public void DeterministicValidator_Should_Catch_Missing_Placeholders_MaxLength_And_Glossary_Violations()
    {
        var validator = new DeterministicTranslationValidator();
        var entry = new TranslationEntry
        {
            Namespace = new TranslationNamespace { Code = "order" },
            Key = "refundTip",
            SourceText = "进入 Lingua 工作台可申请 {days} 天无理由退货",
            MaxLength = 30
        };

        var glossary = new List<GlossaryTerm>
        {
            new()
            {
                SourceTerm = "Lingua",
                DoNotTranslate = true
            },
            new()
            {
                SourceTerm = "工作台",
                DoNotTranslate = false,
                TargetTranslations = new(StringComparer.OrdinalIgnoreCase) { ["en-US"] = "Workspace" }
            }
        };

        // 故意构造：1) 遗漏 {days} 占位符；2) 超出 30 字符限制；3) 未保留 Lingua 品牌名；4) 未将“工作台”译为 Workspace
        var badTranslation = "Go to the system dashboard to apply for a hassle-free return policy now";
        var issues = validator.ValidateEntry(entry, "en-US", badTranslation, glossary);

        Assert.Contains(issues, i => i.RuleCode == "PLACEHOLDER_MISSING");
        Assert.Contains(issues, i => i.RuleCode == "MAX_LENGTH_EXCEEDED");
        Assert.Contains(issues, i => i.RuleCode == "GLOSSARY_DNT_VIOLATION");
        Assert.Contains(issues, i => i.RuleCode == "GLOSSARY_TERM_MISMATCH");
    }

    [Fact]
    public void PostgreSql_Should_Generate_Valid_DDL()
    {
        var optionsBuilder = new DbContextOptionsBuilder<LinguaDbContext>();
        LinguaStorageExtensions.ConfigureDbContextOptions(
            optionsBuilder,
            "Host=127.0.0.1;Port=5432;Database=lingua;Username=postgres;Password=pwd");

        using var db = new LinguaDbContext(optionsBuilder.Options);
        var ddl = db.Database.GenerateCreateScript();

        // 表名不带项目前缀，且语义与实体一一对应
        Assert.Contains("CREATE TABLE projects", ddl);
        Assert.Contains("CREATE TABLE translation_namespaces", ddl);
        Assert.Contains("CREATE TABLE translation_entries", ddl);
        Assert.Contains("CREATE TABLE translation_values", ddl);
        Assert.Contains("CREATE TABLE glossary_terms", ddl);
        Assert.Contains("CREATE TABLE publish_snapshots", ddl);
        Assert.DoesNotContain("lingua_", ddl);

        // JSON 走原生 jsonb；作用域唯一性用部分唯一索引拆开（目标库 PG 14 没有 NULLS NOT DISTINCT）
        Assert.Contains("publish_policy jsonb", ddl);
        Assert.Contains("WHERE project_id IS NULL", ddl);
        Assert.Contains("WHERE project_id IS NOT NULL", ddl);

        // 行版本并发令牌用 PostgreSQL 系统列 xmin（系统列不出现在 CREATE TABLE 里，只能在模型上断言）
        var projectType = db.Model.FindEntityType(typeof(Project));
        Assert.NotNull(projectType);
        var rowVersion = Assert.Single(projectType!.GetProperties(), p => p.IsConcurrencyToken);
        Assert.Equal("xmin", rowVersion.GetColumnName());
        Assert.Equal(typeof(uint), rowVersion.ClrType);
    }

    // ---------------------------------------------------------------------
    // 术语库（Glossary）：词边界 / 最长匹配与 AI 修复
    // ---------------------------------------------------------------------

    [Fact]
    public void GlossaryValidator_Should_Use_WordBoundary_LongestMatch_And_CaseSensitivity()
    {
        var validator = new DeterministicTranslationValidator();

        GlossaryTerm Term(string source, string? en, bool dnt = false, bool caseSensitive = false) => new()
        {
            SourceTerm = source,
            DoNotTranslate = dnt,
            CaseSensitive = caseSensitive,
            TargetTranslations = en is null
                ? new(StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase) { ["en-US"] = en }
        };

        TranslationEntry Entry(string source) => new()
        {
            Namespace = new TranslationNamespace { Code = "t" },
            Key = "k",
            SourceText = source
        };

        // 1. 拉丁术语词边界："Lingua" 不应命中 "Linguaphone"，因此译文不含 Lingua 也不报错
        var lingua = Term("Lingua", null, dnt: true);
        Assert.DoesNotContain(
            validator.ValidateEntry(Entry("Linguaphone 商店"), "en-US", "Phone store", [lingua]),
            i => i.RuleCode.StartsWith("GLOSSARY_"));
        Assert.Contains(
            validator.ValidateEntry(Entry("欢迎使用 Lingua 平台"), "en-US", "Welcome to the platform", [lingua]),
            i => i.RuleCode == "GLOSSARY_DNT_VIOLATION");

        // 2. 区分大小写：开启后小写 lingua 不命中；译文大小写也必须一致
        var strict = Term("Lingua", null, dnt: true, caseSensitive: true);
        Assert.DoesNotContain(
            validator.ValidateEntry(Entry("lingua 平台"), "en-US", "platform", [strict]),
            i => i.RuleCode.StartsWith("GLOSSARY_"));
        Assert.Contains(
            validator.ValidateEntry(Entry("Lingua 平台"), "en-US", "lingua platform", [strict]),
            i => i.RuleCode == "GLOSSARY_DNT_VIOLATION");
        // 默认不区分大小写时，源侧与译侧一致地忽略大小写
        Assert.DoesNotContain(
            validator.ValidateEntry(Entry("Lingua 平台"), "en-US", "lingua platform", [lingua]),
            i => i.RuleCode.StartsWith("GLOSSARY_"));

        // 3. 最长匹配优先：术语表同时存在「结算」与「未结算」时，「未结算」处不再要求出现 Checkout
        var checkout = Term("结算", "Checkout");
        var unsettled = Term("未结算", "Unsettled");
        var okIssues = validator.ValidateEntry(Entry("订单未结算"), "en-US", "Order unsettled", [checkout, unsettled]);
        Assert.DoesNotContain(okIssues, i => i.RuleCode.StartsWith("GLOSSARY_"));

        // 同一句里另有独立的「结算」时仍需约束
        var mixed = validator.ValidateEntry(Entry("订单未结算，请去结算"), "en-US", "Order unsettled, please pay", [checkout, unsettled]);
        Assert.Contains(mixed, i => i.RuleCode == "GLOSSARY_TERM_MISMATCH" && i.SuggestedFix == "Checkout");

        // 4. 英文复数容忍：目标侧不加词边界
        var workspace = Term("工作台", "Workspace");
        Assert.DoesNotContain(
            validator.ValidateEntry(Entry("管理多个工作台"), "en-US", "Manage multiple Workspaces", [workspace]),
            i => i.RuleCode.StartsWith("GLOSSARY_"));

        // 5. 术语违规一律视为阻断问题（包括 Warning 级的标准译法不一致）
        var mismatch = validator.ValidateEntry(Entry("进入工作台"), "en-US", "Go to Dashboard", [workspace]);
        var issue = Assert.Single(mismatch, i => i.RuleCode == "GLOSSARY_TERM_MISMATCH");
        Assert.Equal(IssueSeverity.Warning, issue.Severity);
        Assert.True(issue.IsBlocking);
        Assert.False(new ValidationIssue("t.k", "en-US", "EMPTY_TRANSLATION", IssueSeverity.Warning, "x").IsBlocking);
    }

    [Fact]
    public async Task AiTranslation_Should_Only_Inject_Relevant_Glossary_And_Repair_Blocking_Violations_Once()
    {
        var entryId = Guid.NewGuid();
        var item = new AiTranslationRequestItem(
            entryId, "order", "refundPolicy", "进入工作台可申请 {days} 天无理由退货", "订单详情页底部退货说明", 60);

        var glossary = new List<GlossaryTerm>
        {
            new()
            {
                SourceTerm = "工作台",
                TargetTranslations = new(StringComparer.OrdinalIgnoreCase) { ["en-US"] = "Workspace" }
            },
            new()
            {
                SourceTerm = "结算",
                TargetTranslations = new(StringComparer.OrdinalIgnoreCase) { ["en-US"] = "Checkout" }
            }
        };

        // 第一次：缺占位符 + 未使用标准译法；第二次（修复重试）：返回合规译文
        var client = new ScriptedChatClient(
            $$"""{"{{entryId}}": "Go to Dashboard to request a return"}""",
            $$"""{"{{entryId}}": "Go to Workspace to request a {days}-day return"}""");

        var service = new AiTranslationService(
            new DeterministicTranslationValidator(),
            NullLogger<AiTranslationService>.Instance,
            client,
            Options.Create(new LinguaAiOptions()));

        var results = await service.TranslateBatchAsync("shop-vue", "zh-CN", ["en-US"], [item], glossary);

        var result = Assert.Single(results);
        Assert.Equal("Go to Workspace to request a {days}-day return", result.TranslatedText);
        Assert.DoesNotContain(result.ValidationIssues, i => i.IsBlocking);

        // 恰好两次调用：首次翻译 + 一次修复重试
        Assert.Equal(2, client.Prompts.Count);

        // 只注入本批源文案命中的术语：「结算」未出现在源文案中，不应出现在 Prompt 里
        Assert.Contains("工作台", client.Prompts[0]);
        Assert.DoesNotContain("结算", client.Prompts[0]);
        Assert.Contains("工作台", client.Prompts[1]);
        Assert.DoesNotContain("结算", client.Prompts[1]);
        // 修复 Prompt 带上具体问题与建议修复值
        Assert.Contains("previousTranslation", client.Prompts[1]);
        Assert.Contains("Workspace", client.Prompts[1]);
    }

    [Fact]
    public async Task AiTranslation_Should_Keep_Original_And_Report_Blocking_When_Repair_Does_Not_Help()
    {
        var entryId = Guid.NewGuid();
        var item = new AiTranslationRequestItem(entryId, "order", "k", "进入工作台", null, null);
        var glossary = new List<GlossaryTerm>
        {
            new()
            {
                SourceTerm = "工作台",
                TargetTranslations = new(StringComparer.OrdinalIgnoreCase) { ["en-US"] = "Workspace" }
            }
        };

        var client = new ScriptedChatClient($$"""{"{{entryId}}": "Go to Dashboard"}""");
        var service = new AiTranslationService(
            new DeterministicTranslationValidator(),
            NullLogger<AiTranslationService>.Instance,
            client,
            Options.Create(new LinguaAiOptions()));

        var result = Assert.Single(await service.TranslateBatchAsync("shop-vue", "zh-CN", ["en-US"], [item], glossary));

        // 修复重试仍违规：只重试一次，保留原译文，并把阻断问题交给调用方（调用方据此标记为待复核）
        Assert.Equal(2, client.Prompts.Count);
        Assert.Equal("Go to Dashboard", result.TranslatedText);
        Assert.Contains(result.ValidationIssues, i => i.IsBlocking && i.RuleCode == "GLOSSARY_TERM_MISMATCH");
    }

    // ---------------------------------------------------------------------
    // 阶段 0：语种规范化、版本指纹
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("en-us", "en-US")]
    [InlineData("zh_CN", "zh-CN")]
    [InlineData(" JA-jp ", "ja-JP")]
    [InlineData("zh-hant-tw", "zh-Hant-TW")]
    public void LinguaCultures_Should_Normalize_To_Bcp47(string input, string expected)
    {
        Assert.Equal(expected, Core.Localization.LinguaCultures.Normalize(input));
    }

    [Fact]
    public void LinguaCultures_Resolve_Should_Reject_Garbage_And_Map_To_Existing_Project_Culture()
    {
        Assert.Throws<Core.Localization.LinguaValidationException>(() => Core.Localization.LinguaCultures.Resolve("../etc"));
        Assert.Throws<Core.Localization.LinguaValidationException>(() => Core.Localization.LinguaCultures.Resolve("xx-YY"));
        Assert.Throws<Core.Localization.LinguaValidationException>(() => Core.Localization.LinguaCultures.Resolve(""));

        // 项目已有的写法优先；语种目录内的新语种可以通过
        Assert.Equal("en-US", Core.Localization.LinguaCultures.Resolve("en-us", ["zh-CN", "en-US"]));
        Assert.Equal("fr-FR", Core.Localization.LinguaCultures.Resolve("fr_fr", ["zh-CN"]));
    }

    [Fact]
    public void LinguaCultures_Catalog_Should_Come_From_Icu_With_Stable_Ordering()
    {
        var catalog = Core.Localization.LinguaCultures.Catalog;

        // 目录来自 ICU，没有任何人工清单
        Assert.True(catalog.Count > 200, $"语种目录只有 {catalog.Count} 项，ICU 目录没有接上");
        Assert.Contains(catalog, c => c.Code == "ko-KR");
        Assert.Contains(catalog, c => c.Code == "af-ZA");

        // 按语种代码排序：几百项的下拉必须有可预测的顺序，同一语言的不同地区变体相邻
        var codes = catalog.Select(c => c.Code).ToList();
        Assert.Equal(codes.OrderBy(c => c, StringComparer.Ordinal).ToList(), codes);

        // 目录里不能有本类自己解析不了的历史代码（如 zh-CHS）：选中即报错的项不该出现在下拉里
        Assert.All(catalog, c => Assert.Equal(c.Code, Core.Localization.LinguaCultures.Normalize(c.Code)));

        // 名称取自 ICU 的 NativeName（不是退回代码）
        Assert.NotEqual("ko-KR", Core.Localization.LinguaCultures.GetName("ko-KR"));
        // 不认识的代码原样返回，不抛异常（历史数据里可能存着已弃用的代码）
        Assert.Equal("zz-ZZ", Core.Localization.LinguaCultures.GetName("zz-ZZ"));
    }

    /// <summary>
    /// 校验的判据是「ICU 认不认识这个预定义文化」，与目录枚举结果无关。
    /// 这条测试钉住两个方向：枚举不到的真实代码必须放行（zh-CN 是本平台默认源语种），
    /// 能凭空合成出来的假代码必须继续拒绝。
    /// </summary>
    [Theory]
    [InlineData("zh-CN", true)]     // ICU 不枚举（规范成 zh-Hans-CN），但它是真实预定义文化
    [InlineData("zh-TW", true)]
    [InlineData("zh-HK", true)]
    [InlineData("zh-Hans-CN", true)] // ICU 枚举结果里的规范写法
    [InlineData("en-US", true)]
    [InlineData("iw", true)]        // 旧别名，ICU 认
    [InlineData("xx-YY", false)]    // 可合成但非预定义：必须拒绝
    [InlineData("zz-ZZ", false)]
    [InlineData("zh-CHS", false)]   // 不符合 BCP47 脚本段写法
    public void LinguaCultures_IsKnownCulture_Should_Follow_Icu_Not_Enumeration(string code, bool expected)
    {
        Assert.Equal(expected, Core.Localization.LinguaCultures.IsKnownCulture(code));

        if (expected)
        {
            Assert.Equal(code, Core.Localization.LinguaCultures.Resolve(code, ["en-US"]));
        }
        else
        {
            Assert.Throws<Core.Localization.LinguaValidationException>(
                () => Core.Localization.LinguaCultures.Resolve(code, ["en-US"]));
        }
    }

    /// <summary>
    /// 默认语种必须永远可选：它是词条源文案语种，也是新项目的初始值。
    /// ICU 的枚举结果里没有 zh-CN，所以下拉候选必须靠 <c>WithExtraCodes</c> 补进来，而不是靠硬编码清单。
    /// </summary>
    [Fact]
    public void LinguaCultures_WithExtraCodes_Should_Make_InUse_Cultures_Selectable()
    {
        var defaultCulture = Core.Localization.LinguaCultures.DefaultSourceCulture;
        var withDefault = Core.Localization.LinguaCultures.WithExtraCodes([defaultCulture]);

        Assert.Contains(withDefault, c => c.Code == defaultCulture);
        Assert.Equal(withDefault.Select(c => c.Code).OrderBy(c => c, StringComparer.Ordinal),
            withDefault.Select(c => c.Code));

        // 假代码补不进去（显示层与校验层同一判据）
        var withFake = Core.Localization.LinguaCultures.WithExtraCodes(["xx-YY"]);
        Assert.DoesNotContain(withFake, c => c.Code == "xx-YY");

        // 已存在的代码不会重复
        Assert.Single(withDefault, c => c.Code == "ko-KR");
    }

    /// <summary>
    /// 语种目录的搜索字段：中文名（韩语）、英文名（Korean）、本地名（한국어）、代码（ko-KR）都要能用。
    /// 中文名尤其重要——它来自 ICU 的 DisplayName，随 CurrentUICulture 变化，
    /// 若按容器区域设置取（常见为 en-US）就会变成 "Korean (Korea)"，中文用户搜「韩语」会一无所获。
    /// </summary>
    [Fact]
    public void LinguaCultures_Options_Should_Carry_Searchable_Names_Including_Chinese()
    {
        var ko = Core.Localization.LinguaCultures.Catalog.First(c => c.Code == "ko-KR");

        Assert.Equal("한국어(대한민국)", ko.NativeName);
        Assert.Contains("Korean", ko.EnglishName, StringComparison.Ordinal);
        Assert.Contains("韩语", ko.ChineseName, StringComparison.Ordinal);

        // 与 CurrentUICulture 无关：即使当前线程是英文环境，中文名仍是中文
        var original = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");
            var underEnglish = Core.Localization.LinguaCultures.Catalog.First(c => c.Code == "ko-KR");
            Assert.Contains("韩语", underEnglish.ChineseName, StringComparison.Ordinal);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void LinguaCultures_Resolve_Should_Accept_Every_Catalog_Culture()
    {
        // 下拉里能选到的语种，Resolve 必须都能收（否则「选中即保存」会在界面上直接报错）
        foreach (var culture in Core.Localization.LinguaCultures.Catalog)
        {
            Assert.Equal(culture.Code, Core.Localization.LinguaCultures.Resolve(culture.Code, ["en-US"]));
        }

        // 同理：WithExtraCodes 补进来的项也必须都能被收下
        foreach (var culture in Core.Localization.LinguaCultures.WithExtraCodes(
                     [Core.Localization.LinguaCultures.DefaultSourceCulture]))
        {
            Assert.Equal(culture.Code, Core.Localization.LinguaCultures.Resolve(culture.Code, ["en-US"]));
        }
    }

    [Fact]
    public void BundleCompiler_VersionHash_Should_Cover_All_Cultures_And_Published_Bytes_Should_Keep_ETag()
    {
        var compiler = new BundleCompiler();

        var a = BundleCompiler.ComputeVersionHash([("zh-CN", "aaaa"), ("en-US", "bbbb")]);
        var reordered = BundleCompiler.ComputeVersionHash([("en-US", "bbbb"), ("zh-CN", "aaaa")]);
        var changedSecond = BundleCompiler.ComputeVersionHash([("zh-CN", "aaaa"), ("en-US", "cccc")]);

        Assert.Equal(a, reordered);          // 与语种顺序无关
        Assert.NotEqual(a, changedSecond);   // 非首个语种变化，指纹也会变化（旧实现只取首个语种）
        Assert.Equal("initial", BundleCompiler.ComputeVersionHash([]));

        var compiled = compiler.Compile("p", "zh-CN", [new TranslationLayer("Project:zh-CN", [new TranslationItem("common", "ok", "确定")])]);
        var restored = compiler.FromPublishedBytes("p", "zh-CN", compiled.NestedJsonUtf8Bytes.ToArray());
        Assert.Equal(compiled.ETag, restored.ETag);
        Assert.Equal("确定", restored.LookupEntries["common.ok"]);
    }
}
