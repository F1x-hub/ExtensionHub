#nullable enable
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Hub 2: products, protocol v2, folder proof, journals, locks, self-update,
// migration and uninstall. Every test builds its own TestWorld.
internal static partial class HubTests
{
    private static int checks;

    private static void Check(bool condition, string what)
    {
        checks++;
        if (!condition) throw new Exception("Hub test failed: " + what);
    }

    private static void Same<T>(T expected, T actual, string what)
    {
        checks++;
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Hub test failed: {what}: expected {expected}, got {actual}");
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static void Refused(JsonElement answer, string code, string what)
    {
        Same(false, Flag(answer, "ok") ?? Flag(answer, "success"), what + " (answer)");
        Same(code, Text(answer, "errorCode"), what);
    }

    public static void Run()
    {
        (string Name, Action Body)[] tests =
        [
            ("product table", ProductTable),
            ("Binder: connect, bind, update, confirm (v2)", BinderUpdateCycle),
            ("folder proof refusals", FolderProofRefusals),
            ("rollback and skipped version", RollbackAndSkip),
            ("expired confirmation keeps the copy", ExpiredConfirmationRollback),
            ("feeds: wrong key, wrong product, stale, hub too old", FeedRules),
            ("Binder: feed and archive from the mirror", BinderMirror),
            ("archives of another product", ForeignArchives),
            ("archive names", ArchiveNames),
#if !HUB_MAC
            ("folder rules", FolderRulesChecks),
#endif
            ("first install into a chosen folder", FirstInstallFolder),
            ("foreign state of a product", ForeignState),
            ("journals: damaged, empty, orphan copy", Journals),
            ("locks: products are independent, the gate is not", Locks),
            ("MovieList: update through v1", MovieListV1Cycle),
            ("hub self-update from its own feed", SelfUpdateFromFeed),
            ("the hub waits for the hubs that run", SelfUpdateWaitsForRunningHubs),
            ("hub self-update through the MovieList catalog", SelfUpdateFromCatalog),
            ("MovieList: the media player through v2", PlayerThroughV2),
            ("settings of the window", WindowSettings),
            ("refusals: codes, values and texts", RefusalTexts),
            ("automatic updates: one choice for the window and the browsers", AutoUpdateChoices),
            ("window status: browsers and the age of the answer", WindowStatus),
            ("texts of the window and of the host", WindowTexts),
            ("the start of the page, the report, the logs", WindowStart),
            ("removing the hub", RemovalChecks),
#if HUB_MAC
            ..MacTests,
#else
            ("hub file replacement", HubFileReplacement),
            ("migration from hubs 1.x", Migration),
#endif
            ("uninstall", UninstallChecks),
            ("work log", WorkLog),
            ("client contract (v2 scenario)", ClientContract),
            ("build channel: " + Channel.Name, ChannelNames)
        ];
        foreach (var (name, body) in tests)
        {
            var watch = Stopwatch.StartNew();
            body();
            Console.WriteLine($"Hub 2: {name} passed ({watch.ElapsedMilliseconds} ms).");
        }
        Console.WriteLine($"Hub 2: {tests.Length} tests, {checks} checks passed.");
    }

    // ---- helpers ----

    private static void Connect(TestWorld world, Product product, string version)
    {
        TestWorld.WriteExtension(world.Folder(product), world.ManifestKeyOf(product), version);
        var result = Program.ConnectFolder(product, world.Folder(product));
        Check(result.Ok, $"connect {product.Id}: {result.Code} {result.Message}");
    }

    // What repeats the work after a crash or a power loss. macOS needs nothing
    // of the kind: a swap leaves no half state, and the next call finishes the journal.
    private static void StartsAfterCrash(TestWorld world, string name, string ending, string what)
    {
#if !HUB_MAC
        Check(world.RunOnceValue(name)?.EndsWith(ending) == true, what);
#endif
    }

    private static string InstalledVersion(TestWorld world, Product product) =>
        Program.ReadCurrentManifestVersion(world.Folder(product))?.ToString() ?? "";

    // hello places a proof file in the connected folder; the extension reads
    // the nonce from it through chrome.runtime.getURL.
    private static string ReadProof(TestWorld world, Product product)
    {
        var hello = TestWorld.V2(product, "hello");
        var file = Text(hello, "proofFile") ?? throw new Exception("Hub test failed: hello placed no proof.");
        Check(Program.IsProofFileName(file), "proof file name");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(world.Folder(product), file)));
        return document.RootElement.GetProperty("nonce").GetString()!;
    }

    // Starts an update through v2 and runs the executor in this process.
    private static string ApplyV2(TestWorld world, Product product, string version)
    {
        var operationId = Guid.NewGuid().ToString("D");
        var answer = TestWorld.V2(product, "apply", ("operationId", operationId), ("version", version), ("proof", ReadProof(world, product)));
        Check(Flag(answer, "ok") == true, $"apply {version}: {Text(answer, "errorCode")} {Text(answer, "error")}");
        Same("queued", Text(answer, "status"), "apply status");
        var spawned = world.Spawned[^1];
        Check(spawned.Length == 4 && spawned[1] == "--execute" && spawned[2] == product.Id && spawned[3] == operationId, "executor arguments");
        Program.ExecuteOperation(product, operationId);
        return operationId;
    }

    private static Program.OperationState Journal(Product product) =>
        Program.ReadJournal(product).State ?? throw new Exception("Hub test failed: no journal for " + product.Id);

    private static string ConfirmNonce(TestWorld world, Product product)
    {
        var state = Journal(product);
        Check(Program.IsProofFileName(state.ConfirmProofFile), "confirm proof file name");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(world.Folder(product), state.ConfirmProofFile!)));
        return document.RootElement.GetProperty("nonce").GetString()!;
    }

    // ---- tests ----

    private static void ProductTable()
    {
        using var world = new TestWorld();
        Same(Products.MovieList.ExtensionId, Program.ComputeExtensionId(TestWorld.MovieListManifestKey), "MovieList id from its manifest key");
        Same(Products.Binder.ExtensionId, Program.ComputeExtensionId(TestWorld.BinderManifestKey), "Binder id from its manifest key");
        Check(ReferenceEquals(Products.Binder, Products.ByArguments([Products.Binder.Origin, "--parent-window=0"])), "Binder origin");
        Check(ReferenceEquals(Products.MovieList, Products.ByArguments([Products.MovieList.Origin])), "MovieList origin");
        foreach (var arguments in new[]
                 {
                     new[] { Products.Binder.Origin.TrimEnd('/') },
                     new[] { Products.Binder.Origin.ToUpperInvariant() },
                     new[] { Products.Binder.Origin, Products.MovieList.Origin },
                     new[] { Products.Binder.Origin, Products.Binder.Origin },
                     new[] { "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/" },
                     new[] { Products.Binder.Origin + "x" },
                     Array.Empty<string>()
                 })
            Check(Products.ByArguments(arguments) is null, "origin refused: " + string.Join(' ', arguments));
        Check(Products.All.Select(product => product.HostName).Distinct().Count() == Products.All.Count, "host names differ");
        Check(Products.All.Select(product => product.StateFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Products.All.Count, "state folders differ");
        Check(Products.All.Select(product => product.MutexName).Distinct().Count() == Products.All.Count, "mutex names differ");
        Check(Products.All.Select(product => product.WorkFolderName).Distinct().Count() == Products.All.Count, "work folders differ");
        Check(Products.All.SequenceEqual(Products.All.OrderBy(product => product.Id, StringComparer.Ordinal)), "products sorted by id");
        // v1 belongs to MovieList alone.
        Refused(TestWorld.Call(Products.Binder, new { protocolVersion = 1, action = "status" }), "PROTOCOL_VERSION_UNSUPPORTED", "v1 at the Binder origin");
        Refused(TestWorld.Call(Products.Binder, new { protocolVersion = 2, productId = "movielist", action = "hello" }), "PRODUCT_MISMATCH", "Binder origin naming MovieList");
    }

    private static void BinderUpdateCycle()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;

        var hello = TestWorld.V2(binder, "hello");
        Same(true, Flag(hello, "ok"), "hello before connecting");
        Same(false, Flag(hello, "connected"), "not connected yet");
        Same(Program.UpdaterVersion, Text(hello, "hubVersion"), "hub version in the answer");

        Connect(world, binder, "0.2.0");
        Check(File.Exists(world.Env.MainExe), "the hub copied itself to its own folder");
        foreach (var (browser, executable) in world.Registered(binder))
            Check(Program.SamePath(executable, world.Env.MainExe), "registered in " + browser);
        using (var manifest = JsonDocument.Parse(File.ReadAllText(world.HostManifest(binder))))
        {
            Same(binder.HostName, manifest.RootElement.GetProperty("name").GetString(), "host name");
            var origins = manifest.RootElement.GetProperty("allowed_origins").EnumerateArray().Select(item => item.GetString()).ToArray();
            Check(origins.Length == 1 && origins[0] == binder.Origin, "the host manifest allows Binder alone");
        }
        Check(world.Registered(Products.MovieList).All(link => link.Executable is null), "MovieList is not registered by connecting Binder");

        hello = TestWorld.V2(binder, "hello");
        Same(true, Flag(hello, "connected"), "connected");
        Same("0.2.0", Text(hello, "installedVersion"), "installed version");
        Same(false, Flag(hello, "bindingVerified"), "binding not proven yet");

        Refused(TestWorld.V2(binder, "bind", ("proof", "wrong")), "FOLDER_NOT_LOADED", "bind with a wrong proof");
        var bound = TestWorld.V2(binder, "bind", ("proof", ReadProof(world, binder)));
        Same(true, Flag(bound, "bindingVerified"), "bind with the proof");
        Check(Directory.GetFiles(world.Folder(binder), "hub-proof-*").Length == 0, "the proof file is removed after use");

        world.Publish(binder, "0.2.1", world.ReleaseZip(binder, "0.2.1"));
        var check = TestWorld.V2(binder, "check");
        Same("0.2.1", Text(check, "latestVersion"), "latest version");
        Same(true, Flag(check, "updateAvailable"), "update available");
        Same(false, Flag(check, "stale"), "fresh feed");
        Same("Test release 0.2.1", Text(check, "notes"), "release notes");

        var operationId = ApplyV2(world, binder, "0.2.1");
        var state = Journal(binder);
        Same("awaiting_confirmation", state.Status, "journal after the swap");
        Same("0.2.1", InstalledVersion(world, binder), "new version on disk");
        Same("0.2.0", state.PreviousVersion, "previous version recorded");
        Same("0.2.0", Program.ReadCurrentManifestVersion(Program.GetRecoveryPath(binder, world.Folder(binder), operationId))?.ToString(), "copy of the previous version");
        StartsAfterCrash(world, "!" + binder.RunOnceName, $"--recover binder {operationId}", "RunOnce recovery entry");
        Check(File.Exists(Path.Combine(world.Folder(binder), Program.ReleaseMarkName)), "release mark extracted");

        var status = TestWorld.V2(binder, "status");
        var operation = status.GetProperty("operation");
        Same("awaiting_confirmation", Text(operation, "status"), "status shows the waiting update");
        Same(state.ConfirmProofFile, Text(operation, "confirmProofFile"), "status names the proof file");
        Same(true, Flag(operation, "canRollback"), "rollback offered while waiting");
        Same("0.2.0", Text(operation, "rollbackVersion"), "rollback version");

        Refused(TestWorld.V2(binder, "confirm", ("operationId", operationId), ("version", "0.2.1"), ("proof", "wrong")),
            "FOLDER_NOT_LOADED", "confirm from a browser that loads another folder");
        Same("awaiting_confirmation", Journal(binder).Status, "a refused confirm changes nothing");
        var confirmed = TestWorld.V2(binder, "confirm", ("operationId", operationId), ("version", "0.2.1"), ("proof", ConfirmNonce(world, binder)));
        Same("succeeded", Text(confirmed, "status"), "confirm with the proof");
        Check(Directory.GetFiles(world.Folder(binder), "hub-proof-*").Length == 0, "confirm proof removed");
        Check(!Directory.Exists(Program.GetRecoveryPath(binder, world.Folder(binder), operationId)), "copy removed after confirmation");
        Check(world.RunOnceValue("!" + binder.RunOnceName) is null, "RunOnce entry removed");
        Same(false, Journal(binder).CleanupPending, "cleanup finished");

        check = TestWorld.V2(binder, "check");
        Same(false, Flag(check, "updateAvailable"), "nothing to update after confirmation");
        Refused(TestWorld.V2(binder, "apply", ("operationId", Guid.NewGuid().ToString("D")), ("version", "0.2.1"), ("proof", ReadProof(world, binder))),
            "UPDATE_NOT_NEWER", "the same version again");
    }

    private static void FolderProofRefusals()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Connect(world, binder, "0.2.0");
        world.Publish(binder, "0.2.1", world.ReleaseZip(binder, "0.2.1"));
        var before = world.Spawned.Count;

        // Another profile or a dev build shares the origin but cannot read the folder.
        Refused(TestWorld.V2(binder, "apply", ("operationId", Guid.NewGuid().ToString("D")), ("version", "0.2.1")), "FOLDER_NOT_LOADED", "apply without a proof");
        var nonce = ReadProof(world, binder);
        Refused(TestWorld.V2(binder, "apply", ("operationId", Guid.NewGuid().ToString("D")), ("version", "0.2.1"), ("proof", nonce + "0")),
            "FOLDER_NOT_LOADED", "apply with a wrong proof");
        Refused(TestWorld.V2(binder, "apply", ("operationId", Guid.NewGuid().ToString("D")), ("version", "0.2.1"), ("proof", nonce)),
            "FOLDER_NOT_LOADED", "a proof is spent by the first attempt");
        Same(before, world.Spawned.Count, "no executor was started");
        Check(Program.ReadJournal(binder).State is null, "no journal was written");

        // A proof older than ten minutes is worthless.
        nonce = ReadProof(world, binder);
        world.Offset += TimeSpan.FromMinutes(11);
        Refused(TestWorld.V2(binder, "bind", ("proof", nonce)), "FOLDER_NOT_LOADED", "an old proof");
        world.Offset = TimeSpan.Zero;

        // A proof placed for one folder does not open another, even when the
        // settings were pointed at that folder behind the hub's back.
        var other = Path.Combine(world.Root, "ext", "second", "Extension");
        TestWorld.WriteExtension(other, TestWorld.BinderManifestKey, "0.2.0");
        nonce = ReadProof(world, binder);
        var moved = Program.LoadConfig(binder)!;
        var first = moved.ExtensionPath;
        moved.ExtensionPath = other;
        Program.WriteJsonAtomic(Program.ConfigPath(binder), moved);
        Refused(TestWorld.V2(binder, "bind", ("proof", nonce)), "FOLDER_NOT_LOADED", "a proof of another folder");
        moved.ExtensionPath = first;
        Program.WriteJsonAtomic(Program.ConfigPath(binder), moved);

        nonce = ReadProof(world, binder);
        Check(Program.ConnectFolder(binder, other).Ok, "connect the second folder");
        Refused(TestWorld.V2(binder, "bind", ("proof", nonce)), "FOLDER_NOT_LOADED", "a proof of the previous folder");
        Check(Directory.GetFiles(world.Folder(binder), "hub-proof-*").Length == 0, "the proof left the previous folder");

        Check(Program.ConnectFolder(binder, world.Folder(binder)).Ok, "connect the first folder again");
        var operationId = ApplyV2(world, binder, "0.2.1");
        Refused(TestWorld.V2(binder, "abandon", ("operationId", operationId)), "FOLDER_NOT_LOADED", "abandon without a proof");
        Same("awaiting_confirmation", Journal(binder).Status, "a refused abandon changes nothing");
        var abandoned = TestWorld.V2(binder, "abandon", ("operationId", operationId), ("reason", "RELOAD_VERSION_MISMATCH"), ("proof", ReadProof(world, binder)));
        Same(true, Flag(abandoned, "ok"), "abandon with the proof");
        Same("RELOAD_VERSION_MISMATCH", Journal(binder).ErrorCode, "abandon reason");
    }

    private static void RollbackAndSkip()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Connect(world, binder, "0.2.0");
        world.Publish(binder, "0.2.1", world.ReleaseZip(binder, "0.2.1"));
        ApplyV2(world, binder, "0.2.1");
        Same("0.2.1", InstalledVersion(world, binder), "updated");

        var rolledBack = Program.RollbackCore(binder);
        Check(rolledBack.Ok, $"rollback: {rolledBack.Code} {rolledBack.Message}");
        Same("0.2.0", InstalledVersion(world, binder), "previous version is back");
        Same("ROLLED_BACK", Journal(binder).ErrorCode, "journal after the rollback");
        Same("0.2.1", Program.LoadConfig(binder)!.SkippedVersion, "the removed version is skipped");
        Check(File.ReadAllText(Path.Combine(world.Folder(binder), "background.js")).Contains("0.2.0"), "files of the previous version");

        var check = TestWorld.V2(binder, "check");
        Same(false, Flag(check, "updateAvailable"), "a skipped version is not offered");
        Same("0.2.1", Text(check, "skippedVersion"), "the answer names the skipped version");
        Refused(TestWorld.V2(binder, "apply", ("operationId", Guid.NewGuid().ToString("D")), ("version", "0.2.1"), ("proof", ReadProof(world, binder))),
            "VERSION_SKIPPED", "the extension asks for the skipped version");
        Refused(Program.RollbackCore(binder) is { Ok: false, Code: var code } ? JsonSerializer.SerializeToElement(new { ok = false, errorCode = code }) : default,
            "ROLLBACK_UNAVAILABLE", "nothing left to roll back to");

        // A newer release ends the skip.
        world.Publish(binder, "0.2.2", world.ReleaseZip(binder, "0.2.2"));
        check = TestWorld.V2(binder, "check", ("force", true));
        Same(true, Flag(check, "updateAvailable"), "a newer release is offered");
        var operationId = ApplyV2(world, binder, "0.2.2");
        Check(Program.LoadConfig(binder)!.SkippedVersion is null, "the skip is cleared");
        TestWorld.V2(binder, "confirm", ("operationId", operationId), ("version", "0.2.2"), ("proof", ConfirmNonce(world, binder)));
        Same("succeeded", Journal(binder).Status, "confirmed 0.2.2");

        // The user's own request installs a skipped version.
        world.Publish(binder, "0.2.3", world.ReleaseZip(binder, "0.2.3"));
        TestWorld.V2(binder, "check", ("force", true));
        ApplyV2(world, binder, "0.2.3");
        Check(Program.RollbackCore(binder).Ok, "rollback of 0.2.3");
        Same("0.2.3", Program.LoadConfig(binder)!.SkippedVersion, "0.2.3 skipped");
        var manual = Program.UpdateProductFromWindow(binder);
        Check(manual.Ok, $"update from the window: {manual.Code} {manual.Message}");
        Program.ExecuteOperation(binder, manual.State!.OperationId);
        Same("0.2.3", InstalledVersion(world, binder), "installed on request");
    }

    private static void ExpiredConfirmationRollback()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Connect(world, binder, "0.2.0");
        world.Publish(binder, "0.2.1", world.ReleaseZip(binder, "0.2.1"));
        var operationId = ApplyV2(world, binder, "0.2.1");

        // The browser never loaded the new build: a day later the update is
        // closed, but the copy of the working version stays for a rollback.
        world.Offset += TimeSpan.FromHours(25);
        var status = TestWorld.V2(binder, "status").GetProperty("operation");
        Same("failed", Text(status, "status"), "closed after a day");
        Same("CONFIRMATION_EXPIRED", Text(status, "errorCode"), "expiry code");
        Same(true, Flag(status, "canRollback"), "rollback still offered");
        var copy = Program.GetRecoveryPath(binder, world.Folder(binder), operationId);
        Check(Directory.Exists(copy), "the copy is kept");
        Same("0.2.0", Journal(binder).LastWorking?.Version, "the journal names the last working version");
        Check(!Directory.Exists(Program.GetStagingPath(binder, world.Folder(binder), operationId)), "staging removed");

        // A late browser start still confirms.
        var late = TestWorld.V2(binder, "confirm", ("operationId", operationId), ("version", "0.2.1"), ("proof", ConfirmNonce(world, binder)));
        Same("succeeded", Text(late, "status"), "late confirmation");
        Check(!Directory.Exists(copy), "the copy goes once the new version is confirmed");

        world.Publish(binder, "0.2.2", world.ReleaseZip(binder, "0.2.2"));
        TestWorld.V2(binder, "check", ("force", true));
        ApplyV2(world, binder, "0.2.2");
        world.Offset += TimeSpan.FromHours(25);
        TestWorld.V2(binder, "status");
        var rolledBack = Program.RollbackCore(binder);
        Check(rolledBack.Ok, $"rollback after expiry: {rolledBack.Code} {rolledBack.Message}");
        Same("0.2.1", InstalledVersion(world, binder), "back to the confirmed version");
    }

    private static void FeedRules()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Connect(world, binder, "0.2.0");
        var zip = world.ReleaseZip(binder, "0.2.1");

        void Rejected(string what, RSA? signer = null, Action<Dictionary<string, object?>>? change = null, string error = "FEED_INVALID")
        {
            world.Publish(binder, "0.2.1", zip, signer, change);
            var answer = TestWorld.V2(binder, "check", ("force", true));
            Same(error, Text(answer, "feedError"), what);
            Check(Text(answer, "latestVersion") is null, what + ": no version is offered");
            Same(false, Flag(answer, "updateAvailable"), what + ": no update");
        }
        Rejected("Binder feed signed with the MovieList key", signer: world.MovieListRsa);
        Rejected("Binder feed signed with the hub key", signer: world.HubRsa);
        Rejected("Binder feed naming MovieList", change: feed => feed["productId"] = "movielist");
        Rejected("Binder feed with the MovieList extension id", change: feed => feed["extensionId"] = Products.MovieList.ExtensionId);
        Rejected("Binder feed with an unknown key id", change: feed => feed["keyId"] = "binder-9");
        Rejected("schema 1 feed for Binder", change: feed => feed["schemaVersion"] = 1);
        Rejected("archive from another repository", change: feed => feed["assetUrl"] = "https://github.com/F1x-hub/MovieListExtension/releases/download/v0.2.1/Binder-extension-0.2.1.zip");
        Rejected("archive under another name", change: feed => feed["assetName"] = "MovieList-extension-0.2.1.zip");
        Rejected("pre-release version", change: feed => feed["version"] = "0.2.1-beta");
        Rejected("the mirror of another product", change: feed => feed["assetUrls"] = new[] { feed["assetUrl"], Products.MovieList.MirrorAssetUrl });
        Rejected("release for a newer hub", change: feed => feed["minHubVersion"] = "9.0.0", error: "HUB_TOO_OLD");
        Same("9.0.0", Text(TestWorld.V2(binder, "check", ("force", true)), "requiredHubVersion"), "the answer names the hub version needed");
        Refused(TestWorld.V2(binder, "apply", ("operationId", Guid.NewGuid().ToString("D")), ("proof", ReadProof(world, binder))), "HUB_TOO_OLD", "apply of a release for a newer hub");

        // A good feed, then an outage: the last answer comes back marked stale.
        world.Publish(binder, "0.2.1", zip);
        var good = TestWorld.V2(binder, "check", ("force", true));
        Same("0.2.1", Text(good, "latestVersion"), "good feed");
        var requests = FeedServer.Hits.Values.Sum();
        TestWorld.V2(binder, "check");
        Same(requests, FeedServer.Hits.Values.Sum(), "a fresh answer is not asked for again");
        FeedServer.Remove(binder.LatestRoot + "update.json");
        world.Offset += TimeSpan.FromMinutes(31);
        var stale = TestWorld.V2(binder, "check");
        Same(true, Flag(stale, "stale"), "stale answer");
        Same("0.2.1", Text(stale, "latestVersion"), "last known version");
        Same("HTTP_404", Text(stale, "feedError"), "feed error");

        // The executor verifies the stored feed again before it touches the folder.
        world.Publish(binder, "0.2.1", zip);
        var config = Program.LoadConfig(binder)!;
        var forged = world.Publish(binder, "0.2.1", zip, signer: world.MovieListRsa);
        var metadata = JsonSerializer.Deserialize<Program.UpdateMetadata>(forged.Text, Program.JsonOptions)!;
        metadata.AssetUrls = [metadata.AssetUrl];
        var started = Program.StartApplyCore(binder, config, Guid.NewGuid(), forged.Text, forged.Signature, metadata);
        Check(started.Ok, "the journal accepts what the caller verified");
        Program.ExecuteOperation(binder, started.State!.OperationId);
        Same("failed", Journal(binder).Status, "the executor refuses a feed with a foreign signature");
        Same("0.2.0", InstalledVersion(world, binder), "the folder was not touched");
    }

    private static void BinderMirror()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Check(binder.MirrorLatestRoot is not null && binder.MirrorAssetUrl is not null, "Binder has a mirror");
        Check(binder.MirrorAssetUrl!.StartsWith(binder.MirrorLatestRoot!, StringComparison.Ordinal), "the archive lies under the mirror root");
        Check(Products.All.Select(product => product.MirrorLatestRoot).Distinct().Count() == Products.All.Count, "mirrors differ");
        Connect(world, binder, "0.2.0");
        var zip = world.ReleaseZip(binder, "0.2.1");
        var published = world.Publish(binder, "0.2.1", zip, change: feed => feed["assetUrls"] = new[] { feed["assetUrl"], binder.MirrorAssetUrl });

        // GitHub does not answer: only the mirror has the release.
        void OnlyMirror(string text, string signature)
        {
            FeedServer.Files.Clear();
            FeedServer.Put(binder.MirrorLatestRoot + "update.json", text);
            FeedServer.Put(binder.MirrorLatestRoot + "update.json.sig", signature);
            FeedServer.Put(binder.MirrorAssetUrl, zip);
        }

        // The mirror is trusted no more than GitHub: the signature decides.
        var forged = world.Publish(binder, "0.2.1", zip, signer: world.MovieListRsa);
        OnlyMirror(forged.Text, forged.Signature);
        var refused = TestWorld.V2(binder, "check", ("force", true));
        Same("FEED_INVALID", Text(refused, "feedError"), "a mirror feed with a foreign signature");
        Check(Text(refused, "latestVersion") is null, "a forged mirror feed offers no version");

        OnlyMirror(published.Text, published.Signature);
        var check = TestWorld.V2(binder, "check", ("force", true));
        Same("0.2.1", Text(check, "latestVersion"), "the feed came from the mirror");
        Same(false, Flag(check, "stale"), "a mirror answer is a fresh answer");
        Same(true, Flag(check, "updateAvailable"), "update offered from the mirror");
        ApplyV2(world, binder, "0.2.1");
        Same("awaiting_confirmation", Journal(binder).Status, "the update from the mirror was applied");
        Same("0.2.1", InstalledVersion(world, binder), "the archive came from the mirror");
    }

    private static void ForeignArchives()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Connect(world, binder, "0.2.0");

        void Fails(string what, byte[] zip)
        {
            world.Publish(binder, "0.2.1", zip);
            TestWorld.V2(binder, "check", ("force", true));
            ApplyV2(world, binder, "0.2.1");
            var state = Journal(binder);
            Same("failed", state.Status, what);
            Same("EXECUTION_FAILED", state.ErrorCode, what + ": code");
            Same("0.2.0", InstalledVersion(world, binder), what + ": the folder was not touched");
            Check(File.ReadAllText(Path.Combine(world.Folder(binder), "background.js")).Contains("0.2.0"), what + ": files intact");
            Check(!Directory.Exists(Path.Combine(Program.WorkRoot(binder, world.Folder(binder)), "staging", state.OperationId)), what + ": staging removed");
            Check(world.RunOnceValue("!" + binder.RunOnceName) is null, what + ": RunOnce entry removed");
        }
        Fails("Binder archive with the MovieList mark", world.ReleaseZip(binder, "0.2.1", markProduct: "movielist"));
        Fails("Binder archive without a mark", world.ReleaseZip(binder, "0.2.1", mark: false));
        Fails("Binder archive with the MovieList key", world.ReleaseZip(binder, "0.2.1", manifestKey: TestWorld.MovieListManifestKey));
        Fails("archive of another version", world.ReleaseZip(binder, "0.2.2"));
        Fails("archive that brings a folder proof", world.ReleaseZip(binder, "0.2.1", extra: ("hub-proof-0123456789abcdef.json", "{\"nonce\":\"x\"}")));
        Fails("archive that escapes its folder", world.ReleaseZip(binder, "0.2.1", extra: ("../outside.js", "x")));
        Check(!File.Exists(Path.Combine(Program.WorkRoot(binder, world.Folder(binder)), "outside.js")), "nothing was written outside staging");

        // MovieList archives carry no mark, but a mark of another product is still refused.
        using var second = new TestWorld();
        var movieList = Products.MovieList;
        Connect(second, movieList, "1.6.1");
        var marked = second.ReleaseZip(movieList, "1.6.2", markProduct: "binder");
        var release = second.Publish(movieList, "1.6.2", marked);
        var applied = TestWorld.V1("apply", ("operationId", Guid.NewGuid().ToString("D")), ("metadataText", release.Text), ("signature", release.Signature));
        Same(true, Flag(applied, "success"), "v1 apply accepted");
        Program.ExecuteOperation(movieList, Text(applied, "operationId")!);
        Same("failed", Journal(movieList).Status, "MovieList archive with the Binder mark");
        Same("1.6.1", InstalledVersion(second, movieList), "MovieList folder was not touched");
    }

    private static void ArchiveNames()
    {
        using var world = new TestWorld();
        var file = Path.Combine(world.Root, "archive.zip");

        void Accepted(string what, params (string, string)[] entries)
        {
            File.WriteAllBytes(file, TestWorld.Zip(entries));
            try { Program.ValidateArchive(file); checks++; }
            catch (InvalidDataException error) { throw new Exception($"Hub test failed: {what} was refused: {error.Message}"); }
        }
        void Refuses(string what, params (string, string)[] entries)
        {
            File.WriteAllBytes(file, TestWorld.Zip(entries));
            try { Program.ValidateArchive(file); }
            catch (InvalidDataException) { checks++; return; }
            throw new Exception("Hub test failed: archive accepted: " + what);
        }

        Accepted("an ordinary archive", ("manifest.json", "{}"), ("assets/", ""), ("assets/app.js", "x"), ("_locales/ru/messages.json", "{}"),
            ("icons/icon 128.png", "x"), ("a.b.c/d.e", "x"), ("конфиг/файл.json", "{}"));
        Refuses("parent folder", ("../x.js", "x"));
        Refuses("parent folder inside", ("a/../../x.js", "x"));
        Refuses("absolute path", ("/x.js", "x"));
        Refuses("backslash parent", ("..\\x.js", "x"));
        Refuses("drive letter", ("C:/x.js", "x"));
        Refuses("alternate data stream", ("app.js:hidden", "x"));
        Refuses("trailing dot", ("app.js.", "x"));
        Refuses("trailing space", ("app.js ", "x"));
        Refuses("folder with a trailing dot", ("lib./app.js", "x"));
        Refuses("folder with a trailing space", ("lib /app.js", "x"));
        Refuses("reserved name", ("CON", "x"));
        Refuses("reserved name with an extension", ("nul.txt", "x"));
        Refuses("reserved name as a folder", ("aux/app.js", "x"));
        Refuses("reserved device", ("COM1.js", "x"));
        Refuses("same name in another case", ("A.js", "x"), ("a.js", "y"));
        Refuses("same folder in another case", ("Lib/a.js", "x"), ("lib/A.JS", "y"));
        Refuses("file and folder with one name", ("a", "x"), ("a/b.js", "y"));
        Refuses("wildcard", ("a*.js", "x"));
        Refuses("control character", ("a\u0001.js", "x"));
        Refuses("empty segment", ("a//b.js", "x"));
        Refuses("folder proof at the root", ("hub-proof-0123456789abcdef.json", "{}"));
        Refuses("folder proof in another case", ("HUB-PROOF-0123456789abcdef.json", "{}"));
        Refuses("name longer than 255", (new string('a', 256) + ".js", "x"));
        Refuses("no entries");

        File.WriteAllBytes(file, TestWorld.Zip([("link", "target")], entry => entry.ExternalAttributes = unchecked((int)0xA1FF0000)));
        try { Program.ValidateArchive(file); throw new Exception("Hub test failed: archive accepted: symbolic link"); }
        catch (InvalidDataException) { checks++; }

        // A long path inside the archive is extracted and moved as a whole.
        var deep = string.Join('/', Enumerable.Repeat("folder-with-a-long-name", 12)) + "/file.js";
        Accepted("a path longer than 260 characters", ("manifest.json", "{}"), (deep, "x"));
    }

