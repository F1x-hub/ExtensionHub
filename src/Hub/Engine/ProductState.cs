using System.Text.Json;

// Where a product keeps its state and how that state is read. Every product
// has the same files in its own folder, its own mutex and its own RunOnce
// entry, so one product never waits for, or repairs, another.
internal static partial class Program
{
    internal static readonly TimeSpan ConfirmationExpiry = TimeSpan.FromHours(24);
    internal static readonly TimeSpan StaleOperationAge = TimeSpan.FromMinutes(15);
    internal const string RunOncePath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    internal const string JournalUnreadable = "JOURNAL_UNREADABLE";

    internal static string StateDir(Product product) => Path.Combine(Env.LocalAppData, product.StateFolder);
    internal static string ConfigPath(Product product) => Path.Combine(StateDir(product), "install.json");
    internal static string JournalPath(Product product) => Path.Combine(StateDir(product), "operation.json");
    internal static string InputPath(Product product, string operationId) => Path.Combine(StateDir(product), $"operation-{operationId}.json");
    internal static string FeedCachePath(Product product) => Path.Combine(StateDir(product), "feed.json");
    internal static string ProofPath(Product product) => Path.Combine(StateDir(product), "proof.json");
    internal static string QuarantineDir(Product product) => Path.Combine(StateDir(product), "quarantine");
    internal static string DefaultFolder(Product product) => Path.Combine(Env.LocalAppData, product.DefaultFolder);

    // The setup of a product, or null when it is not connected. A file that
    // names another extension is not this product's setup: the id comes from
    // the product table, never from the file.
    internal static InstallConfig? LoadConfig(Product product)
    {
        var config = ReadJson<InstallConfig>(ConfigPath(product));
        if (config is null) return null;
        return string.Equals(config.ExtensionId, product.ExtensionId, StringComparison.Ordinal) ? config : null;
    }

    internal static bool HasForeignConfig(Product product)
    {
        var config = ReadJson<InstallConfig>(ConfigPath(product));
        return config is not null && !string.Equals(config.ExtensionId, product.ExtensionId, StringComparison.Ordinal);
    }

    // Folders of the other connected products, for the overlap rule.
    internal static IReadOnlyList<(Product Product, string Path)> OtherProductFolders(Product product) =>
        Products.All.Where(other => !ReferenceEquals(other, product))
            .Select(other => (other, LoadConfig(other)?.ExtensionPath ?? ""))
            .Where(pair => pair.Item2.Length > 0).ToArray();

    internal static bool IsConfiguredExtension(Product product, InstallConfig config)
    {
        if (!Directory.Exists(config.ExtensionPath)) return false;
        try
        {
            var manifestPath = Path.Combine(config.ExtensionPath, "manifest.json");
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var key = document.RootElement.GetProperty("key").GetString();
            return !string.IsNullOrWhiteSpace(key)
                && string.Equals(ComputeExtensionId(key), product.ExtensionId, StringComparison.Ordinal)
                && ReadCurrentManifestVersion(config.ExtensionPath) is not null;
        }
        catch
        {
            return false;
        }
    }

    internal sealed record JournalRead(OperationState? State, bool Unreadable);

    // Unreadable: the file exists but holds no journal of this product (empty,
    // damaged, or written for another product).
    internal static JournalRead ReadJournal(Product product)
    {
        var path = JournalPath(product);
        if (!File.Exists(path)) return new(null, false);
        var state = ReadJson<OperationState>(path);
        if (state is null) return new(null, true);
        if (state.ProductId is not null && !string.Equals(state.ProductId, product.Id, StringComparison.Ordinal)) return new(null, true);
        return new(state, false);
    }

    private static OperationState? ReadJournalBackup(Product product)
    {
        var state = ReadJson<OperationState>(JournalPath(product) + ".bak");
        if (state is null) return null;
        return state.ProductId is null || string.Equals(state.ProductId, product.Id, StringComparison.Ordinal) ? state : null;
    }

