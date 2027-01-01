using System.Reflection;

internal sealed record SigningKey(string KeyId, string Pem);

// What people read. It never reaches the disk, a protocol or an address: those
// use the id. In a Russian sentence a translated name stands in quotes.
internal sealed record DisplayName(string Russian, string English)
{
    public string RussianInSentence => Russian == English ? Russian : $"«{Russian}»";
}

// One row of the product table. The extension never tells the hub an address,
// a key or an id: everything comes from here. A new extension is a new row and
// a new hub release.
internal sealed class Product
{
    public required string Id { get; init; }
    public required DisplayName Name { get; init; }
    public required string ExtensionId { get; init; }
    public required string HostName { get; init; }
    // State folder, relative to LocalAppData.
    public required string StateFolder { get; init; }
    // Folder next to the extension folder that holds staging and recovery copies.
    public required string WorkFolderName { get; init; }
    // Without the user SID.
    public required string MutexName { get; init; }
    public required string RunOnceName { get; init; }
    public required string ArchivePrefix { get; init; }
    // GitHub "owner/name" of the releases that carry the feed and the archive.
    public required string ReleaseRepository { get; init; }
    // Other names of the same repository a signed feed may use for its archive.
    public IReadOnlyList<string> OtherRepositories { get; init; } = [];
    public string? MirrorLatestRoot { get; init; }
    public string? MirrorAssetUrl { get; init; }
    // Default install folder, relative to ExtensionsRoot of the environment.
    public required string DefaultFolder { get; init; }
    // MovieList only: protocol v1, the schema 1 feed and the file formats of hubs 1.x.
    public bool Legacy { get; init; }
    // The release archive must carry hub-product.json written by the release workflow.
    public bool RequiresReleaseMark { get; init; }
    public bool HasComponents { get; init; }

    public string Origin => $"chrome-extension://{ExtensionId}/";
    public string ReleasePrefix => $"https://github.com/{ReleaseRepository}/releases/download/";
    public IEnumerable<string> ReleasePrefixes => OtherRepositories.Select(repository => $"https://github.com/{repository}/releases/download/").Prepend(ReleasePrefix);
    public string LatestRoot => $"https://github.com/{ReleaseRepository}/releases/latest/download/";
    public string ArchiveName(string version) => $"{ArchivePrefix}{version}.zip";

    public IEnumerable<string> FeedRoots => MirrorLatestRoot is null ? [LatestRoot] : [LatestRoot, MirrorLatestRoot];
}

internal static class Products
{
    public static readonly Product MovieList = new()
    {
        Id = "movielist",
        Name = new("Сеанс", "Screening"),
        ExtensionId = Channel.MovieListExtensionId,
        HostName = "com.movielist.updater" + Channel.HostSuffix,
#if HUB_MAC
        // No hub 1.x ever ran on a Mac, so nothing there has an old name.
        StateFolder = Path.Combine("ExtensionHub", "products", "movielist"),
        DefaultFolder = "Screening",
        OtherRepositories = ["F1x-hub/Screening"],
#else
        StateFolder = "MovieListExtensionUpdater",
        DefaultFolder = Path.Combine("MovieList", "Extension"),
#endif
        WorkFolderName = ".movielist-updater",
        MutexName = @"Global\MovieListExtensionUpdater.Apply",
        RunOnceName = "MovieListExtensionUpdaterRecovery" + Channel.NameTag,
        ArchivePrefix = "MovieList-extension-",
        ReleaseRepository = "F1x-hub/MovieListExtension",
        MirrorLatestRoot = "https://movielistdb-13208-updates.web.app/updates/latest/",
        MirrorAssetUrl = "https://movielistdb-13208-updates.web.app/updates/latest/MovieList-extension-latest.zip",
        Legacy = true,
        // The media player is one per machine: a test hub leaves it to the release
        // hub. There is none for macOS.
        HasComponents = !Channel.IsTest && !OperatingSystem.IsMacOS()
    };

    public static readonly Product Binder = new()
    {
        Id = "binder",
        Name = new("Binder", "Binder"),
        ExtensionId = Channel.BinderExtensionId,
        HostName = "com.binder.updater" + Channel.HostSuffix,
        StateFolder = Path.Combine("ExtensionHub", "products", "binder"),
        WorkFolderName = ".binder-updater",
        MutexName = @"Global\ExtensionHub.binder.Apply",
        RunOnceName = "ExtensionHubRecovery.binder" + Channel.NameTag,
        ArchivePrefix = "Binder-extension-",
        ReleaseRepository = "F1x-hub/Binder",
        // Firebase Hosting site of the project binder-54fb1; the Binder release
        // workflow publishes the latest release there.
        MirrorLatestRoot = "https://binder-54fb1-updates.web.app/updates/latest/",
        MirrorAssetUrl = "https://binder-54fb1-updates.web.app/updates/latest/Binder-extension-latest.zip",
#if HUB_MAC
        DefaultFolder = "Binder",
#else
        DefaultFolder = Path.Combine("Binder", "Extension"),
#endif
        RequiresReleaseMark = true
    };

    // Sorted by id: product mutexes are always taken in this order.
    public static readonly IReadOnlyList<Product> All =
        new[] { Binder, MovieList }.OrderBy(product => product.Id, StringComparer.Ordinal).ToArray();

    public static Product? Find(string? id) =>
        All.FirstOrDefault(product => string.Equals(product.Id, id, StringComparison.Ordinal));

    public static Product? ByExtensionId(string? extensionId) =>
        All.FirstOrDefault(product => string.Equals(product.ExtensionId, extensionId, StringComparison.Ordinal));

    // The caller is known only by the origin Chrome passes on the command line:
    // exactly one chrome-extension://<id>/ argument that equals a table row.
    public static Product? ByArguments(string[] args)
    {
        var origins = args.Where(arg => arg.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (origins.Length != 1) return null;
        return All.FirstOrDefault(product => string.Equals(product.Origin, origins[0], StringComparison.Ordinal));
    }
}

// Public verification keys are embedded files, one per key: keys/<owner>-<n>.pem.
// A signed document names its key (keyId); a product may hold the current and
// the next key while a key is being replaced.
internal static class SigningKeys
{
    public const string HubOwner = "hub";

    public static IReadOnlyList<SigningKey> For(HubEnvironment env, string owner)
    {
        if (env.KeyOverride is not null && env.KeyOverride.TryGetValue(owner, out var replaced)) return replaced;
        return Embedded.Value.TryGetValue(owner, out var keys) ? keys : [];
    }

    private static readonly Lazy<Dictionary<string, IReadOnlyList<SigningKey>>> Embedded = new(() =>
    {
        var assembly = typeof(SigningKeys).Assembly;
        var result = new Dictionary<string, List<SigningKey>>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (!name.StartsWith("keys/", StringComparison.Ordinal) || !name.EndsWith(".pem", StringComparison.Ordinal)) continue;
            var keyId = name["keys/".Length..^".pem".Length];
            var dash = keyId.LastIndexOf('-');
            if (dash <= 0) continue;
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null) continue;
            using var reader = new StreamReader(stream);
            var owner = keyId[..dash];
            if (!result.TryGetValue(owner, out var list)) result[owner] = list = [];
            list.Add(new SigningKey(keyId, reader.ReadToEnd()));
        }
        return result.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<SigningKey>)pair.Value, StringComparer.Ordinal);
    });
}
