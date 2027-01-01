using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

// Where the hub's own executable lies on Windows, how it gets there and how
// it is replaced. Besides the main copy there may be one at the place of hubs
// 1.x; both are always brought to the same version.
internal sealed partial class WindowsPlatform
{
    private const string ShortcutName = "Extension Hub" + Channel.DisplaySuffix + ".lnk";
    private const string OldShortcutName = "MovieList Hub" + Channel.DisplaySuffix + ".lnk";
    private static HubEnvironment Env => Program.Env;

    public string HubFeedName => "hub.json";
    public string HubAssetName => "ExtensionHubSetup.exe";
    public void ReadHubAsset(JsonElement feed, Program.HubFeedDocument document) { }

    // A Windows hub installs itself when its window starts.
    public bool NeedsInstall => false;
    public Program.EngineResult InstallHub() => Program.EngineResult.Done();

    // Brings both copies of the hub to this version. The copy at the old place
    // goes first: while a hub 1.x lies there, two programs that do not know
    // each other's locks would work on one machine. Never downgrades.
    public void UpdateInstalledCopies()
    {
        if (string.IsNullOrWhiteSpace(Env.ProcessPath) || !File.Exists(Env.ProcessPath)) return;
        var own = Program.Three(Version.Parse(Program.UpdaterVersion));
        var work = Path.Combine(Env.HubStateDir, "install");
        Directory.CreateDirectory(work);
        bool Probe(string path) => Program.ProbeUpdater(path, Program.UpdaterVersion);
        foreach (var (target, backup, onlyExisting) in new[]
                 {
                     (Env.LegacyExe, "previous-legacy.exe", true),
                     (Env.MainExe, "previous-main.exe", false)
                 })
        {
            if (Env.IsRunningFrom(target)) continue;
            var exists = File.Exists(target);
            if (onlyExisting && !exists) continue;
            var installed = exists && ReadHubVersion(target) is { } version ? Program.Three(version) : null;
            if (!Program.ShouldReplaceSetupUpdater(own, installed, runningCapable: true,
                    installedCapable: installed is not null && installed.Equals(own) && Probe(target))) continue;
            Program.ReplaceUpdaterFile(Env.ProcessPath, target, Path.Combine(work, backup), Probe);
            HubLog.Write("install.copy", ("target", Path.GetFileName(target)), ("from", installed?.ToString()), ("to", Program.UpdaterVersion));
        }
    }

    public void TidyInstallation()
    {
        if (File.Exists(Env.MainExe)) RemoveLegacyLeftovers();
        UpdateShortcuts();
    }

