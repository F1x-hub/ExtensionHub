using System.Text.Json;

// Whether an extension and its components update on their own. The hub keeps
// the choice and sends it with hello, status and check; the client in the
// extension obeys it, and its own switch writes here. So the window of the hub
// and every browser of this person show one answer. Nothing chosen means on.
internal static partial class Program
{
    // The extension itself; a component goes by the id protocol v2 gives it.
    internal const string ExtensionTarget = "extension";
    internal const string PlayerTarget = "mediaPlayerSuite";

    private static string AutoUpdatesPath(Product product) => Path.Combine(StateDir(product), "auto-updates.json");
    // Apart from the choices: a browser writes it, and must not undo a click in the window.
    private static string ObeyedByPath(Product product) => Path.Combine(StateDir(product), "client.json");

    private sealed record ClientNote(string? ObeysAutoUpdates);

    internal static bool IsAutoUpdateTarget(Product product, string? target) =>
        target == ExtensionTarget || (target == PlayerTarget && product.HasComponents);

    // What was chosen, and nothing where nobody has chosen yet.
    internal static Dictionary<string, bool> ReadAutoUpdates(Product product) =>
        (ReadJson<Dictionary<string, bool>>(AutoUpdatesPath(product)) ?? []).Where(pair => IsAutoUpdateTarget(product, pair.Key)).ToDictionary();

    internal static void SetAutoUpdate(Product product, string target, bool value)
    {
        var choices = ReadAutoUpdates(product);
        if (choices.TryGetValue(target, out var known) && known == value) return;
        choices[target] = value;
        WriteJsonAtomic(AutoUpdatesPath(product), choices);
        HubLog.Write("auto-update", ("product", product.Id), ("target", target), ("value", value));
    }

    // A client that obeys the choice says so in its questions, with the version
    // of the extension it runs in. Only the version in the connected folder
    // counts: the same extension may be loaded from another one.
    private static void NoteClient(Product product, InstallConfig config, JsonElement request)
    {
        if (!TryParseStableVersion(V2String(request, "obeysAutoUpdates"), out var version)) return;
        if (!version.Equals(ReadCurrentManifestVersion(config.ExtensionPath)) || version.Equals(ObeyedSince(product))) return;
        try { WriteJsonAtomic(ObeyedByPath(product), new ClientNote(version.ToString())); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static Version? ObeyedSince(Product product) =>
        TryParseStableVersion(ReadJson<ClientNote>(ObeyedByPath(product))?.ObeysAutoUpdates, out var version) ? version : null;

    // False after a rollback to a version whose client did not know of it yet.
    internal static bool ObeysAutoUpdates(Product product, InstallConfig? config) =>
        config is not null && ObeyedSince(product) is { } since && ReadCurrentManifestVersion(config.ExtensionPath) is { } installed && installed >= since;

    // For the window: the rows that have a switch, by the ids of its components.
    internal static Dictionary<string, bool> AutoUpdateSwitches()
    {
        var switches = new Dictionary<string, bool>();
        foreach (var product in Products.All)
        {
            if (!ObeysAutoUpdates(product, LoadConfig(product))) continue;
            var choices = ReadAutoUpdates(product);
            switches[product.Id] = choices.GetValueOrDefault(ExtensionTarget, true);
            if (product.HasComponents) switches["player"] = choices.GetValueOrDefault(PlayerTarget, true);
        }
        return switches;
    }

    internal static object SetAutoUpdateFromWindow(string? id, bool? value)
    {
        var product = id == "player" ? Products.All.FirstOrDefault(product => product.HasComponents) : Products.Find(id);
        if (product is null || value is null) return ErrorResponse("REQUEST_INVALID", "The choice names no component.");
        if (!ObeysAutoUpdates(product, LoadConfig(product))) return ErrorResponse("ACTION_UNSUPPORTED", "This extension does not obey the hub's choice.");
        SetAutoUpdate(product, id == "player" ? PlayerTarget : ExtensionTarget, value.Value);
        return new { success = true };
    }
}
