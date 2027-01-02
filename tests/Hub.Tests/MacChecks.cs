#if HUB_MAC
#nullable enable
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// What only macOS does. Every row of section 1 of docs/macos.md marked "quiet"
// (a wrong result without an error) has a check here. What macOS itself
// permits is not proven by any of them: a test machine guards nothing.
internal static partial class HubTests
{
    private static readonly (string Name, Action Body)[] MacTests =
    [
        ("Mac: places of extension folders", MacPlaces),
        ("Mac: every browser on its own", MacBrowsers),
        ("Mac: locks between processes", MacLocks),
        ("Mac: folder swap and a crash in the middle", MacSwap),
        ("Mac: install into ~/Applications", MacInstall),
        ("Mac: a new hub, a broken one and a refusal", MacReplaceHub),
        ("Mac: the hub feed", MacHubFeed),
        ("Mac: copies, versions and detached processes", MacFilesAndProcesses),
        ("Mac: names in archives", MacArchives),
        ("Mac: no player, no roots, no leftovers", MacAbsent)
    ];

    private static (int ExitCode, string Text) Tool(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private static void Must(string file, params string[] arguments)
    {
        var (code, text) = Tool(file, arguments);
        Check(code == 0, $"{file} {string.Join(' ', arguments)}: {code} {text}");
    }

    // An app macOS can seal: a real program, a version and an ad-hoc signature.
    private static string SealedApp(string app, string version)
    {
        Directory.CreateDirectory(Path.Combine(app, "Contents", "MacOS"));
        File.Copy("/usr/bin/true", MacPlatform.ExecutableOf(app), overwrite: true);
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>CFBundleExecutable</key><string>ExtensionHub</string>
              <key>CFBundleIdentifier</key><string>extension-hub.tests</string>
              <key>CFBundlePackageType</key><string>APPL</string>
              <key>CFBundleShortVersionString</key>
              <string>{version}</string>
            </dict></plist>
            """);
        Must("/usr/bin/codesign", "--force", "--sign", "-", app);
        return app;
    }

    private static void Quarantine(string path) => Must("/usr/bin/xattr", "-w", "com.apple.quarantine", "0081;00000000;Chrome;", path);

    private static string? VersionOf(string app) => Platform.Current.ReadHubVersion(MacPlatform.ExecutableOf(app))?.ToString(3);

    private static void MacPlaces()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        var env = world.Env;
        (string Code, string? Detail) Judge(string path, FolderUse use = FolderUse.Connect)
        {
            var problem = FolderRules.Check(env, binder, path, use, Program.OtherProductFolders(binder));
            return (problem?.Code ?? "", problem?.Detail);
        }
        void Is(string code, string? detail, string path, string what, FolderUse use = FolderUse.Connect) => Same((code, detail), Judge(path, use), what);
        string Extension(string folder)
        {
            TestWorld.WriteExtension(folder, TestWorld.BinderManifestKey, "0.2.0");
            return folder;
        }

        var home = env.UserProfile;
        Is("", null, Extension(Path.Combine(world.Root, "good")), "an ordinary folder");
        Is("", null, Extension(Path.Combine(home, "x")), "a short path in the home folder");
        Is("", null, Extension(Path.Combine(home, "Папка с пробелами", "Расширение")), "Cyrillic and spaces");
        Is("", null, Path.Combine(env.ExtensionsRoot, "Binder"), "the default folder, not there yet", FolderUse.Fresh);
        Is("FOLDER_PATH_INVALID", "not_full", "relative/folder", "a relative path");
        Is("FOLDER_PATH_INVALID", "not_full", "", "an empty path");
        Is("FOLDER_PROTECTED", "drive_root", "/", "the root of the disk");
        Is("FOLDER_PROTECTED", "drive_root", "/Users", "a folder of the root");
        Is("FOLDER_PROTECTED", "drive_root", "/Volumes/Disk", "a whole volume", FolderUse.Fresh);
        Is("FOLDER_PROTECTED", "profile", home, "the home folder");
        Is("FOLDER_PROTECTED", "profile", world.Root, "a folder around the home folder");
        Directory.CreateDirectory(env.ExtensionsRoot);
        Is("FOLDER_PROTECTED", "extensions_root", env.ExtensionsRoot, "the common folder of the extensions");
        Is("FOLDER_MISSING", null, Path.Combine(world.Root, "missing"), "a missing folder");
        Is("FOLDER_CONSENT", "desktop", env.Desktop, "the desktop");
        Is("FOLDER_CONSENT", "desktop", Extension(Path.Combine(env.Desktop, "Binder")), "inside the desktop");
        Is("FOLDER_CONSENT", "documents", Extension(Path.Combine(env.Documents, "a", "Binder")), "deep inside Documents");
        Is("FOLDER_CONSENT", "downloads", Path.Combine(env.Downloads!, "Binder"), "inside Downloads, not there yet", FolderUse.Fresh);
        Is("FOLDER_CONSENT", "downloads", Path.Combine(home, "DOWNLOADS", "Binder"), "the same folder in another case", FolderUse.Fresh);
        Is("FOLDER_ONEDRIVE", "icloud", Extension(Path.Combine(world.CloudFolder, "Binder")), "a cloud folder");
        Is("FOLDER_ONEDRIVE", "icloud", Path.Combine(home, "Library", "Mobile Documents", "com~apple~CloudDocs", "Binder"), "iCloud Drive", FolderUse.Fresh);
        Is("FOLDER_PROTECTED", "hub", Extension(Path.Combine(env.HubRoot, "ext")), "inside the hub's folder");
        Is("FOLDER_PROTECTED", "hub", Path.Combine(env.OtherChannelRoots[0], "ext"), "inside the folder of the other channel", FolderUse.Fresh);
        Is("FOLDER_PROTECTED", "system", Path.Combine(home, "Library", "Binder"), "inside ~/Library", FolderUse.Fresh);
        Is("FOLDER_PROTECTED", "system", Path.Combine(env.Applications, "Binder"), "inside ~/Applications", FolderUse.Fresh);
        Is("FOLDER_PROTECTED", "system", "/Applications/Binder", "inside /Applications", FolderUse.Fresh);
        Is("FOLDER_PROTECTED", "system", "/etc/binder", "inside /etc, which is a link", FolderUse.Fresh);
        Is("FOLDER_PROTECTED", "app", Extension(Path.Combine(world.Root, "Some.app", "Contents", "ext")), "inside an app");
        File.WriteAllText(Path.Combine(world.Root, "file.txt"), "x");
        Is("FOLDER_PATH_INVALID", "is_file", Path.Combine(world.Root, "file.txt"), "a file");
        Directory.CreateDirectory(Path.Combine(world.Root, "checkout", ".git"));
        Is("FOLDER_GIT", null, Extension(Path.Combine(world.Root, "checkout", "dist")), "inside a Git checkout");

        // /var and /tmp are links on every Mac: a path through them is taken
        // and stored without the link.
        Check(world.Root.StartsWith("/private/", StringComparison.Ordinal), "the test folder lies behind a link: " + world.Root);
        var throughLink = world.Root["/private".Length..] + "/good";
        Is("", null, throughLink, "a path through /var");
        Check(Program.ConnectFolder(binder, throughLink).Ok, "connecting a path through /var");
        Same(Path.Combine(world.Root, "good"), Program.LoadConfig(binder)!.ExtensionPath, "the stored path has no link in it");
        // The stored folder replaced with a link later: an update must not follow it.
        Directory.Move(Path.Combine(world.Root, "good"), Path.Combine(world.Root, "moved"));
        Directory.CreateSymbolicLink(Path.Combine(world.Root, "good"), Path.Combine(world.Root, "moved"));
        Is("FOLDER_REPARSE", null, Path.Combine(world.Root, "good"), "the connected folder became a link", FolderUse.Replace);
        Is("FOLDER_REPARSE", null, Path.Combine(world.Root, "good"), "and recovery does not follow it either", FolderUse.Recover);
        File.Delete(Path.Combine(world.Root, "good"));
        Directory.Move(Path.Combine(world.Root, "moved"), Path.Combine(world.Root, "good"));
        var withLink = Extension(Path.Combine(world.Root, "withlink"));
        File.CreateSymbolicLink(Path.Combine(withLink, "linked.js"), "/etc/hosts");
        Is("FOLDER_REPARSE", "inside", withLink, "a link inside the folder");

        // Two products never share a folder, whatever the spelling.
        Same("FOLDER_OTHER_PRODUCT", FolderRules.Check(env, Products.MovieList, Path.Combine(world.Root, "GOOD"), FolderUse.Connect,
            Program.OtherProductFolders(Products.MovieList))?.Code, "the folder of another product in another case");

        // A disk image is an external disk: without it the extension is gone.
        var image = Path.Combine(world.Root, "disk.dmg");
        var volume = "/Volumes/hub-tests-" + Guid.NewGuid().ToString("N")[..8];
        Must("/usr/bin/hdiutil", "create", "-size", "8m", "-fs", "APFS", "-volname", Path.GetFileName(volume), "-quiet", image);
        Must("/usr/bin/hdiutil", "attach", "-nobrowse", "-quiet", image);
        try { Is("FOLDER_REMOVABLE", null, Extension(volume + "/Binder"), "an external disk"); }
        finally { Tool("/usr/bin/hdiutil", "detach", "-force", "-quiet", volume); }
    }

    private static void MacBrowsers()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        var main = world.Env.MainExe;
        string States() => string.Join(' ', Platform.Current.ReadRegistration(binder, main).Select(link => link.State));
        var chrome = world.ManifestIn("Google/Chrome", binder);
        var edge = world.ManifestIn("Microsoft Edge", binder);
        var edgeApp = Path.Combine(world.Root, "Applications", "Microsoft Edge.app");

        Same("missing missing", States(), "nothing is registered yet");
        Connect(world, binder, "0.2.0");
        Same("registered registered", States(), "both browsers");
        Check(Program.IsRegisteredEverywhere(binder, main), "registered everywhere");
        using (var manifest = JsonDocument.Parse(File.ReadAllText(chrome)))
            Same(main, manifest.RootElement.GetProperty("path").GetString(), "the manifest names the program, not the app");

        // A right manifest is not written again: a new build of the hub may not
        // have the permission the old one had.
        File.SetLastWriteTimeUtc(chrome, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Platform.Current.Register(binder, main);
        Same(2020, File.GetLastWriteTimeUtc(chrome).Year, "the manifest was left alone");
        // Of another hub, or damaged: written anew.
        File.WriteAllText(chrome, File.ReadAllText(chrome).Replace(main, "/old/hub"));
        Same("missing registered", States(), "a manifest of another hub");
        Platform.Current.Register(binder, main);
        Same("registered registered", States(), "is replaced");

        // A Mac without Edge is connected all the same.
        Directory.Move(edgeApp, edgeApp + "-away");
        File.Delete(edge);
        Same("registered absent", States(), "no Edge");
        Check(Program.IsRegisteredEverywhere(binder, main), "every browser that is installed");
        Platform.Current.Register(binder, main);
        Check(!File.Exists(edge), "nothing is written for a browser that is not there");
        Directory.Move(edgeApp + "-away", edgeApp);
        Same("registered missing", States(), "Edge was installed later");
        Check(!Program.IsRegisteredEverywhere(binder, main), "and has to be connected");
        Same(Program.InstallOutcome.Ready, Program.EnsureInstalled(), "opening the window");
        Same("registered registered", States(), "registers it");

        // macOS refuses one browser: the other one is registered, the state says which.
        var edgeData = Path.Combine(world.Env.BrowserData, "Microsoft Edge");
        File.Delete(edge);
        Directory.Delete(Path.GetDirectoryName(edge)!);
        File.SetUnixFileMode(edgeData, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.Delete(chrome);
        Same("registered refused", string.Join(' ', Platform.Current.Register(binder, main).Select(link => link.State)), "one refusal");
        Check(Program.ConnectFolder(binder, world.Folder(binder)).Ok, "a refusal does not stop connecting");
        var shown = Window("status").GetProperty("products").EnumerateArray().First(item => Text(item, "id") == "binder");
        Same(false, Flag(shown, "registered"), "the window tells it");
        Same("refused", Text(shown.GetProperty("browsers")[1], "state"), "and names the browser");
        File.SetUnixFileMode(edgeData, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Platform.Current.Register(binder, main);
        Same("registered registered", States(), "allowed later");

        // A manifest that may not be read: unknown until a call arrived.
        File.SetUnixFileMode(edge, UnixFileMode.None);
        Same("registered unknown", States(), "unreadable");
        File.WriteAllText(Path.Combine(world.Env.HubStateDir, "browsers", "edge-binder.called"), "");
        Same("registered registered", States(), "a call is the proof");
        File.SetUnixFileMode(edge, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Delete(edge);
        Same("registered missing", States(), "no call proves a manifest that is surely not there");

        // A browser that was never opened has no data folder.
        Directory.Delete(edgeData, recursive: true);
        File.SetUnixFileMode(world.Env.BrowserData, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Platform.Current.Register(binder, main);
        Same("registered never_opened", States(), "never opened");
        File.SetUnixFileMode(world.Env.BrowserData, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Platform.Current.Unregister(binder);
        Check(!File.Exists(chrome), "unregistered");
        Check(!Directory.EnumerateFiles(Path.Combine(world.Env.HubStateDir, "browsers")).Any(), "no notes are left");
    }

    private static void MacLocks()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        // Taken twice by one thread, as EnsureInstalled and what it calls do.
        using (var first = Program.TryProduct(binder))
        {
            using (var again = Program.TryProduct(binder)) Check(first.Held && again.Held, "the holder takes it again");
            using (new OtherProcessLock(() => Program.TryProduct(Products.MovieList))) Check(true, "another lock is free");
            var elsewhere = true;
            var thread = new Thread(() => { using var held = Program.TryProduct(binder); elsewhere = held.Held; });
            thread.Start();
            thread.Join();
            Check(!elsewhere, "the inner release did not let it go");
        }
        var file = Directory.GetFiles(Path.Combine(world.Env.HubRoot, "locks")).First(path => path.Contains("binder", StringComparison.Ordinal));
        Check(!file.Contains('\\') && Path.GetFileName(file).Contains(Platform.Current.UserId), "the lock file: " + file);

        // Held by another process, then that process is killed.
        var start = new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--hold", file }, RedirectStandardOutput = true };
        using var other = Process.Start(start)!;
        Same("held", other.StandardOutput.ReadLine(), "the other process has it");
        using (var busy = Program.TryProduct(binder)) Check(!busy.Held, "held by another process");
        other.Kill();
        other.WaitForExit();
        using (var free = Program.TakeProduct(binder, TimeSpan.FromSeconds(5))) Check(free.Held, "a dead process holds nothing");
        Check(File.Exists(file), "a lock file is never deleted");
    }

    private static void MacSwap()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        var (next, live, old) = (Path.Combine(world.Root, "next"), Path.Combine(world.Root, "live"), Path.Combine(world.Root, "old", "copy"));
        TestWorld.WriteExtension(next, TestWorld.BinderManifestKey, "0.2.1");
        TestWorld.WriteExtension(live, TestWorld.BinderManifestKey, "0.2.0");
        Platform.Current.ReplaceFolder(next, live, old);
        Same("0.2.1", Program.ReadCurrentManifestVersion(live)?.ToString(), "the new folder");
        Same("0.2.0", Program.ReadCurrentManifestVersion(old)?.ToString(), "the previous one");
        Check(!Directory.Exists(next), "nothing is left at the old place of the new one");
        TestWorld.WriteExtension(next, TestWorld.BinderManifestKey, "0.2.2");
        try { Platform.Current.ReplaceFolder(next, live, old); throw new Exception("Hub test failed: a copy was overwritten"); }
        catch (IOException) { checks++; }
        Same("0.2.1", Program.ReadCurrentManifestVersion(live)?.ToString(), "a refused swap changes nothing");

        // The executor dies between the swap and the move of the previous version.
        Connect(world, binder, "0.2.0");
        string Crash(string liveVersion, string stagedVersion)
        {
            var id = Guid.NewGuid().ToString("D");
            TestWorld.WriteExtension(world.Folder(binder), TestWorld.BinderManifestKey, liveVersion);
            TestWorld.WriteExtension(Path.Combine(Program.GetStagingPath(binder, world.Folder(binder), id), "extension"), TestWorld.BinderManifestKey, stagedVersion);
            Program.WriteJournal(Program.JournalPath(binder), new Program.OperationState
            {
                OperationId = id, Status = "replacing", Version = "0.2.1", PreviousVersion = "0.2.0", InstallPath = world.Folder(binder), ProductId = binder.Id,
                StartedAt = world.Env.Now().AddHours(-1), LastProgressAt = world.Env.Now().AddHours(-1),
                RecoveryPath = Program.GetRecoveryPath(binder, world.Folder(binder), id)
            });
            Program.MaintainProduct(binder, Program.LoadConfig(binder)!);
            return id;
        }
        var operation = Crash(liveVersion: "0.2.1", stagedVersion: "0.2.0");
        Same("awaiting_confirmation", Journal(binder).Status, "after the swap: the new version waits for the browser");
        Same("0.2.0", Program.ReadCurrentManifestVersion(Program.GetRecoveryPath(binder, world.Folder(binder), operation))?.ToString(), "the previous version was saved from staging");
        Check(Program.RollbackCore(binder).Ok, "and can be put back");
        Same("0.2.0", InstalledVersion(world, binder), "rolled back");
        Crash(liveVersion: "0.2.0", stagedVersion: "0.2.1");
        Same("failed", Journal(binder).Status, "before the swap: the update is closed");
        Same("0.2.0", InstalledVersion(world, binder), "the folder is as it was");
    }

    private static void MacInstall()
    {
        // The app was downloaded and runs from Downloads.
        using var world = new TestWorld(downloaded: true);
        var env = world.Env;
        var download = Path.Combine(env.Downloads!, MacPlatform.AppName);
        SealedApp(download, Program.UpdaterVersion);
        Quarantine(download);
        Quarantine(MacPlatform.ExecutableOf(download));
        Check(Platform.Current.NeedsInstall, "a downloaded app has to be installed");
        TestWorld.WriteExtension(world.Folder(Products.Binder), TestWorld.BinderManifestKey, "0.2.0");
        Same("HUB_NOT_INSTALLED", Program.ConnectFolder(Products.Binder, world.Folder(Products.Binder)).Code, "no manifest may name a downloaded app");
        Same(Program.InstallOutcome.Ready, Program.EnsureInstalled(), "its window opens");
        Check(!Directory.Exists(env.MainApp), "and installs nothing by itself");

        var closed = false;
        var window = new Program.WindowActions(false, () => closed = true, _ => true);
        var answer = JsonSerializer.SerializeToElement(window.Run("installHub", default));
        Same(true, Flag(answer, "success"), "the button: " + answer);
        Same(Program.UpdaterVersion, VersionOf(env.MainApp), "the app is in ~/Applications");
        Check(Native.HasQuarantine(download) && !Native.HasQuarantine(env.MainApp) && !Native.HasQuarantine(env.MainExe), "the installed app is not a downloaded one");
        Must("/usr/bin/codesign", "--verify", "--strict", env.MainApp);
        Check((File.GetUnixFileMode(env.MainExe) & UnixFileMode.UserExecute) != 0, "the program can be started");
        Check(closed && world.Spawned[^1].SequenceEqual(["/usr/bin/open", "-n", env.MainApp, "--args", "--setup", "--after-update"]), "the installed hub opens and this window closes");
        Check(!Directory.EnumerateDirectories(env.SelfUpdateRoot).Any(), "the work folder is removed");

        // A newer hub that works is not replaced with an older one; a broken one is.
        SealedApp(env.MainApp, "9.0.0");
        Check(Platform.Current.InstallHub().Ok, "an older download next to a newer hub");
        Same("9.0.0", VersionOf(env.MainApp), "the newer hub stays");
        // The download itself was damaged on its way.
        SealedApp(env.MainApp, "1.0.0");
        File.AppendAllText(Path.Combine(download, "Contents", "Info.plist"), "<!-- changed -->");
        var broken = Platform.Current.InstallHub();
        Same("HUB_INSTALL_FAILED", broken.Code, "a download with a broken seal");
        Same("HUB_SEAL_BROKEN", broken.Problem!.Reason, "the reason");
        Same("1.0.0", VersionOf(env.MainApp), "what was installed stays");

        // macOS does not let the hub into ~/Applications.
        SealedApp(download, Program.UpdaterVersion);
        File.SetUnixFileMode(env.Applications, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var denied = Platform.Current.InstallHub();
        File.SetUnixFileMode(env.Applications, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Same("HUB_REPLACE_DENIED", denied.Code, "a refusal has its own code");
        Same("1.0.0", VersionOf(env.MainApp), "the installed app is whole");
    }

    private static void MacReplaceHub()
    {
        using var world = new TestWorld();
        var env = world.Env;
        var work = Directory.CreateDirectory(Path.Combine(world.Root, "work")).FullName;
        SealedApp(env.MainApp, Program.UpdaterVersion);
        string Download(string version, Action<string>? change = null)
        {
            var source = Directory.CreateDirectory(Path.Combine(world.Root, Guid.NewGuid().ToString("N"))).FullName;
            var app = SealedApp(Path.Combine(source, MacPlatform.AppName), version);
            change?.Invoke(app);
            var zip = Path.Combine(source, "hub.zip");
            Must("/usr/bin/ditto", "-c", "-k", "--norsrc", "--keepParent", app, zip);
            return zip;
        }
        string Code(Action action)
        {
            try { action(); return ""; }
            catch (Program.ComponentFailure failure) { return failure.Code; }
            catch (InvalidDataException) { return "INVALID"; }
        }

        var candidate = Platform.Current.UnpackHub(Download("9.0.0"), work, "9.0.0");
        Check(!Native.HasQuarantine(candidate), "what the hub downloads carries no mark");
        Program.ReplaceHubCopies(candidate, work, "9.0.0");
        Same("9.0.0", VersionOf(env.MainApp), "the new hub");
        Same(Program.UpdaterVersion, VersionOf(candidate), "the previous one lies where the new one was");
        Same("9.0.0", Program.InstalledHubVersion(), "the version is read from Info.plist");
        Same("9.0.5", VersionOf(Platform.Current.UnpackHub(Download("9.0.5"), work, "9.0.5")), "another download takes the place of the first");

        // The archive was changed after it was sealed, or answers another version.
        Same("HUB_SEAL_BROKEN", Code(() => Platform.Current.UnpackHub(Download("9.1.0", app => File.AppendAllText(Path.Combine(app, "Contents", "Info.plist"), " ")), work, "9.1.0")), "a broken seal");
        var foreign = Path.Combine(world.Root, "foreign.zip");
        File.WriteAllBytes(foreign, TestWorld.Zip((MacPlatform.AppName + "/Contents/Info.plist", "x"), ("other.txt", "x")));
        Same("INVALID", Code(() => Platform.Current.UnpackHub(foreign, work, "9.1.0")), "something besides the app");

        // The new hub does not start from its place: the previous one comes back.
        candidate = Platform.Current.UnpackHub(Download("9.1.0"), work, "9.1.0");
        world.ProbeAnswer = false;
        Same("UPDATER_PROBE_FAILED", Code(() => Program.ReplaceHubCopies(candidate, work, "9.1.0")), "a hub that does not answer");
        world.ProbeAnswer = true;
        Same("9.0.0", VersionOf(env.MainApp), "the previous hub is back");

        // macOS refuses: nothing changed, and the verified app waits for the person.
        File.SetUnixFileMode(env.Applications, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Same("HUB_REPLACE_DENIED", Code(() => Program.ReplaceHubCopies(candidate, work, "9.1.0")), "refused");
        File.SetUnixFileMode(env.Applications, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Same("9.0.0", VersionOf(env.MainApp), "the installed hub works on");
        Same("9.1.0", VersionOf(Platform.Current.HubToMoveByHand(work)), "the new one can be moved by hand");

        // Only the person may ask for that version again; a newer one is another matter.
        var id = Guid.NewGuid().ToString("D");
        Program.WriteJournal(Program.SelfUpdateJournalPath, new Program.SelfUpdateState
        {
            OperationId = id, Version = "9.1.0", Status = "failed", ErrorCode = "HUB_REPLACE_DENIED", StartedAt = world.Env.Now(), UpdatedAt = world.Env.Now()
        });
        world.PublishHub("9.1.0", new string('a', 64), 1000);
        var spawned = world.Spawned.Count;
        Same("HUB_REPLACE_DENIED", Program.StartSelfUpdateFromFeed(null, force: true).Code, "an extension asks again");
        Same(spawned, world.Spawned.Count, "no worker was started");
        Same(true, Flag(Window("showRefusedHub"), "success"), "showing it");
        Check(world.Spawned[^1] is ["/usr/bin/open", "-R", var shown] && shown == Path.Combine(env.SelfUpdateRoot, id, MacPlatform.AppName), "in Finder");
        Check(Program.StartSelfUpdateFromFeed(null, force: true, byUser: true).Ok, "the button tries again");
        world.Spawned.Clear();
        Program.WriteJournal(Program.SelfUpdateJournalPath, new Program.SelfUpdateState
        {
            OperationId = id, Version = "9.1.0", Status = "failed", ErrorCode = "HUB_REPLACE_DENIED", StartedAt = world.Env.Now(), UpdatedAt = world.Env.Now()
        });
        world.PublishHub("9.2.0", new string('a', 64), 1000);
        Check(Program.StartSelfUpdateFromFeed(null, force: true).Ok, "a newer version is tried by itself");
    }

    private static void MacHubFeed()
    {
        using var world = new TestWorld();
        var arm = Platform.Current.HubAssetName.Contains("arm64", StringComparison.Ordinal);
        Same("hub-mac.json", Platform.Current.HubFeedName, "its own feed: hub.json is read by hubs on Windows");
        object Asset(string arch, char hash) => new
        {
            arch, assetName = $"ExtensionHub-mac-{arch}.zip", assetUrl = $"{Program.HubReleasePrefix}v9.0.0/ExtensionHub-mac-{arch}.zip", sha256 = new string(hash, 64), size = 1000
        };
        string Feed(string platform, params object[] assets) => JsonSerializer.Serialize(new
        {
            schemaVersion = 1, hubId = Program.HubId, keyId = "hub-1", platform, version = "9.0.0", publishedAt = "2026-12-13T10:00:00Z", assets, releases = Array.Empty<object>()
        });
        Program.HubFeedDocument Parse(string text) => Program.ParseHubFeed(text, TestWorld.Sign(world.HubRsa, text));
        void Refuses(string text, string what)
        {
            try { Parse(text); }
            catch (InvalidDataException) { checks++; return; }
            throw new Exception("Hub test failed: " + what);
        }

        var both = Parse(Feed("macos", Asset("x64", 'b'), Asset("arm64", 'a')));
        Same(new string(arm ? 'a' : 'b', 64), both.Sha256, "the file for this processor");
        Refuses(Feed("windows", Asset("x64", 'b'), Asset("arm64", 'a')), "a feed for another system");
        Refuses(Feed("macos", Asset(arm ? "x64" : "arm64", 'a')), "no file for this processor");
        Refuses(Feed("macos"), "no files at all");
        Refuses(JsonSerializer.Serialize(new
        {
            schemaVersion = 1, hubId = Program.HubId, keyId = "hub-1", version = "9.0.0", assetName = "ExtensionHubSetup.exe",
            assetUrl = Program.HubReleasePrefix + "v9.0.0/ExtensionHubSetup.exe", sha256 = new string('a', 64), size = 1000, publishedAt = "2026-12-13T10:00:00Z", releases = Array.Empty<object>()
        }), "the signed feed of the Windows hub");

        // MovieList's repository gets a new name; a signed feed may use either.
        var movieList = Products.MovieList;
        Connect(world, movieList, "1.6.1");
        foreach (var repository in new[] { "MovieListExtension", "Screening" })
        {
            world.Publish(movieList, "1.6.2", world.ReleaseZip(movieList, "1.6.2"),
                change: feed => feed["assetUrl"] = $"https://github.com/F1x-hub/{repository}/releases/download/v1.6.2/MovieList-extension-1.6.2.zip");
            Same("1.6.2", Text(TestWorld.V2(movieList, "check", ("force", true)), "latestVersion"), repository);
        }
        world.Publish(movieList, "1.6.2", world.ReleaseZip(movieList, "1.6.2"),
            change: feed => feed["assetUrl"] = "https://github.com/F1x-hub/Other/releases/download/v1.6.2/MovieList-extension-1.6.2.zip");
        Same("FEED_INVALID", Text(TestWorld.V2(movieList, "check", ("force", true)), "feedError"), "a third repository");
    }

    private static void MacFilesAndProcesses()
    {
        using var world = new TestWorld();
        var source = Directory.CreateDirectory(Path.Combine(world.Root, "source", "inner")).Parent!.FullName;
        var program = Path.Combine(source, "inner", "program");
        File.Copy("/usr/bin/true", program);
        Quarantine(program);
        Quarantine(source);
        var target = Path.Combine(world.Root, "target");
        MacPlatform.CopyFolder(source, target);
        var copy = Path.Combine(target, "inner", "program");
        Check(Native.HasQuarantine(program) && !Native.HasQuarantine(copy) && !Native.HasQuarantine(target), "a byte copy leaves the mark behind");
        Native.ClearQuarantine(program);
        Check(!Native.HasQuarantine(program), "the mark of the hub's own copies can be taken off");
        Same(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(program))), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(copy))), "the same bytes");
        Same(File.GetUnixFileMode(program), File.GetUnixFileMode(copy), "the same mode");

        Check(Platform.Current.ReadHubVersion("/usr/bin/true") is null, "a program without an app has no version");
        Check(Platform.Current.ReadHubVersion(Path.Combine(world.Root, "none")) is null, "nor has a missing one");

        var guarded = Path.Combine(world.Root, "guarded");
        Platform.Current.ProtectFolder(guarded);
        Same(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(guarded), "a work folder only this user can enter");

        // The child has a session of its own and none of the parent's streams.
        var report = Path.Combine(world.Root, "report");
        var child = Platform.Current.Spawn(new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", $"ps -o pgid= -p $$ > '{report}.tmp'; lsof -a -p $$ -d 0,1,2 -Fn >> '{report}.tmp'; echo \"$0 $1\" >> '{report}.tmp'; mv '{report}.tmp' '{report}'; sleep 1", "a b", "в" }
        })!;
        Check(child.StartedAt is not null, "its start time is known");
        for (var attempt = 0; attempt < 200 && !File.Exists(report); attempt++) Thread.Sleep(50);
        var text = File.ReadAllText(report);
        Same(child.Pid.ToString(), text.Split('\n')[0].Trim(), "it leads its own group: " + text);
        Check(text.Split('\n').Count(line => line == "n/dev/null") == 3, "its streams go nowhere: " + text);
        Check(text.Contains("a b в"), "arguments arrive as they are: " + text);
        Thread.Sleep(1500);
        var gone = false;
        try { using var process = Process.GetProcessById(child.Pid); gone = process.HasExited; }
        catch (ArgumentException) { gone = true; }
        Check(gone, "a finished child is not taken for a running one");
    }

    private static void MacArchives()
    {
        using var world = new TestWorld();
        var file = Path.Combine(world.Root, "archive.zip");
        bool Accepts(params (string, string)[] entries)
        {
            File.WriteAllBytes(file, TestWorld.Zip(entries));
            try { Program.ValidateArchive(file); return true; }
            catch (InvalidDataException) { return false; }
        }
        Check(!Accepts(("й.js".Normalize(NormalizationForm.FormC), "x"), ("й.js".Normalize(NormalizationForm.FormD), "y")), "one name in two Unicode forms");
        Check(!Accepts((new string('ж', 130) + ".js", "x")), "a name over 255 bytes");
        Check(Accepts((new string('ж', 120) + ".js", "x")), "a name under 255 bytes");
    }

    private static void MacAbsent()
    {
        using var world = new TestWorld();
        var machine = new HubEnvironment();
        Same(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), machine.Downloads, "the Downloads folder is known");
        foreach (var path in new[] { machine.LocalAppData, machine.UserProfile, machine.Desktop, machine.Documents, machine.HubRoot, machine.MainExe, machine.ExtensionsRoot, machine.BrowserData })
            Check(Path.IsPathFullyQualified(path) && path.Length > 1, "no empty root: " + path);
        Check(machine.LegacyExe is null && !Program.NeedsMigration(), "no hub 1.x ever ran here");

        Check(!Products.MovieList.HasComponents, "no media player");
        Same("unsupported", Platform.Current.ReadPlayer().Status, "its state");
        Connect(world, Products.MovieList, "1.6.1");
        Same(true, Flag(TestWorld.V1("status"), "success"), "v1 status");
        Check(!TestWorld.V2(Products.MovieList, "hello").TryGetProperty("components", out _), "v2 tells nothing about it");
        Refused(TestWorld.V2(Products.MovieList, "component_apply", ("componentId", "mediaPlayerSuite"), ("operationId", Guid.NewGuid().ToString("D"))),
            "COMPONENT_NOT_AVAILABLE", "it cannot be installed");

        Check(Encoding.UTF8.GetByteCount(Platform.Current.WindowPipe) <= 103, "the socket path fits: " + Platform.Current.WindowPipe);
        using var cancel = new CancellationTokenSource();
        var received = "";
        SingleInstance.Listen(command => received = command, cancel.Token);
        var sent = false;
        for (var attempt = 0; attempt < 20 && !sent; attempt++) sent = SingleInstance.Send("show");
        Check(sent, "a second start reaches the window");
        for (var attempt = 0; attempt < 100 && received.Length == 0; attempt++) Thread.Sleep(20);
        Same("show", received, "with its command");
        cancel.Cancel();

        Check(Platform.Current.OpenExtensionsPage("chrome"), "the extensions page");
        Check(world.Spawned[^1] is ["/usr/bin/open", "-a", _, "chrome://extensions/"], "through Chrome itself");
    }
}
#endif
