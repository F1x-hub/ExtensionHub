using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

// The media player of MovieList: one per machine, and only on Windows.
internal sealed partial class WindowsPlatform
{
    public Program.SuiteInventory ReadPlayer() => Program.ReadSuiteInventory();
    public JsonElement AskPlayerService(object request) => Program.BrokerRequest(request);
    public int RunPlayerWorker(string operationId) => Program.ExecuteComponentOperation(operationId);
}

internal static partial class Program
{
    private const string SuiteUninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{E24DC812-7575-4827-9BD8-5571A5E2D2F3}_is1";

    internal static SuiteInventory ReadSuiteInventory()
    {
        if (Env.SuiteOverride is { } described) return described();
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var installed = machine.OpenSubKey(SuiteUninstallKey);
        if (installed is null) return new(false, false, null, null, null, null, "absent", false);
        var location = installed.GetValue("InstallLocation") as string;
        if (string.IsNullOrWhiteSpace(location) || !Path.IsPathFullyQualified(location))
            return new(true, false, null, null, null, null, "installation_invalid", false);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
        var current = Path.Combine(root, "current");
        var layout = File.Exists(Path.Combine(current, "app", "dist", "server.js"))
            && File.Exists(Path.Combine(current, "runtime", "node", "node.exe"))
            && File.Exists(Path.Combine(current, "bridge", "MediaPlayerBridge.exe"));
        string? version = null, build = null;
        int? api = null;
        try
        {
            var markerPath = Path.Combine(current, "suite-version.json");
            if (new FileInfo(markerPath).Length > 8192) throw new InvalidDataException();
            using var marker = JsonDocument.Parse(File.ReadAllText(markerPath));
            version = marker.RootElement.GetProperty("version").GetString();
            if (!ComponentCatalogValidator.IsStableVersion(version ?? "")) version = null;
            if (marker.RootElement.TryGetProperty("apiMajor", out var a)) api = a.GetInt32();
            if (marker.RootElement.TryGetProperty("buildId", out var b)) build = b.GetString();
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or KeyNotFoundException) { }
        var broker = false;
        if (layout)
        {
            try { broker = BrokerRequest(new { action = "status" }).GetProperty("success").GetBoolean(); }
            catch (Exception error) when (error is IOException or TimeoutException or JsonException or KeyNotFoundException or OperationCanceledException or InvalidOperationException) { }
        }
        var service = WindowsServiceInspector.GetTorrentService();
        bool? running = service.Status == "running" ? true : service.Status == "stopped" ? false : null;
        // Legacy installations keep a user-writable configuration that is never
        // trusted; status must still answer, so readiness falls back to the
        // default port that MovieList itself uses when no trusted port exists.
        int? port = null;
        try { port = SuiteRuntimeConfiguration.ReadPort(root); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException) { }
        var ready = false;
        if (running == true)
        {
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                using var response = client.GetAsync(SuiteRuntimeConfiguration.ReadyUri(port ?? 3000)).GetAwaiter().GetResult();
                ready = response.IsSuccessStatusCode;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException) { }
        }
        return new(true, layout, root, version, api, build,
            !layout ? "installation_invalid" : version is null ? "migration_required" : "installed", broker, running, ready, service.Status, port);
    }

    internal static int ExecuteComponentOperation(string id)
    {
        using var held = TakeProduct(Products.MovieList, TimeSpan.FromSeconds(30));
        if (!held.Held) return 1;
        try
        {
            var state = ReadComponentOperation() ?? throw new InvalidDataException("Missing component journal.");
            if (state.OperationId != id || !IsComponentOperationPending(state)) return 0;
            var work = ComponentWork(id);
            RejectReparsePoints(work);
            var expectedWorker = Path.Combine(work, "worker.exe");
            if (!Env.IsRunningFrom(expectedWorker)) throw new InvalidDataException("Invalid worker identity.");
            var input = ReadJson<ComponentInput>(Path.Combine(work, "input.json")) ?? throw new InvalidDataException("Missing input.");
            var catalog = ValidateMovieListCatalog(input.MetadataText, input.Signature);
            if (state.ComponentId != input.ComponentId || !catalog.Components.TryGetValue(input.ComponentId, out var descriptor)
                || state.Version != descriptor.Version) throw new InvalidDataException("Journal mismatch.");
            var candidate = Path.Combine(work, descriptor.AssetName);
            // Hub 2 never queues itself here; only a journal of a hub 1.x can
            // name the updater, and it is closed by what is installed.
            if (input.ComponentId == "updater")
            {
                if (ComponentCatalogValidator.CompareVersions(descriptor.Version, InstalledHubVersion()) > 0)
                    throw new ComponentFailure("HUB_UPDATE_INTERRUPTED");
                FinishComponent(state, "succeeded");
                return 0;
            }
            if (input.ComponentId == "mediaPlayerSuite" && VerifySuiteActivation(descriptor, state.WasRunning == false))
            {
                FinishComponent(state, "succeeded"); return 0;
            }
            ValidateComponentActivation(input.ComponentId, descriptor, input.Install);
            if (input.ComponentId == "mediaPlayerSuite" && input.Install && RequiresFullSuiteSetup(ReadSuiteInventory()))
            {
                SetComponentPhase(state, "downloading");
                DownloadComponentFile(descriptor, candidate);
                SetComponentPhase(state, "installing");
                RunFullSuiteSetup(candidate);
                SetComponentPhase(state, "verifying");
                if (!WaitForSuiteActivation(descriptor, TimeSpan.FromMinutes(3))) throw new ComponentFailure("SUITE_VERSION_MISMATCH");
                FinishComponent(state, "succeeded");
                return 0;
            }
            if (input.ComponentId == "mediaPlayerSuite")
            {
                var suite = ReadSuiteInventory();
                if (suite.BrokerAvailable)
                {
                    state.Broker = true;
                    SetComponentPhase(state, "queued");
                    var broker = BrokerRequest(new { action = "apply", operationId = id, metadataText = input.MetadataText, signature = input.Signature });
                    if (!broker.TryGetProperty("success", out var ok) || !ok.GetBoolean()) throw new ComponentFailure("SUITE_BROKER_REJECTED");
                    // The broker's own download deadline follows the asset size (up
                    // to 6 hours on slow links); only a broker that stops reporting
                    // anything for 20 minutes is treated as stalled.
                    var lastActivity = DateTimeOffset.UtcNow;
                    string? lastMarker = null;
                    var operation = PollSuiteBroker(id, () => BrokerRequest(new { action = "status" }), DateTimeOffset.UtcNow.AddHours(7),
                        () => DateTimeOffset.UtcNow, Thread.Sleep, observed => {
                            if (observed.TryGetProperty("wasRunning", out var running) && running.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                state.WasRunning = running.GetBoolean();
                            var marker = MirrorBrokerPhase(state, observed);
                            SetComponentPhase(state, state.Status);
                            if (marker != lastMarker) { lastMarker = marker; lastActivity = DateTimeOffset.UtcNow; }
                            else if (DateTimeOffset.UtcNow - lastActivity > TimeSpan.FromMinutes(20)) throw new ComponentFailure("SUITE_BROKER_TIMEOUT");
                        });
                    var phase = operation.GetProperty("status").GetString();
                    if (operation.TryGetProperty("wasRunning", out var wasRunning) && wasRunning.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    { state.WasRunning = wasRunning.GetBoolean(); WriteJsonAtomic(ComponentStatePath, state); }
                    if (phase == "succeeded")
                    {
                        if (!VerifySuiteActivation(descriptor, state.WasRunning == false)) throw new ComponentFailure("SUITE_ACTIVATION_NOT_CONFIRMED");
                        FinishComponent(state, "succeeded"); return 0;
                    }
                    throw new ComponentFailure("SUITE_BROKER_" + phase!.ToUpperInvariant());
                }
                if (state.Status is "installing" or "verifying" or "recovery_required")
                    throw new ComponentFailure("SUITE_RECOVERY_REQUIRED");
            }
            SetComponentPhase(state, "downloading");
            // Component downloads are allowed up to 1 GiB and never use a mirror.
            DownloadComponentFile(descriptor, candidate);
            ValidateComponentActivation(input.ComponentId, descriptor, input.Install);
            {
                var suite = ReadSuiteInventory();
                state.WasRunning = suite.Running;
                SetComponentPhase(state, "installing");
                // Setup elevates itself (PrivilegesRequired=admin), so it keeps the
                // original user identity; a pre-elevated hidden "runas" did not.
                var start = new ProcessStartInfo(candidate) { UseShellExecute = true };
                foreach (var argument in new[] { "/UPGRADEONLY=1", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-", "/DIR=" + suite.InstallPath }) start.ArgumentList.Add(argument);
                using var process = StartInstaller(start);
                if (!process.WaitForExit(10 * 60 * 1000)) throw new ComponentFailure("SUITE_INSTALL_TIMEOUT");
                if (process.ExitCode != 0) throw new ComponentFailure(InstallerExitCode(process.ExitCode));
                SetComponentPhase(state, "verifying");
                if (!VerifySuiteActivation(descriptor, state.WasRunning == false)) throw new ComponentFailure("SUITE_VERSION_MISMATCH");
            }
            FinishComponent(state, "succeeded");
            return 0;
        }
        catch (Exception error)
        {
            var state = ReadComponentOperation();
            if (state?.OperationId == id) FinishComponent(state,
                error is ComponentFailure failure && (failure.Code.EndsWith("RECOVERY_REQUIRED", StringComparison.Ordinal)
                    || failure.Code == "SUITE_BROKER_TIMEOUT") ? "recovery_required" : "failed",
                error is ComponentFailure f ? f.Code : "COMPONENT_EXECUTION_FAILED");
            return 1;
        }
    }

    // Maps the broker phase onto the journal statuses the extension understands
    // (without persisting it) and returns a marker that changes whenever the
    // broker makes progress.
    private static string MirrorBrokerPhase(ComponentOperation state, JsonElement observed)
    {
        var phase = observed.TryGetProperty("status", out var value) ? value.GetString() : null;
        long? Number(string name) => observed.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number ? item.GetInt64() : null;
        state.BrokerPhase = phase;
        state.DownloadedBytes = phase == "downloading" ? Number("downloadedBytes") : null;
        state.TotalBytes = phase == "downloading" ? Number("totalBytes") : null;
        state.Status = phase switch
        {
            "queued" => "queued",
            "downloading" => "downloading",
            "draining" or "installing" => "installing",
            "verifying" => "verifying",
            _ => state.Status
        };
        var updatedAt = observed.TryGetProperty("updatedAt", out var stamp) ? stamp.ToString() : "";
        return $"{phase}|{state.DownloadedBytes}|{updatedAt}";
    }

    private static Process StartInstaller(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new ComponentFailure("SUITE_INSTALLER_START_FAILED"); }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new ComponentFailure("ELEVATION_DECLINED");
        }
    }

    // Inno Setup exit codes: 1/2 = cancelled before or during the wizard, 5 = user abort.
    private static string InstallerExitCode(int exitCode) => exitCode switch
    {
        1 or 2 or 5 => "SUITE_INSTALL_CANCELLED",
        _ => "SUITE_INSTALL_FAILED"
    };

    // The full wizard is interactive: it chooses the folder, pairs the
    // original user and proposes legacy migration out of user-owned folders.
    private static void RunFullSuiteSetup(string installer)
    {
        using var process = StartInstaller(new ProcessStartInfo(installer) { UseShellExecute = true });
        if (!process.WaitForExit(60 * 60 * 1000)) throw new ComponentFailure("SUITE_INSTALL_TIMEOUT");
        if (process.ExitCode != 0) throw new ComponentFailure(InstallerExitCode(process.ExitCode));
    }

    private static bool WaitForSuiteActivation(ComponentDescriptor descriptor, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            if (VerifySuiteActivation(descriptor)) return true;
            if (DateTimeOffset.UtcNow >= deadline) return false;
            Thread.Sleep(2000);
        }
    }

    // Clock and transport are injected so service outages are exercised without waiting 45 minutes.
    private static JsonElement PollSuiteBroker(string id, Func<JsonElement> request, DateTimeOffset deadline,
        Func<DateTimeOffset> clock, Action<TimeSpan> delay, Action<JsonElement>? observed)
    {
        while (clock() < deadline)
        {
            delay(TimeSpan.FromSeconds(2));
            if (clock() >= deadline) break;
            JsonElement status;
            try { status = request(); }
            catch (Exception error) when (error is not ComponentFailure && (error is IOException or TimeoutException or OperationCanceledException)) { continue; }
            if (status.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
                throw new ComponentFailure("SUITE_BROKER_REJECTED");
            if (status.TryGetProperty("operation", out var operation) && operation.ValueKind == JsonValueKind.Object
                && operation.GetProperty("operationId").GetString() == id)
            {
                observed?.Invoke(operation);
                if (operation.GetProperty("status").GetString() is "succeeded" or "failed" or "deferred" or "recovery_required") return operation.Clone();
            }
        }
        throw new ComponentFailure("SUITE_BROKER_TIMEOUT");
    }

    private static bool VerifySuiteActivation(ComponentDescriptor descriptor, bool allowStopped = false)
    {
        try
        {
            var installed = ReadSuiteInventory();
            if (!installed.Installed || !installed.LayoutValid || installed.Version != descriptor.Version
                || (descriptor.ApiMajor is not null && installed.ApiMajor != descriptor.ApiMajor)
                || (descriptor.BuildId is not null && installed.BuildId != descriptor.BuildId)) return false;
            var port = SuiteRuntimeConfiguration.ReadPort(installed.InstallPath!);
            if (allowStopped && WindowsServiceInspector.GetTorrentService().Status == "stopped"
                && WindowsServiceInspector.NoListenerOrOrphan(installed.InstallPath!, port)) return true;
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var response = client.GetAsync(SuiteRuntimeConfiguration.ReadyUri(port)).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode) return false;
            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Length > 65536) return false;
            using var ready = JsonDocument.Parse(body);
            return ready.RootElement.GetProperty("version").GetString() == descriptor.Version
                && (descriptor.ApiMajor is null || ready.RootElement.GetProperty("apiMajor").GetInt32() == descriptor.ApiMajor)
                && (descriptor.BuildId is null || ready.RootElement.GetProperty("buildId").GetString() == descriptor.BuildId);
        }
        catch { return false; }
    }

    internal static JsonElement BrokerRequest(object request)
    {
        if (Env.BrokerOverride is { } answer) return answer(request);
        using var pipe = new NamedPipeClientStream(".", "MediaPlayerSuiteUpdates-v1", PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        pipe.Connect(1500);
        var body = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
        pipe.Write(BitConverter.GetBytes(body.Length)); pipe.Write(body); pipe.Flush();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var header = new byte[4];
        pipe.ReadExactlyAsync(header, timeout.Token).AsTask().GetAwaiter().GetResult();
        var length = BitConverter.ToInt32(header);
        if (length is <= 0 or > 256 * 1024) throw new InvalidDataException("Invalid broker response.");
        var response = new byte[length];
        pipe.ReadExactlyAsync(response, timeout.Token).AsTask().GetAwaiter().GetResult();
        using var json = JsonDocument.Parse(response);
        return json.RootElement.Clone();
    }
}
