#nullable enable
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

// MovieList's media player through protocol v2: what hello, status and check
// tell about it, and component_apply and component_dismiss.
internal static partial class HubTests
{
    private const string PlayerAsset = "MediaPlayerSuiteSetup.exe";

    private static string CatalogUrl => Products.MovieList.LatestRoot + "components.json";

    // components.json as the MovieList release workflow signs it.
    private static void PublishPlayer(TestWorld world, string version, string? minUpdaterVersion = null)
    {
        var player = new Dictionary<string, object?>
        {
            ["version"] = version,
            ["assetName"] = PlayerAsset,
            ["assetUrl"] = $"https://github.com/F1x-hub/MovieListExtension/releases/download/v1.7.0/{PlayerAsset}",
            ["sha256"] = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("player " + version))).ToLowerInvariant(),
            ["size"] = 7,
            ["apiMajor"] = 1
        };
        if (minUpdaterVersion is not null) player["minUpdaterVersion"] = minUpdaterVersion;
        var text = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, productId = "movielist", channel = "stable", publishedAt = "2026-12-14T10:00:00Z",
            components = new Dictionary<string, object> { ["mediaPlayerSuite"] = player }
        });
        FeedServer.Put(CatalogUrl, text);
        FeedServer.Put(CatalogUrl + ".sig", TestWorld.Sign(world.MovieListRsa, text));
    }

    private static Program.SuiteInventory InstalledPlayer(string? version, bool broker = true) =>
        new(true, true, @"C:\Program Files\MediaPlayerSuite", version, 1, "build-1",
            version is null ? "migration_required" : "installed", broker, true, true, "running", 3000);

    private static JsonElement Player(JsonElement answer) => answer.GetProperty("components").GetProperty("mediaPlayerSuite");

    private static JsonElement StartPlayer(TestWorld world, string operationId, string? version, bool install = false, bool proof = true)
    {
        var fields = new List<(string, object?)> { ("componentId", "mediaPlayerSuite"), ("operationId", operationId) };
        if (version is not null) fields.Add(("version", version));
        if (install) fields.Add(("install", true));
        if (proof) fields.Add(("proof", ReadProof(world, Products.MovieList)));
        return TestWorld.V2(Products.MovieList, "component_apply", fields.ToArray());
    }

    private static string PlayerJournalPath => Path.Combine(Program.StateDir(Products.MovieList), "components", "operation.json");

    private static void PlayerThroughV2()
    {
        using var world = new TestWorld();
        var movieList = Products.MovieList;
        var binder = Products.Binder;
        Connect(world, movieList, "1.7.0");
        Connect(world, binder, "0.2.0");

        // Binder has no components and cannot start the player.
        Check(!TestWorld.V2(binder, "hello").TryGetProperty("components", out _), "Binder hello has no components");
        Refused(TestWorld.V2(binder, "component_apply", ("componentId", "mediaPlayerSuite"),
            ("operationId", Guid.NewGuid().ToString("D")), ("proof", ReadProof(world, binder))), "COMPONENT_NOT_AVAILABLE", "Binder starts no player");
        Refused(TestWorld.V2(binder, "component_dismiss", ("operationId", Guid.NewGuid().ToString("D"))), "COMPONENT_NOT_AVAILABLE", "Binder dismisses nothing");

        if (!movieList.HasComponents)
        {
            // The player is one per machine and belongs to the release hub.
            Check(!TestWorld.V2(movieList, "hello").TryGetProperty("components", out _), "a test hub tells MovieList nothing about the player");
            Refused(StartPlayer(world, Guid.NewGuid().ToString("D"), null), "COMPONENT_NOT_AVAILABLE", "a test hub starts no player");
            return;
        }

        // No player, no catalog. hello reads only what is cached.
        var player = Player(TestWorld.V2(movieList, "hello"));
        Same(false, Flag(player, "installed"), "no player installed");
        Same(true, Flag(player, "needsFullSetup"), "an absent player needs the full Setup");
        Same(false, Flag(player, "updateAvailable"), "nothing to update");
        Check(Text(player, "latestVersion") is null, "hello knows no catalog yet");
        Check(!FeedServer.Hits.ContainsKey(new Uri(FeedServer.Rewrite(CatalogUrl)).AbsolutePath), "hello did not ask for components.json");
        player = Player(TestWorld.V2(movieList, "check"));
        Same("CATALOG_NOT_PUBLISHED", Text(player, "catalogError"), "a catalog that is not published");
        Refused(StartPlayer(world, Guid.NewGuid().ToString("D"), null, install: true), "CATALOG_UNAVAILABLE", "nothing to install without a catalog");

        // Player 0.1.9 with its maintenance service, catalog 0.2.0.
        world.Suite = InstalledPlayer("0.1.9");
        PublishPlayer(world, "0.2.0");
        player = Player(TestWorld.V2(movieList, "check", ("force", true)));
        Same("0.1.9", Text(player, "version"), "installed player");
        Same("0.2.0", Text(player, "latestVersion"), "latest player");
        Same(true, Flag(player, "updateAvailable"), "a silent update is possible");
        Same(true, Flag(player, "brokerAvailable"), "the maintenance service answers");
        Same(false, Flag(player, "needsFullSetup"), "an installed player needs no full Setup");
        Same(3000, player.GetProperty("port").GetInt32(), "the player's port");
        Same("0.2.0", Text(Player(TestWorld.V2(movieList, "status")), "latestVersion"), "status reads the cached catalog");

        // Refusals before anything starts.
        Refused(TestWorld.V2(movieList, "component_apply", ("componentId", "updater"), ("operationId", Guid.NewGuid().ToString("D")),
            ("proof", ReadProof(world, movieList))), "REQUEST_INVALID", "the hub itself is updated by hub_update, not as a component");
        Refused(TestWorld.V2(movieList, "component_apply", ("componentId", "mediaPlayerSuite"), ("operationId", "nope"),
            ("proof", ReadProof(world, movieList))), "REQUEST_INVALID", "an operation id that is not a GUID");
        Refused(StartPlayer(world, Guid.NewGuid().ToString("D"), "0.2.0", proof: false), "FOLDER_NOT_LOADED", "no folder proof");
        Refused(StartPlayer(world, Guid.NewGuid().ToString("D"), "0.3.0"), "VERSION_MISMATCH", "a version the catalog does not offer");
        Check(!File.Exists(PlayerJournalPath), "no journal after refusals");

        // The update starts: a worker copy of the hub in its own folder.
        var operationId = Guid.NewGuid().ToString("D");
        var started = StartPlayer(world, operationId, "0.2.0");
        Same(true, Flag(started, "ok"), "player update started: " + Text(started, "errorCode"));
        Same("queued", Text(started, "status"), "queued");
        Same(operationId, Text(started, "operationId"), "the client's operation id");
        Same("0.2.0", Text(started, "version"), "the version from the catalog");
        var spawned = world.Spawned[^1];
        Check(spawned.Length == 3 && spawned[1] == "--component-worker" && spawned[2] == operationId, "the component worker is started");
        Check(File.Exists(Path.Combine(Program.StateDir(movieList), "components", operationId, "worker.exe")), "the worker copy");
        Check(world.RunOnceValue("!MovieListComponentRecovery" + Channel.NameTag)?.EndsWith(operationId, StringComparison.Ordinal) == true,
            "the worker is restarted after a reboot");
        var operation = Player(TestWorld.V2(movieList, "status")).GetProperty("operation");
        Same(operationId, Text(operation, "operationId"), "status shows the operation");
        Same("queued", Text(operation, "status"), "operation status");
        Same(false, Flag(operation, "install"), "a silent update, not the full Setup");

        // The same request again is the same operation; another one waits.
        Same(true, Flag(StartPlayer(world, operationId, "0.2.0"), "ok"), "the same request again");
        Refused(StartPlayer(world, Guid.NewGuid().ToString("D"), "0.2.0"), "UPDATE_IN_PROGRESS", "another player update meanwhile");
        // The extension waits for the player, as in protocol v1.
        PublishMovieList(world, "1.8.0");
        Refused(TestWorld.V2(movieList, "apply", ("operationId", Guid.NewGuid().ToString("D")), ("version", "1.8.0"),
            ("proof", ReadProof(world, movieList))), "UPDATE_IN_PROGRESS", "no extension update while the player updates");

        // The worker fails; the client closes the failure.
        var journal = JsonNode.Parse(File.ReadAllText(PlayerJournalPath))!.AsObject();
        journal["status"] = "failed";
        journal["errorCode"] = "SUITE_INSTALL_FAILED";
        File.WriteAllText(PlayerJournalPath, journal.ToJsonString());
        operation = Player(TestWorld.V2(movieList, "status")).GetProperty("operation");
        Same("failed", Text(operation, "status"), "the failure is shown");
        Same("SUITE_INSTALL_FAILED", Text(operation, "errorCode"), "with its code");
        Refused(TestWorld.V2(movieList, "component_dismiss", ("operationId", operationId)), "FOLDER_NOT_LOADED", "dismiss needs the folder proof");
        Refused(TestWorld.V2(movieList, "component_dismiss", ("operationId", Guid.NewGuid().ToString("D")), ("proof", ReadProof(world, movieList))),
            "DISMISS_INVALID", "dismiss of another operation");
        var dismissed = TestWorld.V2(movieList, "component_dismiss", ("operationId", operationId), ("proof", ReadProof(world, movieList)));
        Same(true, Flag(dismissed, "ok"), "dismiss: " + Text(dismissed, "errorCode"));
        Same("dismissed", Text(dismissed, "status"), "dismissed");
        Same("dismissed", Text(Player(TestWorld.V2(movieList, "status")).GetProperty("operation"), "status"), "status after dismiss");
        Check(world.RunOnceValue("!MovieListComponentRecovery" + Channel.NameTag) is null, "no restart after a reboot any more");

        // A player that is up to date, then a catalog that needs a newer hub.
        world.Suite = InstalledPlayer("0.2.0");
        Same(false, Flag(Player(TestWorld.V2(movieList, "status")), "updateAvailable"), "the player is up to date");
        Refused(StartPlayer(world, Guid.NewGuid().ToString("D"), "0.2.0"), "COMPONENT_NOT_NEWER", "no update to the same version");
        PublishPlayer(world, "0.3.0", minUpdaterVersion: "9.0.0");
        player = Player(TestWorld.V2(movieList, "check", ("force", true)));
        Same(false, Flag(player, "updateAvailable"), "this hub cannot install that player");
        Same("9.0.0", Text(player, "requiredHubVersion"), "the hub the player needs");
        Refused(StartPlayer(world, Guid.NewGuid().ToString("D"), "0.3.0"), "UPDATER_UPGRADE_REQUIRED", "a player for a newer hub");

        // No player: only the explicit install runs the full Setup.
        world.Suite = new(false, false, null, null, null, null, "absent", false);
        PublishPlayer(world, "0.3.0");
        TestWorld.V2(movieList, "check", ("force", true));
        Refused(StartPlayer(world, Guid.NewGuid().ToString("D"), "0.3.0"), "SUITE_NOT_INSTALLED", "no silent update of an absent player");
        var install = Guid.NewGuid().ToString("D");
        started = StartPlayer(world, install, "0.3.0", install: true);
        Same(true, Flag(started, "ok"), "the full Setup: " + Text(started, "errorCode"));
        Same(true, Flag(Player(TestWorld.V2(movieList, "status")).GetProperty("operation"), "install"), "the operation is an install");

        // Protocol v1 still answers the old way for the same journal.
        var v1 = TestWorld.V1("status").GetProperty("componentOperation");
        Same(install, Text(v1, "operationId"), "v1 status sees the same operation");
        Same("mediaPlayerSuite", Text(v1, "componentId"), "as the player");
    }

    private static void PublishMovieList(TestWorld world, string version) =>
        world.Publish(Products.MovieList, version, world.ReleaseZip(Products.MovieList, version));
}
