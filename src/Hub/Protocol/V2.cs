using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Protocol v2, for the shared client. The hub downloads and verifies feeds
// itself, and every action that touches the extension's folder or a component
// needs fresh proof that the caller's browser loads the very folder the hub
// manages.
internal static partial class Program
{
    private static readonly TimeSpan ProofInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProofLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CheckBudget = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ComponentCheckBudget = TimeSpan.FromSeconds(6);

    internal static bool IsV2Request(JsonElement request) =>
        request.ValueKind == JsonValueKind.Object
        && request.TryGetProperty("protocolVersion", out var protocol)
        && protocol.ValueKind == JsonValueKind.Number && protocol.TryGetInt32(out var value) && value == 2;

    internal static Dictionary<string, object?> V2Error(Product product, string? requestId, string code, string message) =>
        V2Response(product, requestId, false, ("errorCode", code), ("error", message));

    private static Dictionary<string, object?> V2Response(Product product, string? requestId, bool ok, params (string Key, object? Value)[] fields)
    {
        var response = new Dictionary<string, object?>
        {
            ["ok"] = ok,
            ["protocolVersion"] = 2,
            ["productId"] = product.Id,
            ["hubVersion"] = UpdaterVersion
        };
        if (requestId is not null) response["requestId"] = requestId;
        foreach (var (key, value) in fields)
            if (value is not null) response[key] = value;
        return response;
    }

    private static string? V2String(JsonElement request, string name) =>
        request.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static Dictionary<string, object?> HandleV2Request(Product product, JsonElement request)
    {
        var requestId = V2String(request, "requestId");
        if (requestId is { Length: > 64 }) requestId = null;
        try
        {
            // The caller is known by its origin alone; the message must agree.
            if (!string.Equals(V2String(request, "productId"), product.Id, StringComparison.Ordinal))
                return V2Error(product, requestId, "PRODUCT_MISMATCH", "The request names another product than the caller's origin.");
            return V2String(request, "action") switch
            {
                "hello" => V2Hello(product, requestId, request, placeProof: true),
                "status" => V2Hello(product, requestId, request, placeProof: false),
                "check" => V2Check(product, requestId, request),
                "bind" => V2Bind(product, requestId, request),
                "apply" => V2Apply(product, requestId, request),
                "confirm" => V2Confirm(product, requestId, request),
                "abandon" => V2Abandon(product, requestId, request),
                "hub_update" => V2HubUpdate(product, requestId, request),
                "auto_update" => V2AutoUpdate(product, requestId, request),
                "component_apply" => V2ComponentApply(product, requestId, request),
                "component_dismiss" => V2ComponentDismiss(product, requestId, request),
                _ => V2Error(product, requestId, "ACTION_UNSUPPORTED", "Unsupported hub action.")
            };
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            HubLog.Write("v2.failed", ("product", product.Id), ("error", error.GetType().Name));
            return V2Error(product, requestId, "HOST_REQUEST_FAILED", error.Message);
        }
    }

    private static object? V2OperationView(Product product, InstallConfig? config, OperationState? state)
    {
        if (state is null) return null;
        var rollback = config is null ? null : RollbackTarget(product, config, state);
        return new
        {
            operationId = state.OperationId,
            status = state.Status,
            version = state.Version,
            errorCode = state.ErrorCode,
            errorMessage = state.ErrorMessage,
            startedAt = state.StartedAt,
            lastProgressAt = state.LastProgressAt,
            previousVersion = state.PreviousVersion,
            // Read through chrome.runtime.getURL from the folder the browser loaded.
            confirmProofFile = state.Status is "awaiting_confirmation" or "failed" ? state.ConfirmProofFile : null,
            canRollback = rollback is not null,
            rollbackVersion = rollback?.Version,
            manual = state.Manual
        };
    }

    private static object? V2HubUpdateView()
    {
        var self = ReadSelfUpdate();
        return self is null ? null : new
        {
            operationId = self.ClientOperationId ?? self.OperationId,
            status = self.Status,
            version = self.Version,
            errorCode = self.ErrorCode,
            updatedAt = self.UpdatedAt
        };
    }