    // Hubs 1.x kept the WebView2 data of their window and the previous copy of
    // themselves next to MovieListUpdater.exe; hub 2 uses neither. Everything
    // else there stays: install.json and state\ are MovieList's, and the copy
    // of the hub answers registrations a hub 1.x made. A 1.x window that is
    // still open holds its folder; the next start tries again.
    private static void RemoveLegacyLeftovers()
    {
        Program.TryDeleteFile(Path.Combine(Env.LegacyRoot, "setup-previous.exe"));
        var webview = new DirectoryInfo(Path.Combine(Env.LegacyRoot, "webview"));
        try
        {
            if (!webview.Exists || (webview.Attributes & FileAttributes.ReparsePoint) != 0) return;
            webview.Delete(recursive: true);
            HubLog.Write("legacy.cleaned", ("folder", "webview"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void UpdateShortcuts()
    {
        try
        {
            if (!File.Exists(Env.MainExe) || !Directory.Exists(Env.Programs)) return;
            var shortcut = Path.Combine(Env.Programs, ShortcutName);
            if (!File.Exists(shortcut))
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType is null) return;
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic link = shell.CreateShortcut(shortcut);
                link.TargetPath = Env.MainExe;
                link.Arguments = "--setup";
                link.WorkingDirectory = Env.HubRoot;
                link.Description = "Extension Hub";
                link.IconLocation = Env.MainExe + ",0";
                link.Save();
            }
            if (File.Exists(shortcut)) Program.TryDeleteFile(Path.Combine(Env.Programs, OldShortcutName));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The shortcut is a convenience; the hub works through the extensions.
        }
    }

    // A file the user started from Downloads must not become the registered
    // host. The caller holds the gate.
    public void EnsureInstalledCopy()
    {
        if (File.Exists(Env.MainExe) || Env.IsRunningFrom(Env.LegacyExe)) return;
        if (string.IsNullOrWhiteSpace(Env.ProcessPath) || !File.Exists(Env.ProcessPath)) return;
        var work = Path.Combine(Env.HubStateDir, "install");
        Directory.CreateDirectory(work);
        Program.ReplaceUpdaterFile(Env.ProcessPath, Env.MainExe, Path.Combine(work, "previous-main.exe"),
            path => Program.ProbeUpdater(path, Program.UpdaterVersion));
    }

    // Hubs 1.2.x read the version of an installed hub exactly like this before
    // they replace it; the release build checks the new file the same way.
    public Version? ReadHubVersion(string? executable)
    {
        try
        {
            if (!File.Exists(executable)) return null;
            var fileVersion = FileVersionInfo.GetVersionInfo(executable).ProductVersion
                ?? FileVersionInfo.GetVersionInfo(executable).FileVersion;
            var normalized = fileVersion?.Split('+', 2)[0];
            return Program.TryParseStableVersion(normalized, out var version) ? version : null;
        }
        catch
        {
            return null;
        }
    }

    public string WorkerPath(string work) => Path.Combine(work, "worker.exe");
    public void CopyWorker(string work) => File.Copy(Env.ProcessPath, WorkerPath(work));
    public string DownloadPath(string work) => Path.Combine(work, "candidate.exe");

    public string UnpackHub(string download, string work, string version) =>
        Program.ProbeUpdater(download, version) ? download : throw new Program.ComponentFailure("UPDATER_PROBE_FAILED");

    public string HubToMoveByHand(string work) => work;

    // The main copy first, then the copy at the old place if there is one. The
    // caller holds the gate and every product mutex.
    public void ReplaceHub(string candidate, string work, string version)
    {
        bool Probe(string path) => Program.ProbeUpdater(path, version);
        Program.ReplaceUpdaterFile(candidate, Env.MainExe, Path.Combine(work, "previous-main.exe"), Probe);
        if (!File.Exists(Env.LegacyExe)) return;
        try
        {
            Program.ReplaceUpdaterFile(candidate, Env.LegacyExe, Path.Combine(work, "previous-legacy.exe"), Probe);
        }
        catch (Program.ComponentFailure) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The old copy stays whole and older: it hands calls to the newer
            // main copy, and the next start brings it up to date.
            HubLog.Write("selfupdate.legacy-kept", ("error", error.GetType().Name));
        }
    }

    public void OpenHub(bool afterUpdate)
    {
        try
        {
            var start = new ProcessStartInfo(File.Exists(Env.MainExe) ? Env.MainExe : Env.ProcessPath) { UseShellExecute = false };
            start.ArgumentList.Add("--setup");
            if (afterUpdate) start.ArgumentList.Add("--after-update");
            Env.Spawn(start);
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException) { }
    }

    public void RemoveHubTraces()
    {
        try
        {
            using var runOnce = Env.OpenUserKey(Program.RunOncePath, writable: true);
            if (runOnce is not null)
            {
                var names = Products.All.SelectMany(product => new[] { "!" + product.RunOnceName, product.RunOnceName })
                    .Concat(["!" + Program.ComponentRecoveryRunOnceName, Program.ComponentRecoveryRunOnceName, "!" + Program.SelfUpdateRunOnceName]);
                foreach (var name in names) runOnce.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        Program.TryDeleteFile(Path.Combine(Env.Programs, ShortcutName));
        Program.TryDeleteFile(Path.Combine(Env.Programs, OldShortcutName));
    }

    // The main copy lies in the hub's folder. Next to the copy at the old place
    // are MovieList's own files, which stay.
    public (string Text, string Path)? RemoveProgram()
    {
        // The browser of the window ends a moment after it and holds this file until then.
        var browser = Path.Combine(Env.WebViewDir, "EBWebView", "lockfile");
        for (var attempt = 0; attempt < 40 && File.Exists(browser); attempt++) Thread.Sleep(250);
        for (var attempt = 0; !Program.TryDeleteFile(Env.LegacyExe); attempt++)
        {
            if (attempt == 10) return ("host.removed.partly", Env.LegacyExe);
            Thread.Sleep(500);
        }
        return null;
    }

    public void DeleteAfterExit(string folder)
    {
        // The name goes through the environment: cmd never reads it as a command.
        var start = new ProcessStartInfo("cmd.exe", "/d /c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"%HUB_LEFTOVER%\"")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Env.TempFolder
        };
        start.Environment["HUB_LEFTOVER"] = folder;
        Env.Spawn(start);
    }
}

internal static partial class Program
{
    internal const string RunOncePath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";

    // Kept separate from the CLI so replacement, locked-file retry and rollback
    // can be exercised with real temporary files without installing a host.
    internal static void ReplaceUpdaterFile(string candidate, string permanent, string backup, Func<string, bool> probe)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(permanent)!);
        var staged = Path.Combine(Path.GetDirectoryName(permanent)!, ".updater-replacement-" + Guid.NewGuid().ToString("N"));
        var rollback = staged + ".rollback";
        var existed = File.Exists(permanent);
        File.Copy(candidate, staged);
        try
        {
            // The fully written staging file is on the permanent file's volume.
            // File.Replace is atomic: a crash exposes the complete old or new
            // image, while the previous executable remains available for recovery.
            RetryFileMutation(() => {
                WaitForRunningHubs(permanent);
                if (File.Exists(permanent)) File.Replace(staged, permanent, backup);
                else File.Move(staged, permanent);
            });
            if (!probe(permanent)) throw new InvalidDataException("Installed updater failed activation probe.");
        }
        catch
        {
            try
            {
                // A first copy that fails its probe must not stay in place.
                if (!existed) RetryFileMutation(() => { if (File.Exists(permanent)) File.Delete(permanent); });
                else if (File.Exists(backup))
                {
                    File.Copy(backup, rollback);
                    RetryFileMutation(() => {
                        if (File.Exists(permanent)) File.Replace(rollback, permanent, null);
                        else File.Move(rollback, permanent);
                    });
                }
            }
            catch { throw new ComponentFailure("UPDATER_RECOVERY_REQUIRED"); }
            throw;
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
            if (File.Exists(rollback)) File.Delete(rollback);
        }
    }

    private static void RetryFileMutation(Action mutation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { mutation(); return; }
            catch (Exception error) when (attempt < 29 && error is IOException or UnauthorizedAccessException) { Thread.Sleep(1000); }
        }
    }
}