#if !HUB_MAC
    private static void FolderRulesChecks()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        var movieList = Products.MovieList;

        string Code(Product product, string path, FolderUse use = FolderUse.Connect) =>
            FolderRules.Check(world.Env, product, path, use, Program.OtherProductFolders(product))?.Code ?? "";
        string Extension(string relative, string key = TestWorld.BinderManifestKey, Action<Dictionary<string, object?>>? change = null)
        {
            var folder = Path.Combine(world.Root, relative);
            TestWorld.WriteExtension(folder, key, "0.2.0", change);
            return folder;
        }

        Same("", Code(binder, Extension(@"good\Extension")), "an ordinary folder");
        Same("", Code(binder, Extension(@"Папка с пробелами\Расширение")), "Cyrillic and spaces");
        Same("FOLDER_PATH_INVALID", Code(binder, @"relative\folder"), "relative path");
        Same("FOLDER_PATH_INVALID", Code(binder, ""), "empty path");
        Same("FOLDER_NETWORK", Code(binder, @"\\server\share\Extension"), "network share");
        Same("FOLDER_PROTECTED", Code(binder, Path.GetPathRoot(world.Root)!), "drive root");
        Same("FOLDER_MISSING", Code(binder, Path.Combine(world.Root, "missing")), "missing folder");
        Same("", Code(binder, Path.Combine(world.Root, "missing"), FolderUse.Fresh), "a missing folder for a first install");
        Same("FOLDER_PROTECTED", Code(binder, world.Env.UserProfile), "the whole profile");
        Same("FOLDER_PROTECTED", Code(binder, world.Env.Desktop), "the whole desktop");
        Same("FOLDER_PROTECTED", Code(binder, world.Env.Downloads!), "the whole Downloads folder");
        Same("FOLDER_PROTECTED", Code(binder, world.Root), "a folder that contains the profile");
        Same("", Code(binder, Extension(@"profile\Downloads\Binder")), "a folder inside Downloads");
        Same("FOLDER_PROTECTED", Code(binder, Extension(@"AppData\Local\ExtensionHub\ext")), "inside the hub folder");
        Same("FOLDER_PROTECTED", Code(binder, Extension(@"AppData\Local\MovieListExtensionUpdater\ext")), "inside the folder of hubs 1.x");
        Same("FOLDER_PROTECTED", Code(binder, Path.Combine(world.Env.Windows, "Temp")), "inside Windows");
        Same("FOLDER_ONEDRIVE", Code(binder, Extension(@"OneDrive\Binder")), "inside OneDrive");
        Same("FOLDER_NO_MANIFEST", Code(binder, Directory.CreateDirectory(Path.Combine(world.Root, "empty")).FullName), "no manifest");
        Same("", Code(binder, Path.Combine(world.Root, "empty"), FolderUse.Fresh), "an empty folder for a first install");
        File.WriteAllText(Path.Combine(world.Root, "empty", "notes.txt"), "x");
        Same("FOLDER_NOT_EMPTY", Code(binder, Path.Combine(world.Root, "empty"), FolderUse.Fresh), "a folder with other files for a first install");
        Same("FOLDER_NO_KEY", Code(binder, Extension(@"nokey\Extension", change: manifest => manifest.Remove("key"))), "manifest without a key");
        Same("FOLDER_NO_KEY", Code(binder, Extension(@"badkey\Extension", key: "not base64!")), "damaged key");
        Same("FOLDER_WRONG_EXTENSION", Code(binder, Extension(@"movielist\Extension", TestWorld.MovieListManifestKey)), "MovieList in the Binder card");
        Same("FOLDER_WRONG_EXTENSION", Code(movieList, Extension(@"binder2\Extension")), "Binder in the MovieList card");
        Same("FOLDER_DEV_BUILD", Code(binder, Extension(@"repo\.output\chrome-mv3-dev")), "WXT dev output");
        Same("FOLDER_DEV_BUILD", Code(binder, Extension(@"dev\Extension", change: manifest =>
            manifest["commands"] = new Dictionary<string, object> { ["wxt:reload-extension"] = new { description = "Reload" } })), "dev manifest");
        Same("FOLDER_DEV_BUILD", Code(binder, Extension(@"dev2\Extension", change: manifest =>
            manifest["content_security_policy"] = new { extension_pages = "script-src 'self' http://localhost:3127" })), "dev server in the CSP");
        Directory.CreateDirectory(Path.Combine(world.Root, "checkout", ".git"));
        Same("FOLDER_GIT", Code(binder, Extension(@"checkout\dist\Extension")), "inside a Git checkout");
        var nested = Extension(@"outer\Extension");
        TestWorld.WriteExtension(Path.Combine(nested, "vendor", "other"), TestWorld.MovieListManifestKey, "1.0.0");
        Same("FOLDER_NESTED_EXTENSION", Code(binder, nested), "another extension inside");
        File.WriteAllText(Path.Combine(world.Root, "file.txt"), "x");
        Same("FOLDER_PATH_INVALID", Code(binder, Path.Combine(world.Root, "file.txt")), "a file");

        // A junction would make the hub move something else than the user sees.
        var target = Extension(@"real\Extension");
        var junction = Path.Combine(world.Root, "junction");
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe")
               {
                   UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                   ArgumentList = { "/d", "/c", "mklink", "/J", junction, Path.GetDirectoryName(target)! }
               })!)
        {
            mklink.WaitForExit(10000);
            Check(mklink.ExitCode == 0 && Directory.Exists(junction), "the junction was created");
        }
        Same("FOLDER_REPARSE", Code(binder, Path.Combine(junction, "Extension")), "a path through a junction");
        var inside = Extension(@"withlink\Extension");
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe")
               {
                   UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                   ArgumentList = { "/d", "/c", "mklink", "/J", Path.Combine(inside, "linked"), Path.GetDirectoryName(target)! }
               })!)
            mklink.WaitForExit(10000);
        Same("FOLDER_REPARSE", Code(binder, inside), "a junction inside the folder");
        Directory.Delete(Path.Combine(inside, "linked"));
        Directory.Delete(junction);

        // Two products never share or nest folders.
        Connect(world, binder, "0.2.0");
        Same("FOLDER_OTHER_PRODUCT", Code(movieList, world.Folder(binder)), "the folder of another product");
        Same("FOLDER_OTHER_PRODUCT", Code(movieList, Path.Combine(world.Folder(binder), "sub"), FolderUse.Fresh), "inside the folder of another product");
        Same("FOLDER_OTHER_PRODUCT", Code(movieList, Path.GetDirectoryName(world.Folder(binder))!, FolderUse.Fresh), "around the folder of another product");
        // The same folder under its short name is still the same folder.
        var shortName = ShortPath(world.Folder(binder));
        if (!string.Equals(shortName, world.Folder(binder), StringComparison.OrdinalIgnoreCase))
            Same("FOLDER_OTHER_PRODUCT", Code(movieList, shortName), "the folder of another product under its short name");
        Refused(JsonSerializer.SerializeToElement(new { ok = false, errorCode = Program.ConnectFolder(movieList, world.Folder(binder)).Code }),
            "FOLDER_OTHER_PRODUCT", "connecting the Binder folder to MovieList");
        Check(Program.LoadConfig(movieList) is null, "MovieList stays unconnected");
    }
