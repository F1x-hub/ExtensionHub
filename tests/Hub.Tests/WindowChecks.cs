#nullable enable
using System.Text.Json;
using System.Text.RegularExpressions;

// What the host gives a window that has its own texts: refusals as codes with
// values, the age of the answer, kept settings, and the host's own sentences.
internal static partial class HubTests
{
    private static bool windowClosed;
    private static string copied = "";

    private static JsonElement Window(string action, object? args = null)
    {
        var window = new Program.WindowActions(false, () => windowClosed = true, text => { copied = text; return true; });
        return JsonSerializer.SerializeToElement(window.Run(action, JsonSerializer.SerializeToElement(args ?? new { })), Program.JsonOptions);
    }

    private static void WindowSettings()
    {
        using var world = new TestWorld();
        JsonElement Settings(JsonElement answer) { Same(true, Flag(answer, "success"), "settings answer"); return answer.GetProperty("settings"); }
        string Ids(JsonElement settings, string name) => string.Join(',', settings.GetProperty(name).EnumerateArray().Select(item => item.GetString()));

        var settings = Settings(Window("readSettings"));
        Same("system", Text(settings, "language"), "language of a new hub");
        Same("system", Text(settings, "theme"), "theme of a new hub");
        Same("chrome", Text(settings, "browser"), "browser of a new hub");
        Same("", Ids(settings, "hidden") + Ids(settings, "order"), "nothing hidden, no own order");

        Settings(Window("saveSettings", new { language = "ru", theme = "dark", browser = "edge", hidden = new[] { "player" } }));
        settings = Settings(Window("saveSettings", new { order = new[] { "binder", "movielist", "player" } }));
        Same("ru", Text(settings, "language"), "a field that was not sent stays");
        Same("player", Ids(settings, "hidden"), "hidden stays");
        Same("binder,movielist,player", Ids(Settings(Window("readSettings")), "order"), "the order is read back from the disk");

        // What the hub does not know never reaches the disk.
        settings = Settings(Window("saveSettings", new { language = "xx", theme = 5, hidden = new object[] { "binder", "binder", "other", 7 }, extra = "x" }));
        Same("ru", Text(settings, "language"), "an unknown language");
        Same("dark", Text(settings, "theme"), "a theme of another type");
        Same("binder", Ids(settings, "hidden"), "unknown and repeated ids");
        var file = Path.Combine(world.Env.HubStateDir, "settings.json");
        Check(!File.ReadAllText(file).Contains("extra"), "an unknown field");

        // Hiding changes what the window shows and nothing else.
        Connect(world, Products.Binder, "0.2.0");
        world.Publish(Products.Binder, "0.2.1", world.ReleaseZip(Products.Binder, "0.2.1"));
        Same(true, Flag(TestWorld.V2(Products.Binder, "check"), "updateAvailable"), "a hidden component is updated as before");

        File.WriteAllText(file, "{ damaged");
        Same("system", Text(Settings(Window("readSettings")), "language"), "damaged settings are default settings");
        Settings(Window("saveSettings", new { theme = "light" }));
        Same("light", Text(Settings(Window("readSettings")), "theme"), "and can be saved again");
    }

    private static void RefusalTexts()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        var movieList = Products.MovieList;
        Connect(world, binder, "0.2.0");

