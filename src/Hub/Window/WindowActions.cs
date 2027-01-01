using System.Text.Json;

// The actions a page of the hub's window may ask for, whichever system draws
// the window. Folder dialogs and the clipboard belong to the window itself.
internal static partial class Program
{
    internal sealed class WindowActions(bool installBusy, Action closeWindow)
    {
        private ComponentFeed? catalog;
        private int busy;

        public object Run(string? action, JsonElement args)
        {
            try { return RunCore(action, args); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                HubLog.Write("window.action-failed", ("action", action), ("error", (error as ComponentFailure)?.Code ?? error.GetType().Name));
                return ErrorResponse((error as ComponentFailure)?.Code ?? "HUB_ACTION_FAILED", error.Message);
            }
        }

        private object RunCore(string? action, JsonElement args)
        {
            switch (action)
            {
                case "status":
                {
                    var refresh = ReadBoolean(args, "refresh");
                    // The catalog is the player's; without MovieList nobody asks for it.
                    if (refresh && LoadConfig(Products.MovieList) is not null) catalog = FetchComponentCatalog();
                    return HubStatus(catalog, refresh);
                }
                case "openExtensionsPage":
                    return Platform.Current.OpenExtensionsPage(ReadString(args, "browser"))
                        ? new { success = true }
                        : ErrorResponse("BROWSER_NOT_FOUND", "The browser was not found.");
                case "openFolder":
                    return OpenKnownFolder(ReadString(args, "target"));
                case "installPlayer":
                case "updatePlayer":
                    return Exclusive(() =>
                    {
                        catalog ??= FetchComponentCatalog();
                        return StartPlayer(catalog, install: action == "installPlayer");
                    });
                case "installHub":
                    return Exclusive(InstallHub);
                case "updateHub":
                    return Exclusive(() => WindowResult(StartSelfUpdateFromFeed(null, force: true, byUser: true)));
                case "showRefusedHub":
                    return ShowRefusedHub();
                case "dismissComponent":
                    return DismissComponentOperationCore(ReadString(args, "operationId"));
                case "restartHub":
                    return RestartIntoInstalledHub();
                case "environment":
                    return new { success = true, installBusy, os = Platform.Current.Os, needsInstall = Platform.Current.NeedsInstall };
                case "readSettings":
                    return new { success = true, settings = ReadSettings() };
                case "saveSettings":
                    return new { success = true, settings = SaveSettings(args) };
            }

            if (action is not ("connectFolder" or "installTarget" or "installProduct" or "updateProduct" or "rollback" or "resolveRecovery"))
                return ErrorResponse("ACTION_UNSUPPORTED", "Unsupported hub action.");
            var product = Products.Find(ReadString(args, "productId"));
            if (product is null) return ErrorResponse("PRODUCT_UNKNOWN", "Unknown product.");
            var folder = ReadString(args, "folder");
            if (action == "installTarget")
            {
                var target = InstallTarget(product, folder, out var path);
                return target.Ok ? new { success = true, path } : WindowResult(target);
            }
            return Exclusive(() => WindowResult(action switch
            {
                "connectFolder" => ConnectFolder(product, folder),
                "installProduct" => InstallProduct(product, folder),
                "updateProduct" => UpdateProductFromWindow(product),
                "rollback" => RollbackCore(product),
                _ => ResolveManualRecovery(product, ReadBoolean(args, "restore"))
            }));
        }

        // One long-running hub action at a time; repeated clicks get a clear answer.
        private object Exclusive(Func<object> work)
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return ErrorResponse("HUB_BUSY", "Another hub action is running.");
            try { return work(); }
            finally { Volatile.Write(ref busy, 0); }
        }

        // The window of a downloaded app installs the hub and gives way to the
        // window of the installed one.
        private object InstallHub()
        {
            var result = Platform.Current.InstallHub();
            if (!result.Ok) return WindowResult(result);
            Platform.Current.OpenHub(afterUpdate: true);
            closeWindow();
            return new { success = true };
        }

        // After a self-update the installed executable is newer than this
        // window's image; start it and close this window.
        private object RestartIntoInstalledHub()
        {
            if (ComponentCatalogValidator.CompareVersions(InstalledHubVersion(), UpdaterVersion) <= 0)
                return ErrorResponse("HUB_NOT_UPDATED", "The installed hub is not newer than this window.");
            Platform.Current.OpenHub(afterUpdate: true);
            closeWindow();
            return new { success = true };
        }

        internal static string? ReadString(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

        private static bool ReadBoolean(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }

    // ---- settings of the window ----

    // What the person chose for the window. Only the page uses it; the hub
    // keeps it and drops what it does not know.
    internal sealed class WindowSettings
    {
        public string Language { get; set; } = "system";
        public string Theme { get; set; } = "system";
        public string Browser { get; set; } = "chrome";
        // Ids of components: hidden from the window, and the order of its rows.
        public List<string> Hidden { get; set; } = [];
        public List<string> Order { get; set; } = [];
    }

    private static readonly string[] ComponentIds = [.. Products.All.Select(product => product.Id), "player"];
    private static string SettingsPath => Path.Combine(Env.HubStateDir, "settings.json");

    internal static WindowSettings ReadSettings() => Merge(new WindowSettings(), ReadJson<JsonElement>(SettingsPath));

    // Changes only the fields it is given.
    internal static WindowSettings SaveSettings(JsonElement changes)
    {
        var settings = Merge(ReadSettings(), changes);
        WriteJsonAtomic(SettingsPath, settings);
        return settings;
    }

    private static WindowSettings Merge(WindowSettings settings, JsonElement changes)
    {
        string Choice(string name, string current, params string[] known) =>
            WindowActions.ReadString(changes, name) is { } value && known.Contains(value) ? value : current;
        List<string> Ids(string name, List<string> current) =>
            changes.ValueKind == JsonValueKind.Object && changes.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)
                    .Where(ComponentIds.Contains).Distinct().ToList()
                : current;
        return new WindowSettings
        {
            Language = Choice("language", settings.Language, "system", "ru", "en"),
            Theme = Choice("theme", settings.Theme, "system", "light", "dark"),
            Browser = Choice("browser", settings.Browser, "chrome", "edge"),
            Hidden = Ids("hidden", settings.Hidden),
            Order = Ids("order", settings.Order)
        };
    }
}
