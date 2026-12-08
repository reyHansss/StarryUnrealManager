using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using StarryUnrealManager.Helpers;

namespace StarryUnrealManager.Services;

public sealed class BuildModule(string name, string rulesPath, bool isProgram = false, bool isExternal = false) : ObservableObject
{
    private bool _isSelected;

    public string Name { get; } = name;
    public string RulesPath { get; } = rulesPath;
    // Engine/Source/Programs 下的程序模块，只有程序 Target 编得了
    public bool IsProgram { get; } = isProgram;
    // ThirdParty 下的外部库模块没有编译产物，哪个 Target 都编不了
    public bool IsExternal { get; } = isExternal;
    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

internal record ModuleCatalog(IReadOnlyList<BuildModule> Modules, IReadOnlyList<string> Targets, IReadOnlyList<string> ProgramTargets)
{
    // 勾了所选 Target 编不了的模块，UBT 会报 Unable to find output items for module，整次编译失败
    internal bool CanBuild(BuildModule module, string target) =>
        !module.IsExternal && (!module.IsProgram || ProgramTargets.Contains(target, StringComparer.OrdinalIgnoreCase));
}

internal static partial class ModuleBuildService
{
    private static readonly EnumerationOptions ScanOptions = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    internal static ModuleCatalog LoadCatalog(string engineRoot, string cacheDirectory, bool refresh = false)
    {
        engineRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(engineRoot));
        var engine = GetEngineDirectory(engineRoot);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(engineRoot.ToUpperInvariant())));
        var cacheFile = Path.Combine(cacheDirectory, key + ".json");

        // shortcut: 同一引擎目录的模块增删通过手动刷新更新，需要实时感知源码变化时再加失效检测。
        if (!refresh && File.Exists(cacheFile))
        {
            try
            {
                var cached = JsonSerializer.Deserialize<ModuleCatalog>(File.ReadAllText(cacheFile));
                // 旧版缓存没有 ProgramTargets，也没标出程序模块和外部库，重新扫描
                if (cached is { Modules: not null, Targets: not null, ProgramTargets: not null } &&
                    cached.Modules.All(module => module is { Name.Length: > 0, RulesPath.Length: > 0 }) &&
                    cached.Targets.All(target => !string.IsNullOrEmpty(target)))
                    return cached;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                AppLogService.Warn($"读取引擎模块缓存失败，将重新扫描：{ex.Message}", "ModuleBuild");
            }
        }

        var catalog = Scan(engine);
        try
        {
            AtomicFile.WriteAllText(cacheFile, JsonSerializer.Serialize(catalog));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogService.Warn($"保存引擎模块缓存失败：{ex.Message}", "ModuleBuild");
        }
        return catalog;
    }

    private static ModuleCatalog Scan(string engine)
    {
        var source = Path.Combine(engine, "Source");
        var programs = Path.Combine(source, "Programs") + Path.DirectorySeparatorChar;
        var moduleRoots = new[] { source, Path.Combine(engine, "Plugins") };
        var modules = moduleRoots.SelectMany(root => FindRules(root, "*.Build.cs"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => (Path: path, Name: Path.GetFileName(path)[..^".Build.cs".Length]))
            .Where(rules => rules.Name != "PLUGIN_NAME" && Identifier().IsMatch(rules.Name))
            .Select(rules => new BuildModule(rules.Name, rules.Path,
                rules.Path.StartsWith(programs, StringComparison.OrdinalIgnoreCase), IsExternalLibrary(engine, rules.Path)))
            .OrderBy(module => module.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var targetFiles = FindRules(source, "*.Target.cs").ToArray();
        string[] TargetNames(IEnumerable<string> files) => files
            .Select(path => Path.GetFileName(path)[..^".Target.cs".Length])
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new ModuleCatalog(modules, TargetNames(targetFiles),
            TargetNames(targetFiles.Where(path => path.StartsWith(programs, StringComparison.OrdinalIgnoreCase))));
    }

    // ThirdParty 下的 C++ 模块（如 nanosvg）被引用时照样会编译，只排除声明为 ModuleType.External 的外部库
    private static bool IsExternalLibrary(string engine, string rulesPath)
    {
        if (!Path.GetRelativePath(engine, rulesPath).Split(Path.DirectorySeparatorChar)
                .Contains("ThirdParty", StringComparer.OrdinalIgnoreCase))
            return false;
        try
        {
            return File.ReadAllText(rulesPath).Contains("ModuleType.External", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static ProcessStartInfo CreateCommand(string engineRoot, string target, string platform,
        string configuration, int maxParallelActions, IEnumerable<string> selectedModules)
    {
        var engine = GetEngineDirectory(engineRoot);
        var modules = selectedModules.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!Identifier().IsMatch(target) || !Identifier().IsMatch(platform) || !Identifier().IsMatch(configuration))
            throw new InvalidOperationException("请选择有效的 Target、平台和构建配置。");
        if (modules.Length == 0 || modules.Any(name => !Identifier().IsMatch(name)))
            throw new InvalidOperationException("请勾选至少一个有效的构建模块。");
        if (maxParallelActions < 0)
            throw new InvalidOperationException("并发上限应为非负整数。");

        var ubt = Path.Combine(engine, "Binaries", "DotNET", "UnrealBuildTool", "UnrealBuildTool.dll");
        if (!File.Exists(ubt))
            throw new InvalidOperationException($"未找到所选引擎的 UnrealBuildTool.dll：{ubt}。请先准备该引擎的构建工具。");
        var dotnet = FindDotnet(engine, ubt);
        // 模块增量构建会和其他 Target 共用引擎产物。
        var arguments = new List<string> { ubt, target, platform, configuration, "-WaitMutex", "-IgnoreJunk" };
        if (maxParallelActions > 0)
            arguments.Add($"-MaxParallelActions={maxParallelActions}");
        // 5.7 及更早的 UBT 不认 -Module=A+B，会当成一个叫 A+B 的模块；每个模块单独写一个，各版本都认
        arguments.AddRange(modules.Select(name => "-Module=" + name));

        return CreateStartInfo(dotnet, Path.Combine(engine, "Source"), arguments);
    }

    internal static string FormatCommand(ProcessStartInfo info) =>
        "& " + Quote(info.FileName) + " " + string.Join(" ", info.ArgumentList.Select(Quote));

    internal static string FormatPreview(ProcessStartInfo command) => string.Join(Environment.NewLine,
        "$env:DOTNET_ROOT = " + Quote(command.Environment["DOTNET_ROOT"]!),
        "$env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT",
        "$env:DOTNET_MULTILEVEL_LOOKUP = '0'",
        "$env:DOTNET_ROLL_FORWARD = 'LatestMajor'",
        "$env:PATH = $env:DOTNET_ROOT + ';' + $env:PATH",
        "Set-Location -LiteralPath " + Quote(command.WorkingDirectory),
        FormatCommand(command),
        "if ($LASTEXITCODE -ne 0) { throw \"UBT 失败：$LASTEXITCODE\" }");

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

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Identifier();
}