        // One refusal through the window: the code and its values. The sentence is for the protocols.
        var empty = Directory.CreateDirectory(Path.Combine(world.Root, "empty")).FullName;
        var refused = Window("connectFolder", new { productId = "movielist", folder = empty });
        Same("FOLDER_NO_MANIFEST", Text(refused, "errorCode"), "code");
        Same("movielist", Text(refused, "productId"), "the product by its id");
        Same("В этой папке нет расширения «Сеанс» (файла manifest.json). Подключить можно только папку, где оно уже лежит. Если его ещё нет на компьютере, нажмите «Установить».",
            Problems.Russian(new Problem("FOLDER_NO_MANIFEST") { ProductId = "movielist" }), "the sentence names it as people know it");
        refused = Window("connectFolder", new { productId = "movielist", folder = world.Folder(binder) });
        Same("FOLDER_OTHER_PRODUCT", Text(refused, "errorCode"), "the folder of another product");
        Same("binder", Text(refused, "otherProductId"), "the other product");
        Same(world.Folder(binder), Text(refused, "path"), "its folder");
        refused = Window("connectFolder", new { productId = "binder", folder = world.Env.UserProfile });
        Same("profile", Text(refused, "detail"), "which protected folder it is");
        Same(world.Env.UserProfile, Text(refused, "path"), "and where it lies");

