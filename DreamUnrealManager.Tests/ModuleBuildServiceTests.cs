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

        var first = Assert.Single(Plan(current, ModuleBuildMode.Combined, "Core", "CoreUObject", "core"));
        var second = Assert.Single(Plan(other, ModuleBuildMode.Combined, "Core"));
        Assert.Equal(Path.Combine(current, "Engine", "Binaries", "ThirdParty", "DotNet", sdk, architecture, "dotnet.exe"), first.FileName);
        Assert.Equal(Path.Combine(current, "Engine", "Source"), first.WorkingDirectory);
        Assert.Equal(Path.Combine(current, "Engine", "Binaries", "DotNET", "UnrealBuildTool", "UnrealBuildTool.dll"), first.ArgumentList[0]);
        Assert.Equal(Path.GetDirectoryName(first.FileName), first.Environment["DOTNET_ROOT_X64"]);
        Assert.Contains("-Module=Core+CoreUObject", first.ArgumentList);
        Assert.Contains("-IgnoreJunk", first.ArgumentList);
        Assert.StartsWith(other + Path.DirectorySeparatorChar, second.FileName);
        Assert.StartsWith(other + Path.DirectorySeparatorChar, second.ArgumentList[0]);
    }

    [Fact]
    public void BuildsInOrderAndOmitsTheModuleRestrictionForAWholeTarget()
    {
        var engine = CreateEngine("Engine", "10.0.0", "10.0", "win-x64");
        var sequential = Plan(engine, ModuleBuildMode.Sequential, "CoreUObject", "Core");
        var target = Assert.Single(Plan(engine, ModuleBuildMode.Target));

        Assert.Equal(new[] { "-Module=CoreUObject", "-Module=Core" }, sequential.Select(info => info.ArgumentList.Last()));
        Assert.DoesNotContain(target.ArgumentList, argument => argument.StartsWith("-Module=", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => Plan(engine, ModuleBuildMode.Combined));
    }

    private static IReadOnlyList<System.Diagnostics.ProcessStartInfo> Plan(string root, ModuleBuildMode mode, params string[] modules) =>
        ModuleBuildService.CreatePlan(root, "", "", "UnrealEditor", "Win64", "Development", mode, 2, modules);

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
