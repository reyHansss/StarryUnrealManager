using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DreamUnrealManager.Services;

internal sealed class FabDownloadDirectory : IDisposable
{
    private const uint ReadAttributes = 0x80;
    private const uint DeleteAccess = 0x10000;
    private const uint DirectoryHandle = 0x02200000; // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
    private readonly List<SafeFileHandle> _anchors = new();
    private SafeFileHandle? _stagingHandle;
    private SafeFileHandle? _archiveHandle;
    private bool _published;
    private bool _disposed;

    public string OutputPath { get; }
    private string Stage { get; }
    public bool CleanupSucceeded { get; private set; } = true;

    public FabDownloadDirectory(string selectedFolder, string outputName)
    {
        if (selectedFolder.Length < 3 || !char.IsAsciiLetter(selectedFolder[0]) || selectedFolder[1..3] != ":\\")
            throw new FabFailure("请选择本机磁盘上的保存目录。");
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedFolder));
        if (new DriveInfo(Path.GetPathRoot(folder)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new FabFailure("请选择本机磁盘上的保存目录。");
        OutputPath = Path.Combine(folder, outputName);
        var stagingName = $".fab-{Guid.NewGuid():N}.partial";
        Stage = Path.Combine(folder, stagingName);

        try
        {
            var parents = new Stack<string>();
            for (DirectoryInfo? directory = new(folder); directory is not null; directory = directory.Parent)
                parents.Push(directory.FullName);
            foreach (var parent in parents)
                _anchors.Add(OpenPlainDirectory(parent));
            if (GetFileInformation(_anchors[^1], 23, out var caseFlags, sizeof(uint)) && (caseFlags & 1) != 0)
                throw new FabFailure("请选择使用 Windows 默认大小写规则的保存目录。");
            EnsureOutputAvailable();
            _stagingHandle = CreateStagingDirectory(_anchors[^1], stagingName);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public FileStream OpenPayload() => new(NativePath(Path.Combine(Stage, "payload.tmp")), FileMode.CreateNew,
        FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.Asynchronous | FileOptions.DeleteOnClose);

    public FileStream OpenArchive()
    {
        const uint genericWrite = 0x40000000;
        const uint overlapped = 0x40000000;
        _archiveHandle = CreateFile(NativePath(Path.Combine(Stage, "asset.tar")), genericWrite | DeleteAccess,
            FileShare.None, IntPtr.Zero, 1, overlapped, IntPtr.Zero); // CREATE_NEW
        if (_archiveHandle.IsInvalid)
            throw new FabFailure("无法新建暂存 TAR，请检查磁盘空间和写入权限。");
        return new FileStream(_archiveHandle, FileAccess.Write, bufferSize: 1, isAsync: true);
    }

    public void Publish(CancellationToken token)
    {
        EnsureOutputAvailable();
        token.ThrowIfCancellationRequested();
        // Windows opens the destination parent for write while renaming. Keep its delete lock.
        var parent = OpenPlainDirectory(Path.GetDirectoryName(OutputPath)!, FileShare.Read | FileShare.Write);
        _anchors[^1].Dispose();
        _anchors[^1] = parent;
        var name = Encoding.Unicode.GetBytes(NativePath(OutputPath));
        var lengthOffset = Marshal.OffsetOf<RenameHeader>(nameof(RenameHeader.NameLength)).ToInt32();
        // FILE_RENAME_INFO starts with a zero replacement flag and ends with the inline UTF-16 name.
        var data = new byte[lengthOffset + sizeof(int) + name.Length + sizeof(char)];
        BitConverter.TryWriteBytes(data.AsSpan(lengthOffset), name.Length);
        name.CopyTo(data, lengthOffset + sizeof(int));
        if (!SetFileInformation(_archiveHandle!, 3, data, data.Length))
        {
            var error = Marshal.GetLastWin32Error();
            EnsureOutputAvailable();
            throw new FabFailure($"无法原子保存 TAR，请检查保存目录权限或占用情况（Windows 错误 {error}）。");
        }
        _published = true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_archiveHandle is { IsInvalid: false, IsClosed: false } handle)
        {
            if (!_published)
                CleanupSucceeded &= SetFileInformation(handle, 4, [1], 1);
            handle.Dispose();
        }
        if (_stagingHandle is not null)
        {
            CleanupSucceeded &= SetFileInformation(_stagingHandle, 4, [1], 1);
            _stagingHandle.Dispose();
        }
        foreach (var anchor in _anchors)
            anchor.Dispose();
    }

    private void EnsureOutputAvailable()
    {
        var folder = Path.GetDirectoryName(OutputPath)!;
        if (Directory.EnumerateFileSystemEntries(folder, Path.GetFileName(OutputPath),
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseInsensitive }).Any())
            throw new FabFailure("已存在同名输出，请选择其他目录。");
    }

    private static string NativePath(string path) => @"\\?\" + path;

    private static SafeFileHandle OpenPlainDirectory(string path, FileShare share = FileShare.Read)
    {
        const uint listDirectory = 1;
        var handle = CreateFile(NativePath(path), ReadAttributes | listDirectory, share,
            IntPtr.Zero, 3, DirectoryHandle, IntPtr.Zero);
        if (!handle.IsInvalid && GetFileInformation(handle, 9, out var attributesAndTag, sizeof(ulong))
            && ((FileAttributes)(uint)attributesAndTag & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
            return handle;
        handle.Dispose();
        throw new FabFailure("保存目录不可访问，或路径包含重解析点（链接或联接点）。");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameHeader
    {
        public int Flags;
        public IntPtr RootDirectory;
        public int NameLength;
    }

    private static SafeFileHandle CreateStagingDirectory(SafeFileHandle parent, string name)
    {
        const uint synchronize = 0x100000;
        const uint directoryOnly = 1;
        const uint synchronousIo = 0x20;
        const uint caseInsensitive = 0x40;
        const uint createNew = 2;
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            var bytes = checked((ushort)(name.Length * sizeof(char)));
            Marshal.StructureToPtr(new UnicodeString { Length = bytes, MaximumLength = (ushort)(bytes + sizeof(char)), Buffer = text }, unicode, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(),
                ObjectName = unicode, Attributes = caseInsensitive
            };
            // Create the directory and obtain its exclusive delete lock in one operation.
            var status = NtCreateFile(out var handle, DeleteAccess | ReadAttributes | synchronize, ref attributes,
                out _, IntPtr.Zero, 0, FileShare.Read, createNew, directoryOnly | synchronousIo, IntPtr.Zero, 0);
            if (status >= 0 && !handle.IsInvalid)
                return handle;
            handle?.Dispose();
            throw new FabFailure("无法新建下载暂存目录，请检查磁盘空间和写入权限。");
        }
        finally
        {
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(text);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock status, IntPtr allocationSize, uint fileAttributes, FileShare share, uint disposition, uint options,
        IntPtr extendedAttributes, uint extendedAttributesLength);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        int disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformation(SafeFileHandle handle, int type, out ulong information, int size);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformation(SafeFileHandle handle, int type, byte[] information, int size);
}
