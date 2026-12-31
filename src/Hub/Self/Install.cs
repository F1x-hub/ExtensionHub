using System.Text.Json;

// Installing the hub, registering a product with the browsers, moving a hub
// 1.x installation to the new place and removing the hub's registrations.
internal static partial class Program
{
    private static readonly string[] BrowserKeys = [@"Software\Google\Chrome", @"Software\Microsoft\Edge"];
    private const string ShortcutName = "Extension Hub" + Channel.DisplaySuffix + ".lnk";
    private const string OldShortcutName = "MovieList Hub" + Channel.DisplaySuffix + ".lnk";

    internal static string HostManifestPath(Product product) => Path.Combine(Env.HostsDir, product.HostName + ".json");
    private static string HostKey(string browser, Product product) => $@"{browser}\NativeMessagingHosts\{product.HostName}";
    private static string MigrationMarker => Path.Combine(Env.HubStateDir, "migration-attempt");

    internal enum InstallOutcome { Ready, Relaunch, Busy }

    private static Version Three(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));

    // The executable a browser starts for this product, or null when the
    // product is not registered there.
    internal static string? RegisteredExecutable(Product product, string browser)
    {
        try
        {
            using var key = Env.OpenUserKey(HostKey(browser, product));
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

    internal static bool IsRegisteredAt(Product product, string executable) =>
        BrowserKeys.Any(browser => SamePath(RegisteredExecutable(product, browser), executable));

    internal static bool IsRegisteredEverywhere(Product product, string executable) =>
        BrowserKeys.All(browser => SamePath(RegisteredExecutable(product, browser), executable));

    // Writes the host manifest and points Chrome and Edge at it. The origin
    // comes from the product table and from nowhere else. The caller holds the
    // gate and the product mutex.
    internal static void RegisterHost(Product product)
    {
        var executable = File.Exists(Env.MainExe) ? Env.MainExe : StableExecutable();
        if (string.IsNullOrWhiteSpace(executable)) throw new InvalidOperationException("The hub executable path is unavailable.");
        Directory.CreateDirectory(Env.HostsDir);
        var manifest = HostManifestPath(product);
        WriteJsonAtomic(manifest, new
        {
            name = product.HostName,
            description = "Extension Hub",
            path = executable,
            type = "stdio",
            allowed_origins = new[] { product.Origin }
        });
        foreach (var browser in BrowserKeys)
        {
            using var key = Env.CreateUserKey(HostKey(browser, product));
            key.SetValue(null, manifest);
        }
        HubLog.Write("host.registered", ("product", product.Id));
    }

    // True when a hub 2 runs from the place of hubs 1.x and a browser still
    // starts it from there: the installation has not been moved yet. One
    // attempt in two minutes, so a move that keeps failing does not start a
    // process on every call from the browser.
    internal static bool NeedsMigration()
    {
        if (!Env.IsRunningFrom(Env.LegacyExe) || !IsRegisteredAt(Products.MovieList, Env.LegacyExe)) return false;
        try
        {
            return !File.Exists(MigrationMarker) || Env.Now().UtcDateTime - File.GetLastWriteTimeUtc(MigrationMarker) > TimeSpan.FromMinutes(2);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    // --migrate, started by the native host. Unfinished work is repeated at
    // the next call.
    internal static int Migrate()
    {
        try
        {
            Directory.CreateDirectory(Env.HubStateDir);
            File.WriteAllText(MigrationMarker, "");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        using var locks = TakeEverything(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        if (!locks.Held) return 1;
        try
        {
            MigrateCore(registerConnected: false);
            HubLog.Write("migrate.done");
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            HubLog.Write("migrate.failed", ("error", (error as ComponentFailure)?.Code ?? error.GetType().Name));
            return 1;
        }
    }

    // The caller holds the gate and every product mutex. The state of the
    // products is not touched.
    internal static void MigrateCore(bool registerConnected)
    {
        InstallCopies();
        if (File.Exists(Env.MainExe))
        {
            foreach (var product in Products.All)
            {
                if (LoadConfig(product) is null) continue;
                // A registration a hub 1.x made is moved to the main copy. Opening
                // the hub by hand also restores a registration that is missing.
                var moved = IsRegisteredAt(product, Env.LegacyExe);
                if (moved || registerConnected && !IsRegisteredEverywhere(product, Env.MainExe)) RegisterHost(product);
            }
            RemoveLegacyLeftovers();
        }
        UpdateShortcuts();
    }

    // Hubs 1.x kept the WebView2 data of their window and the previous copy of
    // themselves next to MovieListUpdater.exe; hub 2 uses neither. Everything
    // else there stays: install.json and state\ are MovieList's, and the copy
    // of the hub answers registrations a hub 1.x made. A 1.x window that is
    // still open holds its folder; the next start tries again.
    private static void RemoveLegacyLeftovers()
    {
        TryDeleteFile(Path.Combine(Env.LegacyRoot, "setup-previous.exe"));
        var webview = new DirectoryInfo(Path.Combine(Env.LegacyRoot, "webview"));
        try
        {
            if (!webview.Exists || (webview.Attributes & FileAttributes.ReparsePoint) != 0) return;
            webview.Delete(recursive: true);
            HubLog.Write("legacy.cleaned", ("folder", "webview"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // Brings both copies of the hub to this version. The copy at the old place
    // goes first: while a hub 1.x lies there, two programs that do not know
    // each other's locks would work on one machine. Never downgrades.
    private static void InstallCopies()
    {
        if (string.IsNullOrWhiteSpace(Env.ProcessPath) || !File.Exists(Env.ProcessPath)) return;
        var own = Three(Version.Parse(UpdaterVersion));
        var work = Path.Combine(Env.HubStateDir, "install");
        Directory.CreateDirectory(work);
        bool Probe(string path) => ProbeUpdater(path, UpdaterVersion);
        foreach (var (target, backup, onlyExisting) in new[]
                 {
                     (Env.LegacyExe, "previous-legacy.exe", true),
                     (Env.MainExe, "previous-main.exe", false)
                 })
        {
            if (Env.IsRunningFrom(target)) continue;
            var exists = File.Exists(target);
            if (onlyExisting && !exists) continue;
            var installed = exists && ReadUpdaterVersion(target) is { } version ? Three(version) : null;
            if (!ShouldReplaceSetupUpdater(own, installed, runningCapable: true,
                    installedCapable: installed is not null && installed.Equals(own) && Probe(target))) continue;
            ReplaceUpdaterFile(Env.ProcessPath, target, Path.Combine(work, backup), Probe);
            HubLog.Write("install.copy", ("target", Path.GetFileName(target)), ("from", installed?.ToString()), ("to", UpdaterVersion));
        }
    }

    // Run when the window starts. Installs or upgrades the hub's files and
    // tells the caller whether a newer installed hub should show the window.
    internal static InstallOutcome EnsureInstalled()
    {
        var outcome = InstallOutcome.Ready;
        using (var locks = TakeEverything(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)))
        {
            if (!locks.Held) outcome = InstallOutcome.Busy;
            else
            {
                try
                {
                    foreach (var product in Products.All) QuarantineForeignState(product);
                    MigrateCore(registerConnected: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                {
                    HubLog.Write("install.failed", ("error", (error as ComponentFailure)?.Code ?? error.GetType().Name));
                }
            }
        }
        if (Env.IsRunningFrom(Env.MainExe) || !File.Exists(Env.MainExe)) return outcome;
        var main = ReadUpdaterVersion(Env.MainExe);
        if (main is null || Three(main).CompareTo(Three(Version.Parse(UpdaterVersion))) < 0) return outcome;
        return ProbeUpdater(Env.MainExe, Three(main).ToString(3)) ? InstallOutcome.Relaunch : outcome;
    }

    // A file the user started from Downloads must not become the registered
    // host. The caller holds the gate.
    private static void EnsureMainCopy()
    {
        if (File.Exists(Env.MainExe) || Env.IsRunningFrom(Env.LegacyExe)) return;
        if (string.IsNullOrWhiteSpace(Env.ProcessPath) || !File.Exists(Env.ProcessPath)) return;
        var work = Path.Combine(Env.HubStateDir, "install");
        Directory.CreateDirectory(work);
        ReplaceUpdaterFile(Env.ProcessPath, Env.MainExe, Path.Combine(work, "previous-main.exe"), path => ProbeUpdater(path, UpdaterVersion));
    }

    // Connects a folder the browser already loads (or will load) to a product.
    internal static EngineResult ConnectFolder(Product product, string? folder) => ConnectFolder(product, folder, FolderUse.Connect);

    private static EngineResult ConnectFolder(Product product, string? folder, FolderUse use)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath((folder ?? "").Trim())); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return EngineResult.Fail("FOLDER_PATH_INVALID", "Путь к папке записан неверно.");
        }
        using var locks = TakeGateAndProduct(product, GateWait, TimeSpan.FromSeconds(3));
        if (!locks.Held) return EngineResult.Fail("UPDATE_IN_PROGRESS", "Сейчас идёт обновление. Повторите после его завершения.");
        if (IsSelfUpdateRunning()) return EngineResult.Fail("HUB_UPDATING", "Extension Hub обновляет себя. Повторите через минуту.");
        try
        {
            var refusal = FolderRules.Check(Env, product, full, use, OtherProductFolders(product));
            if (refusal is not null) return EngineResult.Fail(refusal.Code, refusal.Message);
            QuarantineForeignState(product);
            var previous = LoadConfig(product);
            var existing = previous is null ? ReadJournal(product).State : RepairJournal(product, previous);
            if (existing is not null && !SamePath(existing.InstallPath, full))
            {
                if (existing.Status is "queued" or "downloading" or "replacing")
                    return EngineResult.Fail("UPDATE_IN_PROGRESS", "Нельзя сменить папку во время обновления.");
                if (existing.Status == "recovery_required")
                    return EngineResult.Fail("RECOVERY_REQUIRED", "Прежняя папка ждёт восстановления. Сначала завершите его.");
                // Files were already written to the old folder, but the browser
                // runs another one: the waiting operation is closed.
                if (existing.Status == "awaiting_confirmation")
                    CloseAwaitingConfirmation(product, existing, "SETUP_PATH_CHANGED", "Setup switched to another extension folder.");
            }
            RemoveFolderProof(product);
            EnsureMainCopy();
            var same = previous is not null && SamePath(previous.ExtensionPath, full);
            var config = new InstallConfig
            {
                ExtensionPath = full,
                ExtensionId = product.ExtensionId,
                SetupVersion = UpdaterVersion,
                HostVersion = UpdaterVersion,
                ProductId = product.Id,
                // Only the extension itself can prove which folder the browser loads.
                BindingVerified = same && previous!.BindingVerified == true ? true : false,
                SkippedVersion = same ? previous!.SkippedVersion : null,
                ConnectedAt = same ? previous!.ConnectedAt ?? Env.Now() : Env.Now()
            };
            WriteJsonAtomic(ConfigPath(product), config);
            RegisterHost(product);
            HubLog.Write("connect", ("product", product.Id), ("fresh", use == FolderUse.Fresh));
            return EngineResult.Done();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            HubLog.Write("connect.failed", ("product", product.Id), ("error", (error as ComponentFailure)?.Code ?? error.GetType().Name));
            return EngineResult.Fail("CONNECT_FAILED", "Не удалось подключить папку: " + error.Message);
        }
    }

    // The folder a first install would use when the user picks this one, checked
    // before anything is downloaded. People pick the place ("D:\Games",
    // Downloads, a drive), not an empty folder made for one extension: when the
    // picked folder itself does not suit, the extension gets its own folder in it.
    internal static EngineResult InstallTarget(Product product, string? picked, out string path)
    {
        path = (picked ?? "").Trim();
        var others = OtherProductFolders(product);
        var refusal = FolderRules.Check(Env, product, path, UseFor(path), others);
        if (refusal is null) return EngineResult.Done();
        if (HasManifest(path) || !Directory.Exists(path)) return EngineResult.Fail(refusal.Code, refusal.Message);
        path = Path.Combine(path, Path.GetDirectoryName(product.DefaultFolder)!);
        refusal = FolderRules.Check(Env, product, path, UseFor(path), others);
        return refusal is null ? EngineResult.Done() : EngineResult.Fail(refusal.Code, refusal.Message);
    }

    private static bool HasManifest(string folder) => File.Exists(Path.Combine(folder, "manifest.json"));

    // Only a folder with an extension in it can be connected; any other has to be empty.
    private static FolderUse UseFor(string folder) => HasManifest(folder) ? FolderUse.Connect : FolderUse.Fresh;

    // First install from the hub window: the latest signed release goes into
    // an empty folder through the same journaled executor that updates use. A
    // folder that already holds this extension is connected and updated.
    internal static EngineResult InstallProduct(Product product, string? folder)
    {
        var target = string.IsNullOrWhiteSpace(folder) ? DefaultFolder(product) : folder!;
        var feed = GetProductFeed(product, TimeSpan.FromSeconds(25), force: true);
        if (feed.Metadata is null || feed.Document is null)
            return EngineResult.Fail(feed.Error == "HUB_TOO_OLD" ? "HUB_TOO_OLD" : "FEED_UNAVAILABLE",
                "Не удалось получить сведения о выпуске: " + (feed.Error ?? "нет ответа") + ".");
        bool hasFiles;
        try { hasFiles = Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return EngineResult.Fail("FOLDER_PATH_INVALID", "Папка недоступна.");
        }
        var connected = ConnectFolder(product, target, UseFor(target));
        if (!connected.Ok) return connected;
        var config = LoadConfig(product);
        if (config is null) return EngineResult.Fail("CONNECT_FAILED", "Не удалось подключить папку.");
        var started = StartApplyCore(product, config, Guid.NewGuid(), feed.Document.Text, feed.Document.Signature, feed.Metadata,
            fresh: !hasFiles, ignoreSkipped: true);
        // The folder already holds the latest version: connecting it was all there was to do.
        return !started.Ok && hasFiles && started.Code == "UPDATE_NOT_NEWER" ? EngineResult.Done() : started;
    }

    // "Update now" in the hub window. The user asked for it, so a version that
    // was rolled back earlier is installed again.
    internal static EngineResult UpdateProductFromWindow(Product product)
    {
        var config = LoadConfig(product);
        if (config is null) return EngineResult.Fail("NOT_CONNECTED", $"{product.Name} не подключён.");
        var feed = GetProductFeed(product, TimeSpan.FromSeconds(25), force: true);
        if (feed.Metadata is null || feed.Document is null)
            return EngineResult.Fail(feed.Error == "HUB_TOO_OLD" ? "HUB_TOO_OLD" : "FEED_UNAVAILABLE",
                "Не удалось получить сведения о выпуске: " + (feed.Error ?? "нет ответа") + ".");
        return StartApplyCore(product, config, Guid.NewGuid(), feed.Document.Text, feed.Document.Signature, feed.Metadata, ignoreSkipped: true);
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
            if (File.Exists(shortcut)) TryDeleteFile(Path.Combine(Env.Programs, OldShortcutName));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The shortcut is a convenience; the hub works through the extensions.
        }
    }

    // --uninstall: removes what makes the hub start (browser registrations,
    // RunOnce entries, the shortcut). Extension folders, their state and the
    // hub's files stay. Refused while a folder is being replaced or waits for
    // recovery: without the hub nobody would finish that.
    internal static EngineResult Uninstall()
    {
        using var locks = TakeEverything(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        if (!locks.Held) return EngineResult.Fail("UPDATE_IN_PROGRESS", "Сейчас идёт обновление. Повторите после его завершения.");
        foreach (var product in Products.All)
        {
            var read = ReadJournal(product);
            if (read.Unreadable || IsReplacingNow(read.State) || read.State?.Status == "recovery_required")
                return EngineResult.Fail("PRODUCT_BUSY", $"{product.Name}: обновление не завершено или папка ждёт восстановления. Сначала откройте Extension Hub и завершите его.");
        }
        var self = ReadSelfUpdate();
        var component = ReadComponentOperation();
        if (IsSelfUpdateRunning(self) || self?.Status == "recovery_required" || IsComponentOperationRunning(component))
            return EngineResult.Fail("PRODUCT_BUSY", "Идёт обновление Extension Hub или плеера. Повторите после его завершения.");

        foreach (var product in Products.All)
        {
            foreach (var browser in BrowserKeys)
            {
                try
                {
                    using var parent = Env.OpenUserKey($@"{browser}\NativeMessagingHosts", writable: true);
                    parent?.DeleteSubKey(product.HostName, throwOnMissingSubKey: false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException) { }
            }
            TryDeleteFile(HostManifestPath(product));
            // The manifest a hub 1.x wrote next to its state.
            TryDeleteFile(Path.Combine(StateDir(product), product.HostName + ".json"));
            RemoveFolderProof(product);
        }
        try
        {
            using var runOnce = Env.OpenUserKey(RunOncePath, writable: true);
            if (runOnce is not null)
            {
                var names = Products.All.SelectMany(product => new[] { "!" + product.RunOnceName, product.RunOnceName })
                    .Concat(["!" + ComponentRecoveryRunOnceName, ComponentRecoveryRunOnceName, "!" + SelfUpdateRunOnceName]);
                foreach (var name in names) runOnce.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        TryDeleteFile(Path.Combine(Env.Programs, ShortcutName));
        TryDeleteFile(Path.Combine(Env.Programs, OldShortcutName));
        HubLog.Write("uninstall");
        return EngineResult.Done();
    }
}
