using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

// What the hub window shows and does. The extensions decide when they update;
// the window installs a product the first time, connects folders, starts an
// update the user asked for, rolls back and resolves a stuck recovery.
internal static partial class Program
{
    internal sealed record ComponentFeed(SignedDocument? Document, SignedComponentCatalog? Catalog, string? Error);

    // The MovieList component catalog (the player). Checked with MovieList
    // keys only; a catalog that is not published yet is not an error.
    internal static ComponentFeed FetchComponentCatalog()
    {
        try
        {
            var document = FetchSignedDocument(Products.MovieList.LatestRoot + "components.json");
            return new ComponentFeed(document, ValidateMovieListCatalog(document.Text, document.Signature), null);
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new ComponentFeed(null, null, "CATALOG_NOT_PUBLISHED");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
            or OperationCanceledException or JsonException)
        {
            return new ComponentFeed(null, null, DescribeFeedError(error));
        }
    }

    // With refresh the feeds are asked again; without it only what is cached
    // is shown, so the window paints at once.
    internal static object HubStatus(ComponentFeed? catalog, bool refresh)
    {
        var budget = refresh ? TimeSpan.FromSeconds(12) : TimeSpan.FromMilliseconds(1);
        MaintainSelfUpdate();
        RecoverStaleComponentOperation();
        var products = new List<object>();
        foreach (var product in Products.All.OrderBy(product => product.Legacy ? 0 : 1))
        {
            var config = LoadConfig(product);
            if (config is not null) MaintainProduct(product, config);
            var feed = GetProductFeed(product, budget, refresh);
            var state = ViewJournal(product, config);
            var installed = config is null ? null : ReadCurrentManifestVersion(config.ExtensionPath);
            var latest = feed.Metadata?.Version;
            var rollback = config is null ? null : RollbackTarget(product, config, state);
            products.Add(new
            {
                id = product.Id,
                name = product.Name,
                connected = config is not null,
                configured = config is not null && IsConfiguredExtension(product, config),
                registered = config is not null && IsRegisteredEverywhere(product, File.Exists(Env.MainExe) ? Env.MainExe : StableExecutable()),
                path = config?.ExtensionPath,
                defaultPath = DefaultFolder(product),
                installedVersion = installed?.ToString(),
                latestVersion = latest,
                updateAvailable = latest is not null && installed is not null && CompareVersions(latest, installed) > 0,
                notes = feed.Metadata?.Notes,
                feedError = feed.Error,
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
        var self = ReadSelfUpdate();
        var installedHub = InstalledHubVersion();
        var hubLatest = hubFeed.Metadata?.Version;
        var suite = ReadSuiteInventory();
        ComponentDescriptor? suiteDescriptor = null;
        catalog?.Catalog?.Components.TryGetValue("mediaPlayerSuite", out suiteDescriptor);
        return new
        {
            success = true,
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
            player = new
            {
                suite.Installed, suite.LayoutValid, suite.InstallPath, suite.Version, suite.Status,
                suite.BrokerAvailable, suite.Running, suite.Ready, suite.ServiceStatus, suite.Port,
                latestVersion = suiteDescriptor?.Version,
                needsFullSetup = RequiresFullSuiteSetup(suite),
                catalogError = catalog?.Error,
                operation = ReadComponentOperation() is { ComponentId: "mediaPlayerSuite" } operation ? operation : null
            }
        };
    }

    internal static object WindowResult(EngineResult result) => result.Ok
        ? new { success = true, status = result.State?.Status, version = result.State?.Version }
        : ErrorResponse(result.Code ?? "HUB_ACTION_FAILED", result.Message ?? "");

    internal static object StartPlayer(ComponentFeed? catalog, bool install)
    {
        if (catalog?.Document is null) return ErrorResponse(catalog?.Error ?? "CATALOG_NOT_PUBLISHED", "The component catalog is unavailable.");
        return StartComponentApplyCore("mediaPlayerSuite", Guid.NewGuid().ToString("D"), catalog.Document.Text, catalog.Document.Signature, install);
    }

    internal static object OpenKnownFolder(string? target)
    {
        var path = target == "player"
            ? ReadSuiteInventory().InstallPath
            : Products.Find(target) is { } product ? LoadConfig(product)?.ExtensionPath : null;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return ErrorResponse("FOLDER_UNAVAILABLE", "The folder does not exist.");
        Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { path } })?.Dispose();
        return new { success = true };
    }

    // ShellExecute has no handler for chrome:// addresses, so the browser
    // itself is started with the page as its argument.
    internal static bool OpenExtensionsPage(string? browser)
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
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { }
        }
        return false;
    }
}
