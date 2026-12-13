using System.Globalization;
using System.Text;

// Work log of the hub: one file per day in logs\, kept for 7 days. Lines carry
// event names, codes, versions and operation ids only. Signatures, metadata
// texts and addresses with query strings are never written.
internal static class HubLog
{
    private static readonly object Sync = new();
    private static string mode = "host";

    public static void Start(string runMode)
    {
        mode = runMode;
        try
        {
            var folder = Program.Env.LogsDir;
            if (!Directory.Exists(folder)) return;
            var limit = Program.Env.Now().UtcDateTime.AddDays(-7);
            foreach (var file in Directory.EnumerateFiles(folder, "hub-*.log"))
            {
                var stamp = Path.GetFileNameWithoutExtension(file)["hub-".Length..];
                if (DateTime.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day)
                    && day < limit.Date)
                    File.Delete(file);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static void Write(string name, params (string Key, object? Value)[] fields)
    {
        try
        {
            var now = Program.Env.Now().UtcDateTime;
            var line = new StringBuilder();
            line.Append(now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture))
                .Append(' ').Append(Environment.ProcessId)
                .Append(' ').Append(mode)
                .Append(' ').Append(name);
            foreach (var (key, value) in fields)
            {
                if (value is null) continue;
                line.Append(' ').Append(key).Append('=').Append(Clean(value.ToString() ?? ""));
            }
            line.Append('\n');
            var folder = Program.Env.LogsDir;
            lock (Sync)
            {
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder, $"hub-{now:yyyyMMdd}.log"), line.ToString(), new UTF8Encoding(false));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    // One line, bounded, and nothing after a '?': query strings may carry tokens.
    private static string Clean(string value)
    {
        var query = value.IndexOf('?');
        if (query >= 0 && value.Contains("://", StringComparison.Ordinal)) value = value[..query];
        if (value.Length > 300) value = value[..300];
        var builder = new StringBuilder(value.Length);
        foreach (var character in value) builder.Append(char.IsControl(character) ? ' ' : character);
        return builder.ToString().Contains(' ') ? '"' + builder.ToString().Replace('"', '\'') + '"' : builder.ToString();
    }
}
