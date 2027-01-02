using System.Text.Json;

// What the hub window shows and does. The extensions decide when they update;
// the window installs a product the first time, connects folders, starts an
// update the user asked for, rolls back and resolves a stuck recovery.
internal static partial class Program
{
    // The window asks the network every time it refreshes; the answer also
    // goes to the cache MovieList reads through protocol v2.
    internal static ComponentFeed FetchComponentCatalog() => GetComponentFeed(TimeSpan.FromSeconds(20), force: true);

    // With refresh the feeds are asked again; without it only what is cached
    // is shown, so the window paints at once.
    internal static object HubStatus(ComponentFeed? catalog, bool refresh)
    {
        var budget = refresh ? TimeSpan.FromSeconds(12) : TimeSpan.FromMilliseconds(1);
        MaintainSelfUpdate();
        RecoverStaleComponentOperation();
        var hubExecutable = File.Exists(Env.MainExe) ? Env.MainExe : StableExecutable();
        var products = new List<object>();
        var checks = new List<DateTimeOffset?>();
        foreach (var product in Products.All.OrderBy(product => product.Legacy ? 0 : 1))
        {
            var config = LoadConfig(product);
            if (config is not null) MaintainProduct(product, config);
            var feed = GetProductFeed(product, budget, refresh);
            checks.Add(feed.CheckedAt);
            var state = ViewJournal(product, config);
            var installed = config is null ? null : ReadCurrentManifestVersion(config.ExtensionPath);
            var latest = feed.Metadata?.Version;
            var rollback = config is null ? null : RollbackTarget(product, config, state);
            products.Add(new
            {
                id = product.Id,
                connected = config is not null,
                configured = config is not null && IsConfiguredExtension(product, config),
                registered = config is not null && IsRegisteredEverywhere(product, hubExecutable),
                browsers = config is null ? null : Platform.Current.ReadRegistration(product, hubExecutable),
                path = config?.ExtensionPath,
                defaultPath = DefaultFolder(product),
                installedVersion = installed?.ToString(),
                latestVersion = latest,
                updateAvailable = latest is not null && installed is not null && CompareVersions(latest, installed) > 0,
                notes = feed.Metadata?.Notes,
                feedError = feed.Error,
                checkedAt = feed.CheckedAt,
                stale = feed.Stale,
                requiredHubVersion = feed.RequiredHubVersion,
                bindingVerified = config?.BindingVerified == true,
                skippedVersion = config?.SkippedVersion,
                foreignState = HasForeignConfig(product) || HasQuarantine(product),
                hasPlayer = product.HasComponents,
                operation = state is null ? null : new
                {
                    operationId = state.OperationId,
                    status = state.Status,
                    version = state.Version,
                    errorCode = state.ErrorCode,
                    errorMessage = state.ErrorMessage,
                    previousVersion = state.PreviousVersion,
                    manual = state.Manual == true,
                    fresh = state.Fresh == true,
                    lastProgressAt = state.LastProgressAt
                },
                canRollback = rollback is not null,
                rollbackVersion = rollback?.Version
            });
        }

        var hubFeed = GetHubFeed(budget, refresh);
        checks.Add(hubFeed.CheckedAt);
        var self = ReadSelfUpdate();
        var installedHub = InstalledHubVersion();
        var hubLatest = hubFeed.Metadata?.Version;
        return new
        {
            success = true,
            // Everything shown is at least this fresh; missing while one feed was never read.
            checkedAt = checks.Contains(null) ? null : checks.Min(),
            hub = new
            {
                version = UpdaterVersion,
                installedVersion = installedHub,
                latestVersion = hubLatest,
                updateAvailable = hubLatest is not null && ComponentCatalogValidator.CompareVersions(hubLatest, installedHub) > 0,
                feedError = hubFeed.Error,
                // The window still runs the old image after the files were replaced.
                restartNeeded = ComponentCatalogValidator.CompareVersions(installedHub, UpdaterVersion) > 0,
                operation = self is null ? null : new
                {
                    operationId = self.OperationId,
                    status = self.Status,
                    version = self.Version,
                    errorCode = self.ErrorCode
                }
            },
            products,
            autoUpdates = AutoUpdateSwitches(),
            // Missing where no extension of this hub has a player.
            player = Products.All.Any(product => product.HasComponents) ? PlayerStatus(catalog) : null
        };
    }

    private static object PlayerStatus(ComponentFeed? catalog)
    {
        var suite = Platform.Current.ReadPlayer();
        ComponentDescriptor? latest = null;
        catalog?.Catalog?.Components.TryGetValue("mediaPlayerSuite", out latest);
        return new
        {
            suite.Installed, suite.LayoutValid, suite.InstallPath, suite.Version, suite.Status,
            suite.BrokerAvailable, suite.Running, suite.Ready, suite.ServiceStatus, suite.Port,
            latestVersion = latest?.Version,
            needsFullSetup = RequiresFullSuiteSetup(suite),
            catalogError = catalog?.Error,
            operation = ReadComponentOperation() is { ComponentId: "mediaPlayerSuite" } operation ? operation : null
        };
    }

    internal static object WindowResult(EngineResult result) => result.Ok
        ? new { success = true, status = result.State?.Status, version = result.State?.Version }
        : new
        {
            success = false,
            errorCode = result.Code ?? "HUB_ACTION_FAILED",
            detail = result.Problem?.Detail,
            path = result.Problem?.Path,
            productId = result.Problem?.ProductId,
            otherProductId = result.Problem?.OtherProductId,
            reason = result.Problem?.Reason
        };

    internal static object StartPlayer(ComponentFeed? catalog, bool install)
    {
        if (catalog?.Document is null) return ErrorResponse(catalog?.Error ?? "CATALOG_NOT_PUBLISHED", "The component catalog is unavailable.");
        return StartComponentApplyCore("mediaPlayerSuite", Guid.NewGuid().ToString("D"), catalog.Document.Text, catalog.Document.Signature, install);
    }

    internal static object OpenKnownFolder(string? target)
    {
        var path = target == "logs" ? Env.LogsDir
            : target == "player" ? Platform.Current.ReadPlayer().InstallPath
            : Products.Find(target) is { } product ? LoadConfig(product)?.ExtensionPath : null;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return ErrorResponse("FOLDER_UNAVAILABLE", "The folder does not exist.");
        Platform.Current.OpenFolder(path);
        return new { success = true };
    }
}
