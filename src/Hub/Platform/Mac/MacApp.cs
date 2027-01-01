using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

// The hub as an app: how it gets to ~/Applications and how it is replaced.
// "Where the installed app is" (Env.MainApp) and "which file runs"
// (Env.ProcessPath) are never taken for each other: a downloaded app may run
// from a random path, and the worker of an update runs from its own copy.
internal sealed partial class MacPlatform
{
    public const string AppName = "Extension Hub" + Channel.DisplaySuffix + ".app";
    private static readonly string Arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    public static string ExecutableOf(string app) => Path.Combine(app, "Contents", "MacOS", "ExtensionHub");

    private static string RunningApp
    {
        get
        {
            var app = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Env.ProcessPath)));
            return app is not null && app.EndsWith(".app", StringComparison.Ordinal) ? app : throw new InvalidDataException("The hub does not run from an app.");
        }
    }

    // ---- the feed: the fields of hub.json with a platform and one file per processor ----

    public string HubFeedName => "hub-mac.json";
    public string HubAssetName => $"ExtensionHub-mac-{Arch}.zip";

    public void ReadHubAsset(JsonElement feed, Program.HubFeedDocument document)
    {
        try
        {
            if (feed.GetProperty("platform").GetString() != "macos") throw new InvalidDataException("The hub feed is for another system.");
            var asset = feed.GetProperty("assets").EnumerateArray().First(entry => entry.GetProperty("arch").GetString() == Arch);
            document.AssetName = asset.GetProperty("assetName").GetString()!;
            document.AssetUrl = asset.GetProperty("assetUrl").GetString()!;
            document.Sha256 = asset.GetProperty("sha256").GetString()!;
            document.Size = asset.GetProperty("size").GetInt64();
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("The hub feed has no file for this Mac.", error);
        }
    }

    // ---- install ----

    public bool NeedsInstall => !Env.IsRunningFrom(Env.MainExe);

    public Program.EngineResult InstallHub()
    {
        using var locks = Program.TakeEverything(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        if (!locks.Held) return Program.EngineResult.Fail(new Problem("UPDATE_IN_PROGRESS"));
        var work = Path.Combine(Env.SelfUpdateRoot, Guid.NewGuid().ToString("D"));
        try
        {
            // A newer hub that works stays; the window of that one opens.
            var installed = ReadHubVersion(Env.MainExe);
            if (!Env.IsRunningFrom(Env.MainExe) && (installed is null
                || Program.Three(installed) <= Program.Three(Version.Parse(Program.UpdaterVersion))
                || !Program.ProbeUpdater(Env.MainExe, installed.ToString(3))))
            {
                ProtectFolder(Env.SelfUpdateRoot);
                ProtectFolder(work);
                var app = Path.Combine(work, AppName);
                CopyFolder(RunningApp, app);
                CheckApp(app, Program.UpdaterVersion);
                PutInPlace(app, Program.UpdaterVersion);
            }
#if HUB_TEST_CHANNEL
            TestKit.CopyFrom(RunningApp);
#endif
            HubLog.Write("install.app", ("from", installed?.ToString(3)), ("to", Program.UpdaterVersion));
            return Program.EngineResult.Done();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Program.ComponentFailure)
        {
            var code = (error as Program.ComponentFailure)?.Code;
            HubLog.Write("install.failed", ("error", code ?? error.GetType().Name));
            return Program.EngineResult.Fail(new Problem(code == Program.ReplaceDenied ? code : "HUB_INSTALL_FAILED") { Reason = code ?? error.Message });
        }
        finally { Program.TryDeleteDirectory(work); }
    }

    // Copies the hub's app. File.Copy would take the quarantine mark along, and
    // the installed app would then be a "downloaded" one for macOS.
    public static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        Native.ClearQuarantine(target);
        foreach (var folder in Directory.EnumerateDirectories(source)) CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
        foreach (var file in Directory.EnumerateFiles(source))
        {
            using var input = File.OpenRead(file);
            using var output = new FileStream(Path.Combine(target, Path.GetFileName(file)), new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = File.GetUnixFileMode(file)
            });
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
            Native.ClearQuarantine(output.Name);
        }
    }

    private static void CheckApp(string app, string version)
    {
        using var seal = Process.Start(new ProcessStartInfo("/usr/bin/codesign")
        {
            ArgumentList = { "--verify", "--strict", app }, RedirectStandardError = true, RedirectStandardOutput = true
        });
        var text = seal?.StandardError.ReadToEndAsync();
        if (seal is null || !seal.WaitForExit(60_000) || seal.ExitCode != 0)
        {
            HubLog.Write("app.seal-broken", ("text", text is { IsCompleted: true } ? text.Result.Trim() : null));
            throw new Program.ComponentFailure("HUB_SEAL_BROKEN");
        }
        if (Native.HasQuarantine(app) || Native.HasQuarantine(ExecutableOf(app))) throw new Program.ComponentFailure("HUB_QUARANTINED");
        if (!Program.ProbeUpdater(ExecutableOf(app), version)) throw new Program.ComponentFailure("UPDATER_PROBE_FAILED");
    }

    // One swap: the installed app is always whole. What was installed before
    // then lies at the place of the new one, for the way back.
    private static void PutInPlace(string app, string version)
    {
        var existed = Directory.Exists(Env.MainApp);
        try
        {
            Directory.CreateDirectory(Env.Applications);
            Program.WaitForRunningHubs(Env.MainExe);
            if (existed) Native.Swap(app, Env.MainApp);
            else Directory.Move(app, Env.MainApp);
        }
        catch (UnauthorizedAccessException) { throw new Program.ComponentFailure(Program.ReplaceDenied); }
        if (Program.ProbeUpdater(Env.MainExe, version)) return;
        try
        {
            if (existed) Native.Swap(app, Env.MainApp);
            else Directory.Move(Env.MainApp, app);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new Program.ComponentFailure("UPDATER_RECOVERY_REQUIRED");
        }
        throw new Program.ComponentFailure("UPDATER_PROBE_FAILED");
    }

    // Only the person installs: the window says so and has the button.
    public void UpdateInstalledCopies() { }
    public void TidyInstallation() { }
    public void EnsureInstalledCopy() { }
    public void RemoveHubTraces() { }

    // To the Trash, as a person would. macOS may refuse that too.
    public (string Text, string Path)? RemoveProgram() =>
        !Directory.Exists(Env.MainApp) || Objc.MoveToTrash(Env.MainApp) ? null : ("host.removed.byHand", Env.MainApp);

    public void DeleteAfterExit(string folder)
    {
        var start = new ProcessStartInfo("/bin/sh");
        foreach (var argument in new[] { "-c", "sleep 3; rm -rf \"$0\"", folder }) start.ArgumentList.Add(argument);
        Env.Spawn(start);
    }

    public Version? ReadHubVersion(string? executable)
    {
        if (executable is null) return null;
        var plist = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(executable))!, "Info.plist");
        if (!File.Exists(executable) || !Program.TryReadText(plist, out var text)) return null;
        var found = Regex.Match(text, @"<key>CFBundleShortVersionString</key>\s*<string>([^<]+)</string>");
        return Program.TryParseStableVersion(found.Groups[1].Value, out var version) ? version : null;
    }

    // ---- self-update ----

    // A process that swaps its own app crashes on the first code it has not
    // used yet, so the worker is a copy of the whole app.
    private static string WorkerApp(string work) => Path.Combine(work, "worker.app");
    public string WorkerPath(string work) => ExecutableOf(WorkerApp(work));
    public void CopyWorker(string work) => CopyFolder(RunningApp, WorkerApp(work));
    public string DownloadPath(string work) => Path.Combine(work, "candidate.zip");

    public string UnpackHub(string download, string work, string version)
    {
        var app = HubToMoveByHand(work);
        Program.DeleteKnownDirectory(app);
        Program.ValidateArchive(download);
        using (var archive = ZipFile.OpenRead(download))
            if (archive.Entries.Any(entry => !entry.FullName.StartsWith(AppName + "/", StringComparison.Ordinal)))
                throw new InvalidDataException("The hub's archive holds something besides the app.");
        ZipFile.ExtractToDirectory(download, work);
        // The signed feed vouches for these bytes, see DownloadComponentFile.
        foreach (var path in Directory.EnumerateFileSystemEntries(app, "*", SearchOption.AllDirectories).Prepend(app)) Native.ClearQuarantine(path);
        CheckApp(app, version);
        return app;
    }

    // It keeps the name people know: after a refusal they drag it themselves.
    public string HubToMoveByHand(string work) => Path.Combine(work, AppName);

    public void ReplaceHub(string candidate, string work, string version) => PutInPlace(candidate, version);

    public void OpenHub(bool afterUpdate)
    {
        try
        {
            var app = Directory.Exists(Env.MainApp) ? Env.MainApp : RunningApp;
            if (afterUpdate) Open("-n", app, "--args", "--setup", "--after-update");
            else Open("-n", app, "--args", "--setup");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException) { }
    }
}
