using StarryUnrealManager.Models;

namespace StarryUnrealManager.Tests;

public sealed class UnrealEngineInfoTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ue-engine-name-").FullName;

    [Theory]
    [InlineData("StarryUE", "StarryUE - StarryUE", "StarryUE")]
    [InlineData("StarryUE", "StarryUE", "StarryUE")]
    [InlineData("StarryUE", "StarryUE - StarryUE - StarryUE", "StarryUE")]
    [InlineData("SourceTree", "Studio UE - SourceTree", "Studio UE")]
    [InlineData("SourceTree", " - SourceTree", "SourceTree")]
    public void ShowsSourceEngineNamesWithoutSavedFolderSuffixes(string folder, string saved, string expected)
    {
        var engine = new UnrealEngineInfo { Name = saved, EnginePath = CreateEngine(folder, source: true) };

        Assert.True(engine.IsSourceBuild);
        Assert.Equal(expected, engine.Name);
        Assert.Equal(expected, engine.DisplayName);
    }

    [Theory]
    [InlineData("StarryUE", true, "StarryUE")]
    [InlineData("UE_5.6", false, "UE 5.6.1")]
    public void NamesUnnamedSourceEnginesAfterTheFolderAndOthersAfterTheVersion(string folder, bool source, string expected)
    {
        var engine = new UnrealEngineInfo { EnginePath = CreateEngine(folder, source) };

        Assert.Equal(source, engine.IsSourceBuild);
        Assert.Equal(expected, engine.Name);
    }

    private string CreateEngine(string folder, bool source)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, folder)).FullName;
        var build = Directory.CreateDirectory(Path.Combine(root, "Engine", "Build", "BatchFiles")).Parent!.FullName;
        File.WriteAllText(Path.Combine(build, "BatchFiles", "RunUAT.bat"), "");
        File.WriteAllText(Path.Combine(build, "Build.version"), """{"MajorVersion": 5, "MinorVersion": 6, "PatchVersion": 1}""");
        File.WriteAllText(source ? Path.Combine(root, "Setup.bat") : Path.Combine(build, "InstalledBuild.txt"), "");
        return root;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
