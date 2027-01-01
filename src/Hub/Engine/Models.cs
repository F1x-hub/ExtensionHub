// State files of one product. The names and the legacy fields are the ones
// hubs 1.x wrote for MovieList, so a 1.x file is read as is. The types stay
// nested in Program: System.Text.Json puts the type name into some error
// texts, and protocol v1 passes those texts to the extension unchanged.
internal static partial class Program
{
    internal sealed class InstallConfig
    {
        public string ExtensionPath { get; set; } = string.Empty;
        public string ExtensionId { get; set; } = string.Empty;
        public string SetupVersion { get; set; } = string.Empty;
        public string HostVersion { get; set; } = string.Empty;
        // Hub 2.x.
        public string? ProductId { get; set; }
        // The extension proved that Chrome loads this very folder (protocol v2).
        public bool? BindingVerified { get; set; }
        // The version the user rolled back from; it is not installed again
        // unless the user asks for it in the hub window.
        public string? SkippedVersion { get; set; }
        public DateTimeOffset? ConnectedAt { get; set; }
    }

    internal sealed class OperationInput
    {
        public string MetadataText { get; set; } = string.Empty;
        public string Signature { get; set; } = string.Empty;
        public UpdateMetadata Metadata { get; set; } = new();
        public string InstallPath { get; set; } = string.Empty;
    }

    // The copy of the last version the browser confirmed. It outlives the
    // operation that made it until a later version is confirmed.
    internal sealed class LastWorkingCopy
    {
        public string? Version { get; set; }
        public string Path { get; set; } = string.Empty;
        public string OperationId { get; set; } = string.Empty;
    }

    internal sealed class OperationState
    {
        public string OperationId { get; set; } = string.Empty;
        public string Status { get; set; } = "idle";
        public string Version { get; set; } = string.Empty;
        public string InstallPath { get; set; } = string.Empty;
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset LastProgressAt { get; set; }
        public int ExecutorPid { get; set; }
        public DateTimeOffset? ExecutorStartedAt { get; set; }
        public string? RecoveryPath { get; set; }
        public DateTimeOffset? ConfirmedAt { get; set; }
        public bool CleanupPending { get; set; }
        // Hub 2.x. Journals of 1.x have none of these.
        public string? ProductId { get; set; }
        public string? PreviousVersion { get; set; }
        public LastWorkingCopy? LastWorking { get; set; }
        // The file with this nonce lies in the new folder only; reading it
        // proves that the browser loaded the new folder.
        public string? ConfirmProofFile { get; set; }
        public string? ConfirmNonce { get; set; }
        // The target folder was empty or missing: nothing was moved away.
        public bool? Fresh { get; set; }
        // The hub cannot decide from the disk alone; the user chooses in the window.
        public bool? Manual { get; set; }
    }

    // What protocol v1 shows of a journal: exactly the fields of hubs 1.x.
    internal sealed class V1Operation
    {
        public string OperationId { get; set; } = string.Empty;
        public string Status { get; set; } = "idle";
        public string Version { get; set; } = string.Empty;
        public string InstallPath { get; set; } = string.Empty;
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset LastProgressAt { get; set; }
        public int ExecutorPid { get; set; }
        public DateTimeOffset? ExecutorStartedAt { get; set; }
        public string? RecoveryPath { get; set; }
        public DateTimeOffset? ConfirmedAt { get; set; }
        public bool CleanupPending { get; set; }

        public static V1Operation? From(OperationState? state) => state is null ? null : new V1Operation
        {
            OperationId = state.OperationId, Status = state.Status, Version = state.Version, InstallPath = state.InstallPath,
            ErrorCode = state.ErrorCode, ErrorMessage = state.ErrorMessage, StartedAt = state.StartedAt,
            LastProgressAt = state.LastProgressAt, ExecutorPid = state.ExecutorPid, ExecutorStartedAt = state.ExecutorStartedAt,
            RecoveryPath = state.RecoveryPath, ConfirmedAt = state.ConfirmedAt, CleanupPending = state.CleanupPending
        };
    }

    // update.json. Schema 1 is the MovieList feed; schema 2 adds the product,
    // the key and the oldest hub that may install the release.
    internal sealed class UpdateMetadata
    {
        public int SchemaVersion { get; set; }
        public string ExtensionId { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string AssetName { get; set; } = string.Empty;
        public string AssetUrl { get; set; } = string.Empty;
        public List<string> AssetUrls { get; set; } = new();
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
        public string MinUpdaterVersion { get; set; } = string.Empty;
        public string PublishedAt { get; set; } = string.Empty;
        // Schema 2.
        public string? ProductId { get; set; }
        public string? KeyId { get; set; }
        public string? MinHubVersion { get; set; }
        public string? Notes { get; set; }
    }

    // The proof the hub placed in the connected folder for the next action.
    internal sealed class FolderProof
    {
        public string File { get; set; } = string.Empty;
        public string Nonce { get; set; } = string.Empty;
        public string Folder { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
    }

    internal sealed class FeedCache
    {
        public DateTimeOffset CheckedAt { get; set; }
        public string Text { get; set; } = string.Empty;
        public string Signature { get; set; } = string.Empty;
    }

    // Problem carries the values of a failure; Message is its sentence.
    internal sealed record EngineResult(bool Ok, string? Code = null, string? Message = null, OperationState? State = null, Problem? Problem = null)
    {
        public static EngineResult Fail(Problem problem) => new(false, problem.Code, Problems.Russian(problem), Problem: problem);
        public static EngineResult Fail(string code, string message) => new(false, code, message);
        public static EngineResult Done(OperationState? state = null) => new(true, State: state);
    }
}
