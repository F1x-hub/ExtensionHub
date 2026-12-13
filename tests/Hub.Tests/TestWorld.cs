#nullable enable
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

// A local HTTP server that stands in for GitHub releases and the mirror.
internal static class FeedServer
{
    public static readonly ConcurrentDictionary<string, byte[]> Files = new();
    public static readonly ConcurrentDictionary<string, int> Hits = new();
    private static HttpListener? listener;
    private static Task? loop;
    private static string origin = "";

    public static void Start()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        origin = $"http://127.0.0.1:{port}/";
        listener = new HttpListener();
        listener.Prefixes.Add(origin);
        listener.Start();
        loop = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or InvalidOperationException) { break; }
                var route = context.Request.Url!.AbsolutePath;
                Hits.AddOrUpdate(route, 1, (_, value) => value + 1);
                try
                {
                    if (Files.TryGetValue(route, out var bytes))
                    {
                        context.Response.ContentLength64 = bytes.Length;
                        await context.Response.OutputStream.WriteAsync(bytes);
                    }
                    else context.Response.StatusCode = 404;
                    context.Response.Close();
                }
                catch (Exception error) when (error is HttpListenerException or IOException or ObjectDisposedException) { }
            }
        });
    }

    public static void Stop()
    {
        try { listener?.Stop(); } catch (ObjectDisposedException) { }
        try { loop?.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
    }

    // https://github.com/a/b -> http://127.0.0.1:port/github.com/a/b
    public static string Rewrite(string url) =>
        url.StartsWith("https://", StringComparison.Ordinal) ? origin + url["https://".Length..] : url;

    public static void Put(string url, byte[] bytes) => Files[new Uri(Rewrite(url)).AbsolutePath] = bytes;
    public static void Put(string url, string text) => Put(url, Encoding.UTF8.GetBytes(text));
    public static void Remove(string url) => Files.TryRemove(new Uri(Rewrite(url)).AbsolutePath, out _);
}

// One isolated machine for a test: folders, registry subtree, lock names, keys
// and the clock. Creating a world makes it the hub's environment.
internal sealed class TestWorld : IDisposable
{
#if HUB_TEST_CHANNEL
    // tools/test-channel/extension-keys.json
    public const string MovieListManifestKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA1N9XPbdceyExHtTZl7X4qls/0AUM4j2Hv7mmZGKXyRmpqdnH6dFtxmjfh+kaEvbU27dcEZJEaUM+nsBHXwmhzWBPfyOkVRUJLGBRJaU7heRqvkhWMLE+KgD0HxsoQmglkYz3XL9L249TAqDFoPQ7Jswz+KBE45mXGpuVoacMH2VgArneIYw+g+XB+korlmHb4pZQDNkfWnakM+xwSbBErf+pi2AMPXDJD8iR5SqDADhLi4YLETG6gm2jmJg7YTiaTsf6CTj1HuXH+IXaiuQW7EwjXfa0HraPQ1drXz5wnHBDyAT1lhoubjMl1PAtrYJw+bGsU4xslAeNQtab58GNPwIDAQAB";
    public const string BinderManifestKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAoWyKcR1a/teeRIp4EP5vmodKHqXr34C9VEMHxVFt2n5+J1t3xzjzamkZwYVn0X9FgpmVNjINttWbWdxc7giI9yBloxySjek9yKiUakVQ8xuspBDal8fJEZJjEBOL3cuNMiSeYCNqQPA6tI6iyVI1AD7+z7nvrqJ0k6+7nxZSAlgOksDldsIHmuy2BTPLONKs+t72P0fKG/KVipjF9cvlbHRbpW6UFJsYbUiyvHIzC+70mkPDIS6d9OQPDpMWo86RFFxEk6304YXrAM74JwydM/jsnET5bhZhifX8aaP99xaAcN5D3HqWPnYApeqqGBSK4XmAzdxakDq6ymm3+5Z5BQIDAQAB";
#else
    public const string MovieListManifestKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAn9oH6UpxDe3c/EWktNAbNvu9I9EOVjEW4VsEvSYgmEEmWb9Bn2NyMpWyUkG5QsEOHEO+3DQfCS5XN81BKOvsnHJst/1od7ZBp2lXS0Sr0QAAQY0FDZvQ6hnSamDPcw81y6q2NNNnynjLB9z9+AoyW3bEo/DRhBpbqOGHJgOD+rNbOTClSoreH1TggttLyEcDgN/nI7rc3QCSiE7helDgZLOOgmjBdILPZIDxg1XQM5SmPOOry0gcawh2B4Pp2ciQ3p5OuUzVYNG503+rlPUIoZ1BIZkTCnx8ezYJCXXhmMxXQwcpMVnNwmShr/Kzf+J3OehTusS0S332mk3tQAqvlwIDAQAB";
    public const string BinderManifestKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAsZLU4Dg9y7jpHxm2NWh9MFR38L3EIGb+HtEaWdLXq+3DdU4bgpd3K/WcNNTqo6BcMNO5HUqrPMUYsJQckGLKh4dboQFs5V3I6IM2yO/zByNmJD2E3X58DDQM6uu+jEuFfSlK3G5qhsoMGlyNO6bcw1B/wg9za9pPbPM/i0c23Flp+kPaGzdv4P3vzqNVbICGL0hF7UveUScGkQcfB+nnle64pFa87tp0DBkSAq5LgWotDJXcVTBmmZSWbdOM9vAQfpE73ewOEkBLvutbBuuOXRw7MoTPnyUnXqA4djdvuNT2xO97dGNkry3fPopz8Ic1C+gYso8969Lwu9kHa1nyMQIDAQAB";
#endif
    private const string RegistryBase = @"Software\ExtensionHubTests";

