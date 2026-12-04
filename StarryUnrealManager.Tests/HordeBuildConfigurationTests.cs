using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using StarryUnrealManager.Services;

namespace StarryUnrealManager.Tests;

public sealed class HordeBuildConfigurationTests : IDisposable
{
    private const string Namespace = "https://www.unrealengine.com/BuildConfiguration";
    private readonly string _folder = Directory.CreateTempSubdirectory("horde-config-test-").FullName;
    private string FilePath => Path.Combine(_folder, "UnrealBuildTool", "BuildConfiguration.xml");
    private HordeBuildConfiguration Configuration => new(FilePath);

    [Fact]
    public void MissingFileShowsDefaultsAndOnlySaveCreatesIt()
    {
        var configuration = Configuration;
        var loaded = configuration.Read();
        Assert.Equal(new HordeBuildSettings(true, "", "Win-UE5", true, false), loaded.Settings);
        Assert.Null(loaded.Version);
        Assert.False(Directory.Exists(Path.GetDirectoryName(FilePath)));

        var saved = configuration.Save(loaded.Version, loaded.Settings);

        Assert.Null(saved.BackupPath);
        Assert.Equal(saved.Snapshot, configuration.Read());
        var root = XDocument.Load(FilePath).Root!;
        XNamespace ns = Namespace;
        Assert.Equal(ns + "Configuration", root.Name);
        Assert.Equal("true", root.Element(ns + "BuildConfiguration")!.Element(ns + "bAllowUBAExecutor")!.Value);
        Assert.Null(root.Element(ns + "Horde")!.Element(ns + "Server"));
        Assert.Equal("Win-UE5", root.Element(ns + "Horde")!.Element(ns + "WindowsPool")!.Value);
        Assert.Equal("true", root.Element(ns + "UnrealBuildAccelerator")!.Element(ns + "bLaunchVisualizer")!.Value);
        Assert.Equal("false", root.Element(ns + "UnrealBuildAccelerator")!.Element(ns + "bForceBuildAllRemote")!.Value);
    }

