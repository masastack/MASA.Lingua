using MASA.Lingua.Server.Services;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 导入页「一次选多个语种文件」的纯逻辑：文件名识别语种、默认语种的文件排最前、重复与未识别的拦截。
/// 服务端的导入结果已经与顺序无关，这里保证的是 UI 的体验口径：默认语种先导入，其它语种导入时源文案已知、校验当场生效。
/// </summary>
public sealed class ImportFilePlannerTests
{
    private const string Zh = "zh-CN";

    private static ImportFileInfo File(string name, string? culture) => new(name, culture);

    // ---------------------------------------------------------------------
    // DetectCulture
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("zh-CN.json", "zh-CN")]
    [InlineData("en-US.json", "en-US")]
    [InlineData("ja-JP.JSON", "ja-JP")]
    [InlineData("ja-jp.json", "ja-JP")]            // 规范成标准写法
    [InlineData("messages.en_US.json", "en-US")]   // 下划线写法
    [InlineData("app.zh-CN.json", "zh-CN")]        // 取最后一个点分段
    [InlineData("my.app.ko-KR.json", "ko-KR")]
    [InlineData("zh-Hant-TW.json", "zh-Hant-TW")]  // 带文字脚本
    public void DetectCulture_Should_Recognise_Common_File_Name_Patterns(string fileName, string expected) =>
        Assert.Equal(expected, ImportFilePlanner.DetectCulture(fileName));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("messages.json")]    // 不是语种代码
    [InlineData("common.json")]
    [InlineData("zz-ZZ.json")]       // 格式像语种但运行时不认识
    public void DetectCulture_Should_Return_Null_When_Nothing_Looks_Like_A_Culture(string? fileName) =>
        Assert.Null(ImportFilePlanner.DetectCulture(fileName));

    [Fact]
    public void DetectCulture_Should_Also_Work_For_A_Name_Without_An_Extension() =>
        Assert.Equal("zh-CN", ImportFilePlanner.DetectCulture("zh-CN"));

    // ---------------------------------------------------------------------
    // Plan：顺序
    // ---------------------------------------------------------------------

    [Fact]
    public void Plan_Should_Put_The_Default_Culture_File_First_And_Keep_The_Rest_In_Selection_Order()
    {
        var plan = ImportFilePlanner.Plan(
            [File("ja.json", "ja-JP"), File("en.json", "en-US"), File("zh.json", Zh), File("ko.json", "ko-KR")], Zh);

        Assert.Equal([2, 0, 1, 3], plan.Order);
        Assert.True(plan.IncludesDefaultCulture);
        Assert.Empty(plan.Problems);
        Assert.True(plan.CanImport);
    }

    [Fact]
    public void Plan_Should_Keep_Selection_Order_When_The_Default_Culture_Is_Not_Selected()
    {
        var plan = ImportFilePlanner.Plan([File("ja.json", "ja-JP"), File("en.json", "en-US")], Zh);

        Assert.Equal([0, 1], plan.Order);
        Assert.False(plan.IncludesDefaultCulture);
        Assert.True(plan.CanImport); // 允许只导入非默认语种：服务端会在之后补默认语种时自动补齐
    }

    [Fact]
    public void Plan_Should_Match_The_Default_Culture_Ignoring_Case()
    {
        var plan = ImportFilePlanner.Plan([File("en.json", "en-US"), File("zh.json", "zh-cn")], Zh);

        Assert.Equal([1, 0], plan.Order);
        Assert.True(plan.IncludesDefaultCulture);
    }

    [Fact]
    public void Plan_Should_Handle_A_Single_File_And_An_Empty_Selection()
    {
        var single = ImportFilePlanner.Plan([File("en.json", "en-US")], Zh);
        Assert.Equal([0], single.Order);
        Assert.True(single.CanImport);

        var none = ImportFilePlanner.Plan([], Zh);
        Assert.Empty(none.Order);
        Assert.Empty(none.Problems);
        Assert.False(none.IncludesDefaultCulture);
        Assert.False(none.CanImport); // 没有文件就没有可导入的
    }

    // ---------------------------------------------------------------------
    // Plan：必须先解决的问题
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Plan_Should_Block_Files_Without_A_Culture_And_Name_Them(string? culture)
    {
        var plan = ImportFilePlanner.Plan([File("messages.json", culture), File("zh.json", Zh)], Zh);

        var problem = Assert.Single(plan.Problems);
        Assert.Contains("messages.json", problem);
        Assert.False(plan.CanImport);
        Assert.Equal([1, 0], plan.Order); // 排序不受影响：默认语种的文件仍在最前
    }

    [Fact]
    public void Plan_Should_Block_Several_Files_For_One_Culture_Ignoring_Case()
    {
        var plan = ImportFilePlanner.Plan(
            [File("a.json", "en-US"), File("b.json", Zh), File("c.json", "en-us")], Zh);

        var problem = Assert.Single(plan.Problems);
        Assert.Contains("en-US", problem, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("a.json", problem);
        Assert.Contains("c.json", problem);
        Assert.DoesNotContain("b.json", problem);
        Assert.False(plan.CanImport);
    }

    [Fact]
    public void Plan_Should_Report_Every_Problem_At_Once()
    {
        var plan = ImportFilePlanner.Plan(
            [File("x.json", null), File("a.json", "en-US"), File("b.json", "en-US"), File("y.json", " ")], Zh);

        Assert.Equal(3, plan.Problems.Count); // 两个未识别 + 一组重复
        Assert.False(plan.CanImport);
    }

    // ---------------------------------------------------------------------
    // Plan：性质（固定种子的随机输入）
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Plan_Order_Should_Be_A_Permutation_With_Default_Files_First_And_Others_Stable(int seed)
    {
        var rng = new Random(seed);
        string?[] pool = [Zh, "en-US", "ja-JP", "ko-KR", "fr-FR", "de-DE", null];
        var files = Enumerable.Range(0, rng.Next(0, 12))
            .Select(i => File($"f{i}.json", pool[rng.Next(pool.Length)]))
            .ToList();

        var plan = ImportFilePlanner.Plan(files, Zh);

        // 下标集合完整且不重复
        Assert.Equal(Enumerable.Range(0, files.Count), plan.Order.OrderBy(i => i));

        // 默认语种的文件全在前面
        bool IsDefault(int i) => string.Equals(files[i].Culture, Zh, StringComparison.OrdinalIgnoreCase);
        var firstNonDefault = plan.Order.ToList().FindIndex(i => !IsDefault(i));
        if (firstNonDefault >= 0)
        {
            Assert.DoesNotContain(plan.Order.Skip(firstNonDefault), IsDefault);
        }

        // 默认文件内部、非默认文件内部都保持选择顺序
        Assert.Equal(plan.Order.Where(IsDefault).OrderBy(i => i), plan.Order.Where(IsDefault));
        Assert.Equal(plan.Order.Where(i => !IsDefault(i)).OrderBy(i => i), plan.Order.Where(i => !IsDefault(i)));

        Assert.Equal(files.Any(f => string.Equals(f.Culture, Zh, StringComparison.OrdinalIgnoreCase)), plan.IncludesDefaultCulture);

        // 同样的输入得到同样的计划
        Assert.Equal(plan.Order, ImportFilePlanner.Plan(files, Zh).Order);
    }
}
