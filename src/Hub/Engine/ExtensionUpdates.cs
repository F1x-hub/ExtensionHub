using System.Diagnostics;
using System.Text;
using System.Text.Json;

// Replacing the folder of one product. Protocol v1, protocol v2 and the hub
// window all end up here; none of them touches a folder on its own.
internal static partial class Program
{
    private static readonly TimeSpan GateWait = TimeSpan.FromSeconds(3);

    internal static bool IsActiveOperation(OperationState state) =>
        state.Status is "queued" or "downloading" or "replacing" or "awaiting_confirmation";

    internal static bool IsReplacingNow(OperationState? state) =>
        state?.Status is "queued" or "downloading" or "replacing";

    internal static bool IsExpiredConfirmation(OperationState state) =>
        string.Equals(state.Status, "awaiting_confirmation", StringComparison.Ordinal)
        && state.LastProgressAt != default
        && Env.Now() - state.LastProgressAt > ConfirmationExpiry;

    internal static bool IsRecoverableStaleOperation(OperationState state)
    {
        if (state.Status is "recovery_required") return true;
        if (state.Status is not ("queued" or "downloading" or "replacing")) return false;
        var lastProgress = state.LastProgressAt == default ? state.StartedAt : state.LastProgressAt;
        return lastProgress != default
            && Env.Now() - lastProgress > StaleOperationAge
            && !IsExecutorAlive(state);
    }

    internal static bool IsExecutorAlive(OperationState state)
    {
        if (state.ExecutorPid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(state.ExecutorPid);
            if (state.ExecutorStartedAt is null) return true;
            var actualStart = new DateTimeOffset(process.StartTime.ToUniversalTime());
            return Math.Abs((actualStart - state.ExecutorStartedAt.Value).TotalSeconds) < 10;
        }
        catch
        {
            return false;
        }
    }

    // The executable that later commands (executor, RunOnce) should name: the
    // installed hub, not a file the user may delete from Downloads.
    internal static string StableExecutable()
    {
        if (Env.IsRunningFrom(Env.MainExe) || Env.IsRunningFrom(Env.LegacyExe)) return Env.ProcessPath;
        return File.Exists(Env.MainExe) ? Env.MainExe : Env.ProcessPath;
    }