#endif

    private static void FirstInstallFolder()
    {
        using var world = new TestWorld();
        var movieList = Products.MovieList;
        world.Publish(movieList, "1.8.4", world.ReleaseZip(movieList, "1.8.4"));

        // A folder with the user's own files: nothing is written among them,
        // and the answer does not send a new user looking for manifest.json.
        var games = Directory.CreateDirectory(Path.Combine(world.Root, "Games")).FullName;
        File.WriteAllText(Path.Combine(games, "save.txt"), "x");
        Same("FOLDER_NOT_EMPTY", Program.InstallProduct(movieList, games).Code, "installing among other files");
        Check(Program.LoadConfig(movieList) is null, "a refused folder is not connected");

        string Target(string folder)
        {
            var result = Program.InstallTarget(movieList, folder, out var path);
            return result.Ok ? path : result.Code!;
        }
        var own = movieList.DefaultFolder.Split(Path.DirectorySeparatorChar)[0];
        Same(Path.Combine(games, own), Target(games), "a folder with files: the extension gets its own folder in it");
#if HUB_MAC
        Same("Screening", own, "its name on a Mac");
        Same("FOLDER_CONSENT", Target(world.Env.Downloads!), "the whole Downloads folder");
#else
        Same("MovieList", own, "its name on Windows");
        Same(Path.Combine(world.Env.Downloads!, "MovieList"), Target(world.Env.Downloads!), "the whole Downloads folder");
#endif
        var empty = Directory.CreateDirectory(Path.Combine(world.Root, "Моя папка")).FullName;
        Same(empty, Target(empty), "an empty folder is used itself");
        Same("FOLDER_ONEDRIVE", Target(world.CloudFolder), "OneDrive is refused before the install");
        Same("FOLDER_PATH_INVALID", Target(""), "no folder");
        Check(!Directory.Exists(Path.Combine(games, own)), "choosing a folder creates nothing");

        var target = Target(games);
        var started = Program.InstallProduct(movieList, target);
        Check(started.Ok, "the install into the chosen folder starts: " + started.Message);
        Program.ExecuteOperation(movieList, started.State!.OperationId);
        Same("succeeded", Journal(movieList).Status, "the first install");
        Same("1.8.4", Program.ReadCurrentManifestVersion(target)?.ToString(), "manifest.json lies directly in the folder Chrome is given");
        Check(File.Exists(Path.Combine(games, "save.txt")), "the user's files stay");
        Same(target, Target(target), "a folder that already holds the extension is used itself");
        Same(target, Program.LoadConfig(movieList)!.ExtensionPath, "the chosen folder is connected");
    }

