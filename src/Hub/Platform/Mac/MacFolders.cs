using System.Text;

// Which places on a Mac an extension folder may have: section 4 of docs/macos.md.
internal sealed partial class MacPlatform
{
    public string? DownloadsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    private static readonly string[] SystemFolders =
        ["/Applications", "/Library", "/System", "/bin", "/cores", "/dev", "/opt", "/private/etc", "/sbin", "/usr"];

    public string RealPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return path;
        var tail = "";
        for (var head = path; ;)
        {
            if (Native.RealPath(head) is { } real) return tail.Length == 0 ? real : Path.Combine(real, tail);
            if (Path.GetDirectoryName(head) is not { } parent) return path;
            tail = tail.Length == 0 ? Path.GetFileName(head) : Path.Combine(Path.GetFileName(head), tail);
            head = parent;
        }
    }

    // Good for a comparison now, never for storing: the device number may
    // change with a restart.
    public FolderIdentity? Identify(string path) =>
        Native.Identify(path) is { } identity ? new FolderIdentity(identity.Device, identity.Inode, 0, RealPath(path)) : null;

    public Problem? CheckPlace(HubEnvironment env, string full, FolderUse use)
    {
        var real = RealPath(full);
        // The hub stores real paths. One that leads elsewhere now was replaced
        // with a link after it was connected.
        if (use is FolderUse.Replace or FolderUse.Recover && !SameText(real, full))
            return new Problem("FOLDER_REPARSE") { Path = full };
        var parts = real.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length == 2 && parts[0] is "Volumes")
            return new Problem("FOLDER_PROTECTED") { Detail = "drive_root", Path = full };
        if (File.Exists(real))
            return new Problem("FOLDER_PATH_INVALID") { Detail = "is_file" };
        var exists = Directory.Exists(real);
        if (!exists && use is not (FolderUse.Fresh or FolderUse.Recover))
            return new Problem("FOLDER_MISSING") { Path = full };
        if (exists && Identify(real) is null)
            return new Problem("FOLDER_PATH_INVALID") { Detail = "cannot_open" };

        if (Inside(env.UserProfile, real))
            return new Problem("FOLDER_PROTECTED") { Detail = "profile", Path = env.UserProfile };
        if (Inside(env.ExtensionsRoot, real))
            return new Problem("FOLDER_PROTECTED") { Detail = "extensions_root", Path = env.ExtensionsRoot };
        // Everything inside them too: an update makes the hub a new program for
        // macOS, which would ask for the same access again each time.
        foreach (var (folder, detail) in new[] { (env.Desktop, "desktop"), (env.Documents, "documents"), (env.Downloads, "downloads") })
            if (!string.IsNullOrEmpty(folder) && Inside(real, folder))
                return new Problem("FOLDER_CONSENT") { Detail = detail, Path = folder };
        var library = Path.Combine(env.UserProfile, "Library");
        foreach (var cloud in new[] { Path.Combine(library, "Mobile Documents"), Path.Combine(library, "CloudStorage") })
            if (Inside(real, cloud))
                return new Problem("FOLDER_ONEDRIVE") { Detail = "icloud", Path = cloud };
        foreach (var folder in env.OtherChannelRoots.Prepend(env.HubRoot))
            if (Inside(real, folder) || Inside(folder, real))
                return new Problem("FOLDER_PROTECTED") { Detail = "hub", Path = folder };
        foreach (var folder in SystemFolders.Append(library).Append(env.Applications))
            if (Inside(real, folder))
                return new Problem("FOLDER_PROTECTED") { Detail = "system", Path = folder };
        for (var index = 0; index < parts.Length; index++)
            if (parts[index].EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                return new Problem("FOLDER_PROTECTED") { Detail = "app", Path = "/" + string.Join('/', parts[..(index + 1)]) };

        var nearest = real;
        while (!Directory.Exists(nearest)) nearest = Path.GetDirectoryName(nearest)!;
        var (local, removable) = Native.Volume(nearest);
        if (!local) return new Problem("FOLDER_NETWORK");
        return removable ? new Problem("FOLDER_REMOVABLE") : null;
    }

    // By identity, and by text for a folder that does not exist yet.
    private bool Inside(string path, string container)
    {
        if (FolderRules.IsInsideOrSame(path, container)) return true;
        var (inner, outer) = (RealPath(path), RealPath(container));
        return SameText(inner, outer) || inner.Length > outer.Length && inner[outer.Length] == '/' && SameText(inner[..outer.Length], outer);
    }

    // As a Mac volume compares names: without case and Unicode form.
    private static bool SameText(string first, string second) =>
        string.Equals(first.Normalize(NormalizationForm.FormD), second.Normalize(NormalizationForm.FormD), StringComparison.OrdinalIgnoreCase);
}
