using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

internal static partial class Program
{
    internal static HubEnvironment Env = new();

    // ExtensionHub.csproj <Version> is the single source; the probe, status
    // and install comparisons must never drift from the compiled file version.
    internal static readonly string UpdaterVersion = ReadOwnVersion();

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static string ReadOwnVersion()
    {
        var version = typeof(Program).Assembly.GetName().Version ?? new Version(0, 0, 0);
        return $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }

    internal static T? ReadJson<T>(string path)
    {
        if (!File.Exists(path)) return default;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions); }
        catch { return default; }
    }

    // Plain state: the complete old or the complete new file survives a crash.
    internal static void WriteJsonAtomic<T>(string path, T value) =>
        WriteDurable(path, JsonSerializer.Serialize(value, JsonOptions), keepBackup: false);

    // Journals also keep the previous readable version as <name>.bak, so a
    // journal damaged on disk still names the operation it belonged to.
    internal static void WriteJournal<T>(string path, T value) =>
        WriteDurable(path, JsonSerializer.Serialize(value, JsonOptions), keepBackup: true);

    private static void WriteDurable(string path, string text, bool keepBackup)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(text));
                // Without this a power loss can leave the renamed file empty.
                stream.Flush(flushToDisk: true);
            }
            if (keepBackup && IsReadableJson(path))
            {
                try { File.Copy(path, path + ".bak", overwrite: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            if (!MoveFileEx(temporary, path, MoveFileReplaceExisting | MoveFileWriteThrough))
                throw new IOException($"Could not write {Path.GetFileName(path)}.", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally
        {
            TryDeleteFile(temporary);
        }
    }

    private static bool IsReadableJson(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private const int MoveFileReplaceExisting = 0x1;
    private const int MoveFileWriteThrough = 0x8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);

    internal static bool TryDeleteDirectory(string path)
    {
        try
        {
            DeleteKnownDirectory(path);
            return !Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    internal static void DeleteKnownDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var fullPath = Path.GetFullPath(path);
        if (Directory.Exists(fullPath)) Directory.Delete(fullPath, recursive: true);
    }

    internal static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return !File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    internal static void MoveWithRetry(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        Exception? last = null;
        for (var attempt = 0; attempt < 8; attempt += 1)
        {
            try
            {
                if (Directory.Exists(destination) || File.Exists(destination))
                    throw new IOException($"Destination already exists: {destination}");
                Directory.Move(source, destination);
                return;
            }
            catch (Exception error)
            {
                last = error;
                Thread.Sleep(1000);
            }
        }
        throw new IOException(
            $"Could not move the extension directory after retries. Last error: {last?.Message}",
            last);
    }

    internal static bool TryParseStableVersion(string? value, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(value)
            || !System.Text.RegularExpressions.Regex.IsMatch(value, "^\\d+(?:\\.\\d+){2,3}$"))
        {
            return false;
        }

        if (!Version.TryParse(value, out var parsed)) return false;
        version = parsed;
        return true;
    }

    internal static int CompareVersions(string first, Version second)
    {
        return Version.Parse(first).CompareTo(second);
    }

    internal static string ComputeExtensionId(string publicKey)
    {
        var hash = SHA256.HashData(Convert.FromBase64String(publicKey));
        var builder = new StringBuilder(32);
        foreach (var value in hash.Take(16))
        {
            builder.Append((char)('a' + (value >> 4)));
            builder.Append((char)('a' + (value & 0x0F)));
        }
        return builder.ToString();
    }

    // Hubs 1.2.x read the version of an installed hub exactly like this before
    // they replace it; the release build checks the new file the same way.
    internal static Version? ReadUpdaterVersion(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var fileVersion = FileVersionInfo.GetVersionInfo(path).ProductVersion
                ?? FileVersionInfo.GetVersionInfo(path).FileVersion;
            var normalized = fileVersion?.Split('+', 2)[0];
            return TryParseStableVersion(normalized, out var version) ? version : null;
        }
        catch
        {
            return null;
        }
    }

    internal static Version? ReadCurrentManifestVersion(string installPath)
    {
        try
        {
            var manifestPath = Path.Combine(installPath, "manifest.json");
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var value = document.RootElement.GetProperty("version").GetString();
            return TryParseStableVersion(value, out var version) ? version : null;
        }
        catch
        {
            return null;
        }
    }

    // The extension id a folder would get in Chrome, or null without a key.
    internal static string? ReadFolderExtensionId(string folder)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json")));
            var key = document.RootElement.TryGetProperty("key", out var keyElement) ? keyElement.GetString() : null;
            return string.IsNullOrWhiteSpace(key) ? null : ComputeExtensionId(key);
        }
        catch
        {
            return null;
        }
    }

    internal static bool VerifyWithKeys(IReadOnlyList<SigningKey> keys, string? keyId, byte[] data, string signature)
    {
        foreach (var key in keys)
        {
            if (keyId is not null && !string.Equals(key.KeyId, keyId, StringComparison.Ordinal)) continue;
            try
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(key.Pem);
                if (rsa.VerifyData(data, Convert.FromBase64String(signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                    return true;
            }
            catch (Exception)
            {
                // A malformed signature or key never verifies.
            }
        }
        return false;
    }

    internal static string RandomToken(int bytes = 16) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
}
