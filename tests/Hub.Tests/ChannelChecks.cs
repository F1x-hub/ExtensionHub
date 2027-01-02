#nullable enable
using System.Text.Json;

// The build channel (src/Hub/Core/Channel.cs). The same file is compiled for
// both channels: a release build pins every name hubs in the field already
// use, a test build (-p:HubChannel=test) proves it shares none of them.
internal static partial class HubTests
{
    // The names a released hub uses. They are written out here on purpose:
    // these are the values that must never change by accident.
    private const string ReleaseBinderId = "gjbcclblodnhenbfjgfbbjhdmmmpenfh";
    private const string ReleaseMovieListId = "dgdejomdgiabgcfijcdhjefijdfiemhd";

    private static void ChannelNames()
    {
        // What a hub takes from the machine when nothing is replaced by a test.
        var machine = new HubEnvironment();
        var system = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var binder = Products.Binder;
        var movieList = Products.MovieList;

#if HUB_TEST_CHANNEL
        Same("test", Channel.Name, "channel");
        var home = Path.Combine(system, "ExtensionHub-Test");
        Same(home, machine.LocalAppData, "a test hub keeps everything in one folder");
        foreach (var path in new[]
                 {
                     machine.HubRoot, machine.LogsDir, machine.HubStateDir, machine.SelfUpdateRoot,
#if !HUB_MAC
                     machine.MainExe, machine.HostsDir, machine.WebViewDir, machine.LegacyRoot, machine.LegacyExe,
                     Path.Combine(machine.LocalAppData, binder.DefaultFolder), Path.Combine(machine.LocalAppData, movieList.DefaultFolder),
#endif
                     Path.Combine(machine.LocalAppData, binder.StateFolder), Path.Combine(machine.LocalAppData, movieList.StateFolder)
                 })
            Check(path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "inside the test folder: " + path);
#if HUB_MAC
        // What a Mac hub keeps elsewhere has names of its own.
        Same(Path.Combine(machine.UserProfile, "Applications", "Extension Hub (Test).app"), machine.MainApp, "the test app");
        Same(Path.Combine(machine.UserProfile, "Extension Hub (Test)"), machine.ExtensionsRoot, "the folder of its extensions");
#endif
        Check(machine.OtherChannelRoots.SequenceEqual([Path.Combine(system, "ExtensionHub"), Path.Combine(system, "MovieListExtensionUpdater")]),
            "the folders of a release hub are off limits");

        Same("com.binder.updater.test", binder.HostName, "Binder host");
        Same("com.movielist.updater.test", movieList.HostName, "MovieList host");
        Check(binder.ExtensionId != ReleaseBinderId && movieList.ExtensionId != ReleaseMovieListId && binder.ExtensionId != movieList.ExtensionId,
            "test builds of the extensions have their own ids");
        Same("extension-hub-test", Program.HubId, "hub id");
        Same(".Test", machine.NameTag, "name tag");
        Same("http://127.0.0.1:47613/github.com/F1x-hub/Binder/releases/latest/download/update.json",
            machine.RewriteUrl(binder.LatestRoot + "update.json"), "Binder feed address");
        Same("http://127.0.0.1:47613/github.com/F1x-hub/ExtensionHub/releases/latest/download/hub.json",
            machine.RewriteUrl(Program.HubLatestRoot + "hub.json"), "hub feed address");
        Same("http://127.0.0.1:47613/movielistdb-13208-updates.web.app/updates/latest/update.json",
            machine.RewriteUrl(movieList.MirrorLatestRoot + "update.json"), "mirror address");
        Same("http://127.0.0.1:47613/binder-54fb1-updates.web.app/updates/latest/update.json",
            machine.RewriteUrl(binder.MirrorLatestRoot + "update.json"), "Binder mirror address");
        Check(!movieList.HasComponents, "a test hub does not show the media player");

        // The ids come from the manifest keys test builds are made with.
        using var keys = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "test-channel", "extension-keys.json")));
        foreach (var product in Products.All)
        {
            var entry = keys.RootElement.GetProperty("products").GetProperty(product.Id);
            Same(product.ExtensionId, entry.GetProperty("extensionId").GetString(), product.Id + ": id in extension-keys.json");
            Same(product.HostName, entry.GetProperty("hostName").GetString(), product.Id + ": host in extension-keys.json");
            Same(product.ExtensionId, Program.ComputeExtensionId(entry.GetProperty("manifestKey").GetString()!), product.Id + ": id of the manifest key");
        }
#else
        Same("release", Channel.Name, "channel");
        Same(system, machine.LocalAppData, "a release hub works in %LOCALAPPDATA%");
        Same(Path.Combine(system, "ExtensionHub"), machine.HubRoot, "hub folder");
