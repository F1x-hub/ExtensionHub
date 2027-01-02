using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HubMacProbe;

// One executable with the roles the hub has: a native messaging host, a window,
// a detached executor, an updater. run.mjs starts it in each role.
internal static class Program
{
    public static readonly string Version = typeof(Program).Assembly.GetName().Version!.ToString(3);

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0) return Usage();
            if (args[0].StartsWith("chrome-extension://", StringComparison.Ordinal)) return NativeHost(args);
            return args[0] switch
            {
                "version" => Print(Version),
                "runtime" => RuntimeChecks.Run(args[1]),
                "hold" => Hold(args[1], args[2]),
                "sleeper" => Sleeper(args[1]),
                "spawn" => Spawn(args[1], args[2]),
                "victim" => Victim(args[1], args[2]),
                "act" => ActFromFile(args[1], args[2]),
                "window" => MacWindow.Run(args[1]),
                _ => Usage()
            };
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 3;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("HubMacProbe is started by tools/mac-probe/run.mjs.");
        return 2;
    }

    private static int Print(string text)
    {
        Console.WriteLine(text);
        return 0;
    }

    // ---- native messaging ----

    private static int NativeHost(string[] args)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var header = new byte[4];
        input.ReadExactly(header);
        var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
        input.ReadExactly(body);
        var answer = Actions.Run(JsonNode.Parse(body)!.AsObject());
        answer["args"] = new JsonArray(args.Select(value => (JsonNode)value).ToArray());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(answer);
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        output.Write(header);
        output.Write(bytes);
        output.Flush();
        return 0;
    }

    // ---- roles ----

    /// <summary>Runs a list of actions and writes their answers: what "open App.app --args act" does.</summary>
    private static int ActFromFile(string requestFile, string answerFile)
    {
        var answers = new JsonArray();
        foreach (var action in JsonNode.Parse(File.ReadAllText(requestFile))!.AsArray()) answers.Add(Actions.Run(action!.AsObject()));
        File.WriteAllText(answerFile + ".tmp", answers.ToJsonString());
        File.Move(answerFile + ".tmp", answerFile, true);
        return 0;
    }

    /// <summary>Holds an exclusive lock until it is killed.</summary>
    private static int Hold(string file, string ready)
    {
        using var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        File.WriteAllText(ready, Environment.ProcessId.ToString());
        Thread.Sleep(TimeSpan.FromMinutes(2));
        return 0;
    }

    /// <summary>A long job: counts into a file for a minute.</summary>
    private static int Sleeper(string file)
    {
        for (var tick = 1; tick <= 300; tick++)
        {
            File.WriteAllText(file + ".tmp", $"{Environment.ProcessId} {tick}");
            File.Move(file + ".tmp", file, true);
            Thread.Sleep(200);
        }
        return 0;
    }

    private static int Spawn(string file, string mode)
    {
        if (mode == "detached") Native.SpawnDetached(Environment.ProcessPath!, ["sleeper", file]);
        else Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["sleeper", file]) { UseShellExecute = false })!.Dispose();
        return 0;
    }

    /// <summary>
    /// Waits until its own file was replaced, then loads an assembly it has not
    /// touched yet. The bundle is read by path, so this is where a process that
    /// outlives its replacement can break.
    /// </summary>
    private static int Victim(string signal, string answer)
    {
        File.WriteAllText(answer + ".ready", Environment.ProcessId.ToString());
        while (!File.Exists(signal)) Thread.Sleep(100);
        string result;
        try { result = "loaded " + LateAssembly(); }
        catch (Exception error) { result = "failed " + error.GetType().Name + ": " + error.Message; }
        File.WriteAllText(answer, result);
        return 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string LateAssembly() =>
        System.Xml.Linq.XDocument.Parse("<root><item>42</item></root>").Root!.Element("item")!.Value;
}

/// <summary>What can be asked of the probe over native messaging or through a request file.</summary>
internal static class Actions
{
    public static JsonObject Run(JsonObject request)
    {
        var name = (string?)request["action"] ?? "";
        var answer = new JsonObject { ["action"] = name, ["version"] = Program.Version };
        try
        {
            switch (name)
            {
                case "facts":
                    answer["executable"] = Environment.ProcessPath;
                    answer["directory"] = Environment.CurrentDirectory;
                    answer["pid"] = Environment.ProcessId;
                    answer["startedMsAgo"] = (long)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
                    answer["echo"] = request["echo"]?.DeepClone();
                    break;
                case "spawn":
                    answer["pid"] = Native.SpawnDetached(Environment.ProcessPath!, ["sleeper", (string)request["file"]!]);
                    break;
                case "list":
                    // A permission dialog blocks the call, so it gets a deadline.
                    answer["count"] = Within(8, () => Directory.GetFileSystemEntries(Expand(request, "path")).Length);
                    break;
                case "write":
                    Within(8, () =>
                    {
                        var path = Expand(request, "path");
                        if ((bool?)request["createFolder"] == true) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        // The way the hub writes: a temporary file next to the target, then a rename.
                        File.WriteAllText(path + ".tmp", (string?)request["text"] ?? "probe");
                        File.Move(path + ".tmp", path, true);
                        return 0;
                    });
                    break;
                case "delete":
                    File.Delete(Expand(request, "path"));
                    break;
                case "selfInstall":
                    var source = BundleRoot();
                    var target = Expand(request, "target");
                    answer["source"] = source;
                    answer["sourceQuarantine"] = Native.GetQuarantine(source) ?? Native.GetQuarantine(Environment.ProcessPath!);
                    CopyByBytes(source, target);
                    answer["targetQuarantine"] = Native.GetQuarantine(target) ?? Native.GetQuarantine(Path.Combine(target, "Contents", "MacOS", "HubMacProbe"));
                    break;
                case "swap":
                    Native.Swap(Expand(request, "incoming"), Expand(request, "target"));
                    break;
                default:
                    throw new ArgumentException("Unknown action.");
            }
            answer["ok"] = true;
        }
        catch (Exception error)
        {
            answer["ok"] = false;
            answer["error"] = error.GetType().Name + ": " + error.Message;
        }
        return answer;
    }

    private static string Expand(JsonObject request, string key)
    {
        var path = (string)request[key]!;
        return path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]) : path;
    }

    private static T Within<T>(int seconds, Func<T> action)
    {
        var task = Task.Run(action);
        try
        {
            return task.Wait(TimeSpan.FromSeconds(seconds)) ? task.Result
                : throw new TimeoutException($"No answer in {seconds} s: macOS is probably showing a permission dialog.");
        }
        catch (AggregateException error) { throw error.InnerException!; }
    }

    private static string BundleRoot() =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "..", ".."));

    /// <summary>Copies a folder by reading and writing bytes, so no extended attribute comes along.</summary>
    public static void CopyByBytes(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var folder in Directory.EnumerateDirectories(source)) CopyByBytes(folder, Path.Combine(target, Path.GetFileName(folder)));
        foreach (var file in Directory.EnumerateFiles(source))
        {
            using var input = File.OpenRead(file);
            using var output = new FileStream(Path.Combine(target, Path.GetFileName(file)), new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = File.GetUnixFileMode(file)
            });
            input.CopyTo(output);
            output.Flush(true);
        }
    }
}
