using System.Text;
using System.Text.Json;

// The MovieList component catalog (components.json): which media player is
// the latest. It is checked with MovieList keys only and kept on disk like
// the product feed, so status answers do not wait for the network.
internal static partial class Program
{
    private static readonly TimeSpan ComponentFeedAge = TimeSpan.FromMinutes(30);

    internal sealed record ComponentFeed(SignedDocument? Document, SignedComponentCatalog? Catalog, string? Error,
        DateTimeOffset? CheckedAt = null, bool Stale = false);

    private static string ComponentFeedCachePath => Path.Combine(StateDir(Products.MovieList), "components-feed.json");

    // The last verified catalog on disk, whatever its age, or null.
    internal static ComponentFeed? ReadCachedComponentFeed()
    {
        var cache = ReadJson<FeedCache>(ComponentFeedCachePath);
        if (cache is null || string.IsNullOrWhiteSpace(cache.Text)) return null;
        try
        {
            var catalog = ValidateMovieListCatalog(cache.Text, cache.Signature);
            return new ComponentFeed(new SignedDocument(cache.Text, cache.Signature), catalog, null, cache.CheckedAt);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or NullReferenceException)
        {
            return null;
        }
    }

    // A catalog that is not published yet is not an outage: it is reported as
    // CATALOG_NOT_PUBLISHED, and the player simply has no newer version.
    private static ComponentFeed FetchComponentFeed(CancellationToken cancel)
    {
        var document = FetchSignedDocument(Products.MovieList.LatestRoot + "components.json", cancel);
        SignedComponentCatalog catalog;
        try { catalog = ValidateMovieListCatalog(document.Text, document.Signature); }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Component catalog failed validation.", error);
        }
        var checkedAt = Env.Now();
        try { WriteJsonAtomic(ComponentFeedCachePath, new FeedCache { CheckedAt = checkedAt, Text = document.Text, Signature = document.Signature }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new ComponentFeed(document, catalog, null, checkedAt);
    }

    private static string DescribeComponentFeedError(Exception error) =>
        error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } ? "CATALOG_NOT_PUBLISHED" : DescribeFeedError(error);

    // The latest verified catalog. The network part is bounded by the budget;
    // past it the last known catalog comes back marked stale.
    internal static ComponentFeed GetComponentFeed(TimeSpan budget, bool force)
    {
        var cached = ReadCachedComponentFeed();
        if (cached is not null && !force)
        {
            var age = Env.Now() - cached.CheckedAt!.Value;
            if (age >= TimeSpan.Zero && age < ComponentFeedAge) return cached;
        }
        var cancel = new CancellationTokenSource();
        var task = Task.Run(() => FetchComponentFeed(cancel.Token));
        string error;
        try
        {
            if (task.Wait(budget)) return task.Result;
            cancel.Cancel();
            error = "NETWORK_SLOW";
        }
        catch (AggregateException aggregate)
        {
            error = DescribeComponentFeedError(aggregate.InnerException ?? aggregate);
        }
        return cached is null ? new ComponentFeed(null, null, error, null, true) : cached with { Stale = true, Error = error };
    }

    // What protocol v2 tells MovieList about the media player.
    private static object PlayerView(ComponentFeed? feed)
    {
        var suite = Platform.Current.ReadPlayer();
        ComponentDescriptor? latest = null;
        feed?.Catalog?.Components.TryGetValue("mediaPlayerSuite", out latest);
        var operation = ReadComponentOperation() is { ComponentId: "mediaPlayerSuite" } journal ? journal : null;
        var hubTooOld = latest?.MinUpdaterVersion is { } minimum
            && ComponentCatalogValidator.CompareVersions(UpdaterVersion, minimum) < 0;
        return new
        {
            installed = suite.Installed,
            layoutValid = suite.LayoutValid,
            version = suite.Version,
            status = suite.Status,
            brokerAvailable = suite.BrokerAvailable,
            running = suite.Running,
            ready = suite.Ready,
            port = suite.Port,
            // Absent, damaged or legacy: only the interactive full Setup helps.
            needsFullSetup = RequiresFullSuiteSetup(suite),
            latestVersion = latest?.Version,
            // A silent upgrade of an installed player is possible.
            updateAvailable = latest is not null && !hubTooOld && !RequiresFullSuiteSetup(suite)
                && (latest.ApiMajor is null or 1)
                && ComponentCatalogValidator.CompareVersions(latest.Version, suite.Version!) > 0,
            requiredHubVersion = hubTooOld ? latest!.MinUpdaterVersion : null,
            catalogError = feed?.Error,
            checkedAt = feed?.CheckedAt,
            operation = operation is null ? null : new
            {
                operationId = operation.OperationId,
                status = operation.Status,
                version = operation.Version,
                errorCode = operation.ErrorCode,
                install = operation.Install,
                downloadedBytes = operation.DownloadedBytes,
                totalBytes = operation.TotalBytes,
                updatedAt = operation.UpdatedAt
            }
        };
    }
}
