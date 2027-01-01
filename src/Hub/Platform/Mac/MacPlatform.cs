using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

// The reasons behind everything here are in docs/macos.md.
internal sealed partial class MacPlatform : IPlatform
{
    private static HubEnvironment Env => Program.Env;

    public string UserId { get; } = Native.getuid().ToString(CultureInfo.InvariantCulture);
    public string Os => "macos";
    public string SystemLanguage { get; } = Objc.PreferredLanguage().Split('-')[0];

    // ---- files ----

    // An open file with FileShare.None is an flock: the system drops it when
    // the process dies, so no lock is ever abandoned. A lock file is never
    // deleted: a second process could then lock a new one. Like a Windows
    // mutex, a lock may be taken again by the thread that holds it.
    private sealed class HeldFile : HeldLock
    {
        private sealed class Taken { public required FileStream Stream; public int Thread; public int Count; }
        private static readonly Dictionary<string, Taken> Files = [];
        private readonly string path;

        public HeldFile(string path, TimeSpan wait)
        {
            this.path = path;
            var clock = Stopwatch.StartNew();
            while (!(Held = TryTake()) && clock.Elapsed < wait) Thread.Sleep(50);
        }

        private bool TryTake()
        {
            lock (Files)
            {
                if (Files.TryGetValue(path, out var taken))
                {
                    if (taken.Thread != Environment.CurrentManagedThreadId) return false;
                    taken.Count++;
                    return true;
                }
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    Files[path] = new Taken { Stream = stream, Thread = Environment.CurrentManagedThreadId, Count = 1 };
                    return true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
            }
        }

        public override void Dispose()
        {
            if (!Held) return;
            Held = false;
            lock (Files)
            {
                if (--Files[path].Count > 0) return;
                Files[path].Stream.Dispose();
                Files.Remove(path);
            }
        }
    }

    // "Global\" and "Local\" are words of Windows.
    public HeldLock TakeLock(string name, TimeSpan wait) =>
        new HeldFile(Path.Combine(Env.HubRoot, "locks", name[(name.IndexOf('\\') + 1)..] + ".lock"), wait);

    // The content was flushed before; a rename leaves one complete file.
    public void ReplaceFile(string temporary, string path) => File.Move(temporary, path, overwrite: true);

    public void ReplaceFolder(string next, string live, string old)
    {
        if (!Directory.Exists(live))
        {
            Directory.Move(next, live);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        if (Directory.Exists(old)) throw new IOException($"Destination already exists: {old}");
        Native.Swap(next, live);
        Directory.Move(next, old);
    }

    public void ProtectFolder(string path)
    {
        const UnixFileMode onlyMe = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, onlyMe);
        Program.RejectReparsePoints(path);
        File.SetUnixFileMode(path, onlyMe);
    }

    // ---- processes ----

    public SpawnedProcess? Spawn(ProcessStartInfo start)
    {
        var pid = Native.SpawnDetached(start.FileName, start.ArgumentList);
        DateTimeOffset? startedAt = null;
        try
        {
            using var process = Process.GetProcessById(pid);
            startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime());
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { }
        return new SpawnedProcess(pid, startedAt);
    }

    private static void Open(params string[] arguments)
    {
        var start = new ProcessStartInfo("/usr/bin/open");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        Env.Spawn(start);
    }

    // Folders and the app are swapped in one step and are always whole, so
    // nothing has to run at login: the next call finishes the journal.
    public void RunAfterCrash(string name, string executable, string arguments) { }
    public void ForgetAfterCrash(string name, string operationId) { }

    // ---- the browsers ----

    private sealed record Browser(string Id, string App, string DataFolder);

    private static readonly Browser[] Browsers =
    [
        new("chrome", "Google Chrome", Path.Combine("Google", "Chrome")),
        new("edge", "Microsoft Edge", "Microsoft Edge")
    ];

    // A browser is found by its app. Its data folder is guarded since macOS 27:
    // only the exact path of the manifest may be touched, and nothing is listed.
    private static string? AppOf(Browser browser) =>
        Env.ApplicationFolders.Select(folder => Path.Combine(folder, browser.App + ".app")).FirstOrDefault(Directory.Exists);

    private static string ManifestPath(Browser browser, Product product) =>
        Path.Combine(Env.BrowserData, browser.DataFolder, "NativeMessagingHosts", product.HostName + ".json");
    private static string ManifestText(Product product, string executable) =>
        JsonSerializer.Serialize(Program.HostManifest(product, executable), Program.JsonOptions);

    // What the disk cannot tell: how the last attempt to write ended, and that
    // the browser did reach the hub.
    private static string AttemptPath(Browser browser, Product product) =>
        Path.Combine(Env.HubStateDir, "browsers", $"{browser.Id}-{product.Id}.refused");
    private static string CallPath(Browser browser, Product product) =>
        Path.Combine(Env.HubStateDir, "browsers", $"{browser.Id}-{product.Id}.called");

