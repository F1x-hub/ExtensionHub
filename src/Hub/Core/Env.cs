using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

// Everything the hub takes from the machine: folders, the per-user registry,
// the clock, child processes and the network. Production uses the defaults.
// Tests replace them with temporary folders, a private registry subtree and
// in-memory feeds, so no test touches the real installation.
internal sealed class HubEnvironment
{
    private static readonly string SystemLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    // %LOCALAPPDATA% for a release hub; a test hub keeps everything in one folder of it.
    public string LocalAppData { get; init; } = Channel.LocalAppData(SystemLocalAppData);
    // Folders of the hub of the other channel. No extension folder may lie there.
    public IReadOnlyList<string> OtherChannelRoots { get; init; } = Channel.OtherChannelRoots(SystemLocalAppData);
    public string Programs { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    public string UserProfile { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string Desktop { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public string Documents { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    public string? Downloads { get; init; } = FolderRules.KnownDownloadsFolder();
    public string ProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86 { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public string Windows { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public string ProcessPath { get; init; } = Environment.ProcessPath ?? "";

    // Prefix of every HKCU path the hub reads or writes. Empty in production.
    public string RegistryPrefix { get; init; } = "";
    // Appended to mutex and pipe names. Empty in a release hub.
    public string NameTag { get; init; } = Channel.NameTag;

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    // Starts a child process and returns its id and start time.
    public Func<ProcessStartInfo, SpawnedProcess?> Spawn { get; set; } = DefaultSpawn;
    // Tests and a test hub point release addresses at a local server.
    public Func<string, string> RewriteUrl { get; set; } = Channel.RewriteUrl;
    // Tests answer the self-update probe without starting a process.
    public Func<string, string, bool>? ProbeOverride { get; set; }
    // Tests sign feeds with their own keys: owner ("movielist", "binder", "hub") to keys.
    public Dictionary<string, IReadOnlyList<SigningKey>>? KeyOverride { get; set; }
    // Tests read OneDrive folders from here instead of the real environment.
    public Func<IEnumerable<string>>? OneDriveFoldersOverride { get; set; }
    // Tests describe the media player instead of reading the machine-wide installation.
    public Func<Program.SuiteInventory>? SuiteOverride { get; set; }
    // Tests answer for the player's maintenance service instead of its pipe.
    public Func<object, System.Text.Json.JsonElement>? BrokerOverride { get; set; }

    public string HubRoot => Path.Combine(LocalAppData, "ExtensionHub");
    public string MainExe => Path.Combine(HubRoot, "ExtensionHub.exe");
    public string HostsDir => Path.Combine(HubRoot, "hosts");
    public string LogsDir => Path.Combine(HubRoot, "logs");
    public string WebViewDir => Path.Combine(HubRoot, "webview");
    public string HubStateDir => Path.Combine(HubRoot, "state");
    public string SelfUpdateRoot => Path.Combine(HubRoot, "selfupdate");
    // The folder of hubs 1.x. MovieList keeps its state here; a copy of the hub
    // stays here for registrations and RunOnce entries written by 1.x.
    public string LegacyRoot => Path.Combine(LocalAppData, "MovieListExtensionUpdater");
    public string LegacyExe => Path.Combine(LegacyRoot, "MovieListUpdater.exe");

    public string UserSid { get; } = WindowsIdentity.GetCurrent().User!.Value;

    public RegistryKey? OpenUserKey(string path, bool writable = false) =>
        Registry.CurrentUser.OpenSubKey(RegistryPrefix + path, writable);

    public RegistryKey CreateUserKey(string path) =>
        Registry.CurrentUser.CreateSubKey(RegistryPrefix + path)
            ?? throw new InvalidOperationException("Could not open the registry key " + path);

    public bool IsRunningFrom(string path)
    {
        try { return string.Equals(Path.GetFullPath(ProcessPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static SpawnedProcess? DefaultSpawn(ProcessStartInfo start)
    {
        using var process = Process.Start(start);
        if (process is null) return null;
        DateTimeOffset? startedAt = null;
        try { startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime()); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return new SpawnedProcess(process.Id, startedAt);
    }
}

internal sealed record SpawnedProcess(int Pid, DateTimeOffset? StartedAt);
