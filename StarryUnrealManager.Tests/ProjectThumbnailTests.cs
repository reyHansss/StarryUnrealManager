using StarryUnrealManager.Models;

namespace StarryUnrealManager.Tests;

public sealed class ProjectThumbnailTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ue-project-thumbnail-").FullName;

    private string ProjectPath => Path.Combine(_root, "MyGame.uproject");
    private string NamedPng => Path.Combine(_root, "MyGame.png");
    private string AutoScreenshot => Path.Combine(_root, "Saved", "AutoScreenshot.png");

    public ProjectThumbnailTests()
    {
        File.WriteAllText(ProjectPath, "{}");
        Directory.CreateDirectory(Path.GetDirectoryName(AutoScreenshot)!);
    }

    [Fact]
    public void PrefersThePngNamedAfterTheProjectFile()
    {
        File.WriteAllBytes(NamedPng, []);
        File.WriteAllBytes(AutoScreenshot, []);

        Assert.Equal(NamedPng, ProjectInfo.FindThumbnail(ProjectPath));
    }

    [Fact]
    public void FallsBackToTheAutoScreenshot()
    {
        File.WriteAllBytes(AutoScreenshot, []);

        Assert.Equal(AutoScreenshot, ProjectInfo.FindThumbnail(ProjectPath));
    }

    [Fact]
    public void HasNoThumbnailWithoutEither()
    {
        Assert.Null(ProjectInfo.FindThumbnail(ProjectPath));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
