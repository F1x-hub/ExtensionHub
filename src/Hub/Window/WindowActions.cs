using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;

// The actions a page of the hub's window may ask for, whichever system draws
// the window. Folder dialogs belong to the window itself; copy puts a text on
// the clipboard and says whether that worked.
internal static partial class Program
{
    internal sealed class WindowActions(bool installBusy, Action closeWindow, Func<string, bool> copy)
    {
        // Nobody has closed this window before.
        private readonly bool firstRun = !File.Exists(WindowPlacePath);
        private ComponentFeed? catalog;
        private int busy;

        // What the page reads before it draws anything, so that it starts in the
        // right language and theme. page is "main" or "settings".
        public string StartScript(string page, string? tab = null) => $"window.HUB_START = {JsonSerializer.Serialize(new
        {
            os = Platform.Current.Os, page, tab, systemLanguage = Platform.Current.SystemLanguage, settings = ReadSettings(), environment = Environment()
        }, JsonOptions)};";

        private object Environment() => new { success = true, installBusy, needsInstall = Platform.Current.NeedsInstall, firstRun };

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
                    return Environment();
                case "readSettings":
                    return new { success = true, settings = ReadSettings() };
                case "saveSettings":
                    return new { success = true, settings = SaveSettings(args) };
                case "setAutoUpdate":
                    return SetAutoUpdateFromWindow(ReadString(args, "id"), ReadChoice(args, "value"));
                case "copyText":
                    return ReadString(args, "text") is { Length: > 0 and <= 2048 } text ? Copy(text) : ErrorResponse("COPY_INVALID", "Nothing to copy.");
                case "copyReport":
                    return Copy(Report());
                case "openReleases":
                    Platform.Current.OpenAddress($"https://github.com/{HubRepository}/releases");
                    return new { success = true };
                case "removeHub":
                    return Exclusive(RemoveHub);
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

        private object Copy(string text) => copy(text) ? new { success = true } : ErrorResponse("CLIPBOARD_BUSY", "The clipboard is busy.");

        // For a person who asks the author for help: versions, states and the end
        // of the log. The name of the user does not leave the machine.
        private string Report()
        {
            var logs = Directory.Exists(Env.LogsDir) ? Directory.GetFiles(Env.LogsDir, "hub-*.log").Order().TakeLast(2).SelectMany(File.ReadLines).TakeLast(200) : [];
            var report = $"""
                Extension Hub {UpdaterVersion} ({Channel.Name}), {RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture}
                {JsonSerializer.Serialize(ReadSettings(), ReportOptions)}
                {JsonSerializer.Serialize(HubStatus(catalog, refresh: false), ReportOptions)}

                {string.Join('\n', logs)}
                """;
            // In JSON a path has two backslashes.
            return report.Replace(Env.UserProfile.Replace(@"\", @"\\"), "~", StringComparison.OrdinalIgnoreCase).Replace(Env.UserProfile, "~", StringComparison.OrdinalIgnoreCase);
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

        // A copy of the hub removes it, and only once this window has closed.
        private object RemoveHub()
        {
            var result = StartRemoval();
            if (result.Ok) closeWindow();
            return WindowResult(result);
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

        private static readonly JsonSerializerOptions ReportOptions = new(JsonOptions) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        // True when another page of the hub shows something old after this action.
        internal static bool Changes(string? action, JsonElement args) => action == "status" ? ReadBoolean(args, "refresh")
            : action is "connectFolder" or "installProduct" or "updateProduct" or "rollback" or "resolveRecovery" or "updateHub" or "dismissComponent" or "setAutoUpdate";

        internal static string? ReadString(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

        private static bool? ReadChoice(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean() : null;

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
    // Where the window stood; each system writes it in its own form.
    internal static string WindowPlacePath => Path.Combine(Env.HubStateDir, "window.json");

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