#if !HUB_MAC
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, uint size);

    private static string ShortPath(string path)
    {
        var buffer = new StringBuilder(1024);
        var length = GetShortPathNameW(path, buffer, (uint)buffer.Capacity);
        return length == 0 || length >= buffer.Capacity ? path : buffer.ToString();
    }
#endif

    private static void ForeignState()
    {
        using var world = new TestWorld();
        var movieList = Products.MovieList;
        var folder = world.Folder(Products.Binder);
        TestWorld.WriteExtension(folder, TestWorld.BinderManifestKey, "0.2.0");

        // A hub 1.x let any extension with a key into the MovieList slot.
        Directory.CreateDirectory(Program.StateDir(movieList));
        File.WriteAllText(Program.ConfigPath(movieList), JsonSerializer.Serialize(new
        {
            extensionPath = folder, extensionId = Products.Binder.ExtensionId, setupVersion = "1.2.2", hostVersion = "1.2.2"
        }));
        File.WriteAllText(Program.JournalPath(movieList), JsonSerializer.Serialize(new
        {
            operationId = Guid.NewGuid().ToString("D"), status = "replacing", version = "9.9.9", installPath = folder,
            startedAt = DateTimeOffset.UtcNow.AddHours(-2), lastProgressAt = DateTimeOffset.UtcNow.AddHours(-2), executorPid = 0,
            recoveryPath = Path.Combine(world.Root, "ext", "binder", ".movielist-updater", "recovery", Guid.NewGuid().ToString("D"))
        }));
        Check(Program.LoadConfig(movieList) is null, "a config of another extension is not MovieList's");
        Check(Program.HasForeignConfig(movieList), "the foreign config is noticed");
        Check(Program.OtherProductFolders(Products.Binder).Count == 0, "a foreign config claims no folder");

        // The host answers as if MovieList were not connected and follows nothing.
        var hello = TestWorld.V2(movieList, "hello");
        Same(false, Flag(hello, "connected"), "v2: not connected");
        Same(true, Flag(hello, "foreignState"), "v2: foreign state reported");
        Same("0.2.0", Program.ReadCurrentManifestVersion(folder)?.ToString(), "the folder was not touched");
        Check(Directory.Exists(folder), "the folder exists");

        using (var locks = Program.TakeEverything(TimeSpan.Zero, TimeSpan.Zero))
            Check(Program.QuarantineForeignState(movieList), "foreign state moved aside");
        Check(!File.Exists(Program.ConfigPath(movieList)) && !File.Exists(Program.JournalPath(movieList)), "state files left their places");
        Same(2, Directory.GetFiles(Program.QuarantineDir(movieList)).Length, "both files are kept in quarantine");
        Check(Program.HasQuarantine(movieList), "quarantine is reported");

        // The same folder then connects to Binder, where it belongs.
        Check(Program.ConnectFolder(Products.Binder, folder).Ok, "the folder connects to Binder");
    }

    private static void Journals()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Connect(world, binder, "0.2.0");
        var config = Program.LoadConfig(binder)!;
        var journal = Program.JournalPath(binder);

        // Empty file: an unreadable journal is never "no operation".
        File.WriteAllText(journal, "");
        Check(Program.ReadJournal(binder).Unreadable, "empty journal is unreadable");
        Same("recovery_required", Program.ViewJournal(binder, config)?.Status, "a reader sees recovery_required");
        Refused(JsonSerializer.SerializeToElement(new { ok = false, errorCode = Program.Uninstall().Code }), "PRODUCT_BUSY", "uninstall with an unreadable journal");
        Check(world.Registered(binder).All(link => link.Executable is not null), "the registration survived the refused uninstall");
        Program.MaintainProduct(binder, config);
        var repaired = Journal(binder);
        Same("failed", repaired.Status, "nothing was moved: the lost operation is closed");
        Same(Program.JournalUnreadable, repaired.ErrorCode, "repair code");
        Check(Directory.GetFiles(Program.QuarantineDir(binder), "operation-*.json").Length == 1, "the damaged journal is kept");
        Same("0.2.0", InstalledVersion(world, binder), "the folder was not touched");

        // Damaged while replacing, with a readable backup: the disk decides.
        var operationId = Guid.NewGuid().ToString("D");
        var copy = Program.GetRecoveryPath(binder, world.Folder(binder), operationId);
        Program.WriteJournal(journal, new Program.OperationState
        {
            OperationId = operationId, Status = "downloading", Version = "0.2.1", InstallPath = world.Folder(binder),
            StartedAt = world.Env.Now(), LastProgressAt = world.Env.Now(), ProductId = binder.Id
        });
        Program.WriteJournal(journal, new Program.OperationState
        {
            OperationId = operationId, Status = "replacing", Version = "0.2.1", InstallPath = world.Folder(binder),
            StartedAt = world.Env.Now(), LastProgressAt = world.Env.Now(), ProductId = binder.Id, RecoveryPath = copy
        });
        Check(File.Exists(journal + ".bak"), "the journal keeps a backup");
        // The window reads the journal at the moment the updater writes it.
        var reader = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = Task.Delay(300).ContinueWith(_ => reader.Dispose());
        Program.WriteJournal(journal, Program.ReadJson<Program.OperationState>(journal)!);
        Same("replacing", Journal(binder).Status, "a journal is written while someone reads it");
        // The executor died after it moved the folder away.
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        Directory.Move(world.Folder(binder), copy);
        File.WriteAllText(journal, "{\"operationId\":");
        Same("recovery_required", Program.ViewJournal(binder, config)?.Status, "damaged journal: recovery_required");
        Refused(TestWorld.V2(binder, "apply", ("operationId", Guid.NewGuid().ToString("D")), ("proof", "x")), "FEED_UNAVAILABLE", "no feed, no update");
        Program.MaintainProduct(binder, config);
        Same("0.2.0", InstalledVersion(world, binder), "the previous version was put back");
        Check(!Directory.Exists(copy), "the copy was moved back, not duplicated");
        Check(Journal(binder).Status is "failed", "the interrupted update is closed: " + Journal(binder).Status);

        // A journal written for another product is not followed.
        Program.WriteJournal(journal, new Program.OperationState
        {
            OperationId = Guid.NewGuid().ToString("D"), Status = "succeeded", Version = "0.2.0", InstallPath = world.Folder(binder), ProductId = "movielist"
        });
        Check(Program.ReadJournal(binder).Unreadable, "a journal of another product is unreadable");
        TryDelete(journal);
        TryDelete(journal + ".bak");

        // No journal, but a copy next to the live folder: the user decides.
        var orphan = Program.GetRecoveryPath(binder, world.Folder(binder), Guid.NewGuid().ToString("D"));
        TestWorld.WriteExtension(orphan, TestWorld.BinderManifestKey, "0.1.9");
        var seen = Program.ViewJournal(binder, config);
        Same("recovery_required", seen?.Status, "an orphan copy needs a decision");
        Same(true, seen?.Manual, "manual recovery");
        Check(!File.Exists(journal), "a reader writes nothing");
        Program.MaintainProduct(binder, config);
        Same("recovery_required", Journal(binder).Status, "the orphan copy is journaled");
        Same("0.2.0", InstalledVersion(world, binder), "the live folder is not replaced without the user");
        Refused(TestWorld.V2(binder, "status").GetProperty("operation") is var view && Text(view, "status") == "recovery_required"
            ? JsonSerializer.SerializeToElement(new { ok = false, errorCode = "RECOVERY_REQUIRED" }) : default, "RECOVERY_REQUIRED", "status reports the pending recovery");
        var kept = Program.ResolveManualRecovery(binder, restoreCopy: false);
        Check(kept.Ok, $"keep the current folder: {kept.Code}");
        Same("RECOVERY_DISMISSED", Journal(binder).ErrorCode, "the recovery was dismissed");
        Same("0.2.0", InstalledVersion(world, binder), "the current folder stays");

        // The other choice: the copy comes back.
        TryDelete(journal);
        TryDelete(journal + ".bak");
        orphan = Program.GetRecoveryPath(binder, world.Folder(binder), Guid.NewGuid().ToString("D"));
        TestWorld.WriteExtension(orphan, TestWorld.BinderManifestKey, "0.1.9");
        Program.MaintainProduct(binder, config);
        var restored = Program.ResolveManualRecovery(binder, restoreCopy: true);
        Check(restored.Ok, $"restore the copy: {restored.Code} {restored.Message}");
        Same("0.1.9", InstalledVersion(world, binder), "the copy was restored");

        // A journal that names a folder the hub never created is not followed.
        var outside = Path.Combine(world.Root, "precious");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "data.txt"), "keep");
        Program.WriteJournal(journal, new Program.OperationState
        {
            OperationId = Guid.NewGuid().ToString("D"), Status = "replacing", Version = "0.2.1", InstallPath = world.Folder(binder),
            StartedAt = world.Env.Now().AddHours(-1), LastProgressAt = world.Env.Now().AddHours(-1), ProductId = binder.Id, RecoveryPath = outside
        });
        Program.MaintainProduct(binder, config);
        Check(File.Exists(Path.Combine(outside, "data.txt")), "a folder outside recovery\\ is never moved or deleted");
        Same("0.1.9", InstalledVersion(world, binder), "the live folder stays");

        // Every journal a hub 1.x could leave is readable.
        using var second = new TestWorld();
        var movieList = Products.MovieList;
        Directory.CreateDirectory(Program.StateDir(movieList));
        foreach (var status in new[] { "queued", "downloading", "replacing", "awaiting_confirmation", "succeeded", "failed", "recovery_required" })
        {
            File.WriteAllText(Program.JournalPath(movieList), JsonSerializer.Serialize(new
            {
                operationId = Guid.NewGuid().ToString("D"), status, version = "1.6.2", installPath = second.Folder(movieList),
                startedAt = DateTimeOffset.UtcNow, lastProgressAt = DateTimeOffset.UtcNow, executorPid = 1234, cleanupPending = false
            }));
            var read = Program.ReadJournal(movieList);
            Check(!read.Unreadable && read.State?.Status == status && read.State.Version == "1.6.2", "1.x journal with status " + status);
        }
    }

    private static void TryDelete(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private static void Locks()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        var movieList = Products.MovieList;
        Connect(world, binder, "0.2.0");
        Connect(world, movieList, "1.6.1");
        world.Publish(binder, "0.2.1", world.ReleaseZip(binder, "0.2.1"));
        TestWorld.V2(binder, "check");

        // MovieList is being replaced by another process: Binder still updates.
        using (new OtherProcessLock(() => Program.TakeProduct(movieList, TimeSpan.FromSeconds(5))))
        {
            using (var busy = Program.TryProduct(movieList)) Check(!busy.Held, "the MovieList lock is held elsewhere");
            using (var everything = Program.TakeEverything(TimeSpan.Zero, TimeSpan.Zero)) Check(!everything.Held, "self-update waits for every product");
            Refused(JsonSerializer.SerializeToElement(new { ok = false, errorCode = Program.Uninstall().Code }), "UPDATE_IN_PROGRESS", "uninstall while a product is busy");
            Refused(TestWorld.V1("confirm", ("operationId", Guid.NewGuid().ToString("D")), ("version", "1.6.2")), "UPDATE_IN_PROGRESS", "v1 confirm while MovieList is busy");
            var operationId = ApplyV2(world, binder, "0.2.1");
            Same("awaiting_confirmation", Journal(binder).Status, "Binder was replaced meanwhile");
            TestWorld.V2(binder, "confirm", ("operationId", operationId), ("version", "0.2.1"), ("proof", ConfirmNonce(world, binder)));
            Same("succeeded", Journal(binder).Status, "Binder was confirmed meanwhile");
        }

        // Binder busy: the same request for Binder waits, MovieList does not.
        using (new OtherProcessLock(() => Program.TakeProduct(binder, TimeSpan.FromSeconds(5))))
        {
            Refused(TestWorld.V2(binder, "bind", ("proof", "x")), "UPDATE_IN_PROGRESS", "bind while Binder is busy");
            Refused(TestWorld.V2(binder, "confirm", ("operationId", Guid.NewGuid().ToString("D")), ("version", "0.2.1"), ("proof", "x")),
                "UPDATE_IN_PROGRESS", "confirm while Binder is busy");
            using var free = Program.TryProduct(movieList);
            Check(free.Held, "MovieList is free while Binder is busy");
        }

        // The gate (self-update, migration, uninstall) stops every new replacement.
        using (new OtherProcessLock(() => Program.TakeGate(TimeSpan.FromSeconds(5))))
        {
            var release = world.Publish(movieList, "1.6.2", world.ReleaseZip(movieList, "1.6.2"));
            var applied = TestWorld.V1("apply", ("operationId", Guid.NewGuid().ToString("D")), ("metadataText", release.Text), ("signature", release.Signature));
            Refused(applied, "UPDATE_IN_PROGRESS", "v1 apply while the gate is held");
            Refused(JsonSerializer.SerializeToElement(new { ok = false, errorCode = Program.ConnectFolder(binder, world.Folder(binder)).Code }),
                "UPDATE_IN_PROGRESS", "connect while the gate is held");
            // Reading never needs the gate.
            Same(true, Flag(TestWorld.V2(binder, "status"), "ok"), "status while the gate is held");
            Same(true, Flag(TestWorld.V1("status"), "success"), "v1 status while the gate is held");
        }
        Check(Program.ReadJournal(movieList).State is null, "nothing was started for MovieList");
    }

    private static void MovieListV1Cycle()
    {
        using var world = new TestWorld();
        var movieList = Products.MovieList;
        Connect(world, movieList, "1.6.1");

        var status = TestWorld.V1("status");
        Same(true, Flag(status, "success"), "v1 status");
        Same(Program.UpdaterVersion, Text(status, "updaterVersion"), "updaterVersion is the hub version");
        Same(1, status.GetProperty("componentCapabilities").GetProperty("protocolVersion").GetInt32(), "component protocol stays 1");
        Same(true, Flag(status.GetProperty("componentCapabilities"), "signedCatalog"), "signedCatalog stays true");
        Same(true, Flag(status.GetProperty("components").GetProperty("updater"), "installed"), "the hub counts as installed");

        var release = world.Publish(movieList, "1.6.2", world.ReleaseZip(movieList, "1.6.2"));
        var operationId = Guid.NewGuid().ToString("D");
        Refused(TestWorld.V1("apply", ("operationId", operationId), ("metadataText", release.Text), ("signature", TestWorld.Sign(world.BinderRsa, release.Text))),
            "UPDATE_SIGNATURE_INVALID", "MovieList feed signed with the Binder key");
        var applied = TestWorld.V1("apply", ("operationId", operationId), ("metadataText", release.Text), ("signature", release.Signature));
        Same(true, Flag(applied, "success"), "v1 apply");
        var spawned = world.Spawned[^1];
        Check(spawned[1] == "--execute" && spawned[2] == "movielist" && spawned[3] == operationId, "executor arguments name the product");
        StartsAfterCrash(world, "!" + movieList.RunOnceName, $"--recover movielist {operationId}", "RunOnce recovery entry");
        Program.ExecuteOperation(movieList, operationId);
        Same("1.6.2", InstalledVersion(world, movieList), "new version on disk");
        Same("awaiting_confirmation", Text(TestWorld.V1("status").GetProperty("operation"), "status"), "v1 status shows the waiting update");
        // v1 has no folder proof: the old client confirms as it always did.
        var confirmed = TestWorld.V1("confirm", ("operationId", operationId), ("version", "1.6.2"));
        Same(true, Flag(confirmed, "success"), "v1 confirm");
        Same("succeeded", Journal(movieList).Status, "confirmed");
        Check(Directory.GetFiles(world.Folder(movieList), "hub-proof-*").Length == 0, "no proof file is left in the MovieList folder");

        // A running hub update looks like the "updater" component to this client,
        // under the id the client sent, and holds extension updates back.
        var clientId = Guid.NewGuid().ToString("D");
        Program.WriteJournal(Program.SelfUpdateJournalPath, new Program.SelfUpdateState
        {
            OperationId = Guid.NewGuid().ToString("D"), ClientOperationId = clientId, Version = "9.0.0", Status = "downloading",
            StartedAt = world.Env.Now(), UpdatedAt = world.Env.Now(), Sha256 = new string('a', 64), Size = 10
        });
        var component = TestWorld.V1("status").GetProperty("componentOperation");
        Same("updater", Text(component, "componentId"), "self-update shown as the updater component");
        Same(clientId, Text(component, "operationId"), "under the client's operation id");
        Same("downloading", Text(component, "status"), "with its status");
        var next = world.Publish(movieList, "1.6.3", world.ReleaseZip(movieList, "1.6.3"));
        Refused(TestWorld.V1("apply", ("operationId", Guid.NewGuid().ToString("D")), ("metadataText", next.Text), ("signature", next.Signature)),
            "UPDATE_IN_PROGRESS", "v1 apply while the hub updates itself");
        Refused(TestWorld.V2(movieList, "apply", ("operationId", Guid.NewGuid().ToString("D")), ("proof", "x")), "HUB_UPDATING", "v2 apply while the hub updates itself");
        Refused(JsonSerializer.SerializeToElement(new { ok = false, errorCode = Program.ConnectFolder(movieList, world.Folder(movieList)).Code }),
            "HUB_UPDATING", "connect while the hub updates itself");

        // The worker died: once the hub is at that version or the journal is
        // stale, the client stops waiting.
        world.Offset += TimeSpan.FromMinutes(20);
        component = TestWorld.V1("status").GetProperty("componentOperation");
        Same("failed", Text(component, "status"), "a dead self-update is closed");
        Same("HUB_UPDATE_INTERRUPTED", Text(component, "errorCode"), "with a code");
        Same(clientId, Text(component, "operationId"), "still under the client's id");
        var dismissed = TestWorld.V1("dismiss_component", ("operationId", clientId));
        Same(true, Flag(dismissed, "success"), "the client can dismiss it");
    }

    private static void SelfUpdateFromFeed()
    {
        using (var keyless = new TestWorld(hubKey: false))
        {
            keyless.PublishHub("9.0.0", new string('b', 64), 1000);
            var refused = Program.StartSelfUpdateFromFeed(null, force: true);
            Same("HUB_FEED_UNAVAILABLE", refused.Code, "without a hub key nothing is installed");
            Same(0, FeedServer.Hits.Count, "and the network is not asked");
        }

        using var world = new TestWorld();
        var sha = new string('c', 64);
        world.PublishHub("9.0.0", sha, 1000, signer: world.MovieListRsa);
        Same("HUB_FEED_UNAVAILABLE", Program.StartSelfUpdateFromFeed(null, force: true).Code, "hub feed signed with the MovieList key");
        world.PublishHub("9.0.0", sha, 1000, change: feed => feed["hubId"] = "movielist");
        Same("HUB_FEED_UNAVAILABLE", Program.StartSelfUpdateFromFeed(null, force: true).Code, "hub feed of another product");
        world.PublishHub("9.0.0", sha, 1000, change: feed => feed["assetUrl"] = "https://github.com/F1x-hub/Binder/releases/download/v9.0.0/ExtensionHubSetup.exe");
        Same("HUB_FEED_UNAVAILABLE", Program.StartSelfUpdateFromFeed(null, force: true).Code, "hub file from another repository");

        world.PublishHub(Program.UpdaterVersion, sha, 1000);
        Same("HUB_UP_TO_DATE", Program.StartSelfUpdateFromFeed(null, force: true).Code, "the same version is not installed again");
        world.PublishHub("1.9.9", sha, 1000);
        Same("HUB_UP_TO_DATE", Program.StartSelfUpdateFromFeed(null, force: true).Code, "the hub is never downgraded");

        world.PublishHub("9.0.0", sha, 1000);
        // A folder being replaced right now holds the hub update back.
        Connect(world, Products.Binder, "0.2.0");
        Program.WriteJournal(Program.JournalPath(Products.Binder), new Program.OperationState
        {
            OperationId = Guid.NewGuid().ToString("D"), Status = "replacing", Version = "0.2.1", InstallPath = world.Folder(Products.Binder),
            StartedAt = world.Env.Now(), LastProgressAt = world.Env.Now(), ProductId = "binder"
        });
        Same("PRODUCT_BUSY", Program.StartSelfUpdateFromFeed(null, force: true).Code, "a running replacement holds the hub update back");
        // A product that only waits for the browser does not.
        Program.WriteJournal(Program.JournalPath(Products.Binder), new Program.OperationState
        {
            OperationId = Guid.NewGuid().ToString("D"), Status = "awaiting_confirmation", Version = "0.2.0", InstallPath = world.Folder(Products.Binder),
            StartedAt = world.Env.Now(), LastProgressAt = world.Env.Now(), ProductId = "binder"
        });

        var clientId = Guid.NewGuid().ToString("D");
        var answer = TestWorld.V2(Products.Binder, "hub_update", ("operationId", clientId));
        Same(true, Flag(answer, "ok"), "hub_update: " + Text(answer, "errorCode"));
        var state = Program.ReadSelfUpdate()!;
        Same("queued", state.Status, "self-update journal");
        Same("9.0.0", state.Version, "version");
        Same(clientId, state.ClientOperationId, "client id");
        Same("feed", state.Source, "source");
        var work = Path.Combine(world.Env.SelfUpdateRoot, state.OperationId);
        Check(File.Exists(Path.Combine(work, TestWorld.WorkerFile)), "the worker is a copy, so the hub never replaces its own image");
        var input = Program.ReadJson<Program.SelfUpdateInput>(Path.Combine(work, "input.json"))!;
        Check(input.HubFeedText.Contains("\"9.0.0\"") && input.AssetUrls.Count == 1 && input.AssetUrls[0].StartsWith(Program.HubReleasePrefix), "the worker gets the signed feed");
        var spawned = world.Spawned[^1];
        Check(spawned[0].EndsWith(TestWorld.WorkerFile) && spawned[1] == "--self-update" && spawned[2] == state.OperationId, "worker arguments");
        StartsAfterCrash(world, "!ExtensionHubSelfUpdate" + Channel.NameTag, "--self-update " + state.OperationId, "RunOnce entry for the worker");
        Same(clientId, Text(TestWorld.V2(Products.Binder, "status").GetProperty("hubUpdate"), "operationId"), "status shows the hub update");

        Same(true, Flag(TestWorld.V2(Products.Binder, "hub_update", ("operationId", clientId)), "ok"), "the same request again is the same update");
        Refused(TestWorld.V2(Products.Binder, "hub_update", ("operationId", Guid.NewGuid().ToString("D"))), "HUB_UPDATING", "a second hub update");
        Same(state.OperationId, Program.ReadSelfUpdate()!.OperationId, "one update, one journal");
    }

    // The hub's file is not replaced under a hub that a browser has just started.
    private static void SelfUpdateWaitsForRunningHubs()
    {
        using var world = new TestWorld();
        var file = Path.Combine(world.Root, "Started" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        File.Copy(OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "ping.exe") : "/bin/sleep", file);
        Same(false, Program.IsAnotherRunning(file), "nobody runs it");
        Same(false, Program.IsAnotherRunning(Environment.ProcessPath!), "the one who asks does not count");
        // What the system says of a process that is just starting: the rounds below meet it rarely.
        Same(true, Program.MayBeProcessOf(null, file), "starting: no file is named yet");
        Same(true, Program.MayBeProcessOf(Path.Combine(Path.GetTempPath(), "ntdll.dll"), file), "starting: a system library is named");
        Same(true, Program.MayBeProcessOf(file, file), "a hub of this file");
        Same(false, Program.MayBeProcessOf(Path.Combine(Path.GetTempPath(), "other", Path.GetFileName(file)), file), "a hub of another folder");
        for (var round = 0; round < 20; round++)
        {
            var start = new ProcessStartInfo(file, OperatingSystem.IsWindows() ? "-n 60 127.0.0.1" : "60") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var running = Process.Start(start)!;
            Same(true, Program.IsAnotherRunning(file), "seen from its first moment");
            running.Kill();
            running.WaitForExit();
            Same(false, Program.IsAnotherRunning(file), "and not after it ended");
        }
    }

    private static void SelfUpdateFromCatalog()
    {
        using var world = new TestWorld();
        var movieList = Products.MovieList;
        Connect(world, movieList, "1.6.1");
        var sha = new string('d', 64);
        const long size = 52_000_000;

        // The MovieList catalog names a hub file, signed with the MovieList key.
        string Catalog(string version) => JsonSerializer.Serialize(new
        {
            schemaVersion = 1, productId = "movielist", channel = "stable", publishedAt = "2026-12-13T10:00:00Z",
            components = new Dictionary<string, object>
            {
                ["updater"] = new
                {
                    version, assetName = "MovieListSetup.exe",
                    assetUrl = "https://github.com/F1x-hub/MovieListExtension/releases/download/v1.7.0/MovieListSetup.exe", sha256 = sha, size
                }
            }
        });
        JsonElement ApplyComponent(string catalog, string operationId) => TestWorld.V1("apply_component", ("componentId", "updater"),
            ("operationId", operationId), ("metadataText", catalog), ("signature", TestWorld.Sign(world.MovieListRsa, catalog)));

        var text = Catalog("9.0.0");
        var first = Guid.NewGuid().ToString("D");

        // No hub feed at all, then a hub feed that lists another file.
        Refused(ApplyComponent(text, first), "COMPONENT_REQUEST_REJECTED", "the MovieList key alone cannot replace the hub");
        world.PublishHub("9.0.0", new string('e', 64), size);
        Refused(ApplyComponent(text, first), "COMPONENT_REQUEST_REJECTED", "a hub file the hub feed does not list");
        world.PublishHub("9.0.0", sha, size + 1);
        Refused(ApplyComponent(text, first), "COMPONENT_REQUEST_REJECTED", "a hub file of another size");
        Check(Program.ReadSelfUpdate() is null, "nothing was started");
        Check(world.Spawned.All(arguments => !arguments.Contains("--self-update")), "no worker was started");

        // Listed among the releases of the hub feed: accepted.
        world.PublishHub("9.1.0", new string('f', 64), 2000, releases: [("9.0.0", sha, size), ("9.1.0", new string('f', 64), 2000)]);
        var started = ApplyComponent(text, first);
        Same(true, Flag(started, "success"), "listed hub file: " + Text(started, "errorCode"));
        Same(first, Text(started, "operationId"), "the client's operation id");
        var state = Program.ReadSelfUpdate()!;
        Same("movielist-catalog", state.Source, "source");
        Same("9.0.0", state.Version, "version from the catalog");
        Same(first, state.ClientOperationId, "client id in the journal");
        var input = Program.ReadJson<Program.SelfUpdateInput>(Path.Combine(world.Env.SelfUpdateRoot, state.OperationId, "input.json"))!;
        Check(input.AssetUrls.Contains("https://github.com/F1x-hub/MovieListExtension/releases/download/v1.7.0/MovieListSetup.exe"), "the catalog address is kept");
        var component = TestWorld.V1("status").GetProperty("componentOperation");
        Same(first, Text(component, "operationId"), "v1 status answers under the client's id");
        Same("updater", Text(component, "componentId"), "as the updater component");
        Same(true, Flag(ApplyComponent(text, first), "success"), "the same request again");
        Refused(ApplyComponent(text, Guid.NewGuid().ToString("D")), "UPDATE_IN_PROGRESS", "another request meanwhile");

        // A catalog that is not newer than the hub.
        using var second = new TestWorld();
        Connect(second, movieList, "1.6.1");
        var old = Catalog(Program.UpdaterVersion);
        var answer = TestWorld.V1("apply_component", ("componentId", "updater"), ("operationId", Guid.NewGuid().ToString("D")),
            ("metadataText", old), ("signature", TestWorld.Sign(second.MovieListRsa, old)));
        Refused(answer, "COMPONENT_NOT_NEWER", "a catalog with this hub version");
        // A catalog signed with the Binder key.
        answer = TestWorld.V1("apply_component", ("componentId", "updater"), ("operationId", Guid.NewGuid().ToString("D")),
            ("metadataText", text), ("signature", TestWorld.Sign(second.BinderRsa, text)));
        Refused(answer, "COMPONENT_REQUEST_REJECTED", "MovieList catalog signed with the Binder key");
        var binderCatalog = text.Replace("\"productId\":\"movielist\"", "\"productId\":\"binder\"");
        answer = TestWorld.V1("apply_component", ("componentId", "updater"), ("operationId", Guid.NewGuid().ToString("D")),
            ("metadataText", binderCatalog), ("signature", TestWorld.Sign(second.MovieListRsa, binderCatalog)));
        Refused(answer, "COMPONENT_REQUEST_REJECTED", "MovieList catalog naming Binder");
    }

