using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DreamUnrealManager.Services;

public sealed class BuildModule(string name, string rulesPath)
{
    public string Name { get; } = name;
    public string RulesPath { get; } = rulesPath;
    public bool IsSelected { get; set; }
}

internal enum ModuleBuildMode { Combined, Sequential, Target }

internal record ModuleCatalog(IReadOnlyList<BuildModule> Modules, IReadOnlyList<string> Targets);

internal static partial class ModuleBuildService
{
    private static readonly EnumerationOptions ScanOptions = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    internal static ModuleCatalog Scan(string engineRoot, string project, string plugin)
    {
        var engine = GetEngineDirectory(engineRoot);
        ValidateDescriptor(project, ".uproject");
        ValidateDescriptor(plugin, ".uplugin");

        var source = Path.Combine(engine, "Source");
        var targetRoots = new List<string> { source };
        var moduleRoots = new List<string> { source, Path.Combine(engine, "Plugins") };
        if (project.Length > 0)
        {
            var projectRoot = Path.GetDirectoryName(project)!;
            var projectSource = Path.Combine(projectRoot, "Source");
            targetRoots.Add(projectSource);
            moduleRoots.Add(projectSource);
            moduleRoots.Add(Path.Combine(projectRoot, "Plugins"));
            using var descriptor = JsonDocument.Parse(File.ReadAllText(project), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (descriptor.RootElement.TryGetProperty("AdditionalPluginDirectories", out var directories))
            {
                foreach (var directory in directories.EnumerateArray())
                    moduleRoots.Add(Path.GetFullPath(directory.GetString()!, projectRoot));
            }
        }
        if (plugin.Length > 0)
            moduleRoots.Add(Path.Combine(Path.GetDirectoryName(plugin)!, "Source"));

        var modules = moduleRoots.SelectMany(root => FindRules(root, "*.Build.cs"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new BuildModule(Path.GetFileName(path)[..^".Build.cs".Length], path))
            .Where(module => module.Name != "PLUGIN_NAME" && Identifier().IsMatch(module.Name))
            .OrderBy(module => module.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var targets = targetRoots.SelectMany(root => FindRules(root, "*.Target.cs"))
            .Select(path => Path.GetFileName(path)[..^".Target.cs".Length])
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new ModuleCatalog(modules, targets);
    }

    internal static IReadOnlyList<ProcessStartInfo> CreatePlan(string engineRoot, string project, string plugin,
        string target, string platform, string configuration, ModuleBuildMode mode, int maxParallelActions,
        IEnumerable<string> selectedModules)
    {
        var engine = GetEngineDirectory(engineRoot);
        ValidateDescriptor(project, ".uproject");
        ValidateDescriptor(plugin, ".uplugin");
        var modules = mode == ModuleBuildMode.Target ? [] : selectedModules.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!Identifier().IsMatch(target) || !Identifier().IsMatch(platform) || !Identifier().IsMatch(configuration))
            throw new InvalidOperationException("请选择有效的 Target、平台和构建配置。");
        if (mode != ModuleBuildMode.Target && (modules.Length == 0 || modules.Any(name => !Identifier().IsMatch(name))))
            throw new InvalidOperationException("请勾选至少一个有效的构建模块。");
        if (maxParallelActions < 0)
            throw new InvalidOperationException("并发上限应为非负整数。");

        var ubt = Path.Combine(engine, "Binaries", "DotNET", "UnrealBuildTool", "UnrealBuildTool.dll");
        if (!File.Exists(ubt))
            throw new InvalidOperationException($"未找到所选引擎的 UnrealBuildTool.dll：{ubt}。请先准备该引擎的构建工具。");
        var dotnet = FindDotnet(engine, ubt);
        var arguments = new List<string> { ubt, target, platform, configuration, "-WaitMutex" };
        // 单模块增量构建可能和其他目标共享同一套引擎产物。
        if (mode != ModuleBuildMode.Target)
            arguments.Add("-IgnoreJunk");
        if (project.Length > 0)
            arguments.Add("-Project=" + project);
        if (plugin.Length > 0)
            arguments.Add("-Plugin=" + plugin);
        if (maxParallelActions > 0)
            arguments.Add($"-MaxParallelActions={maxParallelActions}");

        var directory = Path.Combine(engine, "Source");
        return mode switch
        {
            ModuleBuildMode.Target => [CreateStartInfo(dotnet, directory, arguments)],
            ModuleBuildMode.Combined => [CreateStartInfo(dotnet, directory, [.. arguments, "-Module=" + string.Join('+', modules)])],
            ModuleBuildMode.Sequential => modules.Select(name => CreateStartInfo(dotnet, directory, [.. arguments, "-Module=" + name])).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }

    internal static string FormatCommand(ProcessStartInfo info) =>
        "& " + Quote(info.FileName) + " " + string.Join(" ", info.ArgumentList.Select(Quote));

    internal static string FormatPreview(IReadOnlyList<ProcessStartInfo> plan)
    {
        var info = plan[0];
        return string.Join(Environment.NewLine,
            "$env:DOTNET_ROOT = " + Quote(info.Environment["DOTNET_ROOT"]!),
            "$env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT",
            "$env:DOTNET_MULTILEVEL_LOOKUP = '0'",
            "$env:DOTNET_ROLL_FORWARD = 'LatestMajor'",
            "$env:PATH = $env:DOTNET_ROOT + ';' + $env:PATH",
            "Set-Location -LiteralPath " + Quote(info.WorkingDirectory),
            string.Join(Environment.NewLine, plan.Select(item => FormatCommand(item) + Environment.NewLine +
                "if ($LASTEXITCODE -ne 0) { throw \"UBT 失败：$LASTEXITCODE\" }")));
    }

    private static string FindDotnet(string engine, string ubt)
    {
        using var config = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(ubt, ".runtimeconfig.json")));
        var required = Version.Parse(config.RootElement.GetProperty("runtimeOptions").GetProperty("framework").GetProperty("version").GetString()!);
        var root = Path.Combine(engine, "Binaries", "ThirdParty", "DotNet");
        if (Directory.Exists(root))
        {
            // 旧版 UE 会用完整 SDK 版本号作为目录名，并将 Windows 子目录命名为 windows。
            var candidates = Directory.EnumerateDirectories(root)
                .Select(path => (Path: path, Version: Version.TryParse(Path.GetFileName(path), out var version) ? version : null))
                .Where(candidate => candidate.Version?.Major == required.Major && candidate.Version.Minor == required.Minor)
                .OrderByDescending(candidate => candidate.Version);
            foreach (var candidate in candidates)
            {
                var dotnet = Path.Combine(candidate.Path, "win-x64", "dotnet.exe");
                if (File.Exists(dotnet))
                    return dotnet;
                dotnet = Path.Combine(candidate.Path, "windows", "dotnet.exe");
                if (File.Exists(dotnet))
                    return dotnet;
            }
        }
        throw new InvalidOperationException($"所选引擎缺少随附的 .NET {required.Major}.{required.Minor}：{root}");
    }

    private static ProcessStartInfo CreateStartInfo(string dotnet, string directory, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        var dotnetRoot = Path.GetDirectoryName(dotnet)!;
        info.Environment["DOTNET_ROOT"] = dotnetRoot;
        info.Environment["DOTNET_ROOT_X64"] = dotnetRoot;
        info.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        info.Environment["DOTNET_ROLL_FORWARD"] = "LatestMajor";
        info.Environment["PATH"] = dotnetRoot + Path.PathSeparator + info.Environment["PATH"];
        return info;
    }

    private static string GetEngineDirectory(string root)
    {
        var engine = Path.Combine(Path.GetFullPath(root), "Engine");
        if (!Directory.Exists(Path.Combine(engine, "Source")))
            throw new InvalidOperationException($"所选引擎缺少 Engine/Source：{root}");
        return engine;
    }

    private static IEnumerable<string> FindRules(string root, string pattern) =>
        Directory.Exists(root) ? Directory.EnumerateFiles(root, pattern, ScanOptions) : [];

    private static void ValidateDescriptor(string path, string extension)
    {
        if (path.Length > 0 && (!Path.IsPathFullyQualified(path) || !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)))
            throw new InvalidOperationException($"请选择存在的 {extension} 文件：{path}");
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Identifier();
}
