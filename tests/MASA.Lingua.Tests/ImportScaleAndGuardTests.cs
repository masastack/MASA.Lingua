using System.Text;
using System.Text.Json;
using MASA.Lingua.Core.Localization;
using MASA.Lingua.Core.Serialization;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// 导入路径的 key 深度防护：超深 key 在数据入口（导入解析 / 段数校验）被拒绝 —— 发布期构建嵌套 JSON 的递归遇到
/// 几千段的 key 会栈溢出，栈溢出无法捕获，是进程级死亡（无异常、无日志）。
/// </summary>
public sealed class ImportScaleAndGuardTests
{
    [Theory]
    [InlineData(4, false)]   // 正常 i18n 结构：放行
    [InlineData(20, false)]  // 恰好在上限内：放行
    [InlineData(21, true)]   // 超限：拒绝
    public void ParseExistingJson_Guards_Flat_Key_Depth(int segments, bool shouldThrow)
    {
        var key = string.Join('.', Enumerable.Range(0, segments).Select(i => $"s{i}"));
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, string> { [key] = "文本" }));

        if (shouldThrow)
        {
            var ex = Assert.Throws<LinguaValidationException>(() => JsonBundleConverter.ParseExistingJson(json));
            Assert.Contains("层级过深", ex.Message);
        }
        else
        {
            var parsed = JsonBundleConverter.ParseExistingJson(json);
            Assert.Single(parsed);
        }
    }

    [Fact]
    public void ParseExistingJson_Guards_Nested_Json_Depth()
    {
        // 嵌套 25 层的对象树（顶层属性展开后同样受上限约束）
        const int depth = 25;
        var sb = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            sb.Append($"\"l{i}\":{{");
        }

        sb.Append("\"leaf\":\"文本\"");
        sb.Append(new string('}', depth));
        var json = Encoding.UTF8.GetBytes('{' + sb.ToString() + '}');

        Assert.Throws<LinguaValidationException>(() => JsonBundleConverter.ParseExistingJson(json));
    }

    [Fact]
    public void EnsureKeySegments_Combines_Namespace_And_Key_Segments()
    {
        var ns10 = string.Join('.', Enumerable.Range(0, 10).Select(i => $"n{i}"));
        var key10 = string.Join('.', Enumerable.Range(0, 10).Select(i => $"k{i}"));
        var key11 = string.Join('.', Enumerable.Range(0, 11).Select(i => $"k{i}"));

        // 命名空间段与 key 段合计计算：10 + 10 = 20 放行，10 + 11 = 21 拒绝
        JsonBundleConverter.EnsureKeySegments(ns10, key10);
        Assert.Throws<LinguaValidationException>(() => JsonBundleConverter.EnsureKeySegments(ns10, key11));

        // 空命名空间（项目根）只有 key 自身的段数
        JsonBundleConverter.EnsureKeySegments("", key11);
        JsonBundleConverter.EnsureKeySegments("", "order:submit".Replace(':', '.'));
    }
}
