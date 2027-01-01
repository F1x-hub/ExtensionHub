using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

internal sealed partial class WindowsPlatform : IPlatform
{
    public string UserId { get; } = WindowsIdentity.GetCurrent().User!.Value;

    public string Os => "windows";
    public string SystemLanguage => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

    // ---- files ----

    // A named mutex belongs to the thread that took it, so every lock is taken
    // and released inside one synchronous method.
    private sealed class HeldMutex : HeldLock
    {
        private readonly Mutex mutex;

        public HeldMutex(string name, TimeSpan wait)
        {
            mutex = new Mutex(false, name);
            try { Held = mutex.WaitOne(wait); }
            // The previous owner was killed while it held the lock; it is ours now.
            catch (AbandonedMutexException) { Held = true; }
        }

        public override void Dispose()
        {
            if (Held)
            {
                Held = false;
                mutex.ReleaseMutex();
            }
            mutex.Dispose();
        }
    }

    public HeldLock TakeLock(string name, TimeSpan wait) => new HeldMutex(name, wait);

    public void ReplaceFile(string temporary, string path)
    {
        // Windows refuses while anyone reads the file, and the window, the host
        // and the updater read each other's state all the time.
        for (var attempt = 0; !MoveFileEx(temporary, path, MoveFileReplaceExisting | MoveFileWriteThrough); attempt++)
        {
            var error = Marshal.GetLastWin32Error();
            if (attempt == 20 || error is not (ErrorAccessDenied or ErrorSharingViolation))
                throw new IOException($"Could not write {Path.GetFileName(path)}.", new Win32Exception(error));
            Thread.Sleep(50);
        }
    }

    public void ReplaceFolder(string next, string live, string old)
    {
        Program.MoveWithRetry(live, old);
        try
        {
            Program.MoveWithRetry(next, live);
        }
        catch
        {
            if (!Directory.Exists(live) && Directory.Exists(old)) Program.MoveWithRetry(old, live);
            throw;
        }
    }