#if !HUB_MAC
    private static void HubFileReplacement()
    {
        using var world = new TestWorld();
        var work = Path.Combine(world.Root, "work");
        Directory.CreateDirectory(work);
        var candidate = Path.Combine(work, "candidate.exe");
        File.WriteAllText(candidate, "new hub");
        Directory.CreateDirectory(world.Env.HubRoot);
        Directory.CreateDirectory(world.Env.LegacyRoot);
        File.WriteAllText(world.Env.MainExe, "old hub");
        File.WriteAllText(world.Env.LegacyExe, "hub 1.2.2");
        File.WriteAllText(Path.Combine(world.Env.LegacyRoot, "install.json"), "keep");

        Program.ReplaceHubCopies(candidate, work, "9.0.0");
        Same("new hub", File.ReadAllText(world.Env.MainExe), "the main copy");
        Same("new hub", File.ReadAllText(world.Env.LegacyExe), "the copy at the old place");
        Same("old hub", File.ReadAllText(Path.Combine(work, "previous-main.exe")), "the previous main copy is kept");
        Same("hub 1.2.2", File.ReadAllText(Path.Combine(work, "previous-legacy.exe")), "the previous old copy is kept");
        Same("keep", File.ReadAllText(Path.Combine(world.Env.LegacyRoot, "install.json")), "MovieList state is not touched");

        // A new file that fails its probe: both copies stay as they were.
        File.WriteAllText(world.Env.MainExe, "old hub");
        File.WriteAllText(world.Env.LegacyExe, "hub 1.2.2");
        world.ProbeAnswer = false;
        try { Program.ReplaceHubCopies(candidate, work, "9.0.0"); throw new Exception("Hub test failed: a hub that fails the probe was installed"); }
        catch (InvalidDataException) { checks++; }
        Same("old hub", File.ReadAllText(world.Env.MainExe), "the main copy is rolled back");
        Same("hub 1.2.2", File.ReadAllText(world.Env.LegacyExe), "the old copy was not reached");

        // Without a copy at the old place only the main copy is written.
        world.ProbeAnswer = true;
        File.Delete(world.Env.LegacyExe);
        Program.ReplaceHubCopies(candidate, work, "9.0.0");
        Check(!File.Exists(world.Env.LegacyExe), "no copy appears at the old place");

        // A first copy that fails its probe does not stay.
        File.Delete(world.Env.MainExe);
        world.ProbeAnswer = false;
        try { Program.ReplaceHubCopies(candidate, work, "9.0.0"); throw new Exception("Hub test failed: a first copy that fails the probe was installed"); }
        catch (InvalidDataException) { checks++; }
        Check(!File.Exists(world.Env.MainExe), "nothing is left at the main place");
    }

    private static void Migration()
    {
        using var world = new TestWorld(runFromLegacy: true);
        var movieList = Products.MovieList;
        var folder = world.Folder(movieList);
        TestWorld.WriteExtension(folder, TestWorld.MovieListManifestKey, "1.6.0");

        // What a hub 1.2.2 leaves: its files, its manifest next to them and
        // registry entries that name the old place.
        var installJson = JsonSerializer.Serialize(new { extensionPath = folder, extensionId = movieList.ExtensionId, setupVersion = "1.2.2", hostVersion = "1.2.2" });
        var journalJson = JsonSerializer.Serialize(new
        {
            operationId = Guid.NewGuid().ToString("D"), status = "succeeded", version = "1.6.0", installPath = folder,
            startedAt = DateTimeOffset.UtcNow.AddDays(-6), lastProgressAt = DateTimeOffset.UtcNow.AddDays(-6), executorPid = 0, cleanupPending = false
        });
        File.WriteAllText(Program.ConfigPath(movieList), installJson);
        File.WriteAllText(Program.JournalPath(movieList), journalJson);
        var oldManifest = Path.Combine(world.Env.LegacyRoot, Products.MovieList.HostName + ".json");
        File.WriteAllText(oldManifest, JsonSerializer.Serialize(new
        {
            name = Products.MovieList.HostName, description = "MovieList updater", path = world.Env.LegacyExe, type = "stdio",
            allowed_origins = new[] { movieList.Origin }
        }));
        foreach (var browser in new[] { @"Software\Google\Chrome", @"Software\Microsoft\Edge" })
        {
            using var key = world.Env.CreateUserKey($@"{browser}\NativeMessagingHosts\{Products.MovieList.HostName}");
            key.SetValue(null, oldManifest);
        }
        File.WriteAllText(Path.Combine(world.Env.Programs, "MovieList Hub" + Channel.DisplaySuffix + ".lnk"), "old shortcut");
        // The window data and the previous file of the 1.x self-update.
        var oldWebView = Path.Combine(world.Env.LegacyRoot, "webview", "EBWebView", "Default");
        Directory.CreateDirectory(oldWebView);
        File.WriteAllText(Path.Combine(oldWebView, "Preferences"), "{}");
        var setupPrevious = Path.Combine(world.Env.LegacyRoot, "setup-previous.exe");
        File.WriteAllText(setupPrevious, "hub 1.2.1");

        Check(Program.NeedsMigration(), "a hub 2 at the old place sees that it has to move");
        Check(!File.Exists(world.Env.MainExe), "nothing at the new place yet");

        // The move is cut short: the new copy fails its probe.
        world.ProbeAnswer = false;
        Same(1, Program.Migrate(), "an interrupted move reports failure");
        Check(!File.Exists(world.Env.MainExe), "no half-installed copy is left");
        Check(Program.IsRegisteredEverywhere(movieList, world.Env.LegacyExe), "the browsers still start the working old copy");
        Check(Directory.Exists(oldWebView) && File.Exists(setupPrevious), "nothing of the old hub is removed before the move succeeds");
        Check(!Program.NeedsMigration(), "the next attempt waits two minutes");
        world.Offset += TimeSpan.FromMinutes(3);
        Check(Program.NeedsMigration(), "then it is tried again");

        world.ProbeAnswer = true;
        Same(0, Program.Migrate(), "the move");
        Check(File.Exists(world.Env.MainExe), "the hub is at its own place");
        Check(File.Exists(world.Env.LegacyExe), "a copy stays at the old place");
        Check(Program.IsRegisteredEverywhere(movieList, world.Env.MainExe), "Chrome and Edge start the main copy");
        using (var manifest = JsonDocument.Parse(File.ReadAllText(world.Env.HostManifestPath(movieList))))
        {
            var origins = manifest.RootElement.GetProperty("allowed_origins").EnumerateArray().Select(item => item.GetString()).ToArray();
            Check(origins.Length == 1 && origins[0] == movieList.Origin, "the MovieList host allows MovieList alone");
            Same(Products.MovieList.HostName, manifest.RootElement.GetProperty("name").GetString(), "the host keeps its name");
        }
        Check(WindowsPlatform.RegisteredExecutable(Products.Binder, @"Software\Google\Chrome") is null, "Binder is not registered by the move");
        Same(installJson, File.ReadAllText(Program.ConfigPath(movieList)), "install.json is untouched");
        Same(journalJson, File.ReadAllText(Program.JournalPath(movieList)), "operation.json is untouched");
        Same("1.6.0", InstalledVersion(world, movieList), "the extension folder is untouched");
        Check(!Directory.Exists(Path.Combine(world.Env.LegacyRoot, "webview")), "the WebView2 data of the 1.x window is removed");
        Check(!File.Exists(setupPrevious), "the previous file of the 1.x self-update is removed");
        Check(File.Exists(oldManifest), "the 1.x host manifest stays");
        Check(!Program.NeedsMigration(), "nothing left to move");
        if (File.Exists(Path.Combine(world.Env.Programs, "Extension Hub" + Channel.DisplaySuffix + ".lnk")))
            Check(!File.Exists(Path.Combine(world.Env.Programs, "MovieList Hub" + Channel.DisplaySuffix + ".lnk")), "the old shortcut is replaced by the new one");

        // Running it again changes nothing.
        var registered = File.ReadAllText(world.Env.HostManifestPath(movieList));
        Same(0, Program.Migrate(), "a second run");
        Same(registered, File.ReadAllText(world.Env.HostManifestPath(movieList)), "the registration is the same");
        Same(installJson, File.ReadAllText(Program.ConfigPath(movieList)), "install.json is still untouched");

        // The old state still answers v1 the old way after the move.
        var status = TestWorld.V1("status");
        Same(true, Flag(status, "configured"), "v1 status after the move");
        Same("1.6.0", Text(status, "extensionVersion"), "extension version");
        Same("succeeded", Text(status.GetProperty("operation"), "status"), "the 1.x journal is shown");

        // A copy that is not newer never hands a call on: no ping-pong.
        Check(!Program.ShouldForwardToMain(out _), "equal copies do not forward to each other");

        // Opening the hub by hand from a download: both copies, registration restored.
        using var fresh = new TestWorld();
        Connect(fresh, movieList, "1.6.0");
        using (var key = fresh.Env.CreateUserKey(@"Software\Google\Chrome\NativeMessagingHosts"))
            key.DeleteSubKey(Products.MovieList.HostName, throwOnMissingSubKey: false);
        Check(!Program.IsRegisteredEverywhere(movieList, fresh.Env.MainExe), "a registration is missing");
        Same(Program.InstallOutcome.Ready, Program.EnsureInstalled(), "opening the window");
        Check(Program.IsRegisteredEverywhere(movieList, fresh.Env.MainExe), "opening the hub restores the registration");
    }
