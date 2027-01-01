using System.Diagnostics;

// Everything the hub takes from the machine: folders, the per-user registry,
// the clock, child processes and the network. Production uses the defaults.
// Tests replace them with temporary folders, a private registry subtree and
// in-memory feeds, so no test touches the real installation.
internal sealed partial class HubEnvironment
{
    private static readonly string SystemLocalAppData = Platform.Current.RealPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    // %LOCALAPPDATA% for a release hub; a test hub keeps everything in one folder of it.
    public string LocalAppData { get; init; } = Channel.LocalAppData(SystemLocalAppData);
    // Folders of the hub of the other channel. No extension folder may lie there.
    public IReadOnlyList<string> OtherChannelRoots { get; init; } = Channel.OtherChannelRoots(SystemLocalAppData);
    public string UserProfile { get; init; } = Platform.Current.RealPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    public string Desktop { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public string Documents { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    public string? Downloads { get; init; } = Platform.Current.DownloadsFolder;
    public string ProcessPath { get; init; } = Environment.ProcessPath ?? "";
    public string TempFolder { get; init; } = Platform.Current.RealPath(Path.GetTempPath());

    // Appended to mutex and pipe names. Empty in a release hub.
    public string NameTag { get; init; } = Channel.NameTag;

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    // Starts a child process and returns its id and start time.
    public Func<ProcessStartInfo, SpawnedProcess?> Spawn { get; set; } = Platform.Current.Spawn;
    // Tests and a test hub point release addresses at a local server.
    public Func<string, string> RewriteUrl { get; set; } = Channel.RewriteUrl;
    // Tests answer the self-update probe without starting a process.
    public Func<string, string, bool>? ProbeOverride { get; set; }
    // Tests sign feeds with their own keys: owner ("movielist", "binder", "hub") to keys.
    public Dictionary<string, IReadOnlyList<SigningKey>>? KeyOverride { get; set; }
    // Tests describe the media player instead of reading the machine-wide installation.
    public Func<Program.SuiteInventory>? SuiteOverride { get; set; }
    // Tests answer for the player's maintenance service instead of its pipe.
    public Func<object, System.Text.Json.JsonElement>? BrokerOverride { get; set; }

    public string HubRoot => Path.Combine(LocalAppData, "ExtensionHub");
    public string LogsDir => Path.Combine(HubRoot, "logs");
    public string HubStateDir => Path.Combine(HubRoot, "state");
    public string SelfUpdateRoot => Path.Combine(HubRoot, "selfupdate");
    public string UserSid => Platform.Current.UserId;

    public bool IsRunningFrom(string? path)
    {
        try { return string.Equals(Path.GetFullPath(ProcessPath), Path.GetFullPath(path!), StringComparison.OrdinalIgnoreCase); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}

internal sealed record SpawnedProcess(int Pid, DateTimeOffset? StartedAt);
