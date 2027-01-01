using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace HubMacProbe;

/// <summary>The few macOS calls .NET has no API for.</summary>
internal static class Native
{
    private const string LibC = "/usr/lib/libSystem.B.dylib";
    private const string QuarantineName = "com.apple.quarantine";
    private const uint RenameSwap = 0x2;
    private const short SpawnSetSid = 0x0400;
    private const short SpawnCloseOnExecDefault = 0x4000;
    private const int ReadOnly = 0, WriteOnly = 1;

    [DllImport(LibC, SetLastError = true)]
    private static extern int renamex_np(string from, string to, uint flags);

    [DllImport(LibC, SetLastError = true)]
    private static extern nint getxattr(string path, string name, byte[]? value, nuint size, uint position, int options);

    [DllImport(LibC, SetLastError = true)]
    private static extern int setxattr(string path, string name, byte[] value, nuint size, uint position, int options);

    [DllImport(LibC)] private static extern int posix_spawnattr_init(ref IntPtr attributes);
    [DllImport(LibC)] private static extern int posix_spawnattr_setflags(ref IntPtr attributes, short flags);
    [DllImport(LibC)] private static extern int posix_spawnattr_destroy(ref IntPtr attributes);
    [DllImport(LibC)] private static extern int posix_spawn_file_actions_init(ref IntPtr actions);
    [DllImport(LibC)] private static extern int posix_spawn_file_actions_addopen(ref IntPtr actions, int descriptor, string path, int flags, ushort mode);
    [DllImport(LibC)] private static extern int posix_spawn_file_actions_destroy(ref IntPtr actions);
    [DllImport(LibC)]
    private static extern int posix_spawn(out int pid, string path, ref IntPtr actions, ref IntPtr attributes, string?[] arguments, string?[] environment);

    // On Intel the 64-bit inode version of stat has its own symbol.
    [DllImport(LibC, EntryPoint = "stat", SetLastError = true)]
    private static extern int stat_arm64(string path, byte[] buffer);
    [DllImport(LibC, EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int stat_x64(string path, byte[] buffer);

    [DllImport(LibC)] public static extern uint getuid();
    [DllImport(LibC)] public static extern int getpgrp();

    /// <summary>Exchanges two files or folders in one step; neither name is ever missing.</summary>
    public static void Swap(string first, string second)
    {
        if (renamex_np(first, second, RenameSwap) != 0) throw LastError("renamex_np");
    }

    public static string? GetQuarantine(string path)
    {
        var buffer = new byte[1024];
        var length = getxattr(path, QuarantineName, buffer, (nuint)buffer.Length, 0, 0);
        return length < 0 ? null : Encoding.UTF8.GetString(buffer, 0, (int)length);
    }

    public static void SetQuarantine(string path)
    {
        // The shape a browser writes: flags; time; agent; no event id.
        var value = Encoding.UTF8.GetBytes($"0083;{DateTimeOffset.UtcNow.ToUnixTimeSeconds():x};HubMacProbe;");
        if (setxattr(path, QuarantineName, value, (nuint)value.Length, 0, 0) != 0) throw LastError("setxattr");
    }

    /// <summary>Device and inode: what makes a folder the same folder after a rename.</summary>
    public static (int Device, ulong Inode) Identify(string path)
    {
        var buffer = new byte[256]; // struct stat is 144 bytes
        var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? stat_arm64(path, buffer) : stat_x64(path, buffer);
        if (result != 0) throw LastError("stat");
        return (BitConverter.ToInt32(buffer, 0), BitConverter.ToUInt64(buffer, 8));
    }

    /// <summary>
    /// Starts a process that depends on nothing of its parent: its own session,
    /// no inherited descriptors, standard streams on /dev/null.
    /// </summary>
    public static int SpawnDetached(string path, string[] arguments)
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
            return pid;
        }
        finally
        {
            posix_spawn_file_actions_destroy(ref actions);
            posix_spawnattr_destroy(ref attributes);
        }
    }

    private static void Check(int error, string call)
    {
        if (error != 0) throw new Win32Exception(error, $"{call}: {Marshal.GetPInvokeErrorMessage(error)}");
    }

    private static IOException LastError(string call)
    {
        var error = Marshal.GetLastPInvokeError();
        return new IOException($"{call}: errno {error}, {Marshal.GetPInvokeErrorMessage(error)}");
    }
}
