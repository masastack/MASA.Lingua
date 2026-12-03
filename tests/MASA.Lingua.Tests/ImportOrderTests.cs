using System.Text;
using System.Text.Json.Nodes;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Storage.EfCore;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 导入顺序陷阱的回归：先导入非默认语种时词条源文案是空的（源未知）；之后再导入默认语种，
/// 旧逻辑把「空 → 有值」当成源文案「变更」，把此前导入的译文全部标成待复核。
/// 现在补齐源文案只对齐基线、补做延后的校验，只有改写一个<b>已知</b>的源文案才会标待复核——
/// 所以无论按什么顺序导入，最终状态都一样。矩阵编辑（<c>UpsertEntryAsync</c>）与批量写入走同一条规则。
/// </summary>
public sealed class ImportOrderTests
{
    private const string Zh = "zh-CN"; // 项目默认语种（新建项目的默认值）
    private const string En = "en-US";
    private const string Ja = "ja-JP";
    private const string Ko = "ko-KR";

    private static ReadOnlyMemory<byte> Bytes(string json) => Encoding.UTF8.GetBytes(json);

    /// <summary>三个语种的同一批词条（占位符齐全）；日文只有一条，验证「只覆盖部分词条」的语种。</summary>
    private static readonly IReadOnlyDictionary<string, string> Checkout = new Dictionary<string, string>
    {
        [Zh] = """{ "checkout": { "pay": "立即支付 {amount} 元", "tip": "请输入优惠券码" }, "home": { "title": "首页" } }""",
        [En] = """{ "checkout": { "pay": "Pay {amount} now", "tip": "Enter coupon code" }, "home": { "title": "Home" } }""",
        [Ja] = """{ "checkout": { "pay": "{amount} 元を支払う" } }"""
    };

    private static async Task<List<JsonImportResult>> ImportInOrderAsync(
        ILinguaRepository repo, string code, IEnumerable<string> cultures, IReadOnlyDictionary<string, string> bundles)
    {
        var results = new List<JsonImportResult>();
        foreach (var culture in cultures)
        {
            results.Add(await repo.ImportJsonBundleAsync(code, culture, Bytes(bundles[culture])));
        }

        return results;
    }

    /// <summary>
    /// 项目最终状态里与导入顺序无关的那部分：每条词条的源文案，以及每个语种译文的文本 / 状态 / 备注 / 是否过时。
    /// 排序后逐行比较，不一致时 xUnit 会把两份清单都打出来，一眼能看出差在哪一行。
    /// </summary>
    private static async Task<List<string>> SnapshotAsync(ILinguaRepository repo, string code)
    {
        var project = await repo.GetProjectByCodeAsync(code);
        Assert.NotNull(project);
        return project!.Namespaces
            .SelectMany(n => n.Entries.Select(e => (Namespace: n.Code, Entry: e)))
            .SelectMany(x =>
            {
                var head = $"{x.Namespace}/{x.Entry.Key} src=[{x.Entry.SourceText}]";
                var rows = x.Entry.Translations
                    .Select(t => $"{head} {t.Culture}=[{t.Text}] {t.Status} comment=[{t.ReviewComment}] stale={t.IsStaleFor(x.Entry)}")
                    .ToList();
                return rows.Count > 0 ? rows : [$"{head} (no translations)"];
            })
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToList();
    }

    private static IEnumerable<IReadOnlyList<string>> Permutations(IReadOnlyList<string> items)
    {
        if (items.Count <= 1)
        {
            yield return items;
            yield break;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var rest = items.Where((_, index) => index != i).ToList();
            foreach (var tail in Permutations(rest))
            {
                yield return [items[i], .. tail];
            }
        }
    }

    // ---------------------------------------------------------------------
    // 陷阱本身：默认语种最后导入，之前导入的译文不能被标成待复核
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Importing_The_Default_Culture_Last_Should_Not_Mark_Earlier_Translations_Stale()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("order-last");

