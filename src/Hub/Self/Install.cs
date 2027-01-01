// Installing the hub, registering a product with the browsers, moving a hub
// 1.x installation to the new place and removing the hub's registrations.
internal static partial class Program
{
    private static string MigrationMarker => Path.Combine(Env.HubStateDir, "migration-attempt");

    internal enum InstallOutcome { Ready, Relaunch, Busy }

    internal static Version Three(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));

    // "Everywhere" means every browser that is installed.
    internal static bool IsRegisteredAt(Product product, string? executable) => executable is not null
        && Platform.Current.ReadRegistration(product, executable).Any(link => link.State == BrowserLink.Registered);

    internal static bool IsRegisteredEverywhere(Product product, string executable) =>
        Platform.Current.ReadRegistration(product, executable).Where(link => link.State != BrowserLink.Absent)
            .Select(link => link.State == BrowserLink.Registered).DefaultIfEmpty(false).All(registered => registered);

    // The origin comes from the product table and from nowhere else.
    internal static object HostManifest(Product product, string executable) => new
    {
        name = product.HostName,
        description = "Extension Hub",
        path = executable,
        type = "stdio",
        allowed_origins = new[] { product.Origin }
    };

    // Points the browsers at the hub. The caller holds the gate and the
    // product lock.
    internal static void RegisterHost(Product product)
    {
        var executable = File.Exists(Env.MainExe) ? Env.MainExe : StableExecutable();
        if (string.IsNullOrWhiteSpace(executable)) throw new InvalidOperationException("The hub executable path is unavailable.");
        var links = Platform.Current.Register(product, executable);
        HubLog.Write("host.registered", ("product", product.Id), ("browsers", string.Join(',', links.Select(link => link.Browser + "=" + link.State))));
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
        Platform.Current.UpdateInstalledCopies();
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
        }
        Platform.Current.TidyInstallation();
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
        var main = Platform.Current.ReadHubVersion(Env.MainExe);
        if (main is null || Three(main).CompareTo(Three(Version.Parse(UpdaterVersion))) < 0) return outcome;
        return ProbeUpdater(Env.MainExe, Three(main).ToString(3)) ? InstallOutcome.Relaunch : outcome;
    }

    // Connects a folder the browser already loads (or will load) to a product.
    internal static EngineResult ConnectFolder(Product product, string? folder) => ConnectFolder(product, folder, FolderUse.Connect);

    private static EngineResult ConnectFolder(Product product, string? folder, FolderUse use)
    {
        string full;
        try { full = Platform.Current.RealPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath((folder ?? "").Trim()))); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return EngineResult.Fail(new Problem("FOLDER_PATH_INVALID"));
        }
        if (Platform.Current.NeedsInstall) return EngineResult.Fail(new Problem("HUB_NOT_INSTALLED"));
        using var locks = TakeGateAndProduct(product, GateWait, TimeSpan.FromSeconds(3));
        if (!locks.Held) return EngineResult.Fail(new Problem("UPDATE_IN_PROGRESS"));
        if (IsSelfUpdateRunning()) return EngineResult.Fail(new Problem("HUB_UPDATING"));
        try
        {
            var refusal = FolderRules.Check(Env, product, full, use, OtherProductFolders(product));
            if (refusal is not null) return EngineResult.Fail(refusal);
            QuarantineForeignState(product);
            var previous = LoadConfig(product);
            var existing = previous is null ? ReadJournal(product).State : RepairJournal(product, previous);
            if (existing is not null && !SamePath(existing.InstallPath, full))
            {
                if (existing.Status is "queued" or "downloading" or "replacing")
                    return EngineResult.Fail(new Problem("UPDATE_IN_PROGRESS") { Detail = "folder" });
                if (existing.Status == "recovery_required")
                    return EngineResult.Fail(new Problem("RECOVERY_REQUIRED") { Detail = "folder" });
                // Files were already written to the old folder, but the browser
                // runs another one: the waiting operation is closed.
                if (existing.Status == "awaiting_confirmation")
                    CloseAwaitingConfirmation(product, existing, "SETUP_PATH_CHANGED", "Setup switched to another extension folder.");
            }
            RemoveFolderProof(product);
            Platform.Current.EnsureInstalledCopy();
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
            return EngineResult.Fail(new Problem("CONNECT_FAILED") { Reason = error.Message });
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
        if (HasManifest(path) || !Directory.Exists(path)) return EngineResult.Fail(refusal);
        path = Path.Combine(path, product.DefaultFolder.Split(Path.DirectorySeparatorChar)[0]);
        refusal = FolderRules.Check(Env, product, path, UseFor(path), others);
        return refusal is null ? EngineResult.Done() : EngineResult.Fail(refusal);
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
            return EngineResult.Fail(new Problem(feed.Error == "HUB_TOO_OLD" ? "HUB_TOO_OLD" : "FEED_UNAVAILABLE") { Reason = feed.Error });
        bool hasFiles;
        try { hasFiles = Directory.Exists(target) && !IsEmptyFolder(target); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return EngineResult.Fail(new Problem("FOLDER_PATH_INVALID") { Detail = "unavailable" });
        }
        var connected = ConnectFolder(product, target, UseFor(target));
        if (!connected.Ok) return connected;
        var config = LoadConfig(product);
        if (config is null) return EngineResult.Fail(new Problem("CONNECT_FAILED"));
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
        if (config is null) return EngineResult.Fail(new Problem("NOT_CONNECTED") { ProductId = product.Id });
        var feed = GetProductFeed(product, TimeSpan.FromSeconds(25), force: true);
        if (feed.Metadata is null || feed.Document is null)
            return EngineResult.Fail(new Problem(feed.Error == "HUB_TOO_OLD" ? "HUB_TOO_OLD" : "FEED_UNAVAILABLE") { Reason = feed.Error });
        return StartApplyCore(product, config, Guid.NewGuid(), feed.Document.Text, feed.Document.Signature, feed.Metadata, ignoreSkipped: true);
    }

    // --uninstall: removes what makes the hub start (browser registrations,
    // RunOnce entries, the shortcut). Extension folders, their state and the
    // hub's files stay. Refused while a folder is being replaced or waits for
    // recovery: without the hub nobody would finish that.
    internal static EngineResult Uninstall()
    {
        using var locks = TakeEverything(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        if (!locks.Held) return EngineResult.Fail(new Problem("UPDATE_IN_PROGRESS"));
        if (UnfinishedWork() is { } unfinished) return EngineResult.Fail(unfinished);
        foreach (var product in Products.All)
        {
            Platform.Current.Unregister(product);
            RemoveFolderProof(product);
        }
        Platform.Current.RemoveHubTraces();
        HubLog.Write("uninstall");
        return EngineResult.Done();
    }

    // What only this hub can finish. The caller holds every lock.
    private static Problem? UnfinishedWork()
    {
        foreach (var product in Products.All)
        {
            var read = ReadJournal(product);
            if (read.Unreadable || IsReplacingNow(read.State) || read.State?.Status == "recovery_required")
                return new Problem("PRODUCT_BUSY") { Detail = "product", ProductId = product.Id };
        }
        var self = ReadSelfUpdate();
        return IsSelfUpdateRunning(self) || self?.Status == "recovery_required" || IsComponentOperationRunning(ReadComponentOperation())
            ? new Problem("PRODUCT_BUSY") : null;
    }
}
