using System;
using System.Runtime.InteropServices;

namespace StarryUnrealManager.Helpers;

public static class Win32DialogHelper
{
    public static string? PickSingleFile(IntPtr ownerHwnd, string title, string filter)
    {
        return ShowFileDialog(
            ownerHwnd,
            title,
            filter,
            suggestedFileName: null,
            OFN_EXPLORER | OFN_PATHMUSTEXIST | OFN_FILEMUSTEXIST,
            isSaveDialog: false);
    }

    public static string? PickFolder(IntPtr ownerHwnd, string? title = null, string? commitButtonText = null)
    {
        const uint pickFolders = 0x00000020;
        const uint forceFileSystem = 0x00000040;
        const uint pathMustExist = 0x00000800;
        const int cancelled = unchecked((int)0x800704C7);

        var dialog = (IFileDialog)new FileOpenDialog();
        try
        {
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | pickFolders | forceFileSystem | pathMustExist);
            if (!string.IsNullOrEmpty(title))
                dialog.SetTitle(title);
            if (!string.IsNullOrEmpty(commitButtonText))
                dialog.SetOkButtonLabel(commitButtonText);

            var result = dialog.Show(ownerHwnd);
            if (result == cancelled)
                return null;
            Marshal.ThrowExceptionForHR(result);

            dialog.GetResult(out var item);
            try
            {
                const uint fileSystemPath = 0x80058000;
                item.GetDisplayName(fileSystemPath, out var path);
                try
                {
                    return Marshal.PtrToStringUni(path);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(path);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    public static string? SaveFile(IntPtr ownerHwnd, string title, string filter, string suggestedFileName)
    {
        return ShowFileDialog(
            ownerHwnd,
            title,
            filter,
            suggestedFileName,
            OFN_EXPLORER | OFN_PATHMUSTEXIST | OFN_OVERWRITEPROMPT,
            isSaveDialog: true);
    }

    private static string? ShowFileDialog(
        IntPtr ownerHwnd,
        string title,
        string filter,
        string? suggestedFileName,
        int flags,
        bool isSaveDialog)
    {
        const int maxFileChars = 4096;
        IntPtr filterPtr = IntPtr.Zero;
        IntPtr titlePtr = IntPtr.Zero;
        IntPtr filePtr = IntPtr.Zero;

        try
        {
            var filterString = BuildFilter(filter);
            filterPtr = Marshal.StringToHGlobalUni(filterString);
            titlePtr = Marshal.StringToHGlobalUni(title ?? string.Empty);

            filePtr = Marshal.AllocHGlobal(maxFileChars * sizeof(char));
            var emptyBuffer = new byte[maxFileChars * sizeof(char)];
            Marshal.Copy(emptyBuffer, 0, filePtr, emptyBuffer.Length);

            if (!string.IsNullOrWhiteSpace(suggestedFileName))
            {
                var trimmed = suggestedFileName.Length >= maxFileChars
                    ? suggestedFileName[..(maxFileChars - 1)]
                    : suggestedFileName;
                var chars = trimmed.ToCharArray();
                Marshal.Copy(chars, 0, filePtr, chars.Length);
                Marshal.WriteInt16(filePtr, chars.Length * sizeof(char), 0);
            }

            var ofn = new OPENFILENAME
            {
                lStructSize = Marshal.SizeOf<OPENFILENAME>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = filterPtr,
                lpstrFile = filePtr,
                nMaxFile = maxFileChars,
                lpstrTitle = titlePtr,
                Flags = flags
            };

            var ok = isSaveDialog ? GetSaveFileName(ref ofn) : GetOpenFileName(ref ofn);
            if (!ok)
            {
                return null;
            }

            var selectedPath = Marshal.PtrToStringUni(filePtr);
            return string.IsNullOrWhiteSpace(selectedPath) ? null : selectedPath;
        }
        finally
        {
            if (filterPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(filterPtr);
            }

            if (titlePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(titlePtr);
            }

            if (filePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(filePtr);
            }
        }
    }

    private static string BuildFilter(string filter)
    {
        // Win32 对话框要求使用 '\0' 分隔，最后双 '\0' 结束。
        if (string.IsNullOrWhiteSpace(filter))
        {
            return "All Files (*.*)\0*.*\0\0";
        }

        var normalized = filter.Replace('|', '\0');
        return normalized.EndsWith("\0\0", StringComparison.Ordinal) ? normalized : $"{normalized}\0\0";
    }

    private const int OFN_FILEMUSTEXIST = 0x00001000;
    private const int OFN_PATHMUSTEXIST = 0x00000800;
    private const int OFN_EXPLORER = 0x00080000;
    private const int OFN_OVERWRITEPROMPT = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAME
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public IntPtr lpstrFilter;
        public IntPtr lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public IntPtr lpstrFileTitle;
        public int nMaxFileTitle;
        public IntPtr lpstrInitialDir;
        public IntPtr lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public IntPtr lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public IntPtr lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetOpenFileName(ref OPENFILENAME lpofn);

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetSaveFileName(ref OPENFILENAME lpofn);

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialog
    {
    }

    // Keep the native vtable order, including the unused slots preceding GetResult.
    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(uint count, IntPtr filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IntPtr events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem folder);
        void SetFolder(IShellItem folder);
        void GetFolder(out IShellItem folder);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName(out IntPtr name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr bindContext, in Guid handler, in Guid iid, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint format, out IntPtr name);
    }
}