    public readonly string Root = Directory.CreateTempSubdirectory("hub-tests-").FullName;
    public readonly List<string[]> Spawned = [];
    public readonly RSA MovieListRsa = RSA.Create(2048);
    public readonly RSA BinderRsa = RSA.Create(2048);
    public readonly RSA HubRsa = RSA.Create(2048);
    public TimeSpan Offset = TimeSpan.Zero;
    public bool ProbeAnswer = true;
    // The media player this machine has: none unless a test installs one. The
    // real installation and its maintenance service are never asked.
    public Program.SuiteInventory Suite = new(false, false, null, null, null, null, "absent", false);
    public Func<object, JsonElement> Broker = _ => throw new IOException("No maintenance service in tests.");
    public HubEnvironment Env { get; }
    private readonly string registryRoot = RegistryBase + @"\" + Guid.NewGuid().ToString("N");

    public TestWorld(bool runFromLegacy = false, bool hubKey = true)
    {
        var local = Path.Combine(Root, "AppData", "Local");
        var profile = Path.Combine(Root, "profile");
        var process = runFromLegacy
            ? Path.Combine(local, "MovieListExtensionUpdater", "MovieListUpdater.exe")
            : Path.Combine(Root, "run", "ExtensionHubSetup.exe");
        foreach (var folder in new[] { local, Path.Combine(Root, "Programs"), Path.Combine(profile, "Desktop"),
                     Path.Combine(profile, "Documents"), Path.Combine(profile, "Downloads"), Path.Combine(Root, "OneDrive"),
                     Path.GetDirectoryName(process)! })
            Directory.CreateDirectory(folder);
        File.WriteAllText(process, "hub-binary " + Program.UpdaterVersion);
        var keys = new Dictionary<string, IReadOnlyList<SigningKey>>
        {
            ["movielist"] = [new SigningKey("movielist-1", MovieListRsa.ExportSubjectPublicKeyInfoPem())],
            ["binder"] = [new SigningKey("binder-1", BinderRsa.ExportSubjectPublicKeyInfoPem())],
            ["hub"] = hubKey ? [new SigningKey("hub-1", HubRsa.ExportSubjectPublicKeyInfoPem())] : []
        };
        Env = new HubEnvironment
        {
            LocalAppData = local,
            OtherChannelRoots = [Path.Combine(local, "OtherChannelHub")],
            Programs = Path.Combine(Root, "Programs"),
            UserProfile = profile,
            Desktop = Path.Combine(profile, "Desktop"),
            Documents = Path.Combine(profile, "Documents"),
            Downloads = Path.Combine(profile, "Downloads"),
            ProcessPath = process,
            RegistryPrefix = registryRoot + @"\",
            NameTag = ".test" + Guid.NewGuid().ToString("N")[..8],
            KeyOverride = keys,
            OneDriveFoldersOverride = () => [Path.Combine(Root, "OneDrive")]
        };
        Env.Now = () => DateTimeOffset.UtcNow + Offset;
        Env.Spawn = start =>
        {
            Spawned.Add(start.ArgumentList.Prepend(start.FileName).ToArray());
            return new SpawnedProcess(0, null);
        };
        Env.RewriteUrl = FeedServer.Rewrite;
        Env.ProbeOverride = (_, _) => ProbeAnswer;
        Env.SuiteOverride = () => Suite;
        Env.BrokerOverride = request => Broker(request);
        FeedServer.Files.Clear();
        FeedServer.Hits.Clear();
        Program.Env = Env;
    }

