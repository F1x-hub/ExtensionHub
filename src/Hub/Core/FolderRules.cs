using System.Text.Json;

// Two paths name one folder when the volume serial and the file id are equal.
// Strings do not decide it: PROGRA~1, subst drives and different spellings of
// one path all compare unequal as text.
internal sealed record FolderIdentity(ulong Volume, ulong IdLow, ulong IdHigh, string FinalPath)
{
    public bool Same(FolderIdentity other) => Volume == other.Volume && IdLow == other.IdLow && IdHigh == other.IdHigh;
}

internal enum FolderUse
{
    // An existing unpacked extension the user points the hub at.
    Connect,
    // The connected folder, right before it is moved or replaced.
    Replace,
    // A folder the hub is about to create: it may be missing or empty.
    Fresh,
    // The install path during recovery: it may be missing or half written, so
    // only the path itself is judged, never the content.
    Recover
}

// Folders the hub refuses to connect, replace, move or delete. Checked when a
// folder is connected, before every replacement and before every move during
// recovery. A refusal is a code with values; Core/Problem.cs has the sentences.
internal static class FolderRules
{
    private const int MaxTreeEntries = 50_000;
    private const long MaxManifestBytes = 1024 * 1024;

    public static Problem? Check(HubEnvironment env, Product product, string path, FolderUse use,
        IReadOnlyList<(Product Product, string Path)> otherProducts)
    {
        string full;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                return new Problem("FOLDER_PATH_INVALID") { Detail = "not_full" };
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new Problem("FOLDER_PATH_INVALID");
        }

        if (Platform.Current.CheckPlace(env, full, use) is { } misplaced) return misplaced;
        var exists = Directory.Exists(full);

        // Replacing a folder moves it away as a whole: another product inside
        // it, or around it, would disappear with it.
        foreach (var (other, otherPath) in otherProducts)
        {
            if (string.Equals(other.Id, product.Id, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(otherPath)) continue;
            if (IsInsideOrSame(full, otherPath) || IsInsideOrSame(otherPath, full))
                return new Problem("FOLDER_OTHER_PRODUCT") { ProductId = product.Id, OtherProductId = other.Id, Path = otherPath };
        }

        for (var current = new DirectoryInfo(full); current is not null; current = current.Parent)
        {
            var git = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                return new Problem("FOLDER_GIT") { Path = current.FullName };
        }
        if (IsDevOutputPath(full))
            return new Problem("FOLDER_DEV_BUILD");

        if (!exists || use == FolderUse.Recover) return null;
        if (use == FolderUse.Fresh && Program.IsEmptyFolder(full)) return null;

        var manifest = Path.Combine(full, "manifest.json");
        if (!File.Exists(manifest))
            return use == FolderUse.Fresh
                ? new Problem("FOLDER_NOT_EMPTY") { ProductId = product.Id }
                : new Problem("FOLDER_NO_MANIFEST") { ProductId = product.Id };
        string? key;
        bool dev;
        try
        {
            if (new FileInfo(manifest).Length > MaxManifestBytes) throw new InvalidDataException();
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            var rootElement = document.RootElement;
            key = rootElement.ValueKind == JsonValueKind.Object && rootElement.TryGetProperty("key", out var keyElement)
                && keyElement.ValueKind == JsonValueKind.String ? keyElement.GetString() : null;
            dev = IsDevManifest(rootElement);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new Problem("FOLDER_NO_MANIFEST") { Detail = "unreadable", ProductId = product.Id };
        }
        if (string.IsNullOrWhiteSpace(key))
            return new Problem("FOLDER_NO_KEY") { ProductId = product.Id };
        string extensionId;
        try { extensionId = Program.ComputeExtensionId(key); }
        catch (FormatException) { return new Problem("FOLDER_NO_KEY") { Detail = "damaged", ProductId = product.Id }; }
        if (!string.Equals(extensionId, product.ExtensionId, StringComparison.Ordinal))
            return new Problem("FOLDER_WRONG_EXTENSION") { ProductId = product.Id, OtherProductId = Products.ByExtensionId(extensionId)?.Id };
        if (dev)
            return new Problem("FOLDER_DEV_BUILD");

        return CheckTree(full);
    }

    private static Problem? CheckTree(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var count = 0;
        try
        {
            while (pending.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++count > MaxTreeEntries)
                        return new Problem("FOLDER_TOO_LARGE");
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        return new Problem("FOLDER_REPARSE") { Detail = "inside", Path = entry };
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(entry);
                        continue;
                    }
                    if (!string.Equals(directory, root, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Path.GetFileName(entry), "manifest.json", StringComparison.OrdinalIgnoreCase)
                        && IsExtensionManifest(entry))
                        return new Problem("FOLDER_NESTED_EXTENSION") { Path = Path.GetDirectoryName(entry) };
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new Problem("FOLDER_PATH_INVALID") { Detail = "cannot_read", Reason = error.Message };
        }
        return null;
    }

    private static bool IsExtensionManifest(string file)
    {
        try
        {
            if (new FileInfo(file).Length > MaxManifestBytes) return false;
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("manifest_version", out _);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    // A WXT dev build: the reload command it adds, or its dev server in the CSP.
    private static bool IsDevManifest(JsonElement manifest)
    {
        if (manifest.ValueKind != JsonValueKind.Object) return false;
        if (manifest.TryGetProperty("commands", out var commands) && commands.ValueKind == JsonValueKind.Object
            && commands.TryGetProperty("wxt:reload-extension", out _)) return true;
        if (manifest.TryGetProperty("content_security_policy", out var policy))
        {
            var text = policy.GetRawText();
            if (text.Contains("localhost", StringComparison.OrdinalIgnoreCase) || text.Contains("127.0.0.1", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool IsDevOutputPath(string full)
    {
        var parts = full.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < parts.Length - 1; index++)
        {
            if (string.Equals(parts[index], ".output", StringComparison.OrdinalIgnoreCase)
                && parts[index + 1].EndsWith("-dev", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // True when path is container or lies inside it. Compared by folder
    // identity while walking up from path, never by text.
    public static bool IsInsideOrSame(string path, string container)
    {
        FolderIdentity? target;
        try { target = Identify(container); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (target is null) return false;
        DirectoryInfo? current;
        try { current = new DirectoryInfo(Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        for (; current is not null; current = current.Parent)
        {
            var identity = Identify(current.FullName);
            if (identity is not null && identity.Same(target)) return true;
        }
        return false;
    }

    public static bool SameFolder(string first, string second)
    {
        var a = Identify(first);
        var b = Identify(second);
        return a is not null && b is not null && a.Same(b);
    }

    public static FolderIdentity? Identify(string path) => Platform.Current.Identify(path);
}