    public IReadOnlyList<BrowserLink> ReadRegistration(Product product, string executable) =>
        Browsers.Select(browser => new BrowserLink(browser.Id, StateOf(browser, product, executable))).ToArray();

    private static string StateOf(Browser browser, Product product, string executable)
    {
        if (AppOf(browser) is null) return BrowserLink.Absent;
        string? text = null;
        var readable = true;
        try { text = File.ReadAllText(ManifestPath(browser, product)); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { readable = false; }
        if (text == ManifestText(product, executable)) return BrowserLink.Registered;
        // A call that arrived proves more than a file that may not be read.
        if (!readable && File.Exists(CallPath(browser, product))) return BrowserLink.Registered;
        try { return File.ReadAllText(AttemptPath(browser, product)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return readable ? BrowserLink.Missing : BrowserLink.Unknown;
    }

    // Every browser on its own: one refusal never stops the other. A manifest
    // that is right is left alone, because a new build may have lost the
    // permission the old one had.
    public IReadOnlyList<BrowserLink> Register(Product product, string executable)
    {
        foreach (var browser in Browsers)
        {
            if (AppOf(browser) is null) continue;
            string? failure = null;
            var manifest = ManifestPath(browser, product);
            try
            {
                if (!Program.TryReadText(manifest, out var text) || text != ManifestText(product, executable))
                    Program.WriteJsonAtomic(manifest, Program.HostManifest(product, executable));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failure = Native.IsAbsent(Path.Combine(Env.BrowserData, browser.DataFolder)) ? BrowserLink.NeverOpened : BrowserLink.Refused;
                HubLog.Write("host.refused", ("product", product.Id), ("browser", browser.Id), ("state", failure), ("error", error.GetType().Name));
            }
            Note(AttemptPath(browser, product), failure);
        }
        return ReadRegistration(product, executable);
    }

    public void NoteCaller(Product product)
    {
        if (NeedsInstall) return;
        var parent = Native.ParentPath();
        var browser = Browsers.FirstOrDefault(candidate => parent.Contains($"/{candidate.App}.app/", StringComparison.Ordinal));
        if (browser is null) return;
        if (!File.Exists(CallPath(browser, product))) Note(CallPath(browser, product), "");
    }

    public void Unregister(Product product)
    {
        foreach (var browser in Browsers)
        {
            Program.TryDeleteFile(ManifestPath(browser, product));
            Note(AttemptPath(browser, product), null);
            Note(CallPath(browser, product), null);
        }
    }

    private static void Note(string path, string? text)
    {
        try
        {
            if (text is null) File.Delete(path);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // ---- the media player: there is none for macOS ----

    public Program.SuiteInventory ReadPlayer() => new(false, false, null, null, null, null, "unsupported", false);
    public JsonElement AskPlayerService(object request) => throw new IOException("There is no media player for macOS.");
    public int RunPlayerWorker(string operationId) => 1;

    // ---- the window ----

    // A socket in the hub's folder. Its path may have 103 bytes; a longer one
    // goes to the user's own temporary folder.
    public string WindowPipe
    {
        get
        {
            var path = Path.Combine(Env.HubRoot, "window.sock");
            return Encoding.UTF8.GetByteCount(path) <= 103 ? path : Path.Combine(Path.GetTempPath(), $"ExtensionHub{Env.NameTag}.sock");
        }
    }

    public int RunWindow(bool busy) => MacWindow.Run(busy);
    public void ShowMessage(string text, bool warning) => MacWindow.ShowMessage(text, warning);

    // An app is shown where it lies; opening it would start it.
    public void OpenFolder(string path)
    {
        if (path.EndsWith(".app", StringComparison.Ordinal)) Open("-R", path);
        else Open(path);
    }

    public void OpenAddress(string url) => Open(url);

    public bool OpenExtensionsPage(string? browser)
    {
        var (found, page) = browser == "edge" ? (Browsers[1], "edge://extensions/") : (Browsers[0], "chrome://extensions/");
        if (AppOf(found) is not { } app) return false;
        Open("-a", app, page);
        return true;
    }
}

// The parts of the environment only macOS has.
internal sealed partial class HubEnvironment
{
    private IReadOnlyList<string>? applicationFolders;
    // Where the browsers' apps are looked for.
    public IReadOnlyList<string> ApplicationFolders { get => applicationFolders ?? ["/Applications", Applications]; init => applicationFolders = value; }
    // The browsers' own data: the same for both channels of the hub.
    public string BrowserData { get; init; } = SystemLocalAppData;

    public string Applications => Path.Combine(UserProfile, "Applications");
    public string MainApp => Path.Combine(Applications, MacPlatform.AppName);
    public string MainExe => MacPlatform.ExecutableOf(MainApp);
    public string ExtensionsRoot => Path.Combine(UserProfile, "Extension Hub" + Channel.DisplaySuffix);
    // No hub 1.x ever ran on a Mac.
    public string? LegacyExe => null;
}