#if HUB_MAC
        Same(Path.Combine(machine.UserProfile, "Applications", "Extension Hub.app", "Contents", "MacOS", "ExtensionHub"), machine.MainExe, "hub file");
        Same(Path.Combine(machine.UserProfile, "Extension Hub"), machine.ExtensionsRoot, "the folder of the extensions");
#else
        Same(Path.Combine(system, "ExtensionHub", "ExtensionHub.exe"), machine.MainExe, "hub file");
        Same(Path.Combine(system, "MovieListExtensionUpdater", "MovieListUpdater.exe"), machine.LegacyExe, "the place of hubs 1.x");
#endif
        Check(machine.OtherChannelRoots.SequenceEqual([Path.Combine(system, "ExtensionHub-Test")]), "the folder of a test hub is off limits");

        Same("com.binder.updater", binder.HostName, "Binder host");
        Same("com.movielist.updater", movieList.HostName, "MovieList host");
        Same(ReleaseBinderId, binder.ExtensionId, "Binder id");
        Same(ReleaseMovieListId, movieList.ExtensionId, "MovieList id");
        Same("extension-hub", Program.HubId, "hub id");
        Same("", machine.NameTag, "name tag");
        Same(binder.LatestRoot + "update.json", machine.RewriteUrl(binder.LatestRoot + "update.json"), "addresses are not rewritten");
        Same("https://github.com/F1x-hub/Binder/releases/latest/download/", binder.LatestRoot, "Binder feed address");
        Same("https://github.com/F1x-hub/ExtensionHub/releases/latest/download/", Program.HubLatestRoot, "hub feed address");
        Same(!OperatingSystem.IsMacOS(), movieList.HasComponents, "MovieList has the media player, except on a Mac");
        Same("MovieListExtensionUpdaterRecovery", movieList.RunOnceName, "MovieList RunOnce name");
        Same("ExtensionHubRecovery.binder", binder.RunOnceName, "Binder RunOnce name");
        Check(SigningKeys.For(machine, "movielist").Any(key => key.KeyId == "movielist-1"), "the MovieList key is built in");
#endif

        using var world = new TestWorld();
        // Names that two hubs on one machine would otherwise share.
        Same(Channel.IsTest ? "MovieListExtensionUpdaterRecovery.Test" : "MovieListExtensionUpdaterRecovery", movieList.RunOnceName, "RunOnce name by channel");
        Check(Program.GateMutexName.Contains(world.Env.NameTag), "the gate carries the name tag");
        Check(Program.ProductMutexName(binder).Contains(world.Env.NameTag), "product locks carry the name tag");

        // An extension folder inside the other channel's hub is refused.
        var other = world.Env.OtherChannelRoots[0];
        var folder = Path.Combine(other, "Binder", "Extension");
        TestWorld.WriteExtension(folder, world.ManifestKeyOf(binder), "0.2.0");
        Same("FOLDER_PROTECTED", Program.ConnectFolder(binder, folder).Code, "a folder inside the hub of the other channel");

        // A hub built for the other channel is never a new version of this one.
        string Probe(string? hubId) => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["productId"] = "movielist", ["componentId"] = "updater", ["version"] = "9.0.0",
            ["protocolVersion"] = 1, ["componentProtocolVersion"] = 1, ["hubId"] = hubId
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value));
        Check(Program.ProbeAnswerMatches(Probe(Program.HubId), "9.0.0"), "a hub of this channel passes the probe");
        Check(Program.ProbeAnswerMatches(Probe(null), "9.0.0"), "a file that does not name its hub passes, as with hubs 1.x");
        Check(!Program.ProbeAnswerMatches(Probe(Channel.IsTest ? "extension-hub" : "extension-hub-test"), "9.0.0"), "a hub of the other channel fails the probe");
        Check(!Program.ProbeAnswerMatches(Probe(Program.HubId), "9.0.1"), "another version fails the probe");

        // A caller with the id of the other channel's build is not a product.
        var foreign = Channel.IsTest ? ReleaseBinderId : "bheapicpgfeplgbnegngjchaipihndch";
        Check(Products.ByArguments([$"chrome-extension://{foreign}/"]) is null, "the extension of the other channel is unknown");
        Check(Products.ByArguments([binder.Origin]) == binder, "the extension of this channel is known");

#if HUB_TEST_CHANNEL
        var refused = JsonSerializer.SerializeToElement(Program.StartComponentApplyCore("mediaPlayerSuite", Guid.NewGuid().ToString("D"), "{}", "x", install: true));
        Same("COMPONENT_NOT_AVAILABLE", Text(refused, "errorCode"), "a test hub does not install the media player");
#endif
    }
}
