using System.Text.Json;
using StarryUnrealManager.Models;

namespace StarryUnrealManager.Tests;

public sealed class UnrealEngineInfoTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ue-engine-name-").FullName;

    [Theory]
    [InlineData("StarryUE", true, "StarryUE - StarryUE")]
    [InlineData("SourceTree", true, "Studio UE")]
    [InlineData("UE_5.6", false, "UE 5.6.1")]
    public void NamesEnginesAfterTheirFolderWhateverNameWasSaved(string folder, bool source, string saved)
    {
        var json = JsonSerializer.Serialize(new { DisplayName = saved, EnginePath = CreateEngine(folder, source) });
        var engine = JsonSerializer.Deserialize<UnrealEngineInfo>(json)!;

        Assert.Equal(source, engine.IsSourceBuild);
        Assert.Equal(folder, engine.DisplayName);
        Assert.DoesNotContain("DisplayName", JsonSerializer.Serialize(engine));
    }

    [Theory]
    [InlineData(@"\")]
    [InlineData("/")]
    public void NamesEnginesAfterTheirFolderWhenThePathEndsWithASeparator(string separator)
    {
        var engine = new UnrealEngineInfo { EnginePath = CreateEngine("UE_5.6", source: false) + separator };

        Assert.Equal("UE_5.6", engine.DisplayName);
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