        // Every code the hub builds from values has a sentence of its own, for the
        // protocols and in both languages of the window.
        var codes = new (string Code, string? Detail)[]
        {
            ("FOLDER_PATH_INVALID", "not_full"), ("FOLDER_PATH_INVALID", "is_file"), ("FOLDER_PATH_INVALID", "cannot_open"), ("FOLDER_PATH_INVALID", "cannot_read"),
            ("FOLDER_PATH_INVALID", "unavailable"), ("FOLDER_PATH_INVALID", null), ("FOLDER_MISSING", null), ("FOLDER_NETWORK", null), ("FOLDER_REMOVABLE", null),
            ("FOLDER_SUBST", null), ("FOLDER_REPARSE", "inside"), ("FOLDER_REPARSE", null), ("FOLDER_PROTECTED", "drive_root"), ("FOLDER_PROTECTED", "profile"),
            ("FOLDER_PROTECTED", "desktop"), ("FOLDER_PROTECTED", "documents"), ("FOLDER_PROTECTED", "downloads"), ("FOLDER_PROTECTED", "extensions_root"),
            ("FOLDER_PROTECTED", "hub"), ("FOLDER_PROTECTED", "app"), ("FOLDER_PROTECTED", "system"), ("FOLDER_CONSENT", "documents"), ("FOLDER_ONEDRIVE", "icloud"),
            ("FOLDER_ONEDRIVE", null), ("FOLDER_OTHER_PRODUCT", null), ("FOLDER_GIT", null), ("FOLDER_DEV_BUILD", null), ("FOLDER_NOT_EMPTY", null),
            ("FOLDER_NO_MANIFEST", "unreadable"), ("FOLDER_NO_MANIFEST", null), ("FOLDER_NO_KEY", "damaged"), ("FOLDER_NO_KEY", null), ("FOLDER_WRONG_EXTENSION", null),
            ("FOLDER_TOO_LARGE", null), ("FOLDER_NESTED_EXTENSION", null), ("UPDATE_IN_PROGRESS", "folder"), ("UPDATE_IN_PROGRESS", "other"), ("UPDATE_IN_PROGRESS", null),
            ("HUB_UPDATING", null), ("HUB_NOT_INSTALLED", null), ("RECOVERY_REQUIRED", "folder"), ("RECOVERY_REQUIRED", "damaged"), ("RECOVERY_NOT_NEEDED", null),
            ("CONNECT_FAILED", null), ("NOT_CONNECTED", null), ("FEED_UNAVAILABLE", null), ("HUB_TOO_OLD", null), ("ROLLBACK_UNAVAILABLE", "damaged"),
            ("ROLLBACK_UNAVAILABLE", null), ("ROLLBACK_FAILED", null), ("PRODUCT_BUSY", "product"), ("PRODUCT_BUSY", null), ("HUB_REPLACE_DENIED", null), ("HUB_INSTALL_FAILED", null)
        };
        foreach (var (code, detail) in codes)
        {
            var text = Problems.Russian(new Problem(code) { Detail = detail, Path = "/p", ProductId = "movielist", OtherProductId = "binder", Reason = "r" });
            Check(Regex.IsMatch(text, "[А-Яа-я]") && !text.Contains(code) && !text.Contains("MovieList"), $"{code} {detail}: {text}");
            foreach (var language in new[] { "ru", "en" })
            {
                text = new Texts(new Program.WindowSettings { Language = language }).Reason(new Problem(code) { Detail = detail, Path = "/p", ProductId = "movielist", OtherProductId = "binder", Reason = "r" });
                Check(Regex.IsMatch(text, "[А-Яа-я]") == (language == "ru") && !text.Contains(code) && !text.Contains("error.") && !text.Contains('{') && !text.Contains("MovieList"), $"{code} {detail} in {language}: {text}");
            }
        }
    }

    private static void WindowStatus()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Connect(world, binder, "0.2.0");
        JsonElement Product(JsonElement status, string id) => status.GetProperty("products").EnumerateArray().First(item => Text(item, "id") == id);

        var status = Window("status");
        Same(Products.MovieList.HasComponents, status.TryGetProperty("player", out _), "a player only where there is one");
        Check(Text(status, "checkedAt") is null, "no feed was ever read: no age");
        Same("chrome=registered,edge=registered", string.Join(',', Product(status, "binder").GetProperty("browsers").EnumerateArray()
            .Select(link => $"{Text(link, "browser")}={Text(link, "state")}")), "each browser on its own");

        world.Publish(binder, "0.2.1", world.ReleaseZip(binder, "0.2.1"));
        world.Publish(Products.MovieList, "1.6.2", world.ReleaseZip(Products.MovieList, "1.6.2"));
        world.PublishHub("9.0.0", new string('b', 64), 1000);
        var before = world.Env.Now();
        status = Window("status", new { refresh = true });
        var first = status.GetProperty("checkedAt").GetDateTimeOffset();
        Check(first >= before && first <= world.Env.Now(), "the time of the answer");
        Same("9.0.0", Text(status.GetProperty("hub"), "latestVersion"), "latest hub");

        // One feed fails later: what is shown is as old as its last answer.
        world.Offset += TimeSpan.FromHours(3);
        FeedServer.Remove(binder.LatestRoot + "update.json");
        status = Window("status", new { refresh = true });
        Same(true, Flag(Product(status, "binder"), "stale"), "the feed that failed");
        Check(status.GetProperty("checkedAt").GetDateTimeOffset() - first < TimeSpan.FromMinutes(1), "the whole answer is as old as its oldest part");
        Check(Product(status, "movielist").GetProperty("checkedAt").GetDateTimeOffset() - first > TimeSpan.FromHours(2), "the other one is fresh");

        Same(false, Flag(Window("environment"), "needsInstall"), "an installed hub");
    }

    private static void AutoUpdateChoices()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        var movieList = Products.MovieList;
        string Switches() => JsonSerializer.Serialize(Window("status").GetProperty("autoUpdates"));
        string Kept(Product product, string action = "status") => JsonSerializer.Serialize(TestWorld.V2(product, action).GetProperty("autoUpdates"));

        Check(!TestWorld.V2(binder, "status").TryGetProperty("autoUpdates", out _), "nothing about a product that is not connected");
        Connect(world, binder, "0.2.0");
        Connect(world, movieList, "1.8.0");
        // A client before 2.2 says nothing: its extension has no switch, and the window cannot turn what would not obey.
        Same("{}", Kept(binder), "nobody has chosen");
        Same("{}", Switches(), "no switch for a client that did not say it obeys");
        Same("ACTION_UNSUPPORTED", Text(Window("setAutoUpdate", new { id = "binder", value = false }), "errorCode"), "nor an action");
        TestWorld.V2(binder, "status", ("obeysAutoUpdates", "0.1.9"));
        TestWorld.V2(binder, "status", ("obeysAutoUpdates", "nonsense"));
        Same("{}", Switches(), "an extension loaded from another folder speaks for itself only");

        TestWorld.V2(binder, "status", ("obeysAutoUpdates", "0.2.0"));
        Same("{\"binder\":true}", Switches(), "on until somebody chooses");
        Same(true, Flag(Window("setAutoUpdate", new { id = "binder", value = false }), "success"), "turned off in the window");
        Same("{\"extension\":false}", Kept(binder), "the client hears it");
        Same("{\"extension\":false}", Kept(binder, "hello"), "with hello");
        Same("{\"extension\":false}", Kept(binder, "check"), "with check");
        Same("{}", Kept(movieList), "the other extension has its own");

        // Turned on in the extension.
        Same(true, Flag(TestWorld.V2(binder, "auto_update", ("target", "extension"), ("value", true)), "ok"), "the switch of the extension");
        Same("{\"binder\":true}", Switches(), "the window shows it");
        Same("REQUEST_INVALID", Text(TestWorld.V2(binder, "auto_update", ("target", "player"), ("value", true)), "errorCode"), "an unknown component");
        Same("REQUEST_INVALID", Text(Window("setAutoUpdate", new { id = "binder" }), "errorCode"), "a choice without a value");
        Same("REQUEST_INVALID", Text(Window("setAutoUpdate", new { id = "hub", value = false }), "errorCode"), "the hub has no switch");

        // The player obeys through the client of its extension.
        TestWorld.V2(movieList, "check", ("obeysAutoUpdates", "1.8.0"));
        if (movieList.HasComponents)
        {
            Window("setAutoUpdate", new { id = "player", value = false });
            Same("{\"mediaPlayerSuite\":false}", Kept(movieList), "the player alone");
            Same("{\"binder\":true,\"movielist\":true,\"player\":false}", Switches(), "three switches");
        }
        else Same("{\"binder\":true,\"movielist\":true}", Switches(), "no player, no switch for it");

        // Back to a version whose client did not know of it; the choice waits for the next one.
        Window("setAutoUpdate", new { id = "binder", value = false });
        TestWorld.WriteExtension(world.Folder(binder), world.ManifestKeyOf(binder), "0.1.0");
        Check(!Switches().Contains("binder"), "no switch after going back to an old client");
        TestWorld.WriteExtension(world.Folder(binder), world.ManifestKeyOf(binder), "0.3.0");
        Check(Switches().Contains("\"binder\":false"), "and again after an update");
    }

    private static void WindowTexts()
    {
        using var world = new TestWorld();
        // The host reads the page's table with a pattern: nothing may slip through it.
        using var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("hub/texts.js")!);
        var keys = Regex.Matches(reader.ReadToEnd(), @"^  '([^']+)':", RegexOptions.Multiline).Select(found => found.Groups[1].Value).ToArray();
        var table = Texts.ReadTable();
        Same(string.Join(' ', keys.Order()), string.Join(' ', table.Keys.Order()), "the same keys");
        foreach (var (key, (russian, english)) in table)
            Same(Parameters(russian), Parameters(english), "the parameters of " + key);
        static string Parameters(string text) => string.Join(' ', Regex.Matches(text, @"\{\w+\}").Select(found => found.Value).Distinct().Order());

        Window("saveSettings", new { language = "en" });
        Same("Extension Hub is already open.", new Texts()["host.running"], "the chosen language");
        Window("saveSettings", new { language = "ru" });
        Same("Extension Hub уже открыт.", new Texts()["host.running"], "the other language");
        Same("Папка, из которой браузер загружает «Сеанс»", new Texts().Get("host.pick.connect", ("name", new Texts().NameIn("movielist"))), "a name in a sentence");
    }

    private static void WindowStart()
    {
        using var world = new TestWorld();
        Connect(world, Products.Binder, "0.2.0");
        JsonElement Start()
        {
            var script = new Program.WindowActions(false, () => { }, _ => true).StartScript("settings", "about");
            Check(script.StartsWith("window.HUB_START = {") && script.EndsWith("};"), script);
            return JsonDocument.Parse(script["window.HUB_START = ".Length..^1]).RootElement;
        }
        var start = Start();
        Same(Platform.Current.Os, Text(start, "os"), "the system");
        Same("settings about", Text(start, "page") + " " + Text(start, "tab"), "the page");
        Same(2, Text(start, "systemLanguage")!.Length, "the language of the system");
        Same("system", Text(start.GetProperty("settings"), "theme"), "the settings");
        Same(true, Flag(start.GetProperty("environment"), "firstRun"), "no window was closed yet");
        Program.WriteJsonAtomic(Program.WindowPlacePath, new { });
        Same(false, Flag(Start().GetProperty("environment"), "firstRun"), "and now one was");

        HubLog.Write("something", ("path", Path.Combine(world.Env.UserProfile, "Extensions")));
        Same(true, Flag(Window("copyReport"), "success"), "the report");
        Check(copied.StartsWith($"Extension Hub {Program.UpdaterVersion}") && copied.Contains("\"installedVersion\": \"0.2.0\"") && copied.Contains(" something path="), "versions, states and the log: " + copied);
        Check(!copied.Contains(world.Env.UserProfile) && !copied.Contains(JsonEncodedText.Encode(world.Env.UserProfile).ToString()), "no profile folder in it");
        Same("COPY_INVALID", Text(Window("copyText", new { text = "" }), "errorCode"), "nothing to copy");
    }

    private static void RemovalChecks()
    {
        using var world = new TestWorld();
        var env = world.Env;
        foreach (var product in Products.All) Connect(world, product, "0.2.0");
        Window("saveSettings", new { theme = "dark" });
#if !HUB_MAC
        File.WriteAllText(env.LegacyExe, "hub-binary 1.2.0");
#endif

        // Refused while something is unfinished; the window then stays open.
        Program.WriteJournal(Program.SelfUpdateJournalPath, new Program.SelfUpdateState
        {
            OperationId = Guid.NewGuid().ToString("D"), Version = "9.0.0", Status = "replacing", StartedAt = env.Now(), UpdatedAt = env.Now()
        });
        windowClosed = false;
        Same("PRODUCT_BUSY", Text(Window("removeHub"), "errorCode"), "while the hub updates itself");
        Check(!windowClosed && !Directory.Exists(env.TempFolder), "nothing was started");
        File.Delete(Program.SelfUpdateJournalPath);

        Same(true, Flag(Window("removeHub"), "success"), "the removal starts");
        var order = world.Spawned[^1];
        Check(windowClosed && order[0].StartsWith(env.TempFolder) && File.Exists(order[0]) && order[1] == "--remove", "a copy outside the hub does it: " + string.Join(' ', order));
        Check(File.Exists(env.MainExe) && Program.IsRegisteredEverywhere(Products.Binder, env.MainExe), "the window itself removes nothing");
        Same(1, Program.ExecuteRemoval(order[2]), "only that copy may remove");

        var journals = Products.All.Select(product => File.ReadAllText(Program.ConfigPath(product))).ToArray();
        var (result, left) = Program.RemoveHub();
        Check(result.Ok && left is null, $"removed: {result.Code}, left {left}");
        Check(!File.Exists(env.MainExe) && !File.Exists(env.LegacyExe), "the program is gone");
        Same("products", string.Join(' ', Directory.GetFileSystemEntries(env.HubRoot).Select(Path.GetFileName)), "what the hub knows about the extensions stays, its own files do not");
        Same(string.Join('\n', journals), string.Join('\n', Products.All.Select(product => File.ReadAllText(Program.ConfigPath(product)))), "unchanged");
        foreach (var product in Products.All)
        {
            Check(File.Exists(Path.Combine(world.Folder(product), "manifest.json")), product.Id + " stays in its folder");
            Check(world.Registered(product).All(entry => entry.Executable is null), product.Id + " is unknown to the browsers");
        }
    }
}
