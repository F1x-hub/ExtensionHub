using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal sealed record FolderRefusal(string Code, string Message);

// Two paths name one folder when the volume serial and the file id are equal.
// Strings do not decide it: IRAKL~1, subst drives and different spellings of
// one path all compare unequal as text.
internal sealed record FolderIdentity(ulong Volume, ulong IdLow, ulong IdHigh, string FinalPath)
{
    public bool Same(FolderIdentity other) => Volume == other.Volume && IdLow == other.IdLow && IdHigh == other.IdHigh;
}

internal enum FolderUse
{
    // An existing unpacked extension the user points the hub at.
    Connect,
    // The connected folder, right before it is moved or replaced.
    Replace,
    // A folder the hub is about to create: it may be missing or empty.
    Fresh,
    // The install path during recovery: it may be missing or half written, so
    // only the path itself is judged, never the content.
    Recover
}

// Folders the hub refuses to connect, replace, move or delete. Checked when a
// folder is connected, before every replacement and before every move during
// recovery. Every refusal is explained to the user in Russian.
internal static class FolderRules
{
    private const int MaxTreeEntries = 50_000;
    private const long MaxManifestBytes = 1024 * 1024;

    public static FolderRefusal? Check(HubEnvironment env, Product product, string path, FolderUse use,
        IReadOnlyList<(Product Product, string Path)> otherProducts)
    {
        string full;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                return new("FOLDER_PATH_INVALID", "Укажите полный путь к папке расширения.");
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new("FOLDER_PATH_INVALID", "Путь к папке записан неверно.");
        }

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return new("FOLDER_NETWORK", "Папка на сетевом диске не подходит: хаб не может надёжно заменить её при обновлении.");
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || root.Length < 3)
            return new("FOLDER_PATH_INVALID", "Путь к папке записан неверно.");
        if (string.Equals(Path.TrimEndingDirectorySeparator(root), full, StringComparison.OrdinalIgnoreCase) || full.Length <= 3)
            return new("FOLDER_PROTECTED", "Корень диска нельзя подключить: при обновлении хаб заменяет папку целиком.");
        if (IsSubstDrive(root))
            return new("FOLDER_SUBST", "Диск создан командой subst. Укажите настоящий путь к папке.");
        try
        {
            if (new DriveInfo(root).DriveType == DriveType.Network)
                return new("FOLDER_NETWORK", "Папка на сетевом диске не подходит: хаб не может надёжно заменить её при обновлении.");
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { }

        if (File.Exists(full))
            return new("FOLDER_PATH_INVALID", "Это файл, а нужна папка.");
        var exists = Directory.Exists(full);
        if (!exists && use is not (FolderUse.Fresh or FolderUse.Recover))
            return new("FOLDER_MISSING", "Папка не найдена.");

        // Reparse points on the way to the folder: a junction or a link would
        // make the hub move or delete something else than the user sees.
        for (var current = new DirectoryInfo(full); current is not null; current = current.Parent)
        {
            if (!current.Exists) continue;
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                return new("FOLDER_REPARSE", $"В пути к папке есть ссылка или точка соединения ({current.FullName}). Укажите настоящую папку.");
        }

        var identity = exists ? Identify(full) : null;
        if (exists && identity is null)
            return new("FOLDER_PATH_INVALID", "Папку не удалось открыть.");
        if (identity is not null && identity.FinalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return new("FOLDER_NETWORK", "Папка на сетевом диске не подходит: хаб не может надёжно заменить её при обновлении.");

        // Folders that are too important to be moved as a whole, and the hub's own.
        foreach (var (folder, name) in new (string?, string)[]
        {
            (env.UserProfile, "профиль пользователя"), (env.Desktop, "«Рабочий стол»"),
            (env.Documents, "«Документы»"), (env.Downloads, "«Загрузки»")
        })
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            if (IsInsideOrSame(folder, full))
                return new("FOLDER_PROTECTED", $"Нельзя подключить {name} целиком: при обновлении хаб заменяет папку целиком. Выберите отдельную папку расширения.");
        }
        foreach (var (folder, name) in new (string?, string)[]
        {
            (env.ProgramFiles, "Program Files"), (env.ProgramFilesX86, "Program Files"), (env.Windows, "Windows"),
            (env.HubRoot, "папке хаба"), (env.LegacyRoot, "папке хаба")
        }.Concat(env.OtherChannelRoots.Select(other => ((string?)other, "папке хаба"))))
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            if (IsInsideOrSame(full, folder) || IsInsideOrSame(folder, full))
                return new("FOLDER_PROTECTED", $"Папка расширения не может лежать в {name}.");
        }
        foreach (var oneDrive in OneDriveFolders(env))
        {
            if (IsInsideOrSame(full, oneDrive) || IsInsideOrSame(oneDrive, full))
                return new("FOLDER_ONEDRIVE", "Папка лежит в OneDrive. Синхронизация держит файлы и возвращает перенесённые папки, обновление сломается. Перенесите расширение в обычную папку.");
        }

        // Replacing a folder moves it away as a whole: another product inside
        // it, or around it, would disappear with it.
        foreach (var (other, otherPath) in otherProducts)
        {
            if (string.Equals(other.Id, product.Id, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(otherPath)) continue;
            if (IsInsideOrSame(full, otherPath) || IsInsideOrSame(otherPath, full))
                return new("FOLDER_OTHER_PRODUCT", $"Эта папка пересекается с папкой {other.Name}. У каждого расширения должна быть своя отдельная папка.");
        }

        for (var current = new DirectoryInfo(full); current is not null; current = current.Parent)
        {
            var git = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                return new("FOLDER_GIT", $"Папка лежит в репозитории Git ({current.FullName}). Хаб заменяет папку целиком и не трогает рабочие копии. Подключите папку с релизной сборкой.");
        }
        if (IsDevOutputPath(full))
            return new("FOLDER_DEV_BUILD", "Это dev-сборка. Хаб обновляет только релизные сборки: подключите папку с релизом.");

        if (!exists || use == FolderUse.Recover) return null;
        if (use == FolderUse.Fresh && !Directory.EnumerateFileSystemEntries(full).Any()) return null;

        var manifest = Path.Combine(full, "manifest.json");
        if (!File.Exists(manifest))
            return use == FolderUse.Fresh
                ? new("FOLDER_NOT_EMPTY", $"Папка не пуста и в ней нет {product.Name}. Выберите пустую папку.")
                : new("FOLDER_NO_MANIFEST", $"В этой папке нет {product.Name} (файла manifest.json). Подключить можно только папку, где расширение уже лежит. Если его ещё нет на компьютере, нажмите «Установить».");
        string? key;
        bool dev;
        try
        {
            if (new FileInfo(manifest).Length > MaxManifestBytes) throw new InvalidDataException();
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            var rootElement = document.RootElement;
            key = rootElement.ValueKind == JsonValueKind.Object && rootElement.TryGetProperty("key", out var keyElement)
                && keyElement.ValueKind == JsonValueKind.String ? keyElement.GetString() : null;
            dev = IsDevManifest(rootElement);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new("FOLDER_NO_MANIFEST", "manifest.json в папке не читается.");
        }
        if (string.IsNullOrWhiteSpace(key))
            return new("FOLDER_NO_KEY", $"В manifest.json нет поля key. Это не релизная сборка {product.Name}.");
        string extensionId;
        try { extensionId = Program.ComputeExtensionId(key); }
        catch (FormatException) { return new("FOLDER_NO_KEY", "Поле key в manifest.json испорчено."); }
        if (!string.Equals(extensionId, product.ExtensionId, StringComparison.Ordinal))
        {
            var owner = Products.ByExtensionId(extensionId);
            return new("FOLDER_WRONG_EXTENSION", owner is null
                ? $"В этой папке другое расширение, не {product.Name}."
                : $"В этой папке {owner.Name}, а не {product.Name}. Подключите её в карточке {owner.Name}.");
        }
        if (dev)
            return new("FOLDER_DEV_BUILD", "Это dev-сборка. Хаб обновляет только релизные сборки: подключите папку с релизом.");

        return CheckTree(full);
    }

    private static FolderRefusal? CheckTree(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var count = 0;
        try
        {
            while (pending.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++count > MaxTreeEntries)
                        return new("FOLDER_TOO_LARGE", "В папке слишком много файлов для расширения. Проверьте, что выбрана папка расширения, а не папка выше.");
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        return new("FOLDER_REPARSE", $"Внутри папки есть ссылка или точка соединения ({entry}). Хаб не заменяет такие папки.");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(entry);
                        continue;
                    }
                    if (!string.Equals(directory, root, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Path.GetFileName(entry), "manifest.json", StringComparison.OrdinalIgnoreCase)
                        && IsExtensionManifest(entry))
                        return new("FOLDER_NESTED_EXTENSION", $"Внутри папки лежит ещё одно расширение ({Path.GetDirectoryName(entry)}). При обновлении оно пропало бы. Вынесите его в отдельную папку.");
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new("FOLDER_PATH_INVALID", "Папку не удалось прочитать целиком: " + error.Message);
        }
        return null;
    }

    private static bool IsExtensionManifest(string file)
    {
        try
        {
            if (new FileInfo(file).Length > MaxManifestBytes) return false;
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("manifest_version", out _);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    // A WXT dev build: the reload command it adds, or its dev server in the CSP.
    private static bool IsDevManifest(JsonElement manifest)
    {
        if (manifest.ValueKind != JsonValueKind.Object) return false;
        if (manifest.TryGetProperty("commands", out var commands) && commands.ValueKind == JsonValueKind.Object
            && commands.TryGetProperty("wxt:reload-extension", out _)) return true;
        if (manifest.TryGetProperty("content_security_policy", out var policy))
        {
            var text = policy.GetRawText();
            if (text.Contains("localhost", StringComparison.OrdinalIgnoreCase) || text.Contains("127.0.0.1", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool IsDevOutputPath(string full)
    {
        var parts = full.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < parts.Length - 1; index++)
        {
            if (string.Equals(parts[index], ".output", StringComparison.OrdinalIgnoreCase)
                && parts[index + 1].EndsWith("-dev", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static IEnumerable<string> OneDriveFolders(HubEnvironment env)
    {
        if (env.OneDriveFoldersOverride is not null) return env.OneDriveFoldersOverride().ToArray();
        var result = new List<string>();
        foreach (var name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) result.Add(value);
        }
        try
        {
            using var accounts = env.OpenUserKey(@"Software\Microsoft\OneDrive\Accounts");
            foreach (var account in accounts?.GetSubKeyNames() ?? [])
            {
                using var key = accounts!.OpenSubKey(account);
                if (key?.GetValue("UserFolder") is string folder && !string.IsNullOrWhiteSpace(folder)) result.Add(folder);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // True when path is container or lies inside it. Compared by folder
    // identity while walking up from path, never by text.
    public static bool IsInsideOrSame(string path, string container)
    {
        FolderIdentity? target;
        try { target = Identify(container); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (target is null) return false;
        DirectoryInfo? current;
        try { current = new DirectoryInfo(Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        for (; current is not null; current = current.Parent)
        {
            var identity = Identify(current.FullName);
            if (identity is not null && identity.Same(target)) return true;
        }
        return false;
    }

    public static bool SameFolder(string first, string second)
    {
        var a = Identify(first);
        var b = Identify(second);
        return a is not null && b is not null && a.Same(b);
    }

    public static FolderIdentity? Identify(string path)
    {
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open,
            FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0) return null;
        if (length > buffer.Length)
        {
            buffer = new char[length + 1];
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length > buffer.Length) return null;
        }
        var finalPath = new string(buffer, 0, (int)length);
        if (GetFileInformationByHandleEx(handle, FileIdInfoClass, out FileIdInfo extended, (uint)Marshal.SizeOf<FileIdInfo>()))
            return new FolderIdentity(extended.VolumeSerialNumber, extended.FileIdLow, extended.FileIdHigh, finalPath);
        if (!GetFileInformationByHandle(handle, out var info)) return null;
        return new FolderIdentity(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow, 0, finalPath);
    }

    private static bool IsSubstDrive(string root)
    {
        if (root.Length < 2 || root[1] != ':') return false;
        var buffer = new char[1024];
        var length = QueryDosDeviceW(root[..2], buffer, (uint)buffer.Length);
        if (length == 0) return false;
        var target = new string(buffer, 0, Array.IndexOf(buffer, '\0') is var end and >= 0 ? end : (int)length);
        // A subst drive maps to "\??\C:\folder"; a real volume to "\Device\HarddiskVolumeN".
        return target.StartsWith(@"\??\", StringComparison.Ordinal);
    }

    public static string? KnownDownloadsFolder()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        try
        {
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var pointer) != 0) return null;
            try { return Marshal.PtrToStringUni(pointer); }
            finally { Marshal.FreeCoTaskMem(pointer); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int FileIdInfoClass = 18;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileIdInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string device, [Out] char[] target, uint length);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}
