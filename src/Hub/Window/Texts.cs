using System.Text.RegularExpressions;

// What the host itself says to a person: dialogs of the system, the menu bar
// of a Mac, messages without a window. The words come from the table of the
// page (Hub/texts.js), so each of them is written once.
internal sealed partial class Texts
{
    private static readonly Dictionary<string, (string Russian, string English)> Table = ReadTable();
    private readonly bool russian;

    public Texts() : this(Program.ReadSettings()) { }
    public Texts(Program.WindowSettings settings) =>
        russian = (settings.Language == "system" ? Platform.Current.SystemLanguage : settings.Language) == "ru";

    public string this[string key] => Get(key);

    public string Get(string key, params (string Name, string? Value)[] values)
    {
        if (!Table.TryGetValue(key + (Platform.Current.Os == "macos" ? "@mac" : ""), out var entry) && !Table.TryGetValue(key, out entry)) return key;
        return Parameter().Replace(russian ? entry.Russian : entry.English,
            found => values.FirstOrDefault(value => value.Name == found.Groups[1].Value).Value ?? "");
    }

    // A component inside a sentence.
    public string NameIn(string id) => Get(Has($"name.{id}.in") ? $"name.{id}.in" : "name." + id);

    // The same choice of a text as reason() in hub.js.
    public string Reason(Problem problem)
    {
        var detail = problem.Detail switch
        {
            "drive_root" or "profile" or "desktop" or "documents" or "downloads" or "extensions_root" => "whole",
            null when problem is { Code: "FOLDER_WRONG_EXTENSION", OtherProductId: not null } => "other",
            _ => problem.Detail
        };
        var key = new[] { $"error.{problem.Code}.{detail}", "error." + problem.Code }.FirstOrDefault(Has);
        // Some are written to follow a colon; here each stands on its own.
        var text = Get(key ?? "error.unknown", ("code", problem.Code), ("path", problem.Path),
            ("name", problem.ProductId is null ? null : NameIn(problem.ProductId)),
            ("other", problem.OtherProductId is null ? null : NameIn(problem.OtherProductId)),
            ("reason", problem.Reason is not null && Has("error." + problem.Reason) ? Get("error." + problem.Reason) : problem.Reason));
        return char.ToUpper(text[0]) + text[1..];
    }

    private static bool Has(string key) => Table.ContainsKey(key);

    internal static Dictionary<string, (string Russian, string English)> ReadTable()
    {
        using var stream = typeof(Texts).Assembly.GetManifestResourceStream("hub/texts.js")!;
        using var reader = new StreamReader(stream);
        return Entry().Matches(reader.ReadToEnd()).ToDictionary(found => found.Groups[1].Value, found => (found.Groups[2].Value, found.Groups[3].Value));
    }

    [GeneratedRegex(@"'([\w.@]+)':\s*\[\s*'([^']*)',\s*'([^']*)'\]")] private static partial Regex Entry();
    [GeneratedRegex(@"\{(\w+)\}")] private static partial Regex Parameter();
}
