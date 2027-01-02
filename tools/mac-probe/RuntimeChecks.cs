using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HubMacProbe;

/// <summary>
/// What .NET 10 does on macOS with the calls the hub is built on. Every line is
/// "CHECK id PASS|FAIL text"; PASS means the behaviour is the one docs/macos.md
/// counts on, which for some checks is a failure of the Windows way.
/// </summary>
internal static class RuntimeChecks
{
    private static int failed;

    public static int Run(string root)
    {
        Directory.CreateDirectory(root);
        string At(string name) => Path.Combine(root, name);
        var self = Environment.ProcessPath!;

        Check("rt.appdata", () =>
        {
            var folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return (folder.EndsWith("/Library/Application Support", StringComparison.Ordinal), folder);
        });
        Check("rt.identity-throws", () => Throws<PlatformNotSupportedException>(() => System.Security.Principal.WindowsIdentity.GetCurrent().Dispose()));
        Inform("rt.registry-current-user", () => Microsoft.Win32.Registry.CurrentUser is null ? "Registry.CurrentUser is null: the next call is a NullReferenceException" : "not null");
        Check("rt.registry-throws", () => Throws<PlatformNotSupportedException>(() =>
            Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64).Dispose()));
        Check("rt.version-of-executable-is-empty", () =>
        {
            var version = FileVersionInfo.GetVersionInfo(self).ProductVersion;
            return (string.IsNullOrEmpty(version), $"ProductVersion of the published file: '{version}'");
        });
        Check("rt.start-time", () =>
        {
            // The executor is found again by pid and start time, read from another process.
            using var child = Process.Start(new ProcessStartInfo(self, ["hold", At("time.lock"), At("time.ready")]))!;
            WaitFor(At("time.ready"));
            var first = child.StartTime;
            using var again = Process.GetProcessById(child.Id);
            var second = again.StartTime;
            var path = again.MainModule?.FileName;
            child.Kill();
            child.WaitForExit();
            return (Math.Abs((first - second).TotalMilliseconds) < 1000 && path == self, $"{first:O} and {second:O}, {path}");
        });

        Check("lock.exclusive-across-processes", () =>
        {
            using var child = Process.Start(new ProcessStartInfo(self, ["hold", At("gate.lock"), At("gate.ready")]))!;
            WaitFor(At("gate.ready"));
            var refused = false;
            try { using var _ = OpenLock(At("gate.lock")); }
            catch (IOException) { refused = true; }
            child.Kill(); // SIGKILL: nothing in the process can clean up
            child.WaitForExit();
            using var free = OpenLock(At("gate.lock"));
            return (refused, refused ? "refused while held, free right after SIGKILL" : "a second process got the lock");
        });

        Check("fs.durable-replace", () =>
        {
            File.WriteAllText(At("state.json"), "old");
            using (var stream = new FileStream(At("state.tmp"), FileMode.Create))
            {
                stream.Write("new"u8);
                stream.Flush(true); // F_FULLFSYNC on macOS
            }
            File.Move(At("state.tmp"), At("state.json"), true);
            return (File.ReadAllText(At("state.json")) == "new" && !File.Exists(At("state.tmp")), "Flush(true) and File.Move over an existing file");
        });
        Check("fs.swap-folders", () =>
        {
            Directory.CreateDirectory(At("current"));
            Directory.CreateDirectory(At("incoming"));
            File.WriteAllText(At("current/name"), "old");
            File.WriteAllText(At("incoming/name"), "new");
            var before = Native.Identify(At("incoming"));
            Native.Swap(At("incoming"), At("current"));
            var after = Native.Identify(At("current"));
            var right = File.ReadAllText(At("current/name")) == "new" && File.ReadAllText(At("incoming/name")) == "old";
            return (right && before == after, $"renamex_np(RENAME_SWAP); the folder kept its identity {after}");
        });
        Check("fs.file-replace-refuses-bundles", () => Throws<UnauthorizedAccessException>(() => File.Replace(At("incoming"), At("current"), null)));
        Inform("fs.case", () =>
        {
            File.WriteAllText(At("Case.txt"), "");
            return File.Exists(At("case.TXT")) ? "case-insensitive" : "case-sensitive";
        });
        Check("fs.unicode-forms-are-one-file", () =>
        {
            // The same name composed and decomposed: two zip entries, one file.
            File.WriteAllText(At("caf\u00e9.txt"), "composed");
            return (File.Exists(At("cafe\u0301.txt")), "an archive must be checked for names that differ only in Unicode form");
        });
        Check("fs.tmp-is-a-link", () => (new DirectoryInfo("/tmp").LinkTarget is not null && new DirectoryInfo("/var").LinkTarget is not null,
            $"/tmp -> {new DirectoryInfo("/tmp").LinkTarget}, /var -> {new DirectoryInfo("/var").LinkTarget}"));

