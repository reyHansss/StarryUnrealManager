namespace StarryUnrealManager.Services;

/// <summary>
/// 源码引擎里放了 Engine/Build/InstalledBuild.txt，UBT 和编辑器就把它当成构建版（Unreal.IsEngineInstalled），
/// 引擎模块按预编译处理，直接编译或运行会失败。清除时删掉这个标记，再删掉标记切换后会过期的各 Target Makefile。
/// </summary>
internal static class InstalledBuildMarker
{
    private static readonly EnumerationOptions MakefileScan = new()
    {
        RecurseSubdirectories = true,
        // Makefile 在 Intermediate/Build/<平台>/[<架构>/]<Target>/<配置>/ 下，不往模块的中间文件目录里钻
        MaxRecursionDepth = 4,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    // Epic 启动器装的引擎根目录没有这两个脚本；带了标记的源码引擎也认得出来
    internal static bool IsSourceEngine(string root) =>
        File.Exists(Path.Combine(root, "Setup.bat")) || File.Exists(Path.Combine(root, "GenerateProjectFiles.bat"));

    internal static string MarkerPath(string root) => Path.Combine(root, "Engine", "Build", "InstalledBuild.txt");

    /// <summary>
    /// 要删的文件：标记本身，以及 Engine/Intermediate/Build 下各 Target 的 Makefile.bin。
    /// UBT 判断 Makefile 能否沿用时不看引擎是不是构建版，标记切换后会接着用另一种模式生成的 Makefile；
    /// 删掉后下次编译重新生成。规则程序集、ActionHistory、依赖缓存会按时间戳自己失效，编好的中间文件和二进制、
    /// DerivedDataCache 都不碰。
    /// </summary>
    internal static IReadOnlyList<string> FindStaleFiles(string root)
    {
        var files = new List<string>();
        var marker = MarkerPath(root);
        if (File.Exists(marker))
            files.Add(marker);
        var build = Path.Combine(root, "Engine", "Intermediate", "Build");
        if (Directory.Exists(build))
            files.AddRange(Directory.EnumerateFiles(build, "Makefile.bin", MakefileScan)
                .Order(StringComparer.OrdinalIgnoreCase));
        return files;
    }

    internal static IReadOnlyList<string> Delete(string root, IEnumerable<string> files)
    {
        var engine = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, "Engine"))) + Path.DirectorySeparatorChar;
        var failures = new List<string>();
        foreach (var file in files.Select(Path.GetFullPath))
        {
            // 只删所选引擎目录里的标记和 Makefile
            var name = Path.GetFileName(file);
            if (!file.StartsWith(engine, StringComparison.OrdinalIgnoreCase) ||
                !(name.Equals("Makefile.bin", StringComparison.OrdinalIgnoreCase) ||
                  file.Equals(Path.GetFullPath(MarkerPath(root)), StringComparison.OrdinalIgnoreCase)))
            {
                failures.Add($"{file}：不在可清除的范围内");
                continue;
            }

            try
            {
                if (!File.Exists(file))
                    continue;
                // 从版本库检出的标记可能是只读的，用户确认过要删
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{file}：{ex.Message}");
            }
        }
        return failures;
    }
}