    public RSA KeyOf(Product product) => product.Legacy ? MovieListRsa : BinderRsa;
    public string ManifestKeyOf(Product product) => product.Legacy ? MovieListManifestKey : BinderManifestKey;

    // Each product in its own parent folder, as on a real machine.
    public string Folder(Product product) => Path.Combine(Root, "ext", product.Id, "Extension");

    public string RegistryPath(string path) => registryRoot + @"\" + path;

    public string? RunOnceValue(string name)
    {
        using var key = Env.OpenUserKey(Program.RunOncePath);
        return key?.GetValue(name) as string;
    }

    public static string Sign(RSA key, string text) =>
        Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));

    public static void WriteExtension(string folder, string manifestKey, string version, Action<Dictionary<string, object?>>? change = null)
    {
        Directory.CreateDirectory(folder);
        var manifest = new Dictionary<string, object?>
        {
            ["manifest_version"] = 3, ["name"] = "Test extension", ["version"] = version, ["key"] = manifestKey
        };
        change?.Invoke(manifest);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(manifest));
        File.WriteAllText(Path.Combine(folder, "background.js"), "// " + version);
    }

    public static byte[] Zip(params (string Name, string Content)[] entries) => Zip(entries, null);

    public static byte[] Zip((string Name, string Content)[] entries, Action<ZipArchiveEntry>? change)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                change?.Invoke(entry);
                if (name.EndsWith('/')) continue;
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        return buffer.ToArray();
    }

    // A release archive as the product's release workflow builds it.
    public byte[] ReleaseZip(Product product, string version, string? manifestKey = null, string? markProduct = null,
        bool mark = true, params (string Name, string Content)[] extra)
    {
        var entries = new List<(string, string)>
        {
            ("manifest.json", JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["manifest_version"] = 3, ["name"] = product.Name, ["version"] = version, ["key"] = manifestKey ?? ManifestKeyOf(product)
            })),
            ("background.js", "// " + version),
            ("assets/app.js", "// app " + version)
        };
        if (mark && (product.RequiresReleaseMark || markProduct is not null))
            entries.Add((Program.ReleaseMarkName, JsonSerializer.Serialize(new { productId = markProduct ?? product.Id, version })));
        entries.AddRange(extra);
        return Zip(entries.ToArray());
    }

    // Publishes update.json, its signature and the archive on the feed server.
    public (string Text, string Signature) Publish(Product product, string version, byte[] zip, RSA? signer = null,
        Action<Dictionary<string, object?>>? change = null)
    {
        var assetName = product.ArchiveName(version);
        var assetUrl = $"{product.ReleasePrefix}v{version}/{assetName}";
        var metadata = new Dictionary<string, object?>
        {
            ["schemaVersion"] = product.Legacy ? 1 : 2,
            ["extensionId"] = product.ExtensionId,
            ["version"] = version,
            ["assetName"] = assetName,
            ["assetUrl"] = assetUrl,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant(),
            ["size"] = zip.LongLength,
            ["publishedAt"] = "2026-12-13T10:00:00Z"
        };
        if (product.Legacy) metadata["minUpdaterVersion"] = "1.0.0";
        else
        {
            metadata["productId"] = product.Id;
            metadata["keyId"] = product.Id + "-1";
            metadata["minHubVersion"] = "2.0.0";
            metadata["notes"] = "Test release " + version;
        }
        change?.Invoke(metadata);
        var text = JsonSerializer.Serialize(metadata);
        var signature = Sign(signer ?? KeyOf(product), text);
        FeedServer.Put(product.LatestRoot + "update.json", text);
        FeedServer.Put(product.LatestRoot + "update.json.sig", signature);
        FeedServer.Put(assetUrl, zip);
        return (text, signature);
    }

    public void PublishHub(string version, string sha256, long size, RSA? signer = null,
        Action<Dictionary<string, object?>>? change = null, params (string Version, string Sha256, long Size)[] releases)
    {
        var feed = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["hubId"] = Program.HubId,
            ["keyId"] = "hub-1",
            ["version"] = version,
            ["assetName"] = Program.HubAssetName,
            ["assetUrl"] = $"{Program.HubReleasePrefix}v{version}/{Program.HubAssetName}",
            ["sha256"] = sha256,
            ["size"] = size,
            ["publishedAt"] = "2026-12-13T10:00:00Z",
            ["releases"] = releases.Select(release => new { version = release.Version, sha256 = release.Sha256, size = release.Size }).ToArray()
        };
        change?.Invoke(feed);
        var text = JsonSerializer.Serialize(feed);
        FeedServer.Put(Program.HubLatestRoot + "hub.json", text);
        FeedServer.Put(Program.HubLatestRoot + "hub.json.sig", Sign(signer ?? HubRsa, text));
    }

    // One native-messaging exchange: frames in, frames out.
    public static JsonElement Call(Product product, object request)
    {
        using var input = new MemoryStream();
        var body = JsonSerializer.SerializeToUtf8Bytes(request);
        input.Write(BitConverter.GetBytes(body.Length));
        input.Write(body);
        input.Position = 0;
        using var output = new MemoryStream();
        Program.ServeNativeHost(product, input, output);
        output.Position = 0;
        var frame = Program.ReadFrame(output) ?? throw new Exception("The host did not answer.");
        using var document = JsonDocument.Parse(frame);
        return document.RootElement.Clone();
    }

    public static JsonElement V2(Product product, string action, params (string Key, object? Value)[] fields)
    {
        var request = new Dictionary<string, object?>
        {
            ["protocolVersion"] = 2, ["productId"] = product.Id, ["requestId"] = Guid.NewGuid().ToString("N"), ["action"] = action
        };
        foreach (var (key, value) in fields) request[key] = value;
        return Call(product, request);
    }

    public static JsonElement V1(string action, params (string Key, object? Value)[] fields)
    {
        var request = new Dictionary<string, object?>
        {
            ["protocolVersion"] = 1, ["extensionId"] = Products.MovieList.ExtensionId, ["action"] = action
        };
        foreach (var (key, value) in fields) request[key] = value;
        return Call(Products.MovieList, request);
    }

    public void Dispose()
    {
        Program.Env = new HubEnvironment
        {
            // Never the real installation, even between two worlds.
            LocalAppData = Path.Combine(Path.GetTempPath(), "hub-tests-idle"),
            RegistryPrefix = RegistryBase + @"\idle\",
            NameTag = ".idle",
            SuiteOverride = () => new(false, false, null, null, null, null, "absent", false),
            BrokerOverride = _ => throw new IOException("No maintenance service in tests.")
        };
        try { Registry.CurrentUser.DeleteSubKeyTree(registryRoot, throwOnMissingSubKey: false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(Root, recursive: true);
                }
                break;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
        MovieListRsa.Dispose();
        BinderRsa.Dispose();
        HubRsa.Dispose();
    }

    public static void RemoveRegistryRoot()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(RegistryBase, throwOnMissingSubKey: false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
}

// Holds a named lock on another thread, the way another hub process would.
internal sealed class OtherProcessLock : IDisposable
{
    private readonly ManualResetEventSlim taken = new();
    private readonly ManualResetEventSlim release = new();
    private readonly Thread thread;

    public OtherProcessLock(Func<IDisposable> take)
    {
        thread = new Thread(() =>
        {
            using var held = take();
            taken.Set();
            release.Wait();
        });
        thread.Start();
        taken.Wait();
    }

    public void Dispose()
    {
        release.Set();
        thread.Join();
    }
}