    // Starts replacing a product's folder with a verified release. The caller
    // has verified the metadata and its signature. The gate is held only while
    // the journal is written; the work itself runs in the executor.
    internal static EngineResult StartApplyCore(Product product, InstallConfig config, Guid operationId,
        string metadataText, string signature, UpdateMetadata metadata, bool fresh = false, bool ignoreSkipped = false)
    {
        using var locks = TakeGateAndProduct(product, GateWait, TimeSpan.Zero);
        if (!locks.Held)
            return EngineResult.Fail("UPDATE_IN_PROGRESS", "Another update operation is already running.");
        if (IsSelfUpdateRunning())
            return EngineResult.Fail("HUB_UPDATING", "A component update is already running.");
        // A player worker holds this mutex while it runs; between its start and
        // the moment it takes the mutex, only its journal says so.
        if (product.Legacy && IsComponentOperationRunning(ReadComponentOperation()))
            return EngineResult.Fail("UPDATE_IN_PROGRESS", "A component update is already running.");

        OperationState? state = null;
        try
        {
            var existing = RepairJournal(product, config);
            if (existing?.CleanupPending == true)
            {
                RetryCleanup(product, existing);
                existing = ReadJournal(product).State;
                if (existing?.CleanupPending == true)
                    return EngineResult.Fail("CLEANUP_PENDING", "The previous update is still cleaning up temporary files.");
            }
            if (existing is not null && string.Equals(existing.Status, "recovery_required", StringComparison.Ordinal))
            {
                return EngineResult.Fail("RECOVERY_REQUIRED",
                    existing.ErrorMessage ?? "The previous update requires recovery before another update can start.");
            }
            if (existing is not null && IsExpiredConfirmation(existing))
            {
                CloseAwaitingConfirmation(product, existing, "CONFIRMATION_EXPIRED",
                    "The installed version was never confirmed by the browser.");
                existing = ReadJournal(product).State;
            }
            if (existing is not null && IsActiveOperation(existing))
            {
                if (!IsRecoverableStaleOperation(existing))
                    return EngineResult.Fail("UPDATE_IN_PROGRESS", "Another update operation is already running.");

                RecoverInterruptedOperation(product, existing, config);
                existing = ReadJournal(product).State;
                if (existing is not null && string.Equals(existing.Status, "recovery_required", StringComparison.Ordinal))
                {
                    return EngineResult.Fail("RECOVERY_REQUIRED",
                        existing.ErrorMessage ?? "The previous update requires recovery before another update can start.");
                }
            }

            var currentVersion = ReadCurrentManifestVersion(config.ExtensionPath);
            if (currentVersion is not null
                && CompareVersions(metadata.Version, currentVersion) <= 0)
            {
                return EngineResult.Fail("UPDATE_NOT_NEWER", "The release is not newer than the installed version.");
            }

            var refusal = FolderRules.Check(Env, product, config.ExtensionPath, fresh ? FolderUse.Fresh : FolderUse.Replace,
                OtherProductFolders(product));
            if (refusal is not null) return EngineResult.Fail(refusal.Code, refusal.Message);
            // Hubs 1.x started an update here without knowing what is installed.
            if (!fresh && currentVersion is null)
                return EngineResult.Fail("EXTENSION_FOLDER_INVALID", "The installed version cannot be read from the extension folder.");
            if (!ignoreSkipped && string.Equals(config.SkippedVersion, metadata.Version, StringComparison.Ordinal))
                return EngineResult.Fail("VERSION_SKIPPED", "This version was rolled back in Extension Hub and is not installed again automatically.");

            var now = Env.Now();
            state = new OperationState
            {
                OperationId = operationId.ToString("D"),
                Status = "queued",
                Version = metadata.Version,
                InstallPath = config.ExtensionPath,
                StartedAt = now,
                LastProgressAt = now,
                ProductId = product.Id,
                PreviousVersion = currentVersion?.ToString(),
                LastWorking = KeptLastWorking(product, config, existing),
                Fresh = fresh ? true : null
            };
            WriteJournal(JournalPath(product), state);
            WriteJsonAtomic(InputPath(product, state.OperationId), new OperationInput
            {
                MetadataText = metadataText,
                Signature = signature,
                Metadata = metadata,
                InstallPath = config.ExtensionPath
            });

            RegisterRecoveryRunOnce(product, state.OperationId);

            var executable = StableExecutable();
            if (string.IsNullOrWhiteSpace(executable))
                return EngineResult.Fail("EXECUTABLE_PATH_UNKNOWN", "The updater executable path is unavailable.");

            var start = new ProcessStartInfo { FileName = executable, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--execute");
            start.ArgumentList.Add(product.Id);
            start.ArgumentList.Add(state.OperationId);
            var process = Env.Spawn(start);
            if (process is null)
                return EngineResult.Fail("EXECUTOR_START_FAILED", "The update executor could not be started.");

            state.ExecutorPid = process.Pid;
            state.ExecutorStartedAt = process.StartedAt;
            state.LastProgressAt = Env.Now();
            WriteJournal(JournalPath(product), state);
            if (config.SkippedVersion is not null)
            {
                // A newer release, or the user's own request, ends the skip.
                config.SkippedVersion = null;
                WriteJsonAtomic(ConfigPath(product), config);
            }
            HubLog.Write("apply.queued", ("product", product.Id), ("operation", state.OperationId), ("version", state.Version));
            return EngineResult.Done(state);
        }
        catch (Exception error)
        {
            if (state is not null)
            {
                state.Status = "failed";
                state.ErrorCode = "EXECUTOR_START_FAILED";
                state.ErrorMessage = error.Message;
                state.CleanupPending = true;
                state.LastProgressAt = Env.Now();
                WriteJournal(JournalPath(product), state);
                RetryCleanup(product, state);
                RemoveRecoveryRunOnce(product, state.OperationId);
            }
            return EngineResult.Fail("EXECUTOR_START_FAILED", error.Message);
        }
    }

    // The copy of the last confirmed version survives into the next operation.
    private static LastWorkingCopy? KeptLastWorking(Product product, InstallConfig config, OperationState? previous)
    {
        var copy = previous?.LastWorking;
        if (copy is null || !IsRecoveryCopyPath(product, config.ExtensionPath, copy.Path) || !Directory.Exists(copy.Path)) return null;
        return copy;
    }

    internal static EngineResult ConfirmCore(Product product, InstallConfig config, string? operationId, string? version, string? proof, bool requireProof)
    {
        if (!Guid.TryParse(operationId, out _))
            return EngineResult.Fail("CONFIRMATION_INVALID", "The update operation identifier is invalid.");

        using var mutex = TryProduct(product);
        if (!mutex.Held)
            return EngineResult.Fail("UPDATE_IN_PROGRESS", "Another update operation is already running.");

        var state = ReadJournal(product).State;
        if (state is null || !string.Equals(state.OperationId, operationId, StringComparison.Ordinal)
            || !string.Equals(state.Version, version, StringComparison.Ordinal)
            || !(string.Equals(state.Status, "awaiting_confirmation", StringComparison.Ordinal)
                // A browser started long after the swap still proves activation.
                || state.Status == "failed" && state.ErrorCode == "CONFIRMATION_EXPIRED"))
        {
            return EngineResult.Fail("CONFIRMATION_INVALID", "No matching update is waiting for confirmation.");
        }

        var installedVersion = ReadCurrentManifestVersion(config.ExtensionPath);
        if (installedVersion is null || CompareVersions(version!, installedVersion) != 0)
            return EngineResult.Fail("CONFIRMATION_INVALID", "The installed extension version does not match the update.");

        // Only a caller that read the file from the new folder knows the nonce.
        if (requireProof && (string.IsNullOrEmpty(state.ConfirmNonce)
            || !string.Equals(state.ConfirmNonce, proof, StringComparison.Ordinal)))
            return EngineResult.Fail("FOLDER_NOT_LOADED", "The browser does not load the folder Extension Hub updated.");

        state.Status = "succeeded";
        state.ErrorCode = null;
        state.ErrorMessage = null;
        state.ConfirmedAt = Env.Now();
        state.CleanupPending = true;
        state.LastProgressAt = Env.Now();
        // The new version works: the copy of the one before it is not needed.
        DropLastWorking(product, state);
        RemoveConfirmProof(state);
        WriteJournal(JournalPath(product), state);
        RetryCleanup(product, state);
        RemoveRecoveryRunOnce(product, state.OperationId);
        HubLog.Write("apply.confirmed", ("product", product.Id), ("operation", state.OperationId), ("version", state.Version));
        return EngineResult.Done(state);
    }

    // The extension calls this after Chrome reloaded and still runs another
    // version: the configured folder is not the loaded one, so waiting longer
    // would only block every later extension and component update.
    internal static EngineResult AbandonCore(Product product, string? operationId, string errorCode)
    {
        if (!Guid.TryParse(operationId, out _))
            return EngineResult.Fail("ABANDON_INVALID", "The update operation identifier is invalid.");

        using var mutex = TryProduct(product);
        if (!mutex.Held)
            return EngineResult.Fail("UPDATE_IN_PROGRESS", "Another update operation is already running.");

        var state = ReadJournal(product).State;
        if (state is null || !string.Equals(state.OperationId, operationId, StringComparison.Ordinal)
            || !string.Equals(state.Status, "awaiting_confirmation", StringComparison.Ordinal))
            return EngineResult.Fail("ABANDON_INVALID", "No matching update is waiting for confirmation.");
        CloseAwaitingConfirmation(product, state, errorCode,
            "Chrome did not load the updated folder. Select the folder loaded in Chrome in MovieList Hub.");
        return EngineResult.Done(state);
    }

    // The new files stay in place (the version on disk is already the release).
    // Staging and the startup recovery entry are removed; the copy of the
    // previous version is kept as the last working one until a later version
    // is confirmed, so the user can roll back in the hub window.
    internal static void CloseAwaitingConfirmation(Product product, OperationState state, string errorCode, string message)
    {
        state.Status = "failed";
        state.ErrorCode = errorCode;
        state.ErrorMessage = message;
        if (state.LastWorking is null && state.Fresh != true && RecoveryCopyOf(product, state) is { } copy && Directory.Exists(copy))
        {
            state.LastWorking = new LastWorkingCopy
            {
                Version = state.PreviousVersion ?? ReadCurrentManifestVersion(copy)?.ToString(),
                Path = copy,
                OperationId = state.OperationId
            };
        }
        state.CleanupPending = true;
        state.LastProgressAt = Env.Now();
        WriteJournal(JournalPath(product), state);
        RetryCleanup(product, state);
        RemoveRecoveryRunOnce(product, state.OperationId);
        HubLog.Write("apply.closed", ("product", product.Id), ("operation", state.OperationId), ("code", errorCode));
    }

    private static void DropLastWorking(Product product, OperationState state)
    {
        var copy = state.LastWorking;
        state.LastWorking = null;
        if (copy is not null && IsRecoveryCopyPath(product, state.InstallPath, copy.Path)) TryDeleteDirectory(copy.Path);
    }

    private static void RemoveConfirmProof(OperationState state)
    {
        if (string.IsNullOrEmpty(state.ConfirmProofFile) || !IsProofFileName(state.ConfirmProofFile)) return;
        TryDeleteFile(Path.Combine(state.InstallPath, state.ConfirmProofFile));
    }

    // Housekeeping a reader may do: repair, stale recovery, expiry, cleanup.
    // Everything that writes happens under the product mutex; with the mutex
    // busy an executor is at work and nothing is touched.
    internal static void MaintainProduct(Product product, InstallConfig config)
    {
        var read = ReadJournal(product);
        var state = read.State;
        var needsWork = read.Unreadable
            || state is null && FindOrphanRecovery(product, config) is not null
            || state is not null && (IsRecoverableStaleOperation(state) || IsExpiredConfirmation(state) || state.CleanupPending);
        if (needsWork)
        {
            using var mutex = TryProduct(product);
            if (mutex.Held)
            {
                state = RepairJournal(product, config);
                if (state is not null && state.Manual != true && IsRecoverableStaleOperation(state))
                {
                    RecoverInterruptedOperation(product, state, config);
                    state = ReadJournal(product).State;
                }
                if (state is not null && IsExpiredConfirmation(state))
                {
                    CloseAwaitingConfirmation(product, state, "CONFIRMATION_EXPIRED", "The installed version was never confirmed by the browser.");
                    state = ReadJournal(product).State;
                }
                if (state?.CleanupPending == true) RetryCleanup(product, state);
            }
        }
        PruneOrphanOperationInputs(product, ReadJournal(product).State?.OperationId);
    }

    // Inputs of earlier operations hold release metadata only; cleanup removes
    // the current input alone, so older ones would accumulate indefinitely.
    private static void PruneOrphanOperationInputs(Product product, string? currentOperationId)
    {
        try
        {
            if (!Directory.Exists(StateDir(product))) return;
            foreach (var file in Directory.EnumerateFiles(StateDir(product), "operation-*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(file)["operation-".Length..];
                if (!Guid.TryParseExact(name, "D", out _)) continue;
                if (string.Equals(name, currentOperationId, StringComparison.OrdinalIgnoreCase)) continue;
                TryDeleteFile(file);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Pruning is housekeeping; the next status call retries it.
        }
    }

    internal static void ExecuteOperation(Product product, string operationId)
    {
        using var mutex = TakeProduct(product, TimeSpan.FromSeconds(30));
        // A host killed while it held the lock leaves it abandoned; the
        // executor then owns it and must not fail the queued update.
        if (!mutex.Held) return;
        try
        {
            var config = LoadConfig(product)
                ?? throw new InvalidOperationException("Updater setup is not configured.");
            var state = ReadJournal(product).State
                ?? throw new InvalidOperationException("Operation state was not found.");
            if (!string.Equals(state.OperationId, operationId, StringComparison.Ordinal)
                || !string.Equals(state.Status, "queued", StringComparison.Ordinal))
            {
                return;
            }

            var input = ReadJson<OperationInput>(InputPath(product, operationId))
                ?? throw new InvalidOperationException("Operation input was not found.");
            if (!string.Equals(
                    Path.GetFullPath(input.InstallPath),
                    Path.GetFullPath(config.ExtensionPath),
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(input.InstallPath, state.InstallPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The operation target no longer matches setup.");
            }

            var validatedMetadata = ParseAndValidateMetadata(input.MetadataText, product);
            if (!VerifyProductSignature(product, validatedMetadata, input.MetadataText, input.Signature))
            {
                throw new InvalidDataException("The operation metadata signature is invalid.");
            }
            if (!string.Equals(validatedMetadata.Version, state.Version, StringComparison.Ordinal))
            {
                throw new InvalidDataException("The operation version no longer matches signed metadata.");
            }
            input.Metadata = validatedMetadata;
            var fresh = state.Fresh == true;
            UpdateOperationState(product, operationId, state => state.Status = "downloading");

            var stageRoot = GetStagingPath(product, input.InstallPath, operationId);
            Directory.CreateDirectory(stageRoot);
            var archivePath = Path.Combine(stageRoot, input.Metadata.AssetName);
            DownloadFile(input.Metadata.AssetUrls, archivePath, input.Metadata.Sha256, input.Metadata.Size);
            var extractionPath = PrepareRelease(product, archivePath, stageRoot, input.Metadata);

            // The proof of the new folder: written before the swap, so the live
            // folder is never written to for a confirmation.
            var proofFile = ProofPrefix + RandomToken(8) + ".json";
            var nonce = RandomToken(24);
            File.WriteAllText(Path.Combine(extractionPath, proofFile), JsonSerializer.Serialize(new { nonce }), new UTF8Encoding(false));

            // The folder may have changed since the request: judge it again
            // right before it is moved.
            var refusal = FolderRules.Check(Env, product, input.InstallPath, fresh ? FolderUse.Fresh : FolderUse.Replace,
                OtherProductFolders(product));
            if (refusal is not null) throw new InvalidDataException(refusal.Message);
            RemoveFolderProof(product);

            var recoveryPath = GetRecoveryPath(product, input.InstallPath, operationId);
            UpdateOperationState(product, operationId, state =>
            {
                state.Status = "replacing";
                state.ConfirmProofFile = proofFile;
                state.ConfirmNonce = nonce;
            });
            if (fresh)
            {
                // Checked as empty or missing a moment ago; an empty folder is
                // removed so the release can take its name.
                if (Directory.Exists(input.InstallPath)) Directory.Delete(input.InstallPath, recursive: false);
                MoveWithRetry(extractionPath, input.InstallPath);
            }
            else
            {
                UpdateOperationState(product, operationId, state => state.RecoveryPath = recoveryPath);
                DeleteKnownDirectory(recoveryPath);
                MoveWithRetry(input.InstallPath, recoveryPath);
                try
                {
                    MoveWithRetry(extractionPath, input.InstallPath);
                }
                catch
                {
                    if (!Directory.Exists(input.InstallPath) && Directory.Exists(recoveryPath))
                    {
                        MoveWithRetry(recoveryPath, input.InstallPath);
                    }
                    throw;
                }
            }

            // A first install of a v1 product has no client that could confirm
            // it before the folder is loaded into the browser.
            var finished = fresh && product.Legacy;
            UpdateOperationState(product, operationId, state =>
            {
                state.Status = finished ? "succeeded" : "awaiting_confirmation";
                state.ErrorCode = null;
                state.ErrorMessage = null;
                if (finished)
                {
                    state.ConfirmedAt = Env.Now();
                    state.CleanupPending = true;
                }
            });
            if (finished)
            {
                var done = ReadJournal(product).State;
                if (done is not null) RetryCleanup(product, done);
                RemoveRecoveryRunOnce(product, operationId);
            }
            HubLog.Write("apply.replaced", ("product", product.Id), ("operation", operationId), ("version", state.Version));
        }
        catch (Exception error)
        {
            HubLog.Write("apply.failed", ("product", product.Id), ("operation", operationId), ("error", error.GetType().Name));
            try
            {
                var failedState = ReadJournal(product).State;
                if (failedState is not null
                    && string.Equals(failedState.OperationId, operationId, StringComparison.Ordinal)
                    && string.Equals(failedState.Status, "replacing", StringComparison.Ordinal))
                {
                    RecoverInterruptedOperation(
                        product,
                        failedState,
                        config: LoadConfig(product) ?? throw new InvalidOperationException("Updater setup is not configured."),
                        interruptionMessage: error.Message);
                }
                else
                {
                    UpdateOperationState(product, operationId, state =>
                    {
                        state.Status = "failed";
                        state.ErrorCode = "EXECUTION_FAILED";
                        state.ErrorMessage = error.Message;
                        state.CleanupPending = true;
                    });
                    var cleanupState = ReadJournal(product).State;
                    if (cleanupState is not null) RetryCleanup(product, cleanupState);
                    RemoveRecoveryRunOnce(product, operationId);
                }
            }
            catch
            {
                // Keep the original executor failure from being masked by a
                // second journal failure during crash recovery.
            }
        }
    }

    private static void UpdateOperationState(Product product, string operationId, Action<OperationState> update)
    {
        var state = ReadJournal(product).State;
        if (state is null || !string.Equals(state.OperationId, operationId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The update operation journal no longer matches the executor.");
        }
        update(state);
        state.LastProgressAt = Env.Now();
        WriteJournal(JournalPath(product), state);
    }

    // Brings the folder back to a whole state after an interrupted operation.
    // The caller holds the product mutex. The live folder is never deleted
    // here: it is moved aside first and removed only after the copy is back.
    internal static void RecoverInterruptedOperation(
        Product product,
        OperationState state,
        InstallConfig config,
        string? interruptionMessage = null)
    {
        var currentVersion = ReadCurrentManifestVersion(config.ExtensionPath);
        if (currentVersion is not null && TryParseStableVersion(state.Version, out var targetVersion)
            && targetVersion.CompareTo(currentVersion) == 0)
        {
            state.Status = "awaiting_confirmation";
            state.ErrorCode = null;
            state.ErrorMessage = null;
            state.LastProgressAt = Env.Now();
            WriteJournal(JournalPath(product), state);
            RemoveRecoveryRunOnce(product, state.OperationId);
            return;
        }

        var wasReplacing = string.Equals(state.Status, "replacing", StringComparison.Ordinal)
            || string.Equals(state.Status, "recovery_required", StringComparison.Ordinal);
        try
        {
            // The journal is followed only where it names the connected folder.
            if (!SamePath(state.InstallPath, config.ExtensionPath))
                throw new InvalidDataException("The update journal names another folder than the connected one.");
            var recoveryPath = RecoveryCopyOf(product, state);
            if (recoveryPath is not null && Directory.Exists(recoveryPath))
            {
                var refusal = FolderRules.Check(Env, product, state.InstallPath, FolderUse.Recover, OtherProductFolders(product));
                if (refusal is not null) throw new InvalidDataException(refusal.Message);
                RestoreCopy(product, state.InstallPath, recoveryPath, state.OperationId);
            }
            else if (wasReplacing && state.Fresh != true && !Directory.Exists(state.InstallPath))
            {
                state.Status = "recovery_required";
                state.ErrorCode = "RECOVERY_REQUIRED";
                state.ErrorMessage = "The extension folder is missing and no recovery copy is available.";
                state.LastProgressAt = Env.Now();
                WriteJournal(JournalPath(product), state);
                RegisterRecoveryRunOnce(product, state.OperationId);
                return;
            }

            state.Status = "failed";
            state.ErrorCode = interruptionMessage is null
                ? "RECOVERED_AFTER_INTERRUPTION"
                : "UPDATE_REPLACEMENT_FAILED";
            state.ErrorMessage = interruptionMessage is null
                ? "The interrupted update was rolled back."
                : $"The extension folder could not be replaced and the update was rolled back: {interruptionMessage}";
            state.Manual = null;
            state.CleanupPending = true;
            state.LastProgressAt = Env.Now();
            WriteJournal(JournalPath(product), state);
            RetryCleanup(product, state);
            RemoveRecoveryRunOnce(product, state.OperationId);
            HubLog.Write("apply.recovered", ("product", product.Id), ("operation", state.OperationId), ("code", state.ErrorCode));
        }
        catch (Exception error)
        {
            state.Status = "recovery_required";
            state.ErrorCode = "RECOVERY_REQUIRED";
            state.ErrorMessage = error.Message;
            state.LastProgressAt = Env.Now();
            WriteJournal(JournalPath(product), state);
            RegisterRecoveryRunOnce(product, state.OperationId);
            HubLog.Write("apply.recovery-required", ("product", product.Id), ("operation", state.OperationId));
        }
    }

    // Puts a copy back in place of the live folder. Whatever is there now is
    // moved to failed\ first and deleted only once the copy is in place.
    private static void RestoreCopy(Product product, string installPath, string copy, string operationId)
    {
        string? aside = null;
        if (Directory.Exists(installPath))
        {
            aside = GetFailedPath(product, installPath, operationId);
            if (Directory.Exists(aside)) aside += "-" + RandomToken(4);
            MoveWithRetry(installPath, aside);
        }
        try
        {
            MoveWithRetry(copy, installPath);
        }
        catch
        {
            if (aside is not null && !Directory.Exists(installPath) && Directory.Exists(aside)) MoveWithRetry(aside, installPath);
            throw;
        }
        if (aside is null) return;
        TryDeleteDirectory(aside);
        try
        {
            var failedRoot = Path.GetDirectoryName(aside)!;
            if (Directory.Exists(failedRoot) && !Directory.EnumerateFileSystemEntries(failedRoot).Any()) Directory.Delete(failedRoot);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static int RecoverOperationAtLogon(Product product, string operationId)
    {
        var config = LoadConfig(product);
        if (config is null) return 1;

        // At logon a self-update may hold every product for a few seconds.
        using var mutex = TakeProduct(product, TimeSpan.FromSeconds(60));
        if (!mutex.Held) return 1;

        var state = RepairJournal(product, config);
        if (state is null || !string.Equals(state.OperationId, operationId, StringComparison.Ordinal))
        {
            RemoveRecoveryRunOnce(product, operationId);
            return 0;
        }

        if (IsExecutorAlive(state)) return 0;
        if (state.Status is "awaiting_confirmation" or "succeeded" or "failed")
        {
            if (state.CleanupPending) RetryCleanup(product, state);
            RemoveRecoveryRunOnce(product, operationId);
            return 0;
        }
        if (state.Manual == true) return 0;

        RecoverInterruptedOperation(product, state, config);
        return 0;
    }

    private static bool CleanupOperationArtifacts(Product product, OperationState state)
    {
        var recoveryClean = false;
        var stagingClean = false;
        try
        {
            var recovery = RecoveryCopyOf(product, state);
            // The copy kept as the last working version is not a leftover.
            recoveryClean = recovery is null || SamePath(recovery, state.LastWorking?.Path) || TryDeleteDirectory(recovery);
            stagingClean = !Guid.TryParseExact(state.OperationId, "D", out _)
                || TryDeleteDirectory(GetStagingPath(product, state.InstallPath, state.OperationId));
        }
        catch
        {
            // Keep cleanup_pending when a damaged journal cannot resolve its paths.
        }
        var inputClean = !Guid.TryParseExact(state.OperationId, "D", out _) || TryDeleteFile(InputPath(product, state.OperationId));
        return recoveryClean && stagingClean && inputClean;
    }

    internal static void RetryCleanup(Product product, OperationState state)
    {
        state.CleanupPending = !CleanupOperationArtifacts(product, state);
        state.LastProgressAt = Env.Now();
        WriteJournal(JournalPath(product), state);
    }

    // ---- rollback and manual recovery, from the hub window only ----

    // The copy the user can go back to, with its version.
    internal static (string Path, string? Version)? RollbackTarget(Product product, InstallConfig config, OperationState? state)
    {
        if (state is null || !SamePath(state.InstallPath, config.ExtensionPath)) return null;
        if (state.LastWorking is { } kept && IsRecoveryCopyPath(product, config.ExtensionPath, kept.Path) && Directory.Exists(kept.Path))
            return (kept.Path, kept.Version ?? ReadCurrentManifestVersion(kept.Path)?.ToString());
        if (state.Status is "awaiting_confirmation" && state.Fresh != true
            && RecoveryCopyOf(product, state) is { } own && Directory.Exists(own))
            return (own, state.PreviousVersion ?? ReadCurrentManifestVersion(own)?.ToString());
        return null;
    }

    // Puts the last working version back. The version that is removed is not
    // installed again until the user asks for it.
    internal static EngineResult RollbackCore(Product product)
    {
        using var locks = TakeGateAndProduct(product, GateWait, TimeSpan.FromSeconds(2));
        if (!locks.Held) return EngineResult.Fail("UPDATE_IN_PROGRESS", "Сейчас идёт другое обновление. Повторите через минуту.");
        var config = LoadConfig(product);
        if (config is null) return EngineResult.Fail("NOT_CONNECTED", $"{product.Name} не подключён.");
        var state = RepairJournal(product, config);
        var target = RollbackTarget(product, config, state);
        if (state is null || target is null) return EngineResult.Fail("ROLLBACK_UNAVAILABLE", "Копии прежней версии нет.");
        if (ReadFolderExtensionId(target.Value.Path) != product.ExtensionId)
            return EngineResult.Fail("ROLLBACK_UNAVAILABLE", "Копия прежней версии повреждена.");
        var refusal = FolderRules.Check(Env, product, config.ExtensionPath, FolderUse.Recover, OtherProductFolders(product));
        if (refusal is not null) return EngineResult.Fail(refusal.Code, refusal.Message);

        var removedVersion = ReadCurrentManifestVersion(config.ExtensionPath)?.ToString() ?? state.Version;
        try
        {
            RestoreCopy(product, config.ExtensionPath, target.Value.Path, state.OperationId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return EngineResult.Fail("ROLLBACK_FAILED", "Не удалось вернуть прежнюю версию: " + error.Message);
        }
        state.Status = "failed";
        state.ErrorCode = "ROLLED_BACK";
        state.ErrorMessage = $"Version {removedVersion} was rolled back in Extension Hub.";
        state.LastWorking = null;
        state.Manual = null;
        state.CleanupPending = true;
        state.LastProgressAt = Env.Now();
        WriteJournal(JournalPath(product), state);
        RetryCleanup(product, state);
        RemoveRecoveryRunOnce(product, state.OperationId);
        if (TryParseStableVersion(removedVersion, out _))
        {
            config.SkippedVersion = removedVersion;
            WriteJsonAtomic(ConfigPath(product), config);
        }
        HubLog.Write("rollback", ("product", product.Id), ("removed", removedVersion), ("restored", target.Value.Version));
        return EngineResult.Done(state);
    }

    // A lost journal with both the live folder and a copy present: the user
    // says which one stays.
    internal static EngineResult ResolveManualRecovery(Product product, bool restoreCopy)
    {
        using var locks = TakeGateAndProduct(product, GateWait, TimeSpan.FromSeconds(2));
        if (!locks.Held) return EngineResult.Fail("UPDATE_IN_PROGRESS", "Сейчас идёт другое обновление. Повторите через минуту.");
        var config = LoadConfig(product);
        if (config is null) return EngineResult.Fail("NOT_CONNECTED", $"{product.Name} не подключён.");
        var state = RepairJournal(product, config);
        if (state is null || state.Status != "recovery_required")
            return EngineResult.Fail("RECOVERY_NOT_NEEDED", "Восстановление не требуется.");
        if (restoreCopy)
        {
            state.Manual = null;
            // An equal version on disk would only mark the operation as done.
            state.Version = "";
            RecoverInterruptedOperation(product, state, config);
        }
        else
        {
            if (!Directory.Exists(config.ExtensionPath) || ReadFolderExtensionId(config.ExtensionPath) != product.ExtensionId)
                return EngineResult.Fail("RECOVERY_REQUIRED", "Текущая папка расширения повреждена: оставить её нельзя.");
            state.Status = "failed";
            state.ErrorCode = "RECOVERY_DISMISSED";
            state.ErrorMessage = "The current folder was kept.";
            state.Manual = null;
            state.CleanupPending = true;
            state.LastProgressAt = Env.Now();
            WriteJournal(JournalPath(product), state);
            RetryCleanup(product, state);
            RemoveRecoveryRunOnce(product, state.OperationId);
        }
        var result = ReadJournal(product).State;
        return result?.Status == "recovery_required"
            ? EngineResult.Fail("RECOVERY_REQUIRED", result.ErrorMessage ?? "Восстановить не удалось.")
            : EngineResult.Done(result);
    }

    // ---- RunOnce ----

    // The value name starts with "!": Windows then removes the entry only after
    // the command has run, so a logon cut short repeats the recovery.
    internal static void RegisterRecoveryRunOnce(Product product, string operationId)
    {
        var executable = StableExecutable();
        if (string.IsNullOrWhiteSpace(executable))
            throw new InvalidOperationException("The updater executable path is unavailable.");

        var escapedExecutable = executable.Replace("\"", "\\\"");
        using var key = Env.CreateUserKey(RunOncePath);
        key.SetValue("!" + product.RunOnceName, $"\"{escapedExecutable}\" --recover {product.Id} {operationId}",
            Microsoft.Win32.RegistryValueKind.String);
        key.DeleteValue(product.RunOnceName, throwOnMissingValue: false);
    }

    internal static void RemoveRecoveryRunOnce(Product product, string operationId)
    {
        try
        {
            using var key = Env.OpenUserKey(RunOncePath, writable: true);
            if (key is null) return;
            // Both the 2.x name and the name hubs 1.x wrote.
            foreach (var name in new[] { "!" + product.RunOnceName, product.RunOnceName })
            {
                if (key.GetValue(name) is not string command) continue;
                if (string.IsNullOrWhiteSpace(command) || command.EndsWith(" " + operationId, StringComparison.OrdinalIgnoreCase))
                    key.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        catch
        {
            // A stale one-shot entry is harmless; the next host status retries cleanup.
        }
    }
}
