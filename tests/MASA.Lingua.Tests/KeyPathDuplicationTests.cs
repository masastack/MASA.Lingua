using System.Globalization;
using System.Text;
using System.Text.Json;
using MASA.Lingua.Core.Compilation;
using MASA.Lingua.Core.Publishing;
using MASA.Lingua.Core.Serialization;
using MASA.Lingua.SDK.Abstractions;
using MASA.Lingua.SDK.AspNetCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// Key / 命名空间重复（键路径冲突）与大小写不敏感的纯函数回归：
/// 发布产物的两种表示（嵌套 / 扁平）共用同一套路径规则，快照编码保持两侧内容与 ETag 不变；
/// 命名空间 / Key 忽略大小写的路径规则、增量与批量冲突检测口径一致，SDK 取词口径同样忽略大小写。
/// 真实案例：MAUI 上项目根的裸 key「Confirm」与命名空间「Confirm」并存，客户端取不到翻译值。
/// </summary>
public sealed class KeyPathDuplicationTests
{
    // ------------------------------------------------------------------
    // 纯函数：路径规则、编译产物、快照编码
    // ------------------------------------------------------------------

    [Fact]
    public void Nested_Flat_And_Conflict_Detection_Share_One_Path_Rule()
    {
        // 命名空间 / key 带空白、根 key 含冒号：嵌套 / 扁平以前各自取不同规则，会出现「嵌套是 A、扁平是 B」的分叉
        (string Namespace, string Key, string Value)[] entries =
        [
            ("Confirm ", "Title", "标题"),
            ("", "a:b", "冒号"),
            ("common", " ok ", "好"),
        ];

        var nested = JsonBundleConverter.ToNestedJsonUtf8Bytes(entries);
        var flat = JsonBundleConverter.ToFlatJsonUtf8Bytes(entries);

        static string[] Paths(byte[] json) => JsonBundleConverter.ParseExistingJson(json)
            .Select(t => string.IsNullOrEmpty(t.Namespace) ? t.Key : $"{t.Namespace}.{t.Key}")
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["Confirm.Title", "a.b", "common.ok"], Paths(flat));
        Assert.Equal(Paths(flat), Paths(nested));