    internal static string WorkRoot(Product product, string installPath)
    {
        var parent = Directory.GetParent(Path.GetFullPath(installPath))?.FullName
            ?? throw new InvalidDataException("The extension install path has no parent directory.");
        return Path.Combine(parent, product.WorkFolderName);
    }

    internal static string GetRecoveryPath(Product product, string installPath, string operationId) =>
        Path.Combine(WorkRoot(product, installPath), "recovery", operationId);

    internal static string GetStagingPath(Product product, string installPath, string operationId) =>
        Path.Combine(WorkRoot(product, installPath), "staging", operationId);

    internal static string GetFailedPath(Product product, string installPath, string operationId) =>
        Path.Combine(WorkRoot(product, installPath), "failed", operationId);

    internal static bool SamePath(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    // A recovery copy is only ever <parent>\<work folder>\recovery\<guid>. A
    // journal that names anything else is not followed: the hub would move or
    // delete a folder it never created.
    internal static bool IsRecoveryCopyPath(Product product, string installPath, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var root = Path.Combine(WorkRoot(product, installPath), "recovery");
            return string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase)
                && Guid.TryParseExact(Path.GetFileName(full), "D", out _);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or InvalidDataException) { return false; }
    }

    // The recovery copy of an operation, or null when the journal names a path
    // the hub does not own.
    internal static string? RecoveryCopyOf(Product product, OperationState state)
    {
        try
        {
            var computed = GetRecoveryPath(product, state.InstallPath, state.OperationId);
            if (state.RecoveryPath is null) return Guid.TryParseExact(state.OperationId, "D", out _) ? computed : null;
            return IsRecoveryCopyPath(product, state.InstallPath, state.RecoveryPath) ? state.RecoveryPath : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or InvalidDataException) { return null; }
    }

    // Copies left in recovery\ that no journal accounts for, newest first.
    private static string? FindOrphanRecovery(Product product, InstallConfig config)
    {
        try
        {
            var root = Path.Combine(WorkRoot(product, config.ExtensionPath), "recovery");
            if (!Directory.Exists(root)) return null;
            return new DirectoryInfo(root).EnumerateDirectories()
                .Where(directory => Guid.TryParseExact(directory.Name, "D", out _))
                .OrderByDescending(directory => directory.LastWriteTimeUtc)
                .Select(directory => directory.FullName).FirstOrDefault();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { return null; }
    }

    private static OperationState SynthesizeRecovery(Product product, InstallConfig config, string copy, OperationState? known)
    {
        var now = Env.Now();
        return new OperationState
        {
            OperationId = Path.GetFileName(copy),
            Status = "recovery_required",
            Version = known?.Version ?? "",
            InstallPath = config.ExtensionPath,
            ErrorCode = JournalUnreadable,
            ErrorMessage = "The update journal was lost while a copy of the previous version exists. Open Extension Hub to choose what to keep.",
            StartedAt = known?.StartedAt ?? now,
            LastProgressAt = now,
            RecoveryPath = copy,
            ProductId = product.Id,
            PreviousVersion = ReadCurrentManifestVersion(copy)?.ToString(),
            // With the live folder in place the hub cannot tell which of the two is wanted.
            Manual = Directory.Exists(config.ExtensionPath) ? true : null
        };
    }

    // What a reader sees without the product mutex. Nothing is written.
    internal static OperationState? ViewJournal(Product product, InstallConfig? config)
    {
        var read = ReadJournal(product);
        if (!read.Unreadable)
        {
            if (read.State is not null || config is null) return read.State;
            var orphan = FindOrphanRecovery(product, config);
            return orphan is null ? null : SynthesizeRecovery(product, config, orphan, null);
        }
        var backup = ReadJournalBackup(product);
        return new OperationState
        {
            OperationId = backup?.OperationId ?? "",
            Status = "recovery_required",
            Version = backup?.Version ?? "",
            InstallPath = backup?.InstallPath ?? config?.ExtensionPath ?? "",
            ErrorCode = JournalUnreadable,
            ErrorMessage = "The update journal is not readable.",
            StartedAt = backup?.StartedAt ?? default,
            LastProgressAt = backup?.LastProgressAt ?? default,
            ProductId = product.Id
        };
    }

    // Turns a missing-but-needed or unreadable journal into a real one. The
    // caller holds the product mutex, so no executor is running and the disk
    // is not changing. An unreadable journal never means "no operation".
    internal static OperationState? RepairJournal(Product product, InstallConfig config)
    {
        var read = ReadJournal(product);
        if (!read.Unreadable)
        {
            if (read.State is not null) return read.State;
            var orphan = FindOrphanRecovery(product, config);
            if (orphan is null) return null;
            var found = SynthesizeRecovery(product, config, orphan, null);
            WriteJournal(JournalPath(product), found);
            HubLog.Write("journal.orphan-copy", ("product", product.Id), ("operation", found.OperationId));
            return found;
        }

        var backup = ReadJournalBackup(product);
        Quarantine(product, JournalPath(product), "operation");
        OperationState repaired;
        if (backup is not null)
        {
            repaired = backup;
            // The backup is one write behind. An operation that was running
            // then may have gone one step further; the disk decides.
            if (backup.Status is "queued" or "downloading" or "replacing" or "recovery_required")
            {
                repaired.Status = "recovery_required";
                repaired.ErrorCode = JournalUnreadable;
                repaired.ErrorMessage = "The update journal was damaged while an update was running.";
                repaired.LastProgressAt = Env.Now();
            }
        }
        else if (FindOrphanRecovery(product, config) is { } copy)
        {
            repaired = SynthesizeRecovery(product, config, copy, null);
        }
        else
        {
            // Nothing was moved: the live folder was never touched. Leftover
            // downloads are removed and the lost operation is closed.
            try { TryDeleteDirectory(Path.Combine(WorkRoot(product, config.ExtensionPath), "staging")); }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or NotSupportedException or PathTooLongException) { }
            var now = Env.Now();
            repaired = new OperationState
            {
                OperationId = Guid.NewGuid().ToString("D"),
                Status = "failed",
                InstallPath = config.ExtensionPath,
                ErrorCode = JournalUnreadable,
                ErrorMessage = "The update journal was not readable. The extension folder was not changed.",
                StartedAt = now,
                LastProgressAt = now,
                ProductId = product.Id
            };
        }
        WriteJournal(JournalPath(product), repaired);
        HubLog.Write("journal.repaired", ("product", product.Id), ("operation", repaired.OperationId), ("status", repaired.Status));
        return repaired;
    }

    // Moves a state file aside instead of deleting it: it may be the only
    // record of what happened.
    internal static void Quarantine(Product product, string file, string label)
    {
        try
        {
            if (!File.Exists(file)) return;
            var folder = QuarantineDir(product);
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, $"{label}-{Env.Now():yyyyMMddTHHmmssfff}-{RandomToken(3)}.json");
            File.Move(file, target);
            HubLog.Write("quarantine", ("product", product.Id), ("file", Path.GetFileName(file)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // Old data in a product's folder that belongs to another extension: the
    // product counts as not connected and its journal is never followed.
    // The caller holds the product mutex.
    internal static bool QuarantineForeignState(Product product)
    {
        if (!HasForeignConfig(product)) return false;
        Quarantine(product, JournalPath(product), "operation");
        Quarantine(product, JournalPath(product) + ".bak", "operation-bak");
        Quarantine(product, ConfigPath(product), "install");
        return true;
    }

    internal static bool HasQuarantine(Product product)
    {
        try { return Directory.Exists(QuarantineDir(product)) && Directory.EnumerateFiles(QuarantineDir(product), "install-*.json").Any(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
