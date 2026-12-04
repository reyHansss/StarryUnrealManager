using System.Security.Cryptography;
using System.Xml;
using StarryUnrealManager.Helpers;

namespace StarryUnrealManager.Services;

internal sealed record HordeBuildSettings(bool AllowUba, string Server, string WindowsPool, bool LaunchVisualizer, bool ForceRemote)
{
    public static HordeBuildSettings Defaults { get; } = new(true, string.Empty, "Win-UE5", true, false);

    public HordeBuildSettings RestoreDefaults() => Defaults with { Server = Server };
}

internal sealed record HordeBuildConfigurationSnapshot(HordeBuildSettings Settings, string? Version);

internal sealed class HordeBuildConfigurationConflictException : IOException { }

internal sealed class HordeBuildConfiguration(string filePath)
{
    private const string ConfigNamespace = "https://www.unrealengine.com/BuildConfiguration";
    private const string Build = "BuildConfiguration";
    private const string Horde = "Horde";
    private const string Uba = "UnrealBuildAccelerator";
    private const string AllowUba = "bAllowUBAExecutor";
    private const string Server = "Server";
    private const string WindowsPool = "WindowsPool";
    private const string Visualizer = "bLaunchVisualizer";
    private const string ForceRemote = "bForceBuildAllRemote";
    private const int UnableToMoveReplacement = 1177;
    private readonly object _saveLock = new();

    public string FilePath { get; } = filePath;

