using System.Security.Cryptography;
using System.Text;

internal static partial class Program
{
    private const int MaxFeedBytes = 128 * 1024;

    internal sealed record SignedDocument(string Text, string Signature);

    private static HttpClient NewClient()
    {
#if HUB_TEST_CHANNEL && HUB_MAC
        var client = TestKit.Exists ? new HttpClient(new TestKit()) : new HttpClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
#else
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
#endif
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ExtensionHub/" + UpdaterVersion);
        return client;
    }

    internal static SignedDocument FetchSignedDocument(string url, CancellationToken cancel = default)
    {
        var text = FetchSmallText(url, cancel);
        var signature = FetchSmallText(url + ".sig", cancel).Trim();
        return new SignedDocument(text, signature);
    }

    internal static string FetchSmallText(string url, CancellationToken cancel = default)
    {
        url = Env.RewriteUrl(url);
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                // HttpClient.Timeout stops at the response headers here; the same
                // deadline also bounds the body so a stalled feed cannot hang the hub.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                using var client = NewClient();
                using var response = client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).GetAwaiter().GetResult();
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    throw new HttpRequestException("Not found.", null, response.StatusCode);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxFeedBytes) throw new InvalidDataException("Feed is too large.");
                var bytes = response.Content.ReadAsByteArrayAsync(deadline.Token).GetAwaiter().GetResult();
                if (bytes.Length > MaxFeedBytes) throw new InvalidDataException("Feed is too large.");
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status
                && (int)status < 500 && (int)status != 408 && (int)status != 429)
            {
                throw;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
            {
                last = error;
                if (cancel.IsCancellationRequested) break;
                if (attempt < 3) Thread.Sleep(TimeSpan.FromSeconds(attempt));
            }
        }
        throw last ?? new IOException("Feed request failed.");
    }

    internal static string DescribeFeedError(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => $"HTTP_{(int)status}",
        HttpRequestException or OperationCanceledException => "NETWORK_UNAVAILABLE",
        HubTooOldException => "HUB_TOO_OLD",
        InvalidDataException or System.Text.Json.JsonException or DecoderFallbackException => "FEED_INVALID",
        _ => "FEED_UNAVAILABLE"
    };

    internal static void DownloadFile(IReadOnlyList<string> urls, string destination, string expectedHash, long expectedSize, long maxBytes = MaxDownloadBytes)
    {
        using var downloadDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        Exception? lastError = null;
        foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            for (var attempt = 1; attempt <= 3 && !downloadDeadline.IsCancellationRequested; attempt++)
            {
                try
                {
                    DownloadFileOnce(url, destination, expectedSize, maxBytes, downloadDeadline.Token);
                    VerifyFileHash(destination, expectedHash, expectedSize);
                    return;
                }
                catch (InvalidDataException error)
                {
                    lastError = error;
                    break;
                }
                catch (HttpRequestException error) when (error.StatusCode is { } status
                    && (int)status < 500 && (int)status != 408 && (int)status != 429)
                {
                    lastError = error;
                    break;
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
                {
                    lastError = error;
                    if (attempt < 3 && !downloadDeadline.IsCancellationRequested)
                        Thread.Sleep(TimeSpan.FromSeconds(attempt));
                }
            }
        }
        var detail = lastError is HttpRequestException httpError
            ? $"HTTP {(int?)httpError.StatusCode}"
            : lastError is InvalidDataException ? "Archive integrity mismatch" : "Network timeout or transport failure";
        throw new IOException($"All release download sources failed: {detail}.", lastError);
    }

    private static void DownloadFileOnce(string url, string destination, long expectedSize, long maxBytes, CancellationToken downloadToken)
    {
        using var client = NewClient();
        using var attemptDeadline = CancellationTokenSource.CreateLinkedTokenSource(downloadToken);
        attemptDeadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var headerDeadline = CancellationTokenSource.CreateLinkedTokenSource(attemptDeadline.Token);
        headerDeadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = client.GetAsync(Env.RewriteUrl(url), HttpCompletionOption.ResponseHeadersRead, headerDeadline.Token).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long contentLength && contentLength != expectedSize)
            throw new InvalidDataException("The response size does not match signed metadata.");

        using var source = response.Content.ReadAsStream();
        using var target = File.Create(destination);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while (true)
        {
            using var idleDeadline = CancellationTokenSource.CreateLinkedTokenSource(attemptDeadline.Token);
            idleDeadline.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                read = source.ReadAsync(buffer.AsMemory(), idleDeadline.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (IOException error)
            {
                throw new HttpRequestException("Download body interrupted.", error);
            }
            if (read == 0) break;
            total += read;
            if (total > expectedSize || total > maxBytes)
                throw new InvalidDataException("The downloaded file is larger than signed metadata.");
            target.Write(buffer, 0, read);
        }
        if (total != expectedSize)
            throw new InvalidDataException("The downloaded file is smaller than signed metadata.");
    }

    internal static void VerifyFileHash(string path, string expectedHash, long expectedSize)
    {
        var info = new FileInfo(path);
        if (info.Length != expectedSize) throw new InvalidDataException("The downloaded size does not match metadata.");
        using var stream = File.OpenRead(path);
        var actualHash = Convert.ToHexString(SHA256.HashData(stream));
        if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The downloaded SHA-256 does not match metadata.");
    }
}

// The signed feed is valid, but this hub is older than the release allows.
internal sealed class HubTooOldException(string message, string requiredVersion) : IOException(message)
{
    public string RequiredVersion { get; } = requiredVersion;
}
