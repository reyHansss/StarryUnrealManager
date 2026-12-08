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
        var engine = new UnrealEngineInfo { Name = saved, EnginePath = CreateSourceEngine(folder) };

        Assert.True(engine.IsSourceBuild);
        Assert.Equal(expected, engine.Name);
        Assert.Equal(expected, engine.DisplayName);
    }

    private string CreateSourceEngine(string folder)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, folder)).FullName;
        var batchFiles = Directory.CreateDirectory(Path.Combine(root, "Engine", "Build", "BatchFiles"));
        File.WriteAllText(Path.Combine(batchFiles.FullName, "RunUAT.bat"), "");
        File.WriteAllText(Path.Combine(root, "Setup.bat"), "");
        return root;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
