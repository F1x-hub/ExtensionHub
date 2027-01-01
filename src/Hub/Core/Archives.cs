using System.IO.Compression;
using System.Text.Json;

internal static partial class Program
{
    internal const long MaxDownloadBytes = 512L * 1024 * 1024;
    private const long MaxArchiveBytes = 512L * 1024 * 1024;
    private const int MaxArchiveEntries = 20_000;
    private const int MaxArchiveSegment = 255;
    private const int MaxArchivePath = 1024;
    // The release mark every product archive may carry; required for products
    // whose table row says so.
    internal const string ReleaseMarkName = "hub-product.json";
    // Folder proofs are written by the hub only; an archive must never bring one.
    internal const string ProofPrefix = "hub-proof-";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    // Everything is judged from the names before a single file is written.
    internal static void ValidateArchive(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count == 0 || archive.Entries.Count > MaxArchiveEntries)
            throw new InvalidDataException("The archive has an invalid number of entries.");
        long totalBytes = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith('/') || normalized.Split('/').Contains("..") || !names.Add(NameKey(normalized.TrimEnd('/'))))
                throw new InvalidDataException("The archive contains an unsafe or duplicate path.");
            var isFolder = normalized.EndsWith('/');
            var segments = normalized.TrimEnd('/').Split('/');
            if (normalized.Length > MaxArchivePath || segments.Any(segment => !IsSafeSegment(segment)))
                throw new InvalidDataException("The archive contains a name Windows cannot store safely.");
            // Unix symbolic link: S_IFLNK in the upper half of the external attributes.
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("The archive contains a symbolic link.");
            if (segments.Length == 1 && segments[0].StartsWith(ProofPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The archive contains a folder proof file.");
            for (var depth = 1; depth < segments.Length; depth++) folders.Add(string.Join('/', segments.Take(depth)));
            if (isFolder) folders.Add(string.Join('/', segments));
            else files.Add(string.Join('/', segments));
            totalBytes += entry.Length;
            if (totalBytes > MaxArchiveBytes) throw new InvalidDataException("The archive is too large after extraction.");
        }
        // "a" as a file and "a/b" as a file cannot both be extracted.
        if (files.Overlaps(folders)) throw new InvalidDataException("The archive contains an unsafe or duplicate path.");
    }

    // A Mac volume also takes two Unicode forms of one name for the same name.
    private static string NameKey(string name) => OperatingSystem.IsMacOS() ? name.Normalize() : name;

    private static bool IsSafeSegment(string segment)
    {
        if (segment.Length == 0 || segment.Length > MaxArchiveSegment || segment is "." or "..") return false;
        // macOS counts bytes, not characters.
        if (OperatingSystem.IsMacOS() && System.Text.Encoding.UTF8.GetByteCount(segment) > MaxArchiveSegment) return false;
        if (segment[^1] is '.' or ' ') return false;
        foreach (var character in segment)
            if (character < 0x20 || character is ':' or '<' or '>' or '"' or '|' or '?' or '*') return false;
        var stem = segment.Split('.', 2)[0].TrimEnd(' ');
        return !ReservedNames.Contains(stem);
    }

    internal static void ValidateManifest(string path, UpdateMetadata metadata)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var version = root.GetProperty("version").GetString();
        var key = root.GetProperty("key").GetString();
        if (!string.Equals(version, metadata.Version, StringComparison.Ordinal))
            throw new InvalidDataException("The archive manifest version does not match metadata.");
        if (string.IsNullOrWhiteSpace(key) || ComputeExtensionId(key) != metadata.ExtensionId)
            throw new InvalidDataException("The archive extension identity does not match metadata.");
    }

    // hub-product.json is written by the product's release workflow only. A
    // mark of another product is rejected for every product; a missing mark is
    // rejected where the table requires one.
    internal static void ValidateReleaseMark(Product product, string extractionPath, string version)
    {
        var markPath = Path.Combine(extractionPath, ReleaseMarkName);
        if (!File.Exists(markPath))
        {
            if (product.RequiresReleaseMark)
                throw new InvalidDataException("The archive has no release mark: it was not built by the release workflow.");
            return;
        }
        try
        {
            if (new FileInfo(markPath).Length > 16 * 1024) throw new InvalidDataException("The release mark is too large.");
            using var document = JsonDocument.Parse(File.ReadAllText(markPath));
            var root = document.RootElement;
            var productId = root.GetProperty("productId").GetString();
            var markVersion = root.GetProperty("version").GetString();
            if (!string.Equals(productId, product.Id, StringComparison.Ordinal))
                throw new InvalidDataException("The release mark belongs to another product.");
            if (!string.Equals(markVersion, version, StringComparison.Ordinal))
                throw new InvalidDataException("The release mark names another version.");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("The release mark is not readable.", error);
        }
    }

    // Validates, extracts and checks one release archive. Returns the folder
    // that holds the new extension.
    internal static string PrepareRelease(Product product, string archivePath, string stageRoot, UpdateMetadata metadata)
    {
        var extractionPath = Path.Combine(stageRoot, "extension");
        Directory.CreateDirectory(extractionPath);
        ValidateArchive(archivePath);
        ZipFile.ExtractToDirectory(archivePath, extractionPath, overwriteFiles: false);
        var manifestPath = Path.Combine(extractionPath, "manifest.json");
        if (!File.Exists(manifestPath)) throw new InvalidDataException("The archive does not contain manifest.json at its root.");
        ValidateManifest(manifestPath, metadata);
        ValidateReleaseMark(product, extractionPath, metadata.Version);
        return extractionPath;
    }
}
