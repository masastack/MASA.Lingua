using System.Text;
using MASA.Lingua.Core.Compilation;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Publishing;
using MASA.Lingua.Core.Serialization;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>阶段 1：发布管线中的纯逻辑——覆盖率统计、快照内容编码、草稿差异、键路径冲突检测。</summary>
public sealed class ReleasePipelineTests
{
    [Fact]
    public void CoverageCalculator_Should_Count_Statuses_And_Live_Percent()
    {
        TranslationEntry Entry(string key, params (string Culture, string Text, TranslationStatus Status)[] trs) => new()
        {
            Namespace = new TranslationNamespace { Code = "t" },
            Key = key,
            SourceText = "源文案",
            Translations = trs.Select(t => new TranslationValue { Culture = t.Culture, Text = t.Text, Status = t.Status }).ToList()
        };

        var entries = new[]
        {
            Entry("a", ("en-US", "A", TranslationStatus.Approved)),
            Entry("b", ("en-US", "B", TranslationStatus.AiTranslated)),
            Entry("c", ("en-US", "C", TranslationStatus.NeedsReview)),
            Entry("d"),
        };

        var coverage = CoverageCalculator.Compute(entries, ["zh-CN", "en-US"], "zh-CN");

        var zh = coverage.Single(c => c.Culture == "zh-CN");
        Assert.Equal(4, zh.Approved);               // 源语种没有译文行：按源文案计入已审核
        var en = coverage.Single(c => c.Culture == "en-US");
        Assert.Equal((1, 1, 1, 1), (en.Approved, en.Ai, en.Review, en.Missing));
        Assert.Equal(25, en.LivePercent(PublishContentMode.ApprovedOnly));
        Assert.Equal(50, en.LivePercent(PublishContentMode.ApprovedAndAi));
        Assert.Equal(75, en.LivePercent(PublishContentMode.All));
    }

    [Fact]
    public void SnapshotContentCodec_Should_RoundTrip_Bytes_Exactly()
    {
        var compiler = new BundleCompiler();
        var bundle = compiler.Compile("p", "zh-CN",
            [new TranslationLayer("Project:zh-CN", [new TranslationItem("common", "ok", "确定 \"引号\" {x}")])]);

        var packed = SnapshotContentCodec.Pack([("zh-CN", bundle.NestedJsonUtf8Bytes)]);
        var unpacked = SnapshotContentCodec.Unpack(packed);

        Assert.Equal(bundle.NestedJsonUtf8Bytes.ToArray(), unpacked["zh-CN"]);
        Assert.Equal(bundle.ETag, compiler.FromPublishedBytes("p", "zh-CN", unpacked["zh-CN"]).ETag);
    }

    [Fact]
    public void BundleDiff_Should_Count_Added_Changed_Removed()
    {
        var published = Encoding.UTF8.GetBytes("""{ "a": { "x": "1", "y": "2", "z": "3" } }""");
        var draft = Encoding.UTF8.GetBytes("""{ "a": { "x": "1", "y": "22", "w": "4" } }""");

        var diff = BundleDiff.Compare(published, draft);
        Assert.Equal((1, 1, 1), (diff.Added, diff.Changed, diff.Removed));
        Assert.Equal(3, diff.ChangedKeys.Count);

        var neverPublished = BundleDiff.Compare(default, draft, hasPublished: false);
        Assert.Equal(3, neverPublished.Added);
    }

    // ---------------------------------------------------------------------
    // 键路径冲突：根裸 key 与同名命名空间在嵌套发布 JSON 中共占一个位置。
    // 真实案例（pinbar）：项目根的裸 key「Confirm」与命名空间「Confirm」并存——
    // 裸 key 的文案从 11-04 导入起就从未进入过任何发布产物，编辑它再发布指纹纹丝不动。
    // ---------------------------------------------------------------------

    [Fact]
    public void DetectPathConflicts_Should_Find_Shadowing_And_Duplicates_Without_False_Positives()    {
        // 根裸 key 与同名命名空间（pinbar 实际形状）
        var conflicts = JsonBundleConverter.DetectPathConflicts(
            [("", "Confirm"), ("Confirm", "Content"), ("Confirm", "Title")]);
        var conflict = Assert.Single(conflicts);
        Assert.Equal("Confirm", conflict.JsonPath);
        Assert.Equal(("", "Confirm"), Assert.Single(conflict.ValueClaims));
        Assert.Equal(2, conflict.BranchClaims.Count);

        // 完全重复的路径：点分 key 与「命名空间 + key」拼出同一条 JSON 路径
        conflicts = JsonBundleConverter.DetectPathConflicts([("A", "B"), ("", "A.B")]);
        conflict = Assert.Single(conflicts);
        Assert.Equal("A.B", conflict.JsonPath);
        Assert.Equal(2, conflict.ValueClaims.Count);
        Assert.Empty(conflict.BranchClaims);

        // 根 key「A」挡住另一个根 key「A.B」的父级位置
        conflicts = JsonBundleConverter.DetectPathConflicts([("", "A"), ("", "A.B")]);
        conflict = Assert.Single(conflicts);
        Assert.Equal("A", conflict.JsonPath);

        // 正常结构不误报：同 (命名空间, Key)（共享层被项目层覆盖，上游去重后只剩一条）、
        // 普通命名空间词条、项目根裸 key、互不相干的点分 key
        Assert.Empty(JsonBundleConverter.DetectPathConflicts(
            [("common", "ok"), ("common", "ok"), ("order", "submitBtn"), ("", "UserNotExist")]));
        Assert.Empty(JsonBundleConverter.DetectPathConflicts([("A", "B.C"), ("X", "Y")]));
    }
}
