using StarryUnrealManager.Services;

namespace StarryUnrealManager.Tests;

public sealed class ModuleBuildServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ue-module-build-").FullName;

    [Theory]
    [InlineData("6.0.0", "6.0.302", "windows")]
    [InlineData("8.0.0", "8.0.300", "win-x64")]
    [InlineData("10.0.0", "10.0", "win-x64")]
    public void UsesOnlyTheSelectedEnginesBundledDotnet(string framework, string sdk, string architecture)
    {
        var current = CreateEngine("Selected Engine", framework, sdk, architecture);
        var other = CreateEngine("Other Engine", "10.0.0", "10.0", "win-x64");

        var first = Command(current, "Core", "CoreUObject", "core");
        var second = Command(other, "Core");
        Assert.Equal(Path.Combine(current, "Engine", "Binaries", "ThirdParty", "DotNet", sdk, architecture, "dotnet.exe"), first.FileName);
        Assert.Equal(Path.Combine(current, "Engine", "Source"), first.WorkingDirectory);
        Assert.Equal(Path.Combine(current, "Engine", "Binaries", "DotNET", "UnrealBuildTool", "UnrealBuildTool.dll"), first.ArgumentList[0]);
        Assert.Equal(Path.GetDirectoryName(first.FileName), first.Environment["DOTNET_ROOT_X64"]);
        Assert.Equal(new[] { "UnrealEditor", "Win64", "Development", "-WaitMutex", "-IgnoreJunk",
            "-MaxParallelActions=2", "-Module=Core", "-Module=CoreUObject" }, first.ArgumentList.Skip(1));
        Assert.StartsWith(other + Path.DirectorySeparatorChar, second.FileName);
        Assert.StartsWith(other + Path.DirectorySeparatorChar, second.ArgumentList[0]);
    }

    [Fact]
    public void RequiresAtLeastOneSelectedModule()
    {
        var engine = CreateEngine("Engine", "10.0.0", "10.0", "win-x64");
        Assert.Throws<InvalidOperationException>(() => Command(engine));
    }

    [Fact]
    public void ScansEngineSourceAndBundledPlugins()
    {
        var engine = CreateEngine("Engine Root", "8.0.0", "8.0.300", "win-x64");
        var source = Path.Combine(engine, "Engine", "Source");
        var bundled = Directory.CreateDirectory(Path.Combine(engine, "Engine", "Plugins", "Example", "Source")).FullName;
        var external = Directory.CreateDirectory(Path.Combine(engine, "ExternalProject", "Source")).FullName;
        File.WriteAllText(Path.Combine(source, "Core.Build.cs"), "");
        File.WriteAllText(Path.Combine(source, "UnrealEditor.Target.cs"), "");
        File.WriteAllText(Path.Combine(bundled, "Bundled.Build.cs"), "");
        File.WriteAllText(Path.Combine(external, "External.Build.cs"), "");
        File.WriteAllText(Path.Combine(external, "ExternalEditor.Target.cs"), "");

        var catalog = ModuleBuildService.LoadCatalog(engine, Path.Combine(_root, "Cache"));

        Assert.Equal(new[] { "Bundled", "Core" }, catalog.Modules.Select(module => module.Name));
        Assert.Equal("UnrealEditor", Assert.Single(catalog.Targets));
    }

    [Fact]
    public void OffersOnlyModulesTheSelectedTargetCanBuild()
    {
        var engine = CreateEngine("Engine", "8.0.0", "8.0.300", "win-x64");
        var source = Path.Combine(engine, "Engine", "Source");
        void Rules(string relativePath, string content = "")
        {
            var path = Path.Combine(source, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        Rules(@"Runtime\Core\Core.Build.cs");
        Rules(@"UnrealEditor.Target.cs");
        Rules(@"Programs\ShaderCompileWorker\ShaderCompileWorker.Build.cs");
        Rules(@"Programs\ShaderCompileWorker\ShaderCompileWorker.Target.cs");
        Rules(@"ThirdParty\zlib\zlib.Build.cs", "Type = ModuleType.External;");
        Rules(@"ThirdParty\nanosvg\nanosvg.Build.cs", "PrivateDependencyModuleNames.Add(\"Core\");");

        var catalog = ModuleBuildService.LoadCatalog(engine, Path.Combine(_root, "Cache"));
        string[] Buildable(string target) =>
            catalog.Modules.Where(module => catalog.CanBuild(module, target)).Select(module => module.Name).ToArray();

        Assert.Equal(new[] { "Core", "nanosvg" }, Buildable("UnrealEditor"));
        Assert.Equal(new[] { "Core", "nanosvg", "ShaderCompileWorker" }, Buildable("ShaderCompileWorker"));
    }

    [Fact]
    public void CachesEachEngineDirectoryAndOnlyRefreshesTheRequestedEngine()
    {
        var first = CreateEngine("First Engine", "8.0.0", "8.0.300", "win-x64");
        var second = CreateEngine("Second Engine", "8.0.0", "8.0.300", "win-x64");
        var cache = Path.Combine(_root, "Cache");
        File.WriteAllText(Path.Combine(first, "Engine", "Source", "First.Build.cs"), "");
        File.WriteAllText(Path.Combine(first, "Engine", "Source", "UnrealEditor.Target.cs"), "");
        File.WriteAllText(Path.Combine(second, "Engine", "Source", "Second.Build.cs"), "");

        Assert.Equal("First", Assert.Single(ModuleBuildService.LoadCatalog(first, cache).Modules).Name);
        Assert.Equal("Second", Assert.Single(ModuleBuildService.LoadCatalog(second, cache).Modules).Name);
        File.WriteAllText(Path.Combine(first, "Engine", "Source", "Added.Build.cs"), "");
        File.WriteAllText(Path.Combine(second, "Engine", "Source", "OtherAdded.Build.cs"), "");

        var cached = ModuleBuildService.LoadCatalog(Path.Combine(first, ".") + Path.DirectorySeparatorChar, cache);
        Assert.Equal("First", Assert.Single(cached.Modules).Name);
        Assert.Equal("UnrealEditor", Assert.Single(cached.Targets));
        var refreshed = ModuleBuildService.LoadCatalog(first, cache, refresh: true);
        Assert.Equal(new[] { "Added", "First" }, refreshed.Modules.Select(module => module.Name));
        Assert.Equal(2, ModuleBuildService.LoadCatalog(first, cache).Modules.Count);
        Assert.Equal("Second", Assert.Single(ModuleBuildService.LoadCatalog(second, cache).Modules).Name);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"Modules\":[null],\"Targets\":[]}")]
    public void RescansAndRepairsInvalidCache(string invalidJson)
    {
        var engine = CreateEngine("Engine", "8.0.0", "8.0.300", "win-x64");
        var cache = Path.Combine(_root, "Cache");
        ModuleBuildService.LoadCatalog(engine, cache);
        var cacheFile = Assert.Single(Directory.GetFiles(cache));
        File.WriteAllText(cacheFile, invalidJson);
        File.WriteAllText(Path.Combine(engine, "Engine", "Source", "Restored.Build.cs"), "");

        Assert.Equal("Restored", Assert.Single(ModuleBuildService.LoadCatalog(engine, cache).Modules).Name);
        Assert.Equal("Restored", Assert.Single(ModuleBuildService.LoadCatalog(engine, cache).Modules).Name);
    }

    private static System.Diagnostics.ProcessStartInfo Command(string root, params string[] modules) =>
        ModuleBuildService.CreateCommand(root, "UnrealEditor", "Win64", "Development", 2, modules);

    private string CreateEngine(string name, string framework, string sdk, string architecture)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        Directory.CreateDirectory(Path.Combine(root, "Engine", "Source"));
        var ubt = Directory.CreateDirectory(Path.Combine(root, "Engine", "Binaries", "DotNET", "UnrealBuildTool"));
        File.WriteAllText(Path.Combine(ubt.FullName, "UnrealBuildTool.dll"), "");
        File.WriteAllText(Path.Combine(ubt.FullName, "UnrealBuildTool.runtimeconfig.json"),
            $$$$"""{"runtimeOptions":{"framework":{"version":"{{{{framework}}}}"}}}""");
        var dotnet = Directory.CreateDirectory(Path.Combine(root, "Engine", "Binaries", "ThirdParty", "DotNet", sdk, architecture));
        File.WriteAllText(Path.Combine(dotnet.FullName, "dotnet.exe"), "");
        return root;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