        // 冲突检测与发布走同一条路径：根 key「a:b」与词条 a/b 是同一个位置
        var conflict = Assert.Single(JsonBundleConverter.DetectPathConflicts([("", "a:b"), ("a", "b")]));
        Assert.Equal("a.b", conflict.JsonPath);
        Assert.Empty(JsonBundleConverter.DetectPathConflicts([("Confirm ", "Title"), ("Confirm", "Other")]));
    }

    [Fact]
    public void ParseExistingJson_Should_Trim_Segments_And_Skip_Empty_Keys()
    {
        const string json = """{ " Confirm ": { " Title ": "t", "": "x" }, " a . b ": "v", "  ": "z" }""";

        var parsed = JsonBundleConverter.ParseExistingJson(Encoding.UTF8.GetBytes(json));

        Assert.Equal(
            [("Confirm", "Title", "t"), ("a", "b", "v")],
            parsed.OrderBy(p => p.Namespace, StringComparer.Ordinal).Select(p => (p.Namespace, p.Key, p.Value)));
    }

    private static CompiledBundle CompileConflictBundle(BundleCompiler compiler) =>
        compiler.Compile("p", "en-US",
        [
            new TranslationLayer("Project:en-US",
            [
                new TranslationItem("", "Confirm", "Confirm"),
                new TranslationItem("Confirm", "Title", "Confirm Title"),
                new TranslationItem("common", "ok", "OK"),
            ])
        ]);

    [Fact]
    public void FromPublishedBytes_Should_Restore_Both_Representations_And_The_Same_ETag()
    {
        var compiler = new BundleCompiler();
        var bundle = CompileConflictBundle(compiler);
        var nested = bundle.NestedJsonUtf8Bytes.ToArray();
        var flat = bundle.FlatJsonUtf8Bytes.ToArray();

        // 前提：嵌套被冲突挤掉了根 key，只有扁平文件完整
        Assert.DoesNotContain("\"Confirm\": \"Confirm\"", Encoding.UTF8.GetString(nested));
        Assert.Contains("\"Confirm\": \"Confirm\"", Encoding.UTF8.GetString(flat));

        // 只拿嵌套字节重建（旧行为）：扁平里的根 key 丢了，ETag 也变了 —— 这正是 .NET 客户端取不到 Confirm 的根因
        var lossy = compiler.FromPublishedBytes("p", "en-US", nested);
        Assert.DoesNotContain("\"Confirm\": \"Confirm\"", Encoding.UTF8.GetString(lossy.FlatJsonUtf8Bytes.Span));
        Assert.NotEqual(bundle.ETag, lossy.ETag);

        // 带上扁平字节还原：两种表示逐字节一致，ETag、条数都与发布时相同
        var exact = compiler.FromPublishedBytes("p", "en-US", nested, flat);
        Assert.Equal(bundle.ETag, exact.ETag);
        Assert.Equal(bundle.ContentHash, exact.ContentHash);
        Assert.Equal(nested, exact.NestedJsonUtf8Bytes.ToArray());
        Assert.Equal(flat, exact.FlatJsonUtf8Bytes.ToArray());
        Assert.Equal(bundle.EntryCount, exact.EntryCount);

        // 磁盘上的扁平文件损坏：抛 JsonException，调用方据此退回嵌套重建而不是把坏内容当线上版本
        Assert.ThrowsAny<JsonException>(
            () => compiler.FromPublishedBytes("p", "en-US", nested, Encoding.UTF8.GetBytes("{ not json")));
    }

    [Fact]
    public void EntryCount_Should_Count_Published_Entries_Not_Lookup_Aliases()
    {
        var bundle = CompileConflictBundle(new BundleCompiler());

        // 3 条词条（含被嵌套挤掉的根 key）；LookupEntries 为每条存了点 / 冒号 / 混合别名，条数不能拿来当词条数
        Assert.Equal(3, bundle.EntryCount);
        Assert.True(bundle.LookupEntries.Count > bundle.EntryCount);
    }

    [Fact]
    public void SnapshotContentCodec_V2_Should_RoundTrip_Both_Representations_And_Read_Legacy_Snapshots()
    {
        var bundle = CompileConflictBundle(new BundleCompiler());

        var packed = SnapshotContentCodec.Pack([("en-US", bundle.NestedJsonUtf8Bytes, bundle.FlatJsonUtf8Bytes)]);
        var unpacked = SnapshotContentCodec.UnpackBundles(packed)["en-US"];
        Assert.Equal(bundle.NestedJsonUtf8Bytes.ToArray(), unpacked.Nested);
        Assert.Equal(bundle.FlatJsonUtf8Bytes.ToArray(), unpacked.Flat);
        Assert.Equal(bundle.NestedJsonUtf8Bytes.ToArray(), SnapshotContentCodec.Unpack(packed)["en-US"]);

        // 旧版快照（只有嵌套）仍可读取，Flat 为 null 由调用方走校准
        var legacy = SnapshotContentCodec.Pack([("en-US", bundle.NestedJsonUtf8Bytes)]);
        var legacyUnpacked = SnapshotContentCodec.UnpackBundles(legacy)["en-US"];
        Assert.Equal(bundle.NestedJsonUtf8Bytes.ToArray(), legacyUnpacked.Nested);
        Assert.Null(legacyUnpacked.Flat);
        Assert.Equal(bundle.NestedJsonUtf8Bytes.ToArray(), SnapshotContentCodec.Unpack(legacy)["en-US"]);
    }

    [Fact]
    public void KeyPathIndex_Should_Detect_Conflicts_Incrementally()
    {
        var index = new KeyPathIndex([("Confirm", "Title"), ("common", "ok")]);

        Assert.NotNull(index.FindConflict("", "Confirm"));           // 根裸 key 与同名命名空间
        Assert.NotNull(index.FindConflict("", "common.ok"));          // 点分根 key 与「命名空间 + key」同一路径
        Assert.NotNull(index.FindConflict("Confirm.Title", "Deep")); // 在已有「值」下面再建子级
        Assert.Null(index.FindConflict("Confirm", "Confirm"));        // 命名空间下的同名 key 是不同层级，不冲突
        Assert.Null(index.FindConflict("Confirm", "Title"));          // 已存在的同一词条（更新）不算冲突
        Assert.Null(index.FindConflict("order", "submit"));

        index.Add("", "Solo");
        var conflict = index.FindConflict("Solo", "Child");
        Assert.NotNull(conflict);
        Assert.Equal("Solo", conflict!.JsonPath);
    }

    [Fact]
    public void KeyPathIndex_Should_Agree_With_Batch_Detection()
    {
        (string Namespace, string Key)[] pool =
        [
            ("", "A"), ("", "A.B"), ("A", "B"), ("A", "B.C"), ("", "a:b"),
            ("A.B", "C"), ("X", "Y"), ("", "X"), ("X ", "Y"),
        ];

        foreach (var existing in pool)
        {
            foreach (var candidate in pool)
            {
                if (existing == candidate)
                {
                    continue;
                }

                var incremental = new KeyPathIndex([existing]).FindConflict(candidate.Namespace, candidate.Key) is not null;
                var batch = JsonBundleConverter.DetectPathConflicts([existing, candidate]).Count > 0;
                Assert.True(
                    incremental == batch,
                    $"{existing} + {candidate}：增量判断 {incremental}，批量检测 {batch}");
            }
        }
    }

    // ------------------------------------------------------------------
    // 大小写不敏感：命名空间 / Key 忽略大小写唯一，全链路同一个口径
    // ------------------------------------------------------------------

    private static (string Path, string Value)[] PathValues(ReadOnlySpan<byte> json) => JsonBundleConverter.ParseExistingJson(json)
        .Select(t => (Path: string.IsNullOrEmpty(t.Namespace) ? t.Key : $"{t.Namespace}.{t.Key}", t.Value))
        .Order()
        .ToArray();

    [Fact]
    public void Bundle_Builders_Should_Treat_Case_Variants_As_One_Entry()
    {
        (string Namespace, string Key, string Value)[] entries =
        [
            ("Confirm", "Title", "first"),
            ("confirm", "title", "second"), // 同一个词条：后者覆盖前者，保留先出现的写法
            ("order", "x", "x"),
        ];

        var nested = JsonBundleConverter.ToNestedJsonUtf8Bytes(entries);
        var flat = JsonBundleConverter.ToFlatJsonUtf8Bytes(entries);

        Assert.Equal([("Confirm.Title", "second"), ("order.x", "x")], PathValues(flat));
        Assert.Equal(PathValues(flat), PathValues(nested));

        // 取词字典同样忽略大小写
        var lookup = JsonBundleConverter.FlattenToLookupDictionary(flat);
        Assert.Equal("second", lookup["CONFIRM.title"]);
        Assert.Equal("x", lookup["Order:X"]);
    }

    [Fact]
    public void Nested_Builder_Should_Merge_Case_Variant_Namespaces_Into_One_Object()
    {
        var nested = JsonBundleConverter.ToNestedJsonUtf8Bytes(
            [("Order", "submit", "提交"), ("order", "cancel", "取消"), ("ORDER", "Submit", "提交2")]);

        using var doc = JsonDocument.Parse(nested);
        var order = Assert.Single(doc.RootElement.EnumerateObject()); // 只有一个 Order 对象，不会并列出 Order / order / ORDER
        Assert.Equal("Order", order.Name);
        Assert.Equal(["cancel", "submit"], order.Value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("提交2", order.Value.GetProperty("submit").GetString());
    }

    [Fact]
    public void BundleCompiler_Should_Merge_Layers_By_Case_Insensitive_Identity()
    {
        var bundle = new BundleCompiler().Compile("p", "en-US",
        [
            new TranslationLayer("Shared", [new TranslationItem("Common", "OK", "shared ok"), new TranslationItem("Common", "Cancel", "shared cancel")]),
            new TranslationLayer("Project", [new TranslationItem("common", "ok", "project ok")]), // 项目层覆盖共享层的同一词条
        ]);

        Assert.Equal(2, bundle.EntryCount);
        Assert.Equal("project ok", bundle.LookupEntries["Common.OK"]);
        Assert.Equal("project ok", bundle.LookupEntries["common.ok"]);
        Assert.Equal("shared cancel", bundle.LookupEntries["COMMON.CANCEL"]);
    }

    [Fact]
    public void KeyPathIndex_Should_Treat_Case_Variants_As_The_Same_Path_And_The_Same_Entry()
    {
        var index = new KeyPathIndex([("Confirm", "Title"), ("common", "ok")]);

        Assert.Null(index.FindConflict("confirm", "title"));            // 写法不同的同一词条：是更新，不是冲突
        Assert.NotNull(index.FindConflict("", "CONFIRM"));              // 根裸 key 与命名空间 Confirm 撞车，不管大小写
        Assert.NotNull(index.FindConflict("", "confirm.TITLE"));        // 点分根 key 与「命名空间 + key」同一路径
        Assert.NotNull(index.FindConflict("CONFIRM.title", "Deep"));    // 在已有值下面再建子级
        Assert.Null(index.FindConflict("CONFIRM", "confirm"));          // 命名空间下的同名 key 是不同层级，不冲突

        // 与批量检测口径一致：写法不同、路径相同的两个不同词条才是「完全重复的路径」
        Assert.Empty(JsonBundleConverter.DetectPathConflicts([("Confirm", "Title"), ("confirm", "title")]));
        var duplicate = Assert.Single(JsonBundleConverter.DetectPathConflicts([("", "A.b"), ("a", "B")]));
        Assert.Equal(2, duplicate.ValueClaims.Count);
    }

    private sealed class OrderController;

    [Fact]
    public void Localizers_And_Store_Should_Resolve_Names_Case_Insensitively()
    {
        var store = new LinguaFrozenMemoryStore();
        store.UpdateCultureFromJsonBytes("en-US", """{ "Order": { "submit": "Submit", "Cancel": "Cancel" }, "Confirm": { "Confirm": "Confirm button" } }"""u8);

        // 存储层：命名空间 / Key 写法随意
        Assert.True(store.TryGetValue("en-US", "order.SUBMIT", out var submit));
        Assert.Equal("Submit", submit);
        Assert.True(store.TryGetValue("en-US", "CONFIRM:confirm", out var confirm));
        Assert.Equal("Confirm button", confirm);

        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("en-US");
        try
        {
            // 按类型解析：前缀是类型名小写 order.，库里命名空间是 Order，照样取得到
            IStringLocalizer<OrderController> localizer = new LinguaStringLocalizer<OrderController>(store);

            Assert.Equal("Submit", localizer["submit"].Value);
            Assert.Equal("Cancel", localizer["cancel"].Value);
            Assert.True(localizer["nothing"].ResourceNotFound);
            Assert.Equal("order.nothing", localizer["nothing"].Value);
            Assert.Equal(
                ["Cancel", "submit"],
                localizer.GetAllStrings(false).Select(s => s.Name).Order(StringComparer.Ordinal));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
