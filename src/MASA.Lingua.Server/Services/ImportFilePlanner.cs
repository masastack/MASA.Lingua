using MASA.Lingua.Core.Localization;

namespace MASA.Lingua.Server.Services;

/// <summary>多文件导入里的一个待导入文件：展示名 + 语种（null 表示没识别出来、还没选）。</summary>
public readonly record struct ImportFileInfo(string Name, string? Culture);

/// <summary>
/// 多文件导入的计划：按什么顺序导入哪些文件，以及导入前必须先解决的问题。
/// </summary>
/// <param name="Order">按导入顺序排列的文件下标（对应传入的列表）：默认语种的文件在最前，其余保持选择顺序。</param>
/// <param name="Problems">非空表示不能导入：有文件没选语种，或同一个语种选了多个文件。</param>
/// <param name="IncludesDefaultCulture">所选文件里是否有默认语种的文件。</param>
public sealed record ImportPlan(IReadOnlyList<int> Order, IReadOnlyList<string> Problems, bool IncludesDefaultCulture)
{
    /// <summary>有文件待导入，且没有需要先解决的问题。</summary>
    public bool CanImport => Order.Count > 0 && Problems.Count == 0;
}

/// <summary>
/// 导入页「一次选多个语种文件」的纯逻辑：从文件名识别语种、把默认语种的文件排到最前、检查重复与未识别。
/// <para>
/// 导入顺序在服务端已经不影响结果（先导非默认语种、后补默认语种，已导入的译文不会被标成待复核）；
/// 仍把默认语种排在最前，是为了其它语种导入时源文案已知、占位符 / 长度 / 术语校验当场生效，而不是等到补导入之后。
/// 抽成纯函数是为了不依赖页面状态就能单测。
/// </para>
/// </summary>
public static class ImportFilePlanner
{
    /// <summary>
    /// 从文件名识别语种：去掉扩展名后取最后一个点分段再规范化（<c>app.zh-CN.json</c> → zh-CN；单段文件名如 <c>en-US.json</c> 取自身）。
    /// 合法性判定与校验同一口径（<see cref="LinguaCultures.IsKnownCulture"/>：ICU 预定义文化），不看目录枚举结果——
    /// 否则 zh-CN.json 这种最常见的文件名会被忽略。识别不出来返回 null（<c>messages.json</c> 之类）。
    /// </summary>
    public static string? DetectCulture(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var candidate = stem.Contains('.') ? stem[(stem.LastIndexOf('.') + 1)..] : stem;
        return LinguaCultures.Normalize(candidate) is { } normalized && LinguaCultures.IsKnownCulture(normalized)
            ? normalized
            : null;
    }

    /// <summary>
    /// 生成导入计划。默认语种的文件排第一，其余保持传入（选择）顺序；
    /// 有文件没选语种、或同一个语种选了多个文件时给出人话描述的问题，调用方据此禁用「导入」。
    /// </summary>
    public static ImportPlan Plan(IReadOnlyList<ImportFileInfo> files, string defaultCulture)
    {
        var problems = new List<string>();

        foreach (var file in files.Where(f => string.IsNullOrWhiteSpace(f.Culture)))
        {
            problems.Add($"{file.Name} 还没有语种：请在语种下拉框里选择它对应的语种。");
        }

        var duplicates = files
            .Where(f => !string.IsNullOrWhiteSpace(f.Culture))
            .GroupBy(f => f.Culture!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);
        foreach (var group in duplicates)
        {
            problems.Add(
                $"{group.Key} 选了多个文件（{string.Join("、", group.Select(f => f.Name))}）：" +
                "一个语种一次只能导入一个文件，请移除多余的。");
        }

        bool IsDefault(ImportFileInfo f) =>
            !string.IsNullOrWhiteSpace(f.Culture) &&
            string.Equals(f.Culture, defaultCulture, StringComparison.OrdinalIgnoreCase);

        // 稳定排序：默认语种的文件在前，其余保持选择顺序
        var order = Enumerable.Range(0, files.Count)
            .OrderBy(i => IsDefault(files[i]) ? 0 : 1)
            .ThenBy(i => i)
            .ToList();

        return new ImportPlan(order, problems, files.Any(IsDefault));
    }
}
