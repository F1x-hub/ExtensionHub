using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Which places on a Windows machine an extension folder may have.
internal sealed partial class WindowsPlatform
{
    public string RealPath(string path) => path;

    public Problem? CheckPlace(HubEnvironment env, string full, FolderUse use)
    {
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return new Problem("FOLDER_NETWORK");
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || root.Length < 3)
            return new Problem("FOLDER_PATH_INVALID");
        if (string.Equals(Path.TrimEndingDirectorySeparator(root), full, StringComparison.OrdinalIgnoreCase) || full.Length <= 3)
            return new Problem("FOLDER_PROTECTED") { Detail = "drive_root", Path = full };
        if (IsSubstDrive(root))
            return new Problem("FOLDER_SUBST");
        try
        {
            if (new DriveInfo(root).DriveType == DriveType.Network)
                return new Problem("FOLDER_NETWORK");
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { }

        if (File.Exists(full))
            return new Problem("FOLDER_PATH_INVALID") { Detail = "is_file" };
        var exists = Directory.Exists(full);
        if (!exists && use is not (FolderUse.Fresh or FolderUse.Recover))
            return new Problem("FOLDER_MISSING") { Path = full };

        // Reparse points on the way to the folder: a junction or a link would
        // make the hub move or delete something else than the user sees.
        for (var current = new DirectoryInfo(full); current is not null; current = current.Parent)
        {
            if (!current.Exists) continue;
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                return new Problem("FOLDER_REPARSE") { Path = current.FullName };
        }

        var identity = exists ? Identify(full) : null;
        if (exists && identity is null)
            return new Problem("FOLDER_PATH_INVALID") { Detail = "cannot_open" };
        if (identity is not null && identity.FinalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return new Problem("FOLDER_NETWORK");

        // Folders that are too important to be moved as a whole, and the hub's own.
        foreach (var (folder, detail) in new (string?, string)[]
        {
            (env.UserProfile, "profile"), (env.Desktop, "desktop"),
            (env.Documents, "documents"), (env.Downloads, "downloads")
        })
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            if (FolderRules.IsInsideOrSame(folder, full))
                return new Problem("FOLDER_PROTECTED") { Detail = detail, Path = folder };
        }
        foreach (var (folder, detail) in new (string?, string)[]
        {
            (env.ProgramFiles, "system"), (env.ProgramFilesX86, "system"), (env.Windows, "system"),
            (env.HubRoot, "hub"), (env.LegacyRoot, "hub")
        }.Concat(env.OtherChannelRoots.Select(other => ((string?)other, "hub"))))
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            if (FolderRules.IsInsideOrSame(full, folder) || FolderRules.IsInsideOrSame(folder, full))
                return new Problem("FOLDER_PROTECTED") { Detail = detail, Path = folder };
        }
        foreach (var oneDrive in OneDriveFolders(env))
        {
            if (FolderRules.IsInsideOrSame(full, oneDrive) || FolderRules.IsInsideOrSame(oneDrive, full))
                return new Problem("FOLDER_ONEDRIVE") { Path = oneDrive };
        }
        return null;
    }

    private static IEnumerable<string> OneDriveFolders(HubEnvironment env)
    {
        if (env.OneDriveFoldersOverride is not null) return env.OneDriveFoldersOverride().ToArray();
        var result = new List<string>();
        foreach (var name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) result.Add(value);
        }
        try
        {
            using var accounts = env.OpenUserKey(@"Software\Microsoft\OneDrive\Accounts");
            foreach (var account in accounts?.GetSubKeyNames() ?? [])
            {
                using var key = accounts!.OpenSubKey(account);
                if (key?.GetValue("UserFolder") is string folder && !string.IsNullOrWhiteSpace(folder)) result.Add(folder);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public FolderIdentity? Identify(string path)
    {
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open,
            FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0) return null;
        if (length > buffer.Length)
        {
            buffer = new char[length + 1];
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length > buffer.Length) return null;
        }
        var finalPath = new string(buffer, 0, (int)length);
        if (GetFileInformationByHandleEx(handle, FileIdInfoClass, out FileIdInfo extended, (uint)Marshal.SizeOf<FileIdInfo>()))
            return new FolderIdentity(extended.VolumeSerialNumber, extended.FileIdLow, extended.FileIdHigh, finalPath);
        if (!GetFileInformationByHandle(handle, out var info)) return null;
        return new FolderIdentity(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow, 0, finalPath);
    }

    private static bool IsSubstDrive(string root)
    {
        if (root.Length < 2 || root[1] != ':') return false;
        var buffer = new char[1024];
        var length = QueryDosDeviceW(root[..2], buffer, (uint)buffer.Length);
        if (length == 0) return false;
        var target = new string(buffer, 0, Array.IndexOf(buffer, '\0') is var end and >= 0 ? end : (int)length);
        // A subst drive maps to "\??\C:\folder"; a real volume to "\Device\HarddiskVolumeN".
        return target.StartsWith(@"\??\", StringComparison.Ordinal);
    }

    public string? DownloadsFolder => KnownDownloadsFolder();

    private static string? KnownDownloadsFolder()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        try
        {
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var pointer) != 0) return null;
            try { return Marshal.PtrToStringUni(pointer); }
            finally { Marshal.FreeCoTaskMem(pointer); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int FileIdInfoClass = 18;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileIdInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string device, [Out] char[] target, uint length);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}