    public void ProtectFolder(string path)
    {
        Directory.CreateDirectory(path);
        Program.RejectReparsePoints(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int MoveFileReplaceExisting = 0x1;
    private const int MoveFileWriteThrough = 0x8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);

    // ---- processes ----

    public SpawnedProcess? Spawn(ProcessStartInfo start)
    {
        using var process = Process.Start(start);
        if (process is null) return null;
        DateTimeOffset? startedAt = null;
        try { startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime()); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        return new SpawnedProcess(process.Id, startedAt);
    }

    // The value name starts with "!": Windows then removes the entry only after
    // the command has run, so a logon cut short repeats the recovery.
    public void RunAfterCrash(string name, string executable, string arguments)
    {
        var escapedExecutable = executable.Replace("\"", "\\\"");
        using var key = Program.Env.CreateUserKey(Program.RunOncePath);
        key.SetValue("!" + name, $"\"{escapedExecutable}\" {arguments}", RegistryValueKind.String);
        key.DeleteValue(name, throwOnMissingValue: false);
    }

    public void ForgetAfterCrash(string name, string operationId)
    {
        try
        {
            using var key = Program.Env.OpenUserKey(Program.RunOncePath, writable: true);
            if (key is null) return;
            // Both the 2.x name and the name hubs 1.x wrote.
            foreach (var value in new[] { "!" + name, name })
            {
                if (key.GetValue(value) is not string command) continue;
                if (string.IsNullOrWhiteSpace(command) || command.EndsWith(" " + operationId, StringComparison.OrdinalIgnoreCase))
                    key.DeleteValue(value, throwOnMissingValue: false);
            }
        }
        catch
        {
            // A stale one-shot entry is harmless; the next host status retries cleanup.
        }
    }

    // ---- the browsers ----

    private static readonly (string Id, string Key)[] Browsers = [("chrome", @"Software\Google\Chrome"), ("edge", @"Software\Microsoft\Edge")];
    private static string HostsKey(string browser) => $@"{browser}\NativeMessagingHosts";

    // The executable a browser starts for this product, or null when the
    // product is not registered there.
    public static string? RegisteredExecutable(Product product, string browserKey)
    {
        try
        {
            using var key = Program.Env.OpenUserKey($@"{HostsKey(browserKey)}\{product.HostName}");
            if (key?.GetValue(null) is not string manifest || !File.Exists(manifest)) return null;
            if (new FileInfo(manifest).Length > 64 * 1024) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            return json.RootElement.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public IReadOnlyList<BrowserLink> ReadRegistration(Product product, string executable) => Browsers
        .Select(browser => new BrowserLink(browser.Id, Program.SamePath(RegisteredExecutable(product, browser.Key), executable)
            ? BrowserLink.Registered : BrowserLink.Missing)).ToArray();

    public IReadOnlyList<BrowserLink> Register(Product product, string executable)
    {
        var manifest = Program.Env.HostManifestPath(product);
        Program.WriteJsonAtomic(manifest, Program.HostManifest(product, executable));
        foreach (var browser in Browsers)
        {
            using var key = Program.Env.CreateUserKey($@"{HostsKey(browser.Key)}\{product.HostName}");
            key.SetValue(null, manifest);
        }
        return Browsers.Select(browser => new BrowserLink(browser.Id, BrowserLink.Registered)).ToArray();
    }

    // The registry can always be read, so a call proves nothing more.
    public void NoteCaller(Product product) { }

    public void Unregister(Product product)
    {
        foreach (var browser in Browsers)
        {
            try
            {
                using var parent = Program.Env.OpenUserKey(HostsKey(browser.Key), writable: true);
                parent?.DeleteSubKey(product.HostName, throwOnMissingSubKey: false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException) { }
        }
        Program.TryDeleteFile(Program.Env.HostManifestPath(product));
        // The manifest a hub 1.x wrote next to its state.
        Program.TryDeleteFile(Path.Combine(Program.StateDir(product), product.HostName + ".json"));
    }

    // ---- the window ----

    public string WindowPipe => $"ExtensionHub.Window{Program.Env.NameTag}.{UserId}";

    public int RunWindow(bool busy)
    {
        ApplicationConfiguration.Initialize();
        if (Program.HubWindow.IsRuntimeAvailable()) Application.Run(new Program.HubWindow(busy));
        else Application.Run(new Program.SetupForm());
        return 0;
    }

    public void ShowMessage(string text, bool warning)
    {
        // Also where no window was opened before: the copy that removes the hub.
        Application.EnableVisualStyles();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        MessageBox.Show(text, "Extension Hub", MessageBoxButtons.OK, warning ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    public void OpenFolder(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { path } })?.Dispose();

    public void OpenAddress(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();

    // ShellExecute has no handler for chrome:// addresses, so the browser
    // itself is started with the page as its argument.
    public bool OpenExtensionsPage(string? browser)
    {
        var (executable, page) = browser == "edge" ? ("msedge.exe", "edge://extensions/") : ("chrome.exe", "chrome://extensions/");
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{executable}");
                var path = key?.GetValue(null) as string;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = false, ArgumentList = { page } })?.Dispose();
                return true;
            }
            catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException) { }
        }
        return false;
    }
}

// The parts of the environment only Windows has.
internal sealed partial class HubEnvironment
{
    public string Programs { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    public string ProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86 { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public string Windows { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    // Prefix of every HKCU path the hub reads or writes. Empty in production.
    public string RegistryPrefix { get; init; } = "";
    // Tests read OneDrive folders from here instead of the real environment.
    public Func<IEnumerable<string>>? OneDriveFoldersOverride { get; set; }

    public string MainExe => Path.Combine(HubRoot, "ExtensionHub.exe");
    public string HostsDir => Path.Combine(HubRoot, "hosts");
    public string HostManifestPath(Product product) => Path.Combine(HostsDir, product.HostName + ".json");
    public string WebViewDir => Path.Combine(HubRoot, "webview");
    public string ExtensionsRoot => LocalAppData;
    // The folder of hubs 1.x. MovieList keeps its state here; a copy of the hub
    // stays here for registrations and RunOnce entries written by 1.x.
    public string LegacyRoot => Path.Combine(LocalAppData, "MovieListExtensionUpdater");
    public string LegacyExe => Path.Combine(LegacyRoot, "MovieListUpdater.exe");

    public RegistryKey? OpenUserKey(string path, bool writable = false) =>
        Registry.CurrentUser.OpenSubKey(RegistryPrefix + path, writable);

    public RegistryKey CreateUserKey(string path) =>
        Registry.CurrentUser.CreateSubKey(RegistryPrefix + path)
            ?? throw new InvalidOperationException("Could not open the registry key " + path);
}
