using DreamUnrealManager.Services;

namespace DreamUnrealManager.Tests;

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
            "-MaxParallelActions=2", "-Module=Core+CoreUObject" }, first.ArgumentList.Skip(1));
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

        var catalog = ModuleBuildService.Scan(engine);

        Assert.Equal(new[] { "Bundled", "Core" }, catalog.Modules.Select(module => module.Name));
        Assert.Equal("UnrealEditor", Assert.Single(catalog.Targets));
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
