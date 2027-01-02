using System.Diagnostics;

// The hub replaces itself. It is asked to by the client of any extension
// (hub_update in v2, apply_component "updater" in v1) or by its own window.
// An executable is installed only when hub.json, signed with the hub's own
// key, lists its version and SHA-256 - also when a product catalog offers it.
internal static partial class Program
{
    internal const string SelfUpdateRunOnceName = "ExtensionHubSelfUpdate" + Channel.NameTag;

    internal const string ReplaceDenied = "HUB_REPLACE_DENIED";

    // The verified hub the system did not let in: the person moves it by hand.
    internal static object ShowRefusedHub()
    {
        if (ReadSelfUpdate() is not { ErrorCode: ReplaceDenied } state) return ErrorResponse("FOLDER_UNAVAILABLE", "No refused hub is kept.");
        Platform.Current.OpenFolder(Platform.Current.HubToMoveByHand(SelfUpdateWork(state.OperationId)));
        return new { success = true };
    }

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
            var version = Platform.Current.ReadHubVersion(path)?.ToString(3);
            if (version is not null && ComponentCatalogValidator.CompareVersions(version, best) > 0) best = version;
        }
        return best;
    }

    private static bool HubCopiesAt(string version)
    {
        var main = Platform.Current.ReadHubVersion(Env.MainExe)?.ToString(3);
        if (main is null || ComponentCatalogValidator.CompareVersions(main, version) != 0 || !ProbeUpdater(Env.MainExe, version)) return false;
        if (!File.Exists(Env.LegacyExe)) return true;
        var legacy = Platform.Current.ReadHubVersion(Env.LegacyExe)?.ToString(3);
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

    internal static EngineResult StartSelfUpdateFromFeed(string? clientOperationId, bool force, bool byUser = false)
    {
        var feed = GetHubFeed(TimeSpan.FromSeconds(8), force);
        if (feed.Metadata is null || feed.Document is null)
            return EngineResult.Fail("HUB_FEED_UNAVAILABLE", "The Extension Hub release feed is unavailable: " + (feed.Error ?? "unknown") + ".");
        // The system refused to replace the hub with this very version. Asking
        // again on its own would only show its notices again; the button may.
        if (!byUser && ReadSelfUpdate() is { ErrorCode: ReplaceDenied } refused && refused.Version == feed.Metadata.Version)
            return EngineResult.Fail(new Problem(ReplaceDenied));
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
            [descriptor.AssetUrl, $"{HubReleasePrefix}v{descriptor.Version}/{Platform.Current.HubAssetName}"], "movielist-catalog", clientOperationId);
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
            Platform.Current.ProtectFolder(Env.SelfUpdateRoot);
            ComponentWorkCache.Prune(Env.SelfUpdateRoot, current is null ? [] : [current.OperationId], DateTimeOffset.UtcNow);
            Platform.Current.ProtectFolder(work);
            WriteJsonAtomic(Path.Combine(work, "input.json"), new SelfUpdateInput
            {
                HubFeedText = feed.Document!.Text,
                HubFeedSignature = feed.Document.Signature,
                AssetUrls = assetUrls.ToList()
            });
            Platform.Current.CopyWorker(work);
            var worker = Platform.Current.WorkerPath(work);
            var now = Env.Now();
            var state = new SelfUpdateState
            {
                OperationId = id, ClientOperationId = clientOperationId, Version = version, Sha256 = sha256, Size = size,
                Source = source, StartedAt = now, UpdatedAt = now
            };
            WriteJournal(SelfUpdateJournalPath, state);
            Platform.Current.RunAfterCrash(SelfUpdateRunOnceName, worker, "--self-update " + id);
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
        Platform.Current.ForgetAfterCrash(SelfUpdateRunOnceName, state.OperationId);
        try { ComponentWorkCache.Prune(Env.SelfUpdateRoot, [state.OperationId], DateTimeOffset.UtcNow); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // The worker: a copy of the hub that started the update, so the files it
    // replaces are never its own image.
    internal static int ExecuteSelfUpdate(string id)
    {
        SelfUpdateState? state = null;
        var windowWasOpen = false;
        try
        {
            state = ReadSelfUpdate() ?? throw new InvalidDataException("Missing self-update journal.");
            if (state.OperationId != id || !IsSelfUpdateRunning(state)) return 0;
            var work = SelfUpdateWork(id);
            RejectReparsePoints(work);
            if (!Env.IsRunningFrom(Platform.Current.WorkerPath(work))) throw new InvalidDataException("Invalid worker identity.");
            var input = ReadJson<SelfUpdateInput>(Path.Combine(work, "input.json")) ?? throw new InvalidDataException("Missing input.");
            // The journal and the input are files anyone under this account can
            // write; the signed feed is what is trusted.
            var feed = ParseHubFeed(input.HubFeedText, input.HubFeedSignature);
            if (!HubReleaseListed(feed, state.Version, state.Sha256, state.Size)) throw new ComponentFailure("HUB_RELEASE_NOT_LISTED");
            // A crash after the replacement is recovered through the probe.
            if (HubCopiesAt(state.Version)) { FinishSelfUpdate(state, "succeeded"); return 0; }
            if (ComponentCatalogValidator.CompareVersions(state.Version, InstalledHubVersion()) < 0) throw new ComponentFailure("COMPONENT_NOT_NEWER");

            SetSelfUpdatePhase(state, "downloading");
            var download = Platform.Current.DownloadPath(work);
            Exception? last = null;
            var downloaded = false;
            foreach (var url in input.AssetUrls.Where(IsHubDownloadUrl).Distinct(StringComparer.Ordinal))
            {
                try
                {
                    DownloadComponentFile(new ComponentDescriptor(state.Version, Platform.Current.HubAssetName, url, state.Sha256, state.Size, null, null, null), download);
                    downloaded = true;
                    break;
                }
                catch (IOException error) { last = error; }
            }
            if (!downloaded) throw new IOException("Hub download failed.", last);
            var candidate = Platform.Current.UnpackHub(download, work, state.Version);

            SetSelfUpdatePhase(state, "replacing");
            windowWasOpen = SingleInstance.Send("quit");
            // Both copies change under the gate and every product mutex: no
            // executor of any product runs while the hub's files are swapped.
            using (var locks = TakeEverything(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)))
            {
                if (!locks.Held) throw new ComponentFailure("PRODUCT_BUSY");
                ReplaceHubCopies(candidate, work, state.Version);
            }
            FinishSelfUpdate(state, "succeeded");
            if (windowWasOpen) Platform.Current.OpenHub(afterUpdate: true);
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
            // The person has to allow it, and the window says where.
            if (windowWasOpen && failure?.Code == ReplaceDenied) Platform.Current.OpenHub(afterUpdate: true);
            return 1;
        }
    }

    // A hub file comes from the hub's releases or, during the move from hubs
    // 1.x, from the MovieList releases under its old name. The SHA-256 from
    // the signed hub feed decides either way.
    private static bool IsHubDownloadUrl(string url) =>
        url.StartsWith(HubReleasePrefix, StringComparison.Ordinal) && url.EndsWith("/" + Platform.Current.HubAssetName, StringComparison.Ordinal)
        || url.StartsWith(ComponentCatalogValidator.RepositoryPrefix, StringComparison.Ordinal) && url.EndsWith("/MovieListSetup.exe", StringComparison.Ordinal);

    internal static void ReplaceHubCopies(string candidate, string work, string version) =>
        Platform.Current.ReplaceHub(candidate, work, version);

    // A program of .NET reads its parts from its own file while it starts. A hub
    // that a browser started a moment before the replacement would read them from
    // another file: it crashes, or Windows asks the person to install .NET. The
    // extension asks the hub every two seconds during an update, so this is not rare.
    internal static void WaitForRunningHubs(string executable)
    {
        for (var end = DateTime.UtcNow + TimeSpan.FromSeconds(10); DateTime.UtcNow < end && IsAnotherRunning(executable);) Thread.Sleep(20);
    }

    internal static bool IsAnotherRunning(string executable)
    {
        var running = false;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
        {
            using (process)
            {
                try
                {
                    running |= process.Id != Environment.ProcessId && MayBeProcessOf(process.MainModule?.FileName, executable);
                }
                // Another answer of the first moments. A process of another person is refused.
                catch (System.ComponentModel.Win32Exception error) { running |= error.NativeErrorCode != 5; }
                catch (InvalidOperationException) { }
            }
        }
        return running;
    }

    // In the first moments of a process, and those are the ones that matter,
    // Windows names no file, or ntdll.dll. The process was found by the name of
    // the program, so a file of another name means that it is still starting.
    internal static bool MayBeProcessOf(string? file, string executable) =>
        string.Equals(file, executable, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(Path.GetFileName(file), Path.GetFileName(executable), StringComparison.OrdinalIgnoreCase);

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
}
