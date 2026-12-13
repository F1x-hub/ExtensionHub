// The channel a hub was built for. A release hub is the only kind that is ever
// published. A test hub (dotnet build -p:HubChannel=test) is for trying the hub,
// the client and release tooling next to a real installation: every name the
// two could share is different, so neither reads, writes, starts or replaces
// anything of the other.
//
//   release                                  test
//   %LOCALAPPDATA%\ExtensionHub, ...         everything under %LOCALAPPDATA%\ExtensionHub-Test
//   com.binder.updater                       com.binder.updater.test
//   the extension ids of the products        ids of test builds with their own manifest key
//   mutexes, pipes, RunOnce values           the same names with ".Test"
//   "Extension Hub" shortcut                 "Extension Hub (Test)"
//   feeds on github.com                      the same paths on http://127.0.0.1:47613/
//   keys in Keys/                            keys in Keys.Test/, made on the machine
//   hub id "extension-hub"                   "extension-hub-test"
//
// The test values exist only under HUB_TEST_CHANNEL, so a release executable
// does not contain them; the release workflow checks that.
internal static class Channel
{
#if HUB_TEST_CHANNEL
    public const bool IsTest = true;
    public const string Name = "test";
    // Mutexes, pipes and RunOnce value names.
    public const string NameTag = ".Test";
    public const string HostSuffix = ".test";
    public const string DisplaySuffix = " (Test)";
    public const string HubId = "extension-hub-test";
    // https://github.com/a/b is asked as http://127.0.0.1:47613/github.com/a/b,
    // served by tools/test-channel/feed-server.mjs.
    public const string FeedOrigin = "http://127.0.0.1:47613/";
    // Extension ids of test builds: tools/test-channel/extension-keys.json holds
    // the manifest keys they come from.
    public const string BinderExtensionId = "bheapicpgfeplgbnegngjchaipihndch";
    public const string MovieListExtensionId = "gdihjhjjcjcfneoahgfjghjbbkchjfoa";

    // Everything a release hub keeps directly in %LOCALAPPDATA% lives in this
    // folder of it instead.
    public static string LocalAppData(string system) => Path.Combine(system, "ExtensionHub-Test");
    // Folders of a release hub: a test hub never connects or replaces a folder there.
    public static string[] OtherChannelRoots(string system) =>
        [Path.Combine(system, "ExtensionHub"), Path.Combine(system, "MovieListExtensionUpdater")];
    public static string RewriteUrl(string url) =>
        url.StartsWith("https://", StringComparison.Ordinal) ? FeedOrigin + url["https://".Length..] : url;
#else
    public const bool IsTest = false;
    public const string Name = "release";
    public const string NameTag = "";
    public const string HostSuffix = "";
    public const string DisplaySuffix = "";
    public const string HubId = "extension-hub";
    public const string BinderExtensionId = "gjbcclblodnhenbfjgfbbjhdmmmpenfh";
    public const string MovieListExtensionId = "dgdejomdgiabgcfijcdhjefijdfiemhd";

    public static string LocalAppData(string system) => system;
    // The folder of a test hub: a release hub never connects or replaces a folder there.
    public static string[] OtherChannelRoots(string system) => [Path.Combine(system, "ExtensionHub-Test")];
    public static string RewriteUrl(string url) => url;
#endif
}