    // hello and status: what the hub knows about the product. hello also places
    // a folder proof for the next bind, apply or abandon.
    private static Dictionary<string, object?> V2Hello(Product product, string? requestId, JsonElement request, bool placeProof)
    {
        var config = LoadConfig(product);
        if (config is null)
        {
            return V2Response(product, requestId, true, ("connected", false),
                ("foreignState", HasForeignConfig(product) || HasQuarantine(product) ? true : null),
                ("hubUpdate", V2HubUpdateView()));
        }
        NoteClient(product, config, request);
        MaintainProduct(product, config);
        MaintainSelfUpdate();
        // MovieList's component journal lives in its state; a worker that died
        // is restarted or closed here, as protocol v1 status does.
        if (product.Legacy) RecoverStaleComponentOperation();
        string? proofFile = null;
        if (placeProof)
        {
            using var mutex = TryProduct(product);
            if (mutex.Held) proofFile = PlaceFolderProof(product, config)?.File;
        }
        var state = ViewJournal(product, config);
        return V2Response(product, requestId, true,
            ("connected", true),
            ("configured", IsConfiguredExtension(product, config)),
            ("installedVersion", ReadCurrentManifestVersion(config.ExtensionPath)?.ToString()),
            ("bindingVerified", config.BindingVerified == true),
            ("skippedVersion", config.SkippedVersion),
            ("proofFile", proofFile),
            ("operation", V2OperationView(product, config, state)),
            ("hubUpdate", V2HubUpdateView()),
            ("autoUpdates", ReadAutoUpdates(product)),
            // Only the cached catalog: hello and status never wait for the network.
            ("components", V2Components(product, ReadCachedComponentFeed())));
    }

    // The product's components, today only MovieList's media player. Null for
    // a product without components, so the field is left out.
    private static object? V2Components(Product product, ComponentFeed? feed) =>
        product.HasComponents ? new { mediaPlayerSuite = PlayerView(feed) } : null;

    private static Dictionary<string, object?> V2Check(Product product, string? requestId, JsonElement request)
    {
        var force = request.TryGetProperty("force", out var forceElement) && forceElement.ValueKind == JsonValueKind.True;
        var config = LoadConfig(product);
        if (config is not null) NoteClient(product, config, request);
        // The catalog is asked at the same time as the product feed: the client
        // waits 20 seconds for the whole answer.
        var components = product.HasComponents && config is not null
            ? Task.Run(() => GetComponentFeed(ComponentCheckBudget, force))
            : null;
        var feed = GetProductFeed(product, CheckBudget, force);
        var hubFeed = GetHubFeed(TimeSpan.FromSeconds(2), force: false);
        var installed = config is null ? null : ReadCurrentManifestVersion(config.ExtensionPath);
        var latest = feed.Metadata;
        var available = latest is not null && installed is not null && CompareVersions(latest.Version, installed) > 0
            && !string.Equals(config?.SkippedVersion, latest.Version, StringComparison.Ordinal);
        var hubLatest = hubFeed.Metadata?.Version;
        return V2Response(product, requestId, true,
            ("connected", config is not null),
            ("installedVersion", installed?.ToString()),
            ("latestVersion", latest?.Version),
            ("notes", latest?.Notes),
            ("publishedAt", latest?.PublishedAt),
            ("size", latest?.Size),
            ("updateAvailable", available),
            ("skippedVersion", config?.SkippedVersion),
            ("stale", feed.Stale),
            ("checkedAt", feed.CheckedAt),
            ("feedError", feed.Error),
            // The release exists but this hub is too old to install it.
            ("requiredHubVersion", feed.RequiredHubVersion),
            ("hub", new
            {
                version = UpdaterVersion,
                latestVersion = hubLatest,
                updateAvailable = hubLatest is not null && ComponentCatalogValidator.CompareVersions(hubLatest, InstalledHubVersion()) > 0,
                feedError = hubFeed.Error
            }),
            ("autoUpdates", config is null ? null : ReadAutoUpdates(product)),
            ("components", components is null ? null : V2Components(product, components.GetAwaiter().GetResult())));
    }

