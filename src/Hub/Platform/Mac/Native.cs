using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

// The macOS calls .NET has no API for. tools/mac-probe tried the signatures on
// both processors before they came here.
internal static class Native
{
    private const string LibC = "/usr/lib/libSystem.B.dylib";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int NotPermitted = 1, NoEntry = 2, Interrupted = 4, AccessDenied = 13;
    private const uint RenameSwap = 0x2;
    private const short SpawnSetSid = 0x0400;
    private const short SpawnCloseOnExecDefault = 0x4000;
    private const int ReadOnly = 0, WriteOnly = 1;
    private const uint MountRemovable = 0x200, MountLocal = 0x1000;

    // On Intel the calls with 64-bit inodes have their own names.
    private static readonly bool Arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    [DllImport(LibC)] public static extern uint getuid();
    [DllImport(LibC)] private static extern int getppid();
    [DllImport(LibC)] private static extern int proc_pidpath(int pid, byte[] path, uint size);
    [DllImport(LibC, SetLastError = true)] private static extern int renamex_np(string from, string to, uint flags);
    [DllImport(LibC, SetLastError = true)] private static extern nint getxattr(string path, string name, IntPtr value, nuint size, uint position, int options);
    [DllImport(LibC)] private static extern int removexattr(string path, string name, int options);
    [DllImport(LibC)] private static extern IntPtr realpath(string path, byte[] resolved);
    [DllImport(LibC, EntryPoint = "stat", SetLastError = true)] private static extern int StatArm(string path, byte[] buffer);
    [DllImport(LibC, EntryPoint = "stat$INODE64", SetLastError = true)] private static extern int StatIntel(string path, byte[] buffer);
    [DllImport(LibC, EntryPoint = "statfs")] private static extern int StatfsArm(string path, byte[] buffer);
    [DllImport(LibC, EntryPoint = "statfs$INODE64")] private static extern int StatfsIntel(string path, byte[] buffer);
    [DllImport(LibC, SetLastError = true)] private static extern int waitpid(int pid, out int status, int options);

    [DllImport(LibC)] private static extern int posix_spawnattr_init(ref IntPtr attributes);
    [DllImport(LibC)] private static extern int posix_spawnattr_setflags(ref IntPtr attributes, short flags);
    [DllImport(LibC)] private static extern int posix_spawnattr_destroy(ref IntPtr attributes);
    [DllImport(LibC)] private static extern int posix_spawn_file_actions_init(ref IntPtr actions);
    [DllImport(LibC)] private static extern int posix_spawn_file_actions_addopen(ref IntPtr actions, int descriptor, string path, int flags, ushort mode);
    [DllImport(LibC)] private static extern int posix_spawn_file_actions_destroy(ref IntPtr actions);
    [DllImport(LibC)] private static extern int posix_spawn(out int pid, string path, ref IntPtr actions, ref IntPtr attributes, string?[] arguments, string?[] environment);