        Check("quarantine.file-copy-keeps-it", () =>
        {
            File.WriteAllText(At("downloaded"), "x");
            Native.SetQuarantine(At("downloaded"));
            File.Copy(At("downloaded"), At("copied"));
            return (Native.GetQuarantine(At("copied")) is not null, "File.Copy clones the file with its attributes: the hub must not install itself with File.Copy");
        });
        Check("quarantine.byte-copy-drops-it", () =>
        {
            using (var input = File.OpenRead(At("downloaded")))
            using (var output = File.Create(At("streamed"))) input.CopyTo(output);
            return (Native.GetQuarantine(At("streamed")) is null, "a file written from bytes carries no quarantine");
        });
        Check("quarantine.http-download-has-none", () =>
        {
            Download(At("from-http")).GetAwaiter().GetResult();
            return (File.Exists(At("from-http")) && Native.GetQuarantine(At("from-http")) is null, "HttpClient to a file");
        });
        Check("zip.keeps-executable-bit", () =>
        {
            using (var archive = ZipFile.Open(At("modes.zip"), ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("tool");
                entry.ExternalAttributes = Convert.ToInt32("100755", 8) << 16;
                using var stream = entry.Open();
                stream.WriteByte((byte)'#');
            }
            ZipFile.ExtractToDirectory(At("modes.zip"), At("modes"));
            return (File.GetUnixFileMode(At("modes/tool")).HasFlag(UnixFileMode.UserExecute), File.GetUnixFileMode(At("modes/tool")).ToString());
        });

        Check("pipe.absolute-path", () =>
        {
            var name = At("window.sock");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var accepted = server.WaitForConnectionAsync();
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            client.Connect(3000);
            accepted.Wait(3000);
            client.WriteByte(7);
            return (server.ReadByte() == 7, $"{Encoding.UTF8.GetByteCount(name)} bytes of at most 104");
        });
        Inform("pipe.default-path", () => Path.Combine(Path.GetTempPath(), "CoreFxPipe_ExtensionHub.Window.501") is var path
            ? $"{Encoding.UTF8.GetByteCount(path)} bytes: {path}" : "");

        Check("process.detached-child-survives", () =>
        {
            using (var parent = Process.Start(new ProcessStartInfo(self, ["spawn", At("detached"), "detached"]))!) parent.WaitForExit();
            WaitFor(At("detached"));
            var first = File.ReadAllText(At("detached"));
            Thread.Sleep(1000);
            var second = File.ReadAllText(At("detached"));
            Process.GetProcessById(int.Parse(second.Split(' ')[0])).Kill();
            return (first != second, $"posix_spawn with a new session: {first} then {second}");
        });
        return failed == 0 ? 0 : 1;
    }

    private static FileStream OpenLock(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static async Task Download(string file)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            var stream = connection.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"u8.ToArray());
        });
        using var http = new HttpClient();
        await using (var body = await http.GetStreamAsync($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"))
        await using (var output = File.Create(file)) await body.CopyToAsync(output);
        await serving;
        listener.Stop();
    }

    private static void WaitFor(string file)
    {
        for (var attempt = 0; attempt < 150 && !File.Exists(file); attempt++) Thread.Sleep(100);
        if (!File.Exists(file)) throw new TimeoutException($"{Path.GetFileName(file)} did not appear in 15 s.");
    }

    private static (bool, string) Throws<T>(Action action) where T : Exception
    {
        try { action(); return (false, "nothing was thrown"); }
        catch (T error) { return (true, error.GetType().Name); }
        catch (TypeInitializationException error) when (error.InnerException is T inner) { return (true, inner.GetType().Name); }
    }

    private static void Check(string id, Func<(bool Passed, string Text)> check)
    {
        bool passed;
        string text;
        try { (passed, text) = check(); }
        catch (Exception error) { (passed, text) = (false, error.GetType().Name + ": " + error.Message); }
        if (!passed) failed++;
        Console.WriteLine($"CHECK {id} {(passed ? "PASS" : "FAIL")} {text.ReplaceLineEndings(" ")}");
    }

    private static void Inform(string id, Func<string> read)
    {
        string text;
        try { text = read(); }
        catch (Exception error) { text = error.GetType().Name + ": " + error.Message; }
        Console.WriteLine($"CHECK {id} INFO {text.ReplaceLineEndings(" ")}");
    }
}