    public static string CurrentUserFilePath => Path.Combine(
        RuntimeHelper.FixtureProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Unreal Engine", "UnrealBuildTool", "BuildConfiguration.xml");

    public HordeBuildConfigurationSnapshot Read()
    {
        using var file = OpenCurrentFile();
        if (file is null)
        {
            return new(HordeBuildSettings.Defaults, null);
        }

        var version = ReadVersion(file);
        var root = ReadDocument(file).DocumentElement!;
        var defaults = HordeBuildSettings.Defaults;
        var settings = new HordeBuildSettings(
            ReadBoolean(root, Build, AllowUba) ?? defaults.AllowUba,
            FindField(root, Horde, Server)?.InnerText ?? defaults.Server,
            FindField(root, Horde, WindowsPool)?.InnerText ?? defaults.WindowsPool,
            ReadBoolean(root, Uba, Visualizer) ?? defaults.LaunchVisualizer,
            ReadBoolean(root, Uba, ForceRemote) ?? defaults.ForceRemote);
        return new(settings, version);
    }

    public (HordeBuildConfigurationSnapshot Snapshot, string? BackupPath) Save(string? expectedVersion, HordeBuildSettings settings)
    {
        var server = settings.Server.Trim();
        if (server.Length != 0 && (!Uri.TryCreate(server, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || !uri.IsWellFormedOriginalString()))
        {
            throw new ArgumentException("Expected an absolute HTTP or HTTPS URI.", nameof(HordeBuildSettings.Server));
        }

        lock (_saveLock)
        {
            using var original = OpenCurrentFile();
            VerifyVersion(original, expectedVersion);
            var document = original is null ? NewDocument() : ReadDocument(original);
            var root = document.DocumentElement!;
            WriteBoolean(root, Build, AllowUba, settings.AllowUba);
            var existingServer = FindField(root, Horde, Server);
            if (server.Length > 0 || existingServer is not null)
            {
                var value = settings.Server == existingServer?.InnerText && server.Length > 0 ? settings.Server : server;
                WriteField(root, Horde, Server, existingServer, value);
            }
            WriteField(root, Horde, WindowsPool, FindField(root, Horde, WindowsPool), settings.WindowsPool);
            WriteBoolean(root, Uba, Visualizer, settings.LaunchVisualizer);
            WriteBoolean(root, Uba, ForceRemote, settings.ForceRemote);

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var savePath = $"{FilePath}.{Guid.NewGuid():N}";
            var temporaryPath = savePath + ".tmp";
            var staged = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            try
            {
                string version;
                using (staged)
                {
                    document.Save(staged);
                    staged.Flush(flushToDisk: true);
                    version = ReadVersion(staged)!;
                }

                using var current = OpenCurrentFile();
                VerifyVersion(current, expectedVersion);
                var snapshot = new HordeBuildConfigurationSnapshot(
                    settings with { Server = FindField(root, Horde, Server)?.InnerText ?? string.Empty }, version);
                if (version == expectedVersion)
                {
                    return (snapshot, null);
                }
                if (current is null)
                {
                    File.Move(temporaryPath, FilePath);
                    return (snapshot, null);
                }

                var backupPath = savePath + ".bak";
                try
                {
                    // shortcut: an external rename can race this check, use a coordinated lock if another editor shares this workflow.
                    File.Replace(temporaryPath, FilePath, backupPath);
                }
                catch (IOException error) when ((error.HResult & 0xffff) == UnableToMoveReplacement)
                {
                    // Windows may move the original to the backup before reporting a failed replacement.
                    File.Move(backupPath, FilePath);
                    throw;
                }
                return (snapshot, backupPath);
            }
            finally
            {
                try { File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private FileStream? OpenCurrentFile()
    {
        if (!Path.IsPathFullyQualified(FilePath))
        {
            throw new IOException("The current user's AppData folder is unavailable.");
        }

        try
        {
            return File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string? ReadVersion(FileStream? file)
    {
        if (file is null)
        {
            return null;
        }

        file.Position = 0;
        var version = Convert.ToHexString(SHA256.HashData(file));
        file.Position = 0;
        return version;
    }

    private static void VerifyVersion(FileStream? file, string? expectedVersion)
    {
        if (ReadVersion(file) != expectedVersion)
        {
            throw new HordeBuildConfigurationConflictException();
        }
    }

    private static XmlDocument ReadDocument(Stream file)
    {
        using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        document.Load(reader);
        // UBT checks the qualified root name and the exact schema URI.
        if (document.DocumentElement is not { Name: "Configuration", NamespaceURI: ConfigNamespace })
        {
            throw new XmlException("Invalid UnrealBuildTool configuration root or namespace.");
        }
        return document;
    }

    private static XmlDocument NewDocument()
    {
        var document = new XmlDocument();
        document.AppendChild(document.CreateXmlDeclaration("1.0", "utf-8", null));
        document.AppendChild(document.CreateElement("Configuration", ConfigNamespace));
        return document;
    }

    private static IEnumerable<XmlElement> NamedChildren(XmlElement parent, string name) =>
        parent.ChildNodes.OfType<XmlElement>().Where(element => element.Name == name);

    private static XmlElement? FindField(XmlElement root, string section, string name)
    {
        var field = NamedChildren(root, section).SelectMany(category => NamedChildren(category, name)).LastOrDefault();
        if (field?.ChildNodes.OfType<XmlElement>().Any() == true)
        {
            throw new XmlException("Expected a scalar build configuration value.");
        }
        return field;
    }

    private static bool? ReadBoolean(XmlElement root, string section, string name) =>
        ReadBoolean(FindField(root, section, name));

    private static bool? ReadBoolean(XmlElement? field) => field?.InnerText.Trim().ToLowerInvariant() switch
    {
        null => null,
        "true" or "1" => true,
        "false" or "0" => false,
        _ => throw new XmlException("Invalid build configuration boolean.")
    };

    private static void WriteBoolean(XmlElement root, string section, string name, bool value)
    {
        var field = FindField(root, section, name);
        if (ReadBoolean(field) != value)
        {
            WriteField(root, section, name, field, value ? "true" : "false");
        }
    }

    private static void WriteField(XmlElement root, string section, string name, XmlElement? field, string value)
    {
        if (field?.InnerText == value)
        {
            return;
        }

        var document = root.OwnerDocument!;
        field ??= AppendElement(NamedChildren(root, section).LastOrDefault() ?? AppendElement(root, section), name);
        foreach (var text in field.ChildNodes.Cast<XmlNode>().Where(node => node is XmlText or XmlCDataSection or XmlWhitespace or XmlSignificantWhitespace).ToArray())
        {
            field.RemoveChild(text);
        }
        if (value.Length > 0)
        {
            field.PrependChild(document.CreateTextNode(value));
        }
    }

    private static XmlElement AppendElement(XmlElement parent, string name)
    {
        var document = parent.OwnerDocument!;
        var child = document.CreateElement(name, parent.NamespaceURI);
        if (parent.LastChild is XmlWhitespace tail && tail.Value is { } indent && indent.Contains('\n'))
        {
            parent.InsertBefore(document.CreateWhitespace(indent + "  "), tail);
            parent.InsertBefore(child, tail);
        }
        else
        {
            parent.AppendChild(child);
        }
        return child;
    }
}