        var en = await h.Repo.ImportJsonBundleAsync("order-last", En, Bytes(Checkout[En]));
        var ja = await h.Repo.ImportJsonBundleAsync("order-last", Ja, Bytes(Checkout[Ja]));

        // 默认语种还没导入：词条的源文案是空的，导入结果如实告诉调用方
        Assert.Equal(3, en.SourceUnknownEntries);
        Assert.Equal(1, ja.SourceUnknownEntries);
        Assert.Equal(0, en.SourceFilled);

        var zh = await h.Repo.ImportJsonBundleAsync("order-last", Zh, Bytes(Checkout[Zh]));

        Assert.Equal(0, zh.StaleMarked);      // 旧逻辑：4（英文 3 条 + 日文 1 条）全被标成待复核
        Assert.Equal(3, zh.SourceFilled);     // 三条词条的源文案被补齐
        Assert.Equal(0, zh.AddedEntries);     // 词条在先导入英文时就已建好
        Assert.Equal(0, zh.SourceUnknownEntries);
        Assert.Equal(0, zh.FlaggedIssues);    // 占位符都齐全，补做的校验也没有发现问题
        Assert.Equal(Zh, zh.DefaultCulture);
        Assert.False(zh.DefaultCultureChanged);

        var project = (await h.Repo.GetProjectByCodeAsync("order-last"))!;
        var entries = project.Namespaces.SelectMany(n => n.Entries).ToList();
        Assert.Equal(3, entries.Count);
        foreach (var entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.SourceText));
            foreach (var tr in entry.Translations)
            {
                Assert.Equal(TranslationStatus.Approved, tr.Status);
                Assert.Null(tr.ReviewComment);
                Assert.False(tr.IsStaleFor(entry), $"{entry.Key}/{tr.Culture} 的源文案基线应已对齐");
            }
        }
    }

    [Fact]
    public async Task Rewriting_A_Known_Source_Should_Still_Mark_Other_Cultures_Stale_After_A_Late_Fill()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("order-rewrite");

        await ImportInOrderAsync(h.Repo, "order-rewrite", [En, Zh], Checkout); // 英文先、默认语种后：补齐

        // 此后改写一个「已知」的源文案：这才是真正的源文案变更，英文译文照旧进入待复核
        var rewritten = await h.Repo.ImportJsonBundleAsync("order-rewrite", Zh,
            Bytes("""{ "home": { "title": "主页" } }"""));
        Assert.Equal(1, rewritten.StaleMarked);
        Assert.Equal(0, rewritten.SourceFilled);

        var title = await h.EntryAsync("order-rewrite", "home", "title");
        var en = title.Translations.Single(t => t.Culture == En);
        Assert.Equal("主页", title.SourceText);
        Assert.Equal(TranslationStatus.NeedsReview, en.Status);
        Assert.Equal(EfCoreLinguaRepository.StaleSourceComment, en.ReviewComment);
        Assert.True(en.IsStaleFor(title));

        // 没被改写的词条不受影响
        var tip = await h.EntryAsync("order-rewrite", "checkout", "tip");
        Assert.Equal(TranslationStatus.Approved, tip.Translations.Single(t => t.Culture == En).Status);
    }

    [Fact]
    public async Task Case_Duplicate_Keys_In_The_Default_File_Should_Fill_One_Entry_Once()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("order-dup");

        await h.Repo.ImportJsonBundleAsync("order-dup", En, Bytes("""{ "ns": { "Title": "Home" } }"""));
        // 命名空间 / Key 忽略大小写：同一个文件里 Title 与 title 是同一条词条，后出现的覆盖先出现的
        var zh = await h.Repo.ImportJsonBundleAsync("order-dup", Zh,
            Bytes("""{ "ns": { "Title": "首页", "title": "主页" } }"""));

        Assert.Equal(1, zh.CaseDuplicateCount);
        Assert.Equal(1, zh.SourceFilled);   // 一条词条只补齐一次，不因为文件里写了两遍而数两次
        Assert.Equal(0, zh.StaleMarked);

        var entry = await h.EntryAsync("order-dup", "ns", "Title");
        Assert.Equal("主页", entry.SourceText);
        var en = entry.Translations.Single(t => t.Culture == En);
        Assert.Equal(TranslationStatus.Approved, en.Status);
        Assert.False(en.IsStaleFor(entry));
    }

    // ---------------------------------------------------------------------
    // 顺序无关：任意顺序的最终状态一致
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Every_Import_Order_Of_Three_Cultures_Should_End_In_The_Same_State()
    {
        using var h = await LinguaRepoHarness.CreateAsync();

        var orders = Permutations([Zh, En, Ja]).ToList();
        Assert.Equal(6, orders.Count);

        List<string>? baseline = null;
        var index = 0;
        foreach (var order in orders)
        {
            var code = $"order-perm-{index++}";
            await h.Repo.CreateProjectAsync(code);
            var results = await ImportInOrderAsync(h.Repo, code, order, Checkout);

            Assert.All(results, r => Assert.Equal(0, r.StaleMarked));
            var snapshot = await SnapshotAsync(h.Repo, code);
            Assert.Contains(snapshot, line => line.Contains("Approved"));
            Assert.DoesNotContain(snapshot, line => line.Contains("NeedsReview") || line.Contains("stale=True"));

            baseline ??= snapshot;
            Assert.Equal(baseline, snapshot);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    public async Task Random_Bundles_Should_End_In_The_Same_State_For_Two_Random_Import_Orders(int seed)
    {
        // 固定种子的随机数据：每个语种随机覆盖一部分词条，译文随机漏掉占位符；
        // 不变量：两种随机顺序下，最终状态、新增 / 更新 / 校验问题的总数都相同，且从不触发待复核。
        var rng = new Random(seed);
        string[] cultures = [Zh, En, Ja, Ko];
        (string Namespace, string Key)[] keys =
            [("a", "k1"), ("a", "k2"), ("a", "k3"), ("b", "k1"), ("b", "k2"), ("", "rootKey")];
        var bundles = cultures.ToDictionary(c => c, c => RandomBundle(rng, c, keys));

        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("rand-a");
        await h.Repo.CreateProjectAsync("rand-b");

        var orderA = cultures.OrderBy(_ => rng.Next()).ToList();
        var orderB = cultures.OrderBy(_ => rng.Next()).ToList();
        var resultsA = await ImportInOrderAsync(h.Repo, "rand-a", orderA, bundles);
        var resultsB = await ImportInOrderAsync(h.Repo, "rand-b", orderB, bundles);

        var because = $"seed={seed} orderA=[{string.Join(",", orderA)}] orderB=[{string.Join(",", orderB)}]";
        Assert.True(resultsA.All(r => r.StaleMarked == 0) && resultsB.All(r => r.StaleMarked == 0), because);
        Assert.True(resultsA.Sum(r => r.AddedEntries) == resultsB.Sum(r => r.AddedEntries), because);
        Assert.True(resultsA.Sum(r => r.UpdatedTranslations) == resultsB.Sum(r => r.UpdatedTranslations), because);
        Assert.True(resultsA.Sum(r => r.FlaggedIssues) == resultsB.Sum(r => r.FlaggedIssues), because);
        Assert.Equal(await SnapshotAsync(h.Repo, "rand-a"), await SnapshotAsync(h.Repo, "rand-b"));
    }

    /// <summary>某个语种的随机文件：至少含一条词条；默认语种的源文案以较高概率带占位符，其它语种的译文随机漏掉它。</summary>
    private static string RandomBundle(Random rng, string culture, (string Namespace, string Key)[] keys)
    {
        var chosen = keys.Where(_ => rng.NextDouble() < 0.6).ToList();
        if (chosen.Count == 0)
        {
            chosen.Add(keys[rng.Next(keys.Length)]);
        }

        var root = new JsonObject();
        foreach (var (ns, key) in chosen)
        {
            var withPlaceholder = culture == Zh ? rng.NextDouble() < 0.7 : rng.NextDouble() < 0.5;
            var text = $"{culture} {ns}.{key}" + (withPlaceholder ? " {count}" : "");

            if (ns.Length == 0)
            {
                root[key] = text;
                continue;
            }

            if (root[ns] is not JsonObject branch)
            {
                root[ns] = branch = new JsonObject();
            }

            branch[key] = text;
        }

        return root.ToJsonString();
    }

    // ---------------------------------------------------------------------
    // 补齐源文案时补做延后的校验：计入一次，不改状态
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Filling_The_Source_Should_Run_The_Deferred_Validation_Exactly_Once_And_Keep_Statuses()
    {
        const string zh = """{ "pay": "支付 {amount} 元" }""";
        const string en = """{ "pay": "Pay now" }"""; // 漏了 {amount}

        using var h = await LinguaRepoHarness.CreateAsync();

        // 顺序一：默认语种先导入 → 英文导入时源文案已知，当场统计
        await h.Repo.CreateProjectAsync("deferred-a");
        await h.Repo.ImportJsonBundleAsync("deferred-a", Zh, Bytes(zh));
        var enNow = await h.Repo.ImportJsonBundleAsync("deferred-a", En, Bytes(en));
        Assert.Equal(1, enNow.FlaggedIssues);

        // 顺序二：英文先导入 → 源文案未知，没法校验；补齐源文案那一次补做并统计
        await h.Repo.CreateProjectAsync("deferred-b");
        var enFirst = await h.Repo.ImportJsonBundleAsync("deferred-b", En, Bytes(en));
        Assert.Equal(0, enFirst.FlaggedIssues);
        Assert.Equal(1, enFirst.SourceUnknownEntries);

        var zhLater = await h.Repo.ImportJsonBundleAsync("deferred-b", Zh, Bytes(zh));
        Assert.Equal(1, zhLater.FlaggedIssues);
        Assert.Equal(1, zhLater.SourceFilled);
        Assert.Equal(0, zhLater.StaleMarked);

        // 两种顺序最终一致：导入一律按已审核入库、违规留给发布门禁，补做的校验不改状态也不写备注
        var pay = await h.EntryAsync("deferred-b", "", "pay");
        var enTr = pay.Translations.Single(t => t.Culture == En);
        Assert.Equal(TranslationStatus.Approved, enTr.Status);
        Assert.Null(enTr.ReviewComment);
        Assert.Equal(await SnapshotAsync(h.Repo, "deferred-a"), await SnapshotAsync(h.Repo, "deferred-b"));
    }

    // ---------------------------------------------------------------------
    // 矩阵 / API 路径：UpsertEntryAsync 与批量写入同一条规则
    // ---------------------------------------------------------------------

    [Fact]
    public async Task UpsertEntry_Filling_An_Unknown_Source_Should_Rebaseline_And_Keep_Translations_Approved()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("matrix-fill");

        // 只导入过英文：词条的源文案是空的
        await h.Repo.ImportJsonBundleAsync("matrix-fill", En, Bytes("""{ "ns": { "title": "Home" } }"""));
        Assert.Equal(string.Empty, (await h.EntryAsync("matrix-fill", "ns", "title")).SourceText);

        // 在矩阵里补上源文案（不带译文）：补齐，不是改写
        await h.Repo.UpsertEntryAsync("matrix-fill", "ns", "title", "首页", null, null);

        var filled = await h.EntryAsync("matrix-fill", "ns", "title");
        var en = filled.Translations.Single(t => t.Culture == En);
        Assert.Equal("首页", filled.SourceText);
        Assert.Equal(TranslationStatus.Approved, en.Status);
        Assert.Null(en.ReviewComment);
        Assert.False(en.IsStaleFor(filled));

        // 之后改写这条已知的源文案：照旧标待复核
        await h.Repo.UpsertEntryAsync("matrix-fill", "ns", "title", "主页", null, null);

        var rewritten = await h.EntryAsync("matrix-fill", "ns", "title");
        en = rewritten.Translations.Single(t => t.Culture == En);
        Assert.Equal(TranslationStatus.NeedsReview, en.Status);
        Assert.Equal(EfCoreLinguaRepository.StaleSourceComment, en.ReviewComment);
        Assert.True(en.IsStaleFor(rewritten));
    }

    [Fact]
    public async Task UpsertEntry_Filling_The_Source_Together_With_A_Translation_Should_Validate_That_Translation()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("matrix-fill-validate");
        await h.Repo.ImportJsonBundleAsync("matrix-fill-validate", En, Bytes("""{ "ns": { "pay": "Pay now" } }"""));

        // 同一次写入既补齐源文案又提交日文译文：日文译文漏了 {amount}，按写入校验降级为待复核；
        // 之前导入的英文译文只对齐基线，状态不动
        await h.Repo.UpsertEntryAsync("matrix-fill-validate", "ns", "pay", "支付 {amount} 元", null, null,
            new Dictionary<string, string> { [Ja] = "今すぐ支払う" });

        var entry = await h.EntryAsync("matrix-fill-validate", "ns", "pay");
        Assert.Equal(TranslationStatus.NeedsReview, entry.Translations.Single(t => t.Culture == Ja).Status);
        var en = entry.Translations.Single(t => t.Culture == En);
        Assert.Equal(TranslationStatus.Approved, en.Status);
        Assert.False(en.IsStaleFor(entry));
    }

    [Fact]
    public async Task UpsertTranslationsBatch_Should_Distinguish_Filling_From_Rewriting_The_Source()
    {
        using var h = await LinguaRepoHarness.CreateAsync();
        await h.Repo.CreateProjectAsync("batch-fill");
        await h.Repo.ImportJsonBundleAsync("batch-fill", En, Bytes("""{ "ns": { "title": "Home" } }"""));

        // 补齐：批量写入带来默认语种的源文案与日文译文，未提供的英文译文只对齐基线
        await h.Repo.UpsertTranslationsBatchAsync("batch-fill",
        [
            new TranslationUpsertBatchItem("ns", "title", "首页", null, null,
                new Dictionary<string, string> { [Ja] = "ホーム" }, TranslationStatus.AiTranslated)
        ]);

        var filled = await h.EntryAsync("batch-fill", "ns", "title");
        Assert.Equal("首页", filled.SourceText);
        var en = filled.Translations.Single(t => t.Culture == En);
        Assert.Equal(TranslationStatus.Approved, en.Status);
        Assert.False(en.IsStaleFor(filled));
        Assert.Equal(TranslationStatus.AiTranslated, filled.Translations.Single(t => t.Culture == Ja).Status);

        // 改写已知的源文案：没有在这次批量里重新提供的英文译文进入待复核，刚写入的日文译文以新源文案为基线
        await h.Repo.UpsertTranslationsBatchAsync("batch-fill",
        [
            new TranslationUpsertBatchItem("ns", "title", "主页", null, null,
                new Dictionary<string, string> { [Ja] = "ホームページ" }, TranslationStatus.AiTranslated)
        ]);

        var rewritten = await h.EntryAsync("batch-fill", "ns", "title");
        en = rewritten.Translations.Single(t => t.Culture == En);
        Assert.Equal(TranslationStatus.NeedsReview, en.Status);
        Assert.Equal(EfCoreLinguaRepository.StaleSourceComment, en.ReviewComment);
        var ja = rewritten.Translations.Single(t => t.Culture == Ja);
        Assert.Equal(TranslationStatus.AiTranslated, ja.Status);
        Assert.False(ja.IsStaleFor(rewritten));
    }
}