    [Fact]
    public void ExistingSettingsWinAndUnrelatedXmlSurvivesWithAnExactBackup()
    {
        WriteXml($"""
            <?xml version="1.0" encoding="utf-8"?>
            <!--document comment-->
            <Configuration xmlns="{Namespace}" xmlns:ue="{Namespace}" keep="root">
              <BuildConfiguration><bAllowUBAExecutor keep="attribute"> 0 </bAllowUBAExecutor><MaxParallelActions>12</MaxParallelActions></BuildConfiguration>
              <Horde><Server>https://horde.example:13340/base</Server><Token>fixture-secret</Token></Horde>
              <Horde><WindowsPool><![CDATA[Custom-Windows]]></WindowsPool></Horde>
              <UnrealBuildAccelerator>
                <bLaunchVisualizer>FaLsE</bLaunchVisualizer>
                <bForceBuildAllRemote>1<!--field comment--></bForceBuildAllRemote>
              </UnrealBuildAccelerator>
              <Other><ue:Custom /></Other>
            </Configuration>
            """);
        var before = File.ReadAllBytes(FilePath);
        var configuration = Configuration;
        var loaded = configuration.Read();
        Assert.Equal(new HordeBuildSettings(false, "https://horde.example:13340/base", "Custom-Windows", false, true), loaded.Settings);

        var draft = loaded.Settings with { ForceRemote = false };
        var saved = configuration.Save(loaded.Version, draft);

        Assert.Equal(draft, configuration.Read().Settings);
        Assert.NotNull(saved.BackupPath);
        Assert.Equal(before, File.ReadAllBytes(saved.BackupPath));
        var xml = File.ReadAllText(FilePath);
        Assert.Contains("<!--document comment-->", xml);
        Assert.Contains("<!--field comment-->", xml);
        Assert.Contains("keep=\"root\"", xml);
        Assert.Contains("""<bAllowUBAExecutor keep="attribute"> 0 </bAllowUBAExecutor>""", xml);
        Assert.Contains("<MaxParallelActions>12</MaxParallelActions>", xml);
        Assert.Contains("<bLaunchVisualizer>FaLsE</bLaunchVisualizer>", xml);
        Assert.Contains("<Token>fixture-secret</Token>", xml);
        Assert.Contains("<![CDATA[Custom-Windows]]>", xml);
        Assert.Contains("<ue:Custom", xml);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(FilePath)!, "*.tmp"));
    }

    [Fact]
    public void RestoreDefaultsChangesTheDraftAndKeepsTheServer()
    {
        WriteXml($"""
            <Configuration xmlns="{Namespace}">
              <BuildConfiguration><bAllowUBAExecutor>false</bAllowUBAExecutor></BuildConfiguration>
              <Horde><Server>https://horde.example/base</Server><WindowsPool>Local</WindowsPool></Horde>
              <UnrealBuildAccelerator><bLaunchVisualizer>false</bLaunchVisualizer><bForceBuildAllRemote>true</bForceBuildAllRemote></UnrealBuildAccelerator>
            </Configuration>
            """);
        var configuration = Configuration;
        var before = File.ReadAllBytes(FilePath);
        var loaded = configuration.Read();

        var draft = loaded.Settings.RestoreDefaults();

        Assert.Equal(new HordeBuildSettings(true, "https://horde.example/base", "Win-UE5", true, false), draft);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
        configuration.Save(loaded.Version, draft);
        Assert.Equal(draft, configuration.Read().Settings);
    }

    [Fact]
    public void BlankServerClearsTheSettingAndKeepsItsMetadata()
    {
        WriteXml($"""
            <Configuration xmlns="{Namespace}">
              <Horde><Server>https://old.example</Server></Horde>
              <Horde><Server keep="yes">https://new.example<!--server comment--></Server></Horde>
            </Configuration>
            """);
        var configuration = Configuration;
        var loaded = configuration.Read();
        Assert.Equal(HordeBuildSettings.Defaults with { Server = "https://new.example" }, loaded.Settings);

        var saved = configuration.Save(loaded.Version, loaded.Settings with { Server = "  " });

        Assert.Equal(HordeBuildSettings.Defaults, configuration.Read().Settings);
        Assert.Equal(configuration.Read(), saved.Snapshot);
        Assert.Contains("""<Server keep="yes"><!--server comment--></Server>""", File.ReadAllText(FilePath));
    }

    [Theory]
    [InlineData("<Configuration>")]
    [InlineData("<Configuration />")]
    [InlineData("<Wrong xmlns='https://www.unrealengine.com/BuildConfiguration' />")]
    [InlineData("<Configuration xmlns='http://www.unrealengine.com/BuildConfiguration' />")]
    [InlineData("<ue:Configuration xmlns:ue='https://www.unrealengine.com/BuildConfiguration' />")]
    [InlineData("<!DOCTYPE Configuration SYSTEM 'file:///nowhere.dtd'><Configuration xmlns='https://www.unrealengine.com/BuildConfiguration' />")]
    [InlineData("<Configuration xmlns='https://www.unrealengine.com/BuildConfiguration'><BuildConfiguration><bAllowUBAExecutor>maybe</bAllowUBAExecutor></BuildConfiguration></Configuration>")]
    public void BadXmlCannotBeOverwritten(string contents)
    {
        WriteXml(contents);
        var before = File.ReadAllBytes(FilePath);
        var configuration = Configuration;
        Assert.Throws<XmlException>(configuration.Read);
        var actualVersion = Convert.ToHexString(SHA256.HashData(before));

        Assert.Throws<XmlException>(() => configuration.Save(actualVersion, HordeBuildSettings.Defaults));
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    [Theory]
    [InlineData("http://XXXX:XXXX")]
    [InlineData("/horde")]
    [InlineData("//horde.example")]
    [InlineData("ftp://horde.example")]
    [InlineData("https:///horde.example")]
    [InlineData("https://horde.example:65536")]
    [InlineData("https://horde.example/bad path")]
    public void InvalidServerCannotBeSaved(string server)
    {
        var configuration = Configuration;
        var error = Assert.Throws<ArgumentException>(() => configuration.Save(null, HordeBuildSettings.Defaults with { Server = server }));
        Assert.Equal(nameof(HordeBuildSettings.Server), error.ParamName);
        Assert.False(File.Exists(FilePath));
    }

    [Theory]
    [InlineData("https://horde.example:13340/sub/path/")]
    [InlineData("http://[2001:db8::1]:8080/a%20b")]
    public void AbsoluteHttpAddressesRoundTrip(string server)
    {
        var configuration = Configuration;
        var saved = configuration.Save(null, HordeBuildSettings.Defaults with { Server = $" {server} " });
        Assert.Equal(server, saved.Snapshot.Settings.Server);
        Assert.Equal(saved.Snapshot, configuration.Read());
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("created")]
    [InlineData("removed")]
    public void SaveRefusesAnExternalFileChange(string change)
    {
        var configuration = Configuration;
        if (change != "created")
        {
            WriteXml($"<Configuration xmlns='{Namespace}'><!--old--></Configuration>");
        }
        var read = configuration.Read();

        if (change == "removed")
        {
            File.Delete(FilePath);
        }
        else
        {
            WriteXml($"<Configuration xmlns='{Namespace}'><!--new--></Configuration>");
        }
        var beforeSave = File.Exists(FilePath) ? File.ReadAllBytes(FilePath) : null;

        Assert.Throws<HordeBuildConfigurationConflictException>(() => configuration.Save(read.Version, read.Settings));
        Assert.Equal(beforeSave, File.Exists(FilePath) ? File.ReadAllBytes(FilePath) : null);
        Assert.DoesNotContain(Directory.EnumerateFiles(Path.GetDirectoryName(FilePath)!), path => path != FilePath);
    }

    [Fact]
    public void FailedReplacementOfAnOpenFileKeepsTheOriginal()
    {
        WriteXml($"<Configuration xmlns='{Namespace}' />");
        var configuration = Configuration;
        var read = configuration.Read();
        var before = File.ReadAllBytes(FilePath);
        using var open = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.ThrowsAny<IOException>(() => configuration.Save(read.Version, read.Settings));

        Assert.Equal(before, File.ReadAllBytes(FilePath));
        Assert.Equal(FilePath, Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(FilePath)!)));
    }

    private void WriteXml(string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, contents);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