    [DllImport(CoreFoundation)] private static extern IntPtr CFURLCreateFromFileSystemRepresentation(IntPtr allocator, byte[] path, nint length, byte isDirectory);
    [DllImport(CoreFoundation)] private static extern byte CFURLCopyResourcePropertyForKey(IntPtr url, IntPtr key, out IntPtr value, out IntPtr error);
    [DllImport(CoreFoundation)] private static extern byte CFBooleanGetValue(IntPtr value);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr value);

    // Exchanges two files or folders in one step; neither name is ever missing.
    public static void Swap(string first, string second)
    {
        if (renamex_np(first, second, RenameSwap) == 0) return;
        var error = Marshal.GetLastPInvokeError();
        var text = $"renamex_np: errno {error}, {Marshal.GetPInvokeErrorMessage(error)}";
        throw error is NotPermitted or AccessDenied ? new UnauthorizedAccessException(text) : new IOException(text);
    }

    public static bool HasQuarantine(string path) => getxattr(path, "com.apple.quarantine", 0, 0, 0, 0) >= 0;

    // macOS marks every file written by a process that a browser started, so a
    // hub asked by an extension marks its own copies. macOS would then refuse
    // to run them. Only for an app whose origin the hub has checked itself.
    public static void ClearQuarantine(string path) => removexattr(path, "com.apple.quarantine", 0);

    // Device and inode: what makes a folder the same folder whatever its path.
    // Null when it cannot be read.
    public static (uint Device, ulong Inode)? Identify(string path)
    {
        var buffer = new byte[256]; // struct stat is 144 bytes
        return Stat(path, buffer) == 0 ? (BitConverter.ToUInt32(buffer, 0), BitConverter.ToUInt64(buffer, 8)) : null;
    }

    // True only when the system says there is nothing there; a refusal is not that.
    public static bool IsAbsent(string path) =>
        Stat(path, new byte[256]) != 0 && Marshal.GetLastPInvokeError() == NoEntry;

    private static int Stat(string path, byte[] buffer) => Arm ? StatArm(path, buffer) : StatIntel(path, buffer);

    public static string? RealPath(string path)
    {
        var buffer = new byte[1024]; // PATH_MAX
        return realpath(path, buffer) == 0 ? null : Text(buffer);
    }

    // The volume a path lies on: on this machine at all, and one that stays.
    public static (bool Local, bool Removable) Volume(string path)
    {
        var buffer = new byte[4096]; // struct statfs is 2168 bytes
        if ((Arm ? StatfsArm(path, buffer) : StatfsIntel(path, buffer)) != 0) return (true, false);
        var flags = BitConverter.ToUInt32(buffer, 64);
        var mountedOn = Text(buffer.AsSpan(88, 1024));
        // A USB disk is "fixed" for statfs; only the volume itself knows that it is external.
        return ((flags & MountLocal) != 0,
            (flags & MountRemovable) != 0 || mountedOn.StartsWith("/Volumes/", StringComparison.Ordinal) && !IsInternal(mountedOn));
    }

    private static bool IsInternal(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(path);
        var url = CFURLCreateFromFileSystemRepresentation(0, bytes, bytes.Length, 1);
        if (url == 0) return false;
        try
        {
            var key = Marshal.ReadIntPtr(NativeLibrary.GetExport(NativeLibrary.Load(CoreFoundation), "kCFURLVolumeIsInternalKey"));
            var answered = CFURLCopyResourcePropertyForKey(url, key, out var value, out var error) != 0;
            var result = answered && value != 0 && CFBooleanGetValue(value) != 0;
            if (value != 0) CFRelease(value);
            if (error != 0) CFRelease(error);
            return result;
        }
        finally { CFRelease(url); }
    }

    // The program that started this process: a browser, for a native host.
    public static string ParentPath()
    {
        var buffer = new byte[4096];
        return proc_pidpath(getppid(), buffer, (uint)buffer.Length) > 0 ? Text(buffer) : "";
    }

    // Starts a process that depends on nothing of its parent: its own session,
    // no inherited descriptors, standard streams on /dev/null.
    public static int SpawnDetached(string path, IEnumerable<string> arguments)
    {
        IntPtr attributes = 0, actions = 0;
        Check(posix_spawnattr_init(ref attributes), "posix_spawnattr_init");
        Check(posix_spawn_file_actions_init(ref actions), "posix_spawn_file_actions_init");
        try
        {
            Check(posix_spawnattr_setflags(ref attributes, SpawnSetSid | SpawnCloseOnExecDefault), "posix_spawnattr_setflags");
            Check(posix_spawn_file_actions_addopen(ref actions, 0, "/dev/null", ReadOnly, 0), "addopen 0");
            Check(posix_spawn_file_actions_addopen(ref actions, 1, "/dev/null", WriteOnly, 0), "addopen 1");
            Check(posix_spawn_file_actions_addopen(ref actions, 2, "/dev/null", WriteOnly, 0), "addopen 2");
            var environment = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                .Select(entry => (string?)$"{entry.Key}={entry.Value}").Append(null).ToArray();
            string?[] argv = [path, .. arguments, null];
            Check(posix_spawn(out var pid, path, ref actions, ref attributes, argv, environment), "posix_spawn");
            // While nobody asks for its end, a finished child still looks alive
            // to a window that stays open.
            new Thread(() => { while (waitpid(pid, out _, 0) < 0 && Marshal.GetLastPInvokeError() == Interrupted) { } }) { IsBackground = true }.Start();
            return pid;
        }
        finally
        {
            posix_spawn_file_actions_destroy(ref actions);
            posix_spawnattr_destroy(ref attributes);
        }
    }

    private static string Text(ReadOnlySpan<byte> buffer) => Encoding.UTF8.GetString(buffer[..buffer.IndexOf((byte)0)]);

    private static void Check(int error, string call)
    {
        if (error != 0) throw new Win32Exception(error, $"{call}: {Marshal.GetPInvokeErrorMessage(error)}");
    }
}
