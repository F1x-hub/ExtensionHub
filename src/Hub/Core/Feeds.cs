using System.Text;
using System.Text.Json;

// Release feeds. The hub downloads and verifies them itself from the addresses
// in the product table; an extension never passes an address or a key.
internal static partial class Program
{
    internal const string HubId = Channel.HubId;
    internal const string HubRepository = "F1x-hub/ExtensionHub";
    internal static string HubLatestRoot => $"https://github.com/{HubRepository}/releases/latest/download/";
    internal static string HubReleasePrefix => $"https://github.com/{HubRepository}/releases/download/";
    private static readonly TimeSpan ProductFeedAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan HubFeedAge = TimeSpan.FromHours(6);
    private static readonly TimeSpan HubFeedRetry = TimeSpan.FromMinutes(30);
    internal const long MaxHubBytes = 1024L * 1024 * 1024;

    internal sealed record ProductFeed(SignedDocument? Document, UpdateMetadata? Metadata, DateTimeOffset? CheckedAt,
        bool Stale, string? Error, string? RequiredHubVersion = null);

    internal static UpdateMetadata ParseAndValidateMetadata(string metadataText, Product product)
    {
        var metadata = JsonSerializer.Deserialize<UpdateMetadata>(metadataText, JsonOptions)
            ?? throw new InvalidDataException("Release metadata is empty.");
        var expectedAssetName = $"{product.ArchivePrefix}{metadata.Version}.zip";
        // The address is compared whole, under each name the repository is known by.
        var assetUrlsAllowed = product.ReleasePrefixes.Select(prefix => $"{prefix}v{metadata.Version}/{expectedAssetName}").ToArray();
        var expectedAssetUrl = assetUrlsAllowed.FirstOrDefault(url => url == metadata.AssetUrl) ?? assetUrlsAllowed[0];
        var assetUrls = metadata.AssetUrls is { Count: > 0 }
            ? metadata.AssetUrls
            : new List<string> { metadata.AssetUrl };
        var minimum = product.Legacy ? metadata.MinUpdaterVersion : metadata.MinHubVersion;
        if (metadata.SchemaVersion != (product.Legacy ? 1 : 2)
            || !TryParseStableVersion(metadata.Version, out _)
            || !string.Equals(metadata.ExtensionId, product.ExtensionId, StringComparison.Ordinal)
            || !string.Equals(metadata.AssetName, expectedAssetName, StringComparison.Ordinal)
            || !string.Equals(metadata.AssetUrl, expectedAssetUrl, StringComparison.Ordinal)
            || assetUrls.Count > 3
            || !assetUrls.Contains(expectedAssetUrl, StringComparer.Ordinal)
            || assetUrls.Any(url => !string.Equals(url, expectedAssetUrl, StringComparison.Ordinal)
                && !(product.MirrorAssetUrl is not null && string.Equals(url, product.MirrorAssetUrl, StringComparison.Ordinal)))
            || !metadata.Sha256.All(Uri.IsHexDigit)
            || metadata.Sha256.Length != 64
            || metadata.Size <= 0
            || metadata.Size > MaxDownloadBytes
            || !TryParseStableVersion(minimum, out var minimumVersion))
        {
            throw new InvalidDataException("Release metadata failed validation.");
        }
        if (!product.Legacy
            && (!string.Equals(metadata.ProductId, product.Id, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(metadata.KeyId)
                || (metadata.Notes?.Length ?? 0) > 4000))
        {
            throw new InvalidDataException("Release metadata failed validation.");
        }
        if (CompareVersions(UpdaterVersion, minimumVersion) < 0)
        {
            throw new HubTooOldException(product.Legacy
                ? $"This update requires updater {metadata.MinUpdaterVersion} or newer."
                : $"This update requires Extension Hub {metadata.MinHubVersion} or newer.", minimum!);
        }
        metadata.AssetUrls = assetUrls;
        return metadata;
    }

    // A feed is accepted only with a key of its own product: the Binder feed
    // signed with the MovieList key fails here, and the other way round.
    internal static bool VerifyProductSignature(Product product, UpdateMetadata? metadata, string metadataText, string signature) =>
        VerifyWithKeys(SigningKeys.For(Env, product.Id), product.Legacy ? null : metadata?.KeyId,
            Encoding.UTF8.GetBytes(metadataText), signature);

    private static ProductFeed? ReadCachedFeed(Product product)
    {
        var cache = ReadJson<FeedCache>(FeedCachePath(product));
        if (cache is null || string.IsNullOrWhiteSpace(cache.Text)) return null;
        try
        {
            var metadata = ParseAndValidateMetadata(cache.Text, product);
            if (!VerifyProductSignature(product, metadata, cache.Text, cache.Signature)) return null;
            return new ProductFeed(new SignedDocument(cache.Text, cache.Signature), metadata, cache.CheckedAt, false, null);
        }
        catch (Exception error) when (error is InvalidDataException or HubTooOldException or JsonException or NullReferenceException)
        {
            return null;
        }
    }

    private static bool IsRefusedFeed(Exception error) =>
        error is InvalidDataException or JsonException or DecoderFallbackException or NullReferenceException;

    private static ProductFeed FetchProductFeed(Product product, CancellationToken cancel)
    {
        Exception? last = null;
        foreach (var root in product.FeedRoots)
        {
            try
            {
                var document = FetchSignedDocument(root + "update.json", cancel);
                var metadata = ParseAndValidateMetadata(document.Text, product);
                if (!VerifyProductSignature(product, metadata, document.Text, document.Signature))
                    throw new InvalidDataException("The release metadata signature is invalid.");
                var checkedAt = Env.Now();
                try { WriteJsonAtomic(FeedCachePath(product), new FeedCache { CheckedAt = checkedAt, Text = document.Text, Signature = document.Signature }); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return new ProductFeed(document, metadata, checkedAt, false, null);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                or OperationCanceledException or JsonException or DecoderFallbackException or NullReferenceException)
            {
                // A feed that was read and refused says more than an address that did
                // not answer: GitHub's refusal is not replaced by the mirror's 404.
                if (last is null || !IsRefusedFeed(last) || IsRefusedFeed(error)) last = error;
                // A release that needs a newer hub is an answer, not an outage.
                if (error is HubTooOldException) break;
            }
        }
        throw last ?? new IOException("Feed request failed.");
    }

    // The latest verified release of a product. The network part is bounded by
    // the budget; past it the last known answer comes back marked stale.
    internal static ProductFeed GetProductFeed(Product product, TimeSpan budget, bool force)
    {
        var cached = ReadCachedFeed(product);
        if (cached is not null && !force)
        {
            var age = Env.Now() - cached.CheckedAt!.Value;
            if (age >= TimeSpan.Zero && age < ProductFeedAge) return cached;
        }
        var cancel = new CancellationTokenSource();
        var task = Task.Run(() => FetchProductFeed(product, cancel.Token));
        string error;
        string? required = null;
        try
        {
            if (task.Wait(budget)) return task.Result;
            cancel.Cancel();
            error = "NETWORK_SLOW";
        }
        catch (AggregateException aggregate)
        {
            var inner = aggregate.InnerException ?? aggregate;
            error = DescribeFeedError(inner);
            required = (inner as HubTooOldException)?.RequiredVersion;
        }
        return cached is null
            ? new ProductFeed(null, null, null, true, error, required)
            : cached with { Stale = true, Error = error, RequiredHubVersion = required };
    }

    // ---- the hub's own feed ----

    internal sealed class HubRelease
    {
        public string Version { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
    }

    internal sealed class HubFeedDocument
    {
        public int SchemaVersion { get; set; }
        public string HubId { get; set; } = string.Empty;
        public string KeyId { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string AssetName { get; set; } = string.Empty;
        public string AssetUrl { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
        public string PublishedAt { get; set; } = string.Empty;
        // Every published hub file, the current one included. An executable
        // offered by a product catalog is accepted only when it is listed here.
        public List<HubRelease> Releases { get; set; } = new();
    }

    internal sealed record HubFeed(SignedDocument? Document, HubFeedDocument? Metadata, DateTimeOffset? CheckedAt, bool Stale, string? Error);

    private static string HubFeedCachePath => Path.Combine(Env.HubStateDir, "hub-feed.json");

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    // hub.json is trusted only with a key of the hub itself.
    internal static HubFeedDocument ParseHubFeed(string text, string signature)
    {
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > MaxFeedBytes || string.IsNullOrWhiteSpace(signature))
            throw new InvalidDataException("The hub feed envelope is invalid.");
        HubFeedDocument? feed;
        try { feed = JsonSerializer.Deserialize<HubFeedDocument>(text, JsonOptions); }
        catch (JsonException error) { throw new InvalidDataException("The hub feed is not readable.", error); }
        if (feed is null || string.IsNullOrWhiteSpace(feed.KeyId)
            || !VerifyWithKeys(SigningKeys.For(Env, SigningKeys.HubOwner), feed.KeyId, Encoding.UTF8.GetBytes(text), signature.Trim()))
            throw new InvalidDataException("The hub feed signature is invalid.");
        using (var document = JsonDocument.Parse(text)) Platform.Current.ReadHubAsset(document.RootElement, feed);
        if (feed.SchemaVersion != 1
            || !string.Equals(feed.HubId, HubId, StringComparison.Ordinal)
            || !TryParseStableVersion(feed.Version, out _)
            || !string.Equals(feed.AssetName, Platform.Current.HubAssetName, StringComparison.Ordinal)
            || !string.Equals(feed.AssetUrl, $"{HubReleasePrefix}v{feed.Version}/{Platform.Current.HubAssetName}", StringComparison.Ordinal)
            || !IsSha256(feed.Sha256) || feed.Size <= 0 || feed.Size > MaxHubBytes
            || feed.Releases is null || feed.Releases.Count > 500
            || feed.Releases.Any(release => release is null || !TryParseStableVersion(release.Version, out _)
                || !IsSha256(release.Sha256) || release.Size <= 0 || release.Size > MaxHubBytes))
            throw new InvalidDataException("The hub feed failed validation.");
        return feed;
    }

    internal static bool HubReleaseListed(HubFeedDocument feed, string version, string sha256, long size) =>
        string.Equals(feed.Version, version, StringComparison.Ordinal)
            && string.Equals(feed.Sha256, sha256, StringComparison.OrdinalIgnoreCase) && feed.Size == size
        || feed.Releases.Any(release => string.Equals(release.Version, version, StringComparison.Ordinal)
            && string.Equals(release.Sha256, sha256, StringComparison.OrdinalIgnoreCase) && release.Size == size);

    private static HubFeed? ReadCachedHubFeed()
    {
        var cache = ReadJson<FeedCache>(HubFeedCachePath);
        if (cache is null || string.IsNullOrWhiteSpace(cache.Text)) return null;
        try { return new HubFeed(new SignedDocument(cache.Text, cache.Signature), ParseHubFeed(cache.Text, cache.Signature), cache.CheckedAt, false, null); }
        catch (InvalidDataException) { return null; }
    }

    private static string HubFeedFailurePath => Path.Combine(Env.HubStateDir, "hub-feed-failed.json");

    // Checked at most once in 6 hours unless forced. A failed check is not
    // repeated for 30 minutes: every product check asks for this feed, and an
    // outage must not cost each of them a network wait.
    internal static HubFeed GetHubFeed(TimeSpan budget, bool force)
    {
        var cached = ReadCachedHubFeed();
        if (cached is not null && !force)
        {
            var age = Env.Now() - cached.CheckedAt!.Value;
            if (age >= TimeSpan.Zero && age < HubFeedAge) return cached;
        }
        if (!force && ReadJson<FeedCache>(HubFeedFailurePath) is { CheckedAt: { } failedAt, Text: { Length: > 0 } failure })
        {
            var age = Env.Now() - failedAt;
            if (age >= TimeSpan.Zero && age < HubFeedRetry)
                return cached is null ? new HubFeed(null, null, null, true, failure) : cached with { Stale = true, Error = failure };
        }
        // Without a hub key nothing can be verified; do not ask the network at all.
        if (SigningKeys.For(Env, SigningKeys.HubOwner).Count == 0)
            return cached ?? new HubFeed(null, null, null, true, "HUB_KEY_MISSING");
        var cancel = new CancellationTokenSource();
        var task = Task.Run(() =>
        {
            var document = FetchSignedDocument(HubLatestRoot + Platform.Current.HubFeedName, cancel.Token);
            var metadata = ParseHubFeed(document.Text, document.Signature);
            var checkedAt = Env.Now();
            try { WriteJsonAtomic(HubFeedCachePath, new FeedCache { CheckedAt = checkedAt, Text = document.Text, Signature = document.Signature }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            try { File.Delete(HubFeedFailurePath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return new HubFeed(document, metadata, checkedAt, false, null);
        });
        string error;
        try
        {
            if (task.Wait(budget)) return task.Result;
            cancel.Cancel();
            error = "NETWORK_SLOW";
        }
        catch (AggregateException aggregate)
        {
            error = DescribeFeedError(aggregate.InnerException ?? aggregate);
        }
        try { WriteJsonAtomic(HubFeedFailurePath, new FeedCache { CheckedAt = Env.Now(), Text = error, Signature = string.Empty }); }
        catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException) { }
        return cached is null ? new HubFeed(null, null, null, true, error) : cached with { Stale = true, Error = error };
    }
}
