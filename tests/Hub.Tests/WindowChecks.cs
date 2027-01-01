#nullable enable
using System.Text.Json;
using System.Text.RegularExpressions;

// What the host gives a window that has its own texts: refusals as codes with
// values, names apart from ids, the age of the answer, and kept settings.
internal static partial class HubTests
{
    private static JsonElement Window(string action, object? args = null) =>
        JsonSerializer.SerializeToElement(new Program.WindowActions(false, () => { }).Run(action, JsonSerializer.SerializeToElement(args ?? new { })), Program.JsonOptions);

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

        // One refusal through the window: the code, its values and the sentence of the present page.
        var empty = Directory.CreateDirectory(Path.Combine(world.Root, "empty")).FullName;
        var refused = Window("connectFolder", new { productId = "movielist", folder = empty });
        Same("FOLDER_NO_MANIFEST", Text(refused, "errorCode"), "code");
        Same("movielist", Text(refused, "productId"), "the product by its id");
        Same("В этой папке нет расширения «Сеанс» (файла manifest.json). Подключить можно только папку, где оно уже лежит. Если его ещё нет на компьютере, нажмите «Установить».",
            Text(refused, "error"), "the sentence names it as people know it");
        refused = Window("connectFolder", new { productId = "movielist", folder = world.Folder(binder) });
        Same("FOLDER_OTHER_PRODUCT", Text(refused, "errorCode"), "the folder of another product");
        Same("binder", Text(refused, "otherProductId"), "the other product");
        Same(world.Folder(binder), Text(refused, "path"), "its folder");
        refused = Window("connectFolder", new { productId = "binder", folder = world.Env.UserProfile });
        Same("profile", Text(refused, "detail"), "which protected folder it is");
        Same(world.Env.UserProfile, Text(refused, "path"), "and where it lies");

        // Every code the hub builds from values has a Russian sentence of its own.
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
        }
    }

    private static void WindowStatus()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Connect(world, binder, "0.2.0");
        JsonElement Product(JsonElement status, string id) => status.GetProperty("products").EnumerateArray().First(item => Text(item, "id") == id);

        var status = Window("status");
        Same("Сеанс", Text(Product(status, "movielist"), "name"), "the name people read");
        Same("Binder", Text(Product(status, "binder"), "name"), "the name of Binder");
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

        var environment = Window("environment");
        Same(Platform.Current.Os, Text(environment, "os"), "the system");
        Same(false, Flag(environment, "needsInstall"), "an installed hub");
    }
}