    // The switch of the extension: whether it, or its component, updates on its
    // own. It changes no file of the extension, and the window of the hub shows
    // it, so no proof is asked.
    private static Dictionary<string, object?> V2AutoUpdate(Product product, string? requestId, JsonElement request)
    {
        var target = V2String(request, "target");
        if (!IsAutoUpdateTarget(product, target) || !request.TryGetProperty("value", out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return V2Error(product, requestId, "REQUEST_INVALID", "The choice names no component of this product.");
        if (LoadConfig(product) is null) return V2Error(product, requestId, "NOT_CONNECTED", "The product is not connected in Extension Hub.");
        SetAutoUpdate(product, target!, value.GetBoolean());
        return V2Response(product, requestId, true, ("autoUpdates", ReadAutoUpdates(product)));
    }

    // Starts a media player update (or, with install, the interactive full
    // Setup). The hub takes the catalog itself; the caller names the
    // component, an operation id and the version it saw.
    private static Dictionary<string, object?> V2ComponentApply(Product product, string? requestId, JsonElement request)
    {
        if (!product.HasComponents) return V2Error(product, requestId, "COMPONENT_NOT_AVAILABLE", "This product has no components.");
        if (V2String(request, "componentId") != "mediaPlayerSuite" || !Guid.TryParse(V2String(request, "operationId"), out var operationId))
            return V2Error(product, requestId, "REQUEST_INVALID", "The component request is incomplete.");
        var config = LoadConfig(product);
        if (config is null) return V2Error(product, requestId, "NOT_CONNECTED", "The product is not connected in Extension Hub.");
        if (IsSelfUpdateRunning()) return V2Error(product, requestId, "HUB_UPDATING", "Extension Hub is updating itself.");
        var install = request.TryGetProperty("install", out var installElement) && installElement.ValueKind == JsonValueKind.True;

        var wanted = V2String(request, "version");
        ComponentDescriptor? Player(ComponentFeed feed) =>
            feed.Catalog?.Components.TryGetValue("mediaPlayerSuite", out var descriptor) == true ? descriptor : null;
        var catalog = GetComponentFeed(CheckBudget, force: false);
        if (wanted is not null && Player(catalog) is { } seen && !string.Equals(seen.Version, wanted, StringComparison.Ordinal))
            catalog = GetComponentFeed(CheckBudget, force: true);
        var player = Player(catalog);
        if (catalog.Document is null || player is null)
            return V2Error(product, requestId, "CATALOG_UNAVAILABLE", "The component catalog is unavailable: " + (catalog.Error ?? "no media player") + ".");
        if (wanted is not null && !string.Equals(player.Version, wanted, StringComparison.Ordinal))
            return V2Error(product, requestId, "VERSION_MISMATCH", "The latest media player is not the requested version.");

        // The player is one per machine, but only a browser that loads the
        // connected folder may start its update: not a dev build of the same id.
        using (var mutex = TryProduct(product))
        {
            if (!mutex.Held) return V2Error(product, requestId, "UPDATE_IN_PROGRESS", "Another update operation is already running.");
            if (!ConsumeFolderProof(product, config, V2String(request, "proof")))
                return V2Error(product, requestId, "FOLDER_NOT_LOADED", "The browser loads this extension from another folder. Connect that folder in Extension Hub.");
        }
        var result = StartComponent("mediaPlayerSuite", operationId.ToString("D"), catalog.Document.Text, catalog.Document.Signature, install);
        return result.Ok
            ? V2Response(product, requestId, true, ("status", result.Status), ("operationId", result.OperationId), ("version", result.Version))
            : V2Error(product, requestId, result.Code!, result.Message!);
    }

    // Closes a failed media player operation, or one that waits for repair.
    private static Dictionary<string, object?> V2ComponentDismiss(Product product, string? requestId, JsonElement request)
    {
        if (!product.HasComponents) return V2Error(product, requestId, "COMPONENT_NOT_AVAILABLE", "This product has no components.");
        var config = LoadConfig(product);
        if (config is null) return V2Error(product, requestId, "NOT_CONNECTED", "The product is not connected in Extension Hub.");
        using var mutex = TryProduct(product);
        if (!mutex.Held) return V2Error(product, requestId, "UPDATE_IN_PROGRESS", "A component worker is running.");
        if (!ConsumeFolderProof(product, config, V2String(request, "proof")))
            return V2Error(product, requestId, "FOLDER_NOT_LOADED", "The browser loads this extension from another folder. Connect that folder in Extension Hub.");
        var operationId = Guid.TryParse(V2String(request, "operationId"), out var parsed) ? parsed.ToString("D") : null;
        var result = DismissComponentJournal(operationId);
        return result.Ok
            ? V2Response(product, requestId, true, ("status", result.Status), ("operationId", result.OperationId))
            : V2Error(product, requestId, result.Code!, result.Message!);
    }

    private static Dictionary<string, object?> V2Bind(Product product, string? requestId, JsonElement request)
    {
        using var locks = TakeGateAndProduct(product, GateWait, TimeSpan.FromSeconds(2));
        if (!locks.Held) return V2Error(product, requestId, "UPDATE_IN_PROGRESS", "Another update operation is already running.");
        var config = LoadConfig(product);
        if (config is null) return V2Error(product, requestId, "NOT_CONNECTED", "The product is not connected in Extension Hub.");
        if (!ConsumeFolderProof(product, config, V2String(request, "proof")))
            return V2Error(product, requestId, "FOLDER_NOT_LOADED", "The browser loads this extension from another folder. Connect that folder in Extension Hub.");
        if (config.BindingVerified != true)
        {
            config.BindingVerified = true;
            WriteJsonAtomic(ConfigPath(product), config);
            HubLog.Write("bind", ("product", product.Id));
        }
        return V2Response(product, requestId, true, ("bindingVerified", true));
    }

    private static Dictionary<string, object?> V2Apply(Product product, string? requestId, JsonElement request)
    {
        if (!Guid.TryParse(V2String(request, "operationId"), out var operationId))
            return V2Error(product, requestId, "REQUEST_INVALID", "The update request is incomplete.");
        var config = LoadConfig(product);
        if (config is null) return V2Error(product, requestId, "NOT_CONNECTED", "The product is not connected in Extension Hub.");
        if (IsSelfUpdateRunning()) return V2Error(product, requestId, "HUB_UPDATING", "Extension Hub is updating itself.");

        var wanted = V2String(request, "version");
        var feed = GetProductFeed(product, CheckBudget, force: false);
        if (feed.Metadata is not null && wanted is not null && !string.Equals(feed.Metadata.Version, wanted, StringComparison.Ordinal))
            feed = GetProductFeed(product, CheckBudget, force: true);
        if (feed.Metadata is null || feed.Document is null)
            return V2Error(product, requestId, feed.Error == "HUB_TOO_OLD" ? "HUB_TOO_OLD" : "FEED_UNAVAILABLE",
                "The release feed is unavailable: " + (feed.Error ?? "unknown") + ".");
        if (wanted is not null && !string.Equals(feed.Metadata.Version, wanted, StringComparison.Ordinal))
            return V2Error(product, requestId, "VERSION_MISMATCH", "The latest release is not the requested version.");

        // The proof is spent whether or not the update then starts.
        using (var mutex = TryProduct(product))
        {
            if (!mutex.Held) return V2Error(product, requestId, "UPDATE_IN_PROGRESS", "Another update operation is already running.");
            if (!ConsumeFolderProof(product, config, V2String(request, "proof")))
                return V2Error(product, requestId, "FOLDER_NOT_LOADED", "The browser loads this extension from another folder. Connect that folder in Extension Hub.");
            if (config.BindingVerified != true)
            {
                config.BindingVerified = true;
                WriteJsonAtomic(ConfigPath(product), config);
            }
        }

        var result = StartApplyCore(product, config, operationId, feed.Document.Text, feed.Document.Signature, feed.Metadata);
        return result.Ok
            ? V2Response(product, requestId, true, ("status", result.State!.Status), ("operationId", result.State.OperationId), ("version", result.State.Version))
            : V2Error(product, requestId, result.Code!, result.Message!);
    }

    private static Dictionary<string, object?> V2Confirm(Product product, string? requestId, JsonElement request)
    {
        var config = LoadConfig(product);
        if (config is null) return V2Error(product, requestId, "NOT_CONNECTED", "The product is not connected in Extension Hub.");
        var result = ConfirmCore(product, config, V2String(request, "operationId"), V2String(request, "version"),
            V2String(request, "proof"), requireProof: true);
        if (!result.Ok) return V2Error(product, requestId, result.Code!, result.Message!);
        // Reading the nonce from the new folder is the same proof bind asks for.
        if (config.BindingVerified != true)
        {
            using var mutex = TryProduct(product);
            if (mutex.Held && LoadConfig(product) is { } current)
            {
                current.BindingVerified = true;
                WriteJsonAtomic(ConfigPath(product), current);
            }
        }
        return V2Response(product, requestId, true, ("status", result.State!.Status), ("version", result.State.Version));
    }

    private static Dictionary<string, object?> V2Abandon(Product product, string? requestId, JsonElement request)
    {
        var config = LoadConfig(product);
        if (config is null) return V2Error(product, requestId, "NOT_CONNECTED", "The product is not connected in Extension Hub.");
        using (var mutex = TryProduct(product))
        {
            if (!mutex.Held) return V2Error(product, requestId, "UPDATE_IN_PROGRESS", "Another update operation is already running.");
            // A dev build or another profile shares the origin but not the folder:
            // without the proof it must not close someone else's update.
            if (!ConsumeFolderProof(product, config, V2String(request, "proof")))
                return V2Error(product, requestId, "FOLDER_NOT_LOADED", "The browser loads this extension from another folder. Connect that folder in Extension Hub.");
        }
        var errorCode = V2String(request, "reason") is "RELOAD_VERSION_MISMATCH" ? "RELOAD_VERSION_MISMATCH" : "CONFIRMATION_ABANDONED";
        var result = AbandonCore(product, V2String(request, "operationId"), errorCode);
        return result.Ok
            ? V2Response(product, requestId, true, ("status", "failed"), ("operationId", result.State!.OperationId))
            : V2Error(product, requestId, result.Code!, result.Message!);
    }

    private static Dictionary<string, object?> V2HubUpdate(Product product, string? requestId, JsonElement request)
    {
        var clientId = Guid.TryParse(V2String(request, "operationId"), out var parsed) ? parsed.ToString("D") : null;
        var result = StartSelfUpdateFromFeed(clientId, force: false);
        return result.Ok
            ? V2Response(product, requestId, true, ("status", "queued"), ("hubUpdate", V2HubUpdateView()))
            : V2Error(product, requestId, result.Code!, result.Message!);
    }

    // ---- folder proof ----

    internal static bool IsProofFileName(string? name) =>
        name is not null && Regex.IsMatch(name, "\\Ahub-proof-[0-9a-f]{16}\\.json\\z");

    // One proof per product. A new one replaces the old; hello may ask for one
    // at most once in 10 seconds. The name does not start with "_": Chrome
    // refuses to load such files. The caller holds the product mutex.
    private static FolderProof? PlaceFolderProof(Product product, InstallConfig config)
    {
        var existing = ReadJson<FolderProof>(ProofPath(product));
        var now = Env.Now();
        if (existing is not null && IsProofFileName(existing.File) && SamePath(existing.Folder, config.ExtensionPath)
            && now - existing.CreatedAt < ProofInterval && now >= existing.CreatedAt
            && File.Exists(Path.Combine(existing.Folder, existing.File)))
            return existing;
        RemoveFolderProof(product);
        // Nothing is written into a folder the hub would refuse to replace.
        if (FolderRules.Check(Env, product, config.ExtensionPath, FolderUse.Replace, OtherProductFolders(product)) is not null) return null;
        var proof = new FolderProof
        {
            File = ProofPrefix + RandomToken(8) + ".json",
            Nonce = RandomToken(24),
            Folder = config.ExtensionPath,
            CreatedAt = now
        };
        try
        {
            File.WriteAllText(Path.Combine(proof.Folder, proof.File), JsonSerializer.Serialize(new { nonce = proof.Nonce }), new UTF8Encoding(false));
            WriteJsonAtomic(ProofPath(product), proof);
            return proof;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // True when the nonce is the one placed in the connected folder. The file
    // is removed right after the check, whatever the answer. The caller holds
    // the product mutex.
    private static bool ConsumeFolderProof(Product product, InstallConfig config, string? nonce)
    {
        var proof = ReadJson<FolderProof>(ProofPath(product));
        var valid = proof is not null && !string.IsNullOrEmpty(nonce) && !string.IsNullOrEmpty(proof.Nonce)
            && SamePath(proof.Folder, config.ExtensionPath)
            && Env.Now() - proof.CreatedAt < ProofLifetime
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(proof.Nonce), Encoding.UTF8.GetBytes(nonce!));
        RemoveFolderProof(product);
        return valid;
    }

    internal static void RemoveFolderProof(Product product)
    {
        var proof = ReadJson<FolderProof>(ProofPath(product));
        if (proof is not null && IsProofFileName(proof.File) && !string.IsNullOrWhiteSpace(proof.Folder))
            TryDeleteFile(Path.Combine(proof.Folder, proof.File));
        TryDeleteFile(ProofPath(product));
    }
}
