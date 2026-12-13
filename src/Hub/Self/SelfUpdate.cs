using System.Diagnostics;

// The hub replaces itself. It is asked to by the client of any extension
// (hub_update in v2, apply_component "updater" in v1) or by its own window.
// An executable is installed only when hub.json, signed with the hub's own
// key, lists its version and SHA-256 - also when a product catalog offers it.
internal static partial class Program
{
    private const string SelfUpdateRunOnceName = "ExtensionHubSelfUpdate" + Channel.NameTag;

    internal sealed class SelfUpdateState
    {
        public string OperationId { get; set; } = "";
        // The id the v1 client sent with apply_component; it polls for this id.
        public string? ClientOperationId { get; set; }
        public string Version { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public long Size { get; set; }
        public string Source { get; set; } = "feed";
        public string Status { get; set; } = "queued";
        public string? ErrorCode { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public int WorkerPid { get; set; }
        public DateTimeOffset? WorkerStartedAt { get; set; }
    }

    internal sealed class SelfUpdateInput
    {
        public string HubFeedText { get; set; } = "";
        public string HubFeedSignature { get; set; } = "";
        public List<string> AssetUrls { get; set; } = new();
    }

    internal static string SelfUpdateJournalPath => Path.Combine(Env.SelfUpdateRoot, "operation.json");
    private static string SelfUpdateWork(string id) => Path.Combine(Env.SelfUpdateRoot, id);

    internal static SelfUpdateState? ReadSelfUpdate() => ReadJson<SelfUpdateState>(SelfUpdateJournalPath);

    internal static bool IsSelfUpdateRunning(SelfUpdateState? state) =>
        state?.Status is "queued" or "downloading" or "replacing" or "verifying";

    internal static bool IsSelfUpdateRunning() => IsSelfUpdateRunning(ReadSelfUpdate());

    // The newest hub on this machine: this process, the main copy or the copy
    // at the old place.
    internal static string InstalledHubVersion()
    {
        var best = UpdaterVersion;
        foreach (var path in new[] { Env.MainExe, Env.LegacyExe })
        {
            var version = ReadUpdaterVersion(path)?.ToString(3);
            if (version is not null && ComponentCatalogValidator.CompareVersions(version, best) > 0) best = version;
        }
        return best;
    }

    private static bool HubCopiesAt(string version)
    {
        var main = ReadUpdaterVersion(Env.MainExe)?.ToString(3);
        if (main is null || ComponentCatalogValidator.CompareVersions(main, version) != 0 || !ProbeUpdater(Env.MainExe, version)) return false;
        if (!File.Exists(Env.LegacyExe)) return true;
        var legacy = ReadUpdaterVersion(Env.LegacyExe)?.ToString(3);
        return legacy is not null && ComponentCatalogValidator.CompareVersions(legacy, version) >= 0;
    }

    // A product in the middle of a replacement, or a running MovieList
    // component, holds the self-update back. A product that waits for the
    // browser or for recovery does not: the new hub can finish both.
    private static bool AnyProductBusy()
    {
        if (IsComponentOperationRunning(ReadComponentOperation())) return true;
        foreach (var product in Products.All)
        {
            var state = ReadJournal(product).State;
            if (state is null || !IsReplacingNow(state)) continue;
            if (IsExecutorAlive(state) || !IsRecoverableStaleOperation(state)) return true;
        }
        return false;
    }

    internal static EngineResult StartSelfUpdateFromFeed(string? clientOperationId, bool force)
    {
        var feed = GetHubFeed(TimeSpan.FromSeconds(8), force);
        if (feed.Metadata is null || feed.Document is null)
            return EngineResult.Fail("HUB_FEED_UNAVAILABLE", "The Extension Hub release feed is unavailable: " + (feed.Error ?? "unknown") + ".");
        using var gate = TakeGate(GateWait);
        if (!gate.Held) return EngineResult.Fail("HUB_UPDATING", "Extension Hub is busy.");
        return StartSelfUpdate(feed, feed.Metadata.Version, feed.Metadata.Sha256, feed.Metadata.Size,
            [feed.Metadata.AssetUrl], "feed", clientOperationId);
    }

    // The MovieList catalog names a hub executable (hubs 1.x are updated this
    // way). The catalog key alone must not give power over every product, so
    // the file is taken only when the hub's own feed lists it. The caller
    // holds the gate.
    private static EngineResult StartSelfUpdateFromCatalog(ComponentDescriptor descriptor, string clientOperationId)
    {
        var feed = GetHubFeed(TimeSpan.FromSeconds(8), force: false);
        if (feed.Metadata is null || !HubReleaseListed(feed.Metadata, descriptor.Version, descriptor.Sha256, descriptor.Size))
            feed = GetHubFeed(TimeSpan.FromSeconds(8), force: true);
        if (feed.Metadata is null || !HubReleaseListed(feed.Metadata, descriptor.Version, descriptor.Sha256, descriptor.Size))
            return EngineResult.Fail("HUB_RELEASE_NOT_LISTED", "The hub feed does not list this executable.");
        return StartSelfUpdate(feed, descriptor.Version, descriptor.Sha256, descriptor.Size,
            [descriptor.AssetUrl, $"{HubReleasePrefix}v{descriptor.Version}/{HubAssetName}"], "movielist-catalog", clientOperationId);
    }

    // The caller holds the gate.
    private static EngineResult StartSelfUpdate(HubFeed feed, string version, string sha256, long size,
        IReadOnlyList<string> assetUrls, string source, string? clientOperationId)
    {
        var current = ReadSelfUpdate();
        if (IsSelfUpdateRunning(current))
        {
            // The same request again: the client keeps polling the same id.
            return clientOperationId is not null && current!.ClientOperationId == clientOperationId
                ? EngineResult.Done()
                : EngineResult.Fail("HUB_UPDATING", "Extension Hub is already updating itself.");
        }
        // The hub is never downgraded and never reinstalled at the same version.
        if (ComponentCatalogValidator.CompareVersions(version, InstalledHubVersion()) <= 0)
            return EngineResult.Fail("HUB_UP_TO_DATE", "Extension Hub is already at this version or newer.");
        if (AnyProductBusy())
            return EngineResult.Fail("PRODUCT_BUSY", "An extension or component update is running.");

        var id = Guid.NewGuid().ToString("D");
        var work = SelfUpdateWork(id);
        try
        {
            ProtectUserComponentDirectory(Env.SelfUpdateRoot);
            ComponentWorkCache.Prune(Env.SelfUpdateRoot, current is null ? [] : [current.OperationId], DateTimeOffset.UtcNow);
            ProtectUserComponentDirectory(work);
            WriteJsonAtomic(Path.Combine(work, "input.json"), new SelfUpdateInput
            {
                HubFeedText = feed.Document!.Text,
                HubFeedSignature = feed.Document.Signature,
                AssetUrls = assetUrls.ToList()
            });
            var worker = Path.Combine(work, "worker.exe");
            File.Copy(Env.ProcessPath, worker);
            var now = Env.Now();
            var state = new SelfUpdateState
            {
                OperationId = id, ClientOperationId = clientOperationId, Version = version, Sha256 = sha256, Size = size,
                Source = source, StartedAt = now, UpdatedAt = now
            };
            WriteJournal(SelfUpdateJournalPath, state);
            using (var runOnce = Env.CreateUserKey(RunOncePath))
                runOnce.SetValue("!" + SelfUpdateRunOnceName, $"\"{worker}\" --self-update {id}");
            var start = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--self-update");
            start.ArgumentList.Add(id);
            var process = Env.Spawn(start);
            if (process is not null)
            {
                state.WorkerPid = process.Pid;
                state.WorkerStartedAt = process.StartedAt;
                WriteJournal(SelfUpdateJournalPath, state);
            }
            HubLog.Write("selfupdate.queued", ("operation", id), ("version", version), ("source", source));
            return EngineResult.Done();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            HubLog.Write("selfupdate.start-failed", ("error", error.GetType().Name));
            var failed = ReadSelfUpdate();
            if (failed?.OperationId == id) FinishSelfUpdate(failed, "failed", "HUB_UPDATE_START_FAILED");
            return EngineResult.Fail("HUB_UPDATE_START_FAILED", "The hub update could not be started.");
        }
    }

    private static void SetSelfUpdatePhase(SelfUpdateState state, string status)
    {
        state.Status = status;
        state.UpdatedAt = Env.Now();
        WriteJournal(SelfUpdateJournalPath, state);
    }

    private static void FinishSelfUpdate(SelfUpdateState state, string status, string? errorCode = null)
    {
        state.ErrorCode = errorCode;
        SetSelfUpdatePhase(state, status);
        HubLog.Write("selfupdate." + status, ("operation", state.OperationId), ("version", state.Version), ("code", errorCode));
        if (status == "recovery_required") return;
        try
        {
            using var key = Env.OpenUserKey(RunOncePath, writable: true);
            if (key?.GetValue("!" + SelfUpdateRunOnceName) is string command && command.EndsWith(state.OperationId, StringComparison.Ordinal))
                key.DeleteValue("!" + SelfUpdateRunOnceName, throwOnMissingValue: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        try { ComponentWorkCache.Prune(Env.SelfUpdateRoot, [state.OperationId], DateTimeOffset.UtcNow); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // The worker: a copy of the hub that started the update, so the files it
    // replaces are never its own image.
    internal static int ExecuteSelfUpdate(string id)
    {
        SelfUpdateState? state = null;
        try
        {
            state = ReadSelfUpdate() ?? throw new InvalidDataException("Missing self-update journal.");
            if (state.OperationId != id || !IsSelfUpdateRunning(state)) return 0;
            var work = SelfUpdateWork(id);
            RejectReparsePoints(work);
            if (!Env.IsRunningFrom(Path.Combine(work, "worker.exe"))) throw new InvalidDataException("Invalid worker identity.");
            var input = ReadJson<SelfUpdateInput>(Path.Combine(work, "input.json")) ?? throw new InvalidDataException("Missing input.");
            // The journal and the input are files anyone under this account can
            // write; the signed feed is what is trusted.
            var feed = ParseHubFeed(input.HubFeedText, input.HubFeedSignature);
            if (!HubReleaseListed(feed, state.Version, state.Sha256, state.Size)) throw new ComponentFailure("HUB_RELEASE_NOT_LISTED");
            // A crash after the replacement is recovered through the probe.
            if (HubCopiesAt(state.Version)) { FinishSelfUpdate(state, "succeeded"); return 0; }
            if (ComponentCatalogValidator.CompareVersions(state.Version, InstalledHubVersion()) < 0) throw new ComponentFailure("COMPONENT_NOT_NEWER");

            SetSelfUpdatePhase(state, "downloading");
            var candidate = Path.Combine(work, "candidate.exe");
            Exception? last = null;
            var downloaded = false;
            foreach (var url in input.AssetUrls.Where(IsHubDownloadUrl).Distinct(StringComparer.Ordinal))
            {
                try
                {
                    DownloadComponentFile(new ComponentDescriptor(state.Version, HubAssetName, url, state.Sha256, state.Size, null, null, null), candidate);
                    downloaded = true;
                    break;
                }
                catch (IOException error) { last = error; }
            }
            if (!downloaded) throw new IOException("Hub download failed.", last);
            if (!ProbeUpdater(candidate, state.Version)) throw new ComponentFailure("UPDATER_PROBE_FAILED");

            SetSelfUpdatePhase(state, "replacing");
            var windowWasOpen = SingleInstance.Send("quit");
            // Both copies change under the gate and every product mutex: no
            // executor of any product runs while the hub's files are swapped.
            using (var locks = TakeEverything(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)))
            {
                if (!locks.Held) throw new ComponentFailure("PRODUCT_BUSY");
                ReplaceHubCopies(candidate, work, state.Version);
            }
            FinishSelfUpdate(state, "succeeded");
            if (windowWasOpen) StartHubWindow(afterUpdate: true);
            return 0;
        }
        catch (Exception error)
        {
            var failure = error as ComponentFailure;
            HubLog.Write("selfupdate.error", ("operation", id), ("error", failure?.Code ?? error.GetType().Name));
            var current = ReadSelfUpdate() ?? state;
            if (current?.OperationId == id)
            {
                FinishSelfUpdate(current,
                    failure is not null && failure.Code.EndsWith("RECOVERY_REQUIRED", StringComparison.Ordinal) ? "recovery_required" : "failed",
                    failure?.Code ?? "HUB_UPDATE_FAILED");
            }
            return 1;
        }
    }

    // A hub file comes from the hub's releases or, during the move from hubs
    // 1.x, from the MovieList releases under its old name. The SHA-256 from
    // the signed hub feed decides either way.
    private static bool IsHubDownloadUrl(string url) =>
        url.StartsWith(HubReleasePrefix, StringComparison.Ordinal) && url.EndsWith("/" + HubAssetName, StringComparison.Ordinal)
        || url.StartsWith(ComponentCatalogValidator.RepositoryPrefix, StringComparison.Ordinal) && url.EndsWith("/MovieListSetup.exe", StringComparison.Ordinal);

    // The main copy first, then the copy at the old place if there is one. The
    // caller holds the gate and every product mutex.
    internal static void ReplaceHubCopies(string candidate, string work, string version)
    {
        bool Probe(string path) => ProbeUpdater(path, version);
        ReplaceUpdaterFile(candidate, Env.MainExe, Path.Combine(work, "previous-main.exe"), Probe);
        if (!File.Exists(Env.LegacyExe)) return;
        try
        {
            ReplaceUpdaterFile(candidate, Env.LegacyExe, Path.Combine(work, "previous-legacy.exe"), Probe);
        }
        catch (ComponentFailure) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The old copy stays whole and older: it hands calls to the newer
            // main copy, and the next start brings it up to date.
            HubLog.Write("selfupdate.legacy-kept", ("error", error.GetType().Name));
        }
    }

    // A worker that died is noticed by any later call: the journal is closed
    // by what is on disk, so the client stops waiting.
    internal static void MaintainSelfUpdate()
    {
        var state = ReadSelfUpdate();
        if (!IsSelfUpdateRunning(state) || Env.Now() - state!.UpdatedAt <= StaleOperationAge) return;
        if (IsWorkerAlive(state)) return;
        using var gate = TakeGate(TimeSpan.Zero);
        if (!gate.Held) return;
        var current = ReadSelfUpdate();
        if (current is null || current.OperationId != state.OperationId || !IsSelfUpdateRunning(current)) return;
        if (HubCopiesAt(current.Version) || ComponentCatalogValidator.CompareVersions(UpdaterVersion, current.Version) >= 0)
            FinishSelfUpdate(current, "succeeded");
        else
            FinishSelfUpdate(current, "failed", "HUB_UPDATE_INTERRUPTED");
    }

    private static bool IsWorkerAlive(SelfUpdateState state)
    {
        if (state.WorkerPid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(state.WorkerPid);
            if (state.WorkerStartedAt is null) return true;
            return Math.Abs((new DateTimeOffset(process.StartTime.ToUniversalTime()) - state.WorkerStartedAt.Value).TotalSeconds) < 10;
        }
        catch { return false; }
    }

    // The user leaves a failed or stuck hub update. Returns null when the id
    // is not a hub update.
    private static object? DismissSelfUpdate(string? operationId)
    {
        var state = ReadSelfUpdate();
        if (state is null || operationId is null || state.OperationId != operationId && state.ClientOperationId != operationId) return null;
        if (state.Status is not ("recovery_required" or "failed"))
            return ErrorResponse("DISMISS_INVALID", "No matching component operation can be dismissed.");
        FinishSelfUpdate(state, "dismissed", state.ErrorCode);
        return new { success = true, operationId, status = "dismissed" };
    }

    internal static void StartHubWindow(bool afterUpdate)
    {
        try
        {
            var start = new ProcessStartInfo(File.Exists(Env.MainExe) ? Env.MainExe : Env.ProcessPath) { UseShellExecute = false };
            start.ArgumentList.Add("--setup");
            if (afterUpdate) start.ArgumentList.Add("--after-update");
            Env.Spawn(start);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { }
    }
}
