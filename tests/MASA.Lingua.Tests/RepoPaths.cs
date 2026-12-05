namespace MASA.Lingua.Tests;

/// <summary>
/// 读源码 / 样式的守卫测试用：从测试程序集所在目录往上找仓库根（有 <c>MASA.Lingua.sln</c> 的那一层）。
/// </summary>
internal static class RepoPaths
{
    /// <summary>仓库根目录的绝对路径。</summary>
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MASA.Lingua.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("找不到仓库根目录（MASA.Lingua.sln）：守卫测试需要读取 src 下的源码 / 样式文件。");
    }
}
