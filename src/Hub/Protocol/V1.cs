using System.Text.Json;

// Protocol v1: what every released MovieList speaks. It is frozen. Each action
// answers field for field like hub 1.2.2 (contracts/movielist-v1); refusals
// that 1.2.2 did not have are reported with codes the old client already
// waits on.
internal static partial class Program
{
    private const int ProtocolVersion = 1;

    internal static object ErrorResponse(string code, string message) => new
    {
        success = false,
        errorCode = code,
        error = message
    };

    internal static object HandleV1Request(JsonElement request, InstallConfig config)
    {
        var product = Products.MovieList;
        if (request.TryGetProperty("protocolVersion", out var protocol)
            && protocol.GetInt32() != ProtocolVersion)
        {
            return ErrorResponse("PROTOCOL_VERSION_UNSUPPORTED", "Unsupported updater protocol.");
        }

        if (request.TryGetProperty("extensionId", out var extensionId)
            && !string.Equals(extensionId.GetString(), config.ExtensionId, StringComparison.Ordinal))
        {
            return ErrorResponse("EXTENSION_ID_MISMATCH", "The extension identity does not match setup.");
        }

        var action = request.TryGetProperty("action", out var actionElement)
            ? actionElement.GetString()
            : null;

        return action switch
        {
            "status" => V1Status(product, config),
            "apply" => V1Apply(product, request, config),
            "apply_component" => StartComponentApply(request),
            "validate_component_catalog" => ValidateComponentCatalogRequest(request),
            "confirm" => V1Confirm(product, request, config),
            "abandon" => V1Abandon(product, request),
            "dismiss_component" => DismissComponentOperation(request),
            _ => ErrorResponse("ACTION_UNSUPPORTED", "Unsupported updater action.")
        };
    }

    private static object V1Status(Product product, InstallConfig config)
    {
        MaintainProduct(product, config);
        RecoverStaleComponentOperation();
        MaintainSelfUpdate();
        var operation = ViewJournal(product, config);
        var currentVersion = ReadCurrentManifestVersion(config.ExtensionPath);
        return new
        {
            success = true,
            configured = IsConfiguredExtension(product, config),
            installPath = config.ExtensionPath,
            extensionId = config.ExtensionId,
            extensionVersion = currentVersion?.ToString(),
            updaterVersion = UpdaterVersion,
            // The old client treats anything else as "no hub": protocolVersion 1
            // and signedCatalog stay for as long as v1 exists.
            componentCapabilities = new { protocolVersion = 1, signedCatalog = true, updaterSelfUpdate = true, mediaPlayerSuite = true,
                mediaPlayerInstall = true, abandonConfirmation = true, dismissComponent = true },
            components = GetComponentInventory(config),
            componentOperation = V1ComponentOperation(),
            operation = V1Operation.From(operation)
        };
    }

    // The component journal the old client polls. A hub self-update is shown
    // as the component "updater" under the operation id the client sent. With
    // a player journal present too, the one still running wins, of two running
    // ones the earlier, otherwise the one updated last.
    private static object? V1ComponentOperation()
    {
        var component = ReadComponentOperation();
        var self = ReadSelfUpdate();
        if (self is null) return component;
        var selfView = new
        {
            operationId = self.ClientOperationId ?? self.OperationId,
            componentId = "updater",
            version = self.Version,
            status = self.Status,
            updatedAt = self.UpdatedAt,
            errorCode = self.ErrorCode,
            install = false,
            broker = false
        };
        if (component is null) return selfView;
        var componentRunning = IsComponentOperationRunning(component);
        var selfRunning = IsSelfUpdateRunning(self);
        if (componentRunning != selfRunning) return componentRunning ? (object)component : selfView;
        if (componentRunning) return component.UpdatedAt <= self.StartedAt ? (object)component : selfView;
        return component.UpdatedAt >= self.UpdatedAt ? (object)component : selfView;
    }

    private static object V1Apply(Product product, JsonElement request, InstallConfig config)
    {
        // Only a component worker that is actually running blocks the extension.
        // A component waiting for repair must never freeze extension updates.
        // A hub that is replacing itself answers the same way: the old client
        // waits on UPDATE_IN_PROGRESS and treats any other code as a failure.
        if (IsComponentOperationRunning(ReadComponentOperation()) || IsSelfUpdateRunning())
            return ErrorResponse("UPDATE_IN_PROGRESS", "A component update is already running.");
        var operationId = request.TryGetProperty("operationId", out var operationElement)
            ? operationElement.GetString()
            : null;
        var metadataText = request.TryGetProperty("metadataText", out var metadataElement)
            ? metadataElement.GetString()
            : null;
        var signature = request.TryGetProperty("signature", out var signatureElement)
            ? signatureElement.GetString()
            : null;

        if (!Guid.TryParse(operationId, out var parsedOperationId)
            || string.IsNullOrWhiteSpace(metadataText)
            || string.IsNullOrWhiteSpace(signature))
        {
            return ErrorResponse("UPDATE_REQUEST_INVALID", "The update request is incomplete.");
        }

        UpdateMetadata metadata;
        try
        {
            metadata = ParseAndValidateMetadata(metadataText, product);
        }
        catch (Exception error) when (error is InvalidDataException or HubTooOldException)
        {
            return ErrorResponse("RELEASE_METADATA_INVALID", error.Message);
        }

        if (!VerifyProductSignature(product, metadata, metadataText, signature))
        {
            return ErrorResponse("UPDATE_SIGNATURE_INVALID", "The release metadata signature is invalid.");
        }

        var result = StartApplyCore(product, config, parsedOperationId, metadataText, signature, metadata);
        if (result.Ok) return new { success = true, status = result.State!.Status, operationId = result.State.OperationId };
        return ErrorResponse(result.Code == "HUB_UPDATING" ? "UPDATE_IN_PROGRESS" : result.Code!, result.Message!);
    }

    private static object V1Confirm(Product product, JsonElement request, InstallConfig config)
    {
        var operationId = request.TryGetProperty("operationId", out var operationElement)
            ? operationElement.GetString()
            : null;
        var version = request.TryGetProperty("version", out var versionElement)
            ? versionElement.GetString()
            : null;
        var result = ConfirmCore(product, config, operationId, version, proof: null, requireProof: false);
        return result.Ok
            ? new { success = true, status = result.State!.Status, version = result.State.Version }
            : ErrorResponse(result.Code!, result.Message!);
    }

    private static object V1Abandon(Product product, JsonElement request)
    {
        var operationId = request.TryGetProperty("operationId", out var operationElement)
            ? operationElement.GetString()
            : null;
        if (!Guid.TryParse(operationId, out _))
            return ErrorResponse("ABANDON_INVALID", "The update operation identifier is invalid.");
        var errorCode = request.TryGetProperty("reason", out var reasonElement)
            && reasonElement.GetString() is "RELOAD_VERSION_MISMATCH" ? "RELOAD_VERSION_MISMATCH" : "CONFIRMATION_ABANDONED";
        var result = AbandonCore(product, operationId, errorCode);
        return result.Ok
            ? new { success = true, status = "failed", operationId = result.State!.OperationId }
            : ErrorResponse(result.Code!, result.Message!);
    }
}