#endif

    private static void UninstallChecks()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        var movieList = Products.MovieList;
        Connect(world, binder, "0.2.0");
        Connect(world, movieList, "1.6.1");
#if !HUB_MAC
        File.WriteAllText(Path.Combine(world.Env.Programs, "Extension Hub" + Channel.DisplaySuffix + ".lnk"), "shortcut");
        File.WriteAllText(Path.Combine(world.Env.Programs, "MovieList Hub" + Channel.DisplaySuffix + ".lnk"), "old shortcut");
        using (var runOnce = world.Env.CreateUserKey(Program.RunOncePath))
        {
            runOnce.SetValue("!" + binder.RunOnceName, "x");
            runOnce.SetValue(movieList.RunOnceName, "x");
            runOnce.SetValue("!MovieListComponentRecovery" + Channel.NameTag, "x");
            runOnce.SetValue("!ExtensionHubSelfUpdate" + Channel.NameTag, "x");
            runOnce.SetValue("SomethingElse", "keep");
        }
#endif

        // Refused while a folder is being replaced or waits for recovery.
        foreach (var status in new[] { "queued", "downloading", "replacing", "recovery_required" })
        {
            Program.WriteJournal(Program.JournalPath(binder), new Program.OperationState
            {
                OperationId = Guid.NewGuid().ToString("D"), Status = status, Version = "0.2.1", InstallPath = world.Folder(binder),
                StartedAt = world.Env.Now(), LastProgressAt = world.Env.Now(), ProductId = "binder"
            });
            Same("PRODUCT_BUSY", Program.Uninstall().Code, "uninstall while Binder is " + status);
        }
        Check(Program.IsRegisteredEverywhere(binder, world.Env.MainExe), "a refused uninstall removes nothing");
        Program.WriteJournal(Program.JournalPath(binder), new Program.OperationState
        {
            OperationId = Guid.NewGuid().ToString("D"), Status = "awaiting_confirmation", Version = "0.2.0", InstallPath = world.Folder(binder),
            StartedAt = world.Env.Now(), LastProgressAt = world.Env.Now(), ProductId = "binder"
        });
        Program.WriteJournal(Program.SelfUpdateJournalPath, new Program.SelfUpdateState
        {
            OperationId = Guid.NewGuid().ToString("D"), Version = "9.0.0", Status = "replacing", StartedAt = world.Env.Now(), UpdatedAt = world.Env.Now()
        });
        Same("PRODUCT_BUSY", Program.Uninstall().Code, "uninstall while the hub updates itself");
        File.Delete(Program.SelfUpdateJournalPath);

        var journal = File.ReadAllText(Program.JournalPath(binder));
        var result = Program.Uninstall();
        Check(result.Ok, $"uninstall: {result.Code} {result.Message}");
        foreach (var product in Products.All)
        {
            foreach (var (browser, executable) in world.Registered(product))
                Check(executable is null, $"{product.Id} left {browser}");
            Check(!File.Exists(world.HostManifest(product)), product.Id + " host manifest removed");
            Check(File.Exists(Path.Combine(world.Folder(product), "manifest.json")), product.Id + " extension folder stays");
            Check(File.Exists(Program.ConfigPath(product)), product.Id + " state stays");
        }
        Same(journal, File.ReadAllText(Program.JournalPath(binder)), "journals are not touched");
#if !HUB_MAC
        foreach (var name in new[] { "!" + binder.RunOnceName, movieList.RunOnceName, "!MovieListComponentRecovery" + Channel.NameTag, "!ExtensionHubSelfUpdate" + Channel.NameTag })
            Check(world.RunOnceValue(name) is null, "RunOnce value removed: " + name);
        Same("keep", world.RunOnceValue("SomethingElse"), "RunOnce values of other programs stay");
        Check(!File.Exists(Path.Combine(world.Env.Programs, "Extension Hub" + Channel.DisplaySuffix + ".lnk")) && !File.Exists(Path.Combine(world.Env.Programs, "MovieList Hub" + Channel.DisplaySuffix + ".lnk")), "shortcuts removed");
#endif
        Check(File.Exists(world.Env.MainExe), "the hub's own files stay");
        Check(Program.Uninstall().Ok, "a second uninstall is harmless");
    }

    private static void WorkLog()
    {
        using var world = new TestWorld();
        var binder = Products.Binder;
        Connect(world, binder, "0.2.0");
        var release = world.Publish(binder, "0.2.1", world.ReleaseZip(binder, "0.2.1"));
        TestWorld.V2(binder, "check");
        var operationId = ApplyV2(world, binder, "0.2.1");
        var nonce = ConfirmNonce(world, binder);
        TestWorld.V2(binder, "confirm", ("operationId", operationId), ("version", "0.2.1"), ("proof", nonce));
        HubLog.Write("test.address", ("url", "https://example.invalid/file.zip?token=secret-value&x=1"), ("multi", "line one\nline two"));

        var logs = Directory.GetFiles(world.Env.LogsDir, "hub-*.log");
        Same(1, logs.Length, "one log file per day");
        var text = File.ReadAllText(logs[0]);
        Check(text.Contains("apply.queued") && text.Contains("apply.replaced") && text.Contains("apply.confirmed") && text.Contains(operationId), "the log tells what happened");
        Check(!text.Contains(release.Signature) && !text.Contains(release.Signature[..24]), "no signature in the log");
        Check(!text.Contains(nonce), "no proof in the log");
        Check(!text.Contains("secret-value"), "nothing after '?' in an address");
        Check(!text.Contains("line two\n") || text.Split('\n').All(line => line.Length == 0 || char.IsDigit(line[0])), "one event per line");

        // Files older than seven days are removed at the next start.
        var old = Path.Combine(world.Env.LogsDir, $"hub-{DateTime.UtcNow.AddDays(-9):yyyyMMdd}.log");
        var recent = Path.Combine(world.Env.LogsDir, $"hub-{DateTime.UtcNow.AddDays(-3):yyyyMMdd}.log");
        File.WriteAllText(old, "old");
        File.WriteAllText(recent, "recent");
        File.WriteAllText(Path.Combine(world.Env.LogsDir, "notes.txt"), "not a log");
        HubLog.Start("test");
        Check(!File.Exists(old), "a log older than a week is removed");
        Check(File.Exists(recent) && File.Exists(Path.Combine(world.Env.LogsDir, "notes.txt")), "newer logs and other files stay");
    }
}
