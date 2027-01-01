#if HUB_TEST_CHANNEL
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;

// Two signed test releases that travel inside the first test app, so that one
// friend can try updates without the owner's machine: kit/1 and kit/2, each
// laid out as tools/test-channel/feed-server.mjs serves it. Only the transport
// is replaced; signatures, hashes and addresses are checked as always. Only
// the test channel has this file.
internal sealed class TestKit : HttpMessageHandler
{
    private static string Folder => Path.Combine(Program.Env.HubRoot, "kit");
    private static string SelectedPath => Path.Combine(Folder, "selected");

    public static bool Exists => Directory.Exists(Folder);

    // The second app comes without a kit and keeps the one that is there.
    public static void CopyFrom(string app)
    {
        var source = Path.Combine(app, "Contents", "Resources", "kit");
        if (!Directory.Exists(source)) return;
        Program.DeleteKnownDirectory(Folder);
        MacPlatform.CopyFolder(source, Folder);
        File.WriteAllText(SelectedPath, "1");
    }

    private static string Selected => Program.TryReadText(SelectedPath, out var text) && text == "2" ? "2" : "1";

    public static object Select(string? release)
    {
        if (!Exists) return new { success = true };
        if (release is "1" or "2") File.WriteAllText(SelectedPath, release);
        return new { success = true, selected = Selected };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var root = Path.Combine(Folder, Selected);
        var file = Path.GetFullPath(Path.Combine(root, request.RequestUri!.AbsolutePath.TrimStart('/')));
        var found = request.RequestUri.AbsoluteUri.StartsWith(Channel.FeedOrigin, StringComparison.Ordinal)
            && file.StartsWith(root + "/", StringComparison.Ordinal) && File.Exists(file);
        return Task.FromResult(found
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(file)) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

// Lets tools/mac-test use the window as a person would, where no person is:
// while the hub's folder has a folder "drive", <name>.js in it runs in the page
// and what it returned is written to <name>.json; <name>.shot asks for a
// picture, <name>.png.
internal static unsafe partial class MacWindow
{
    private static string drive = "";

    private static void StartDriver()
    {
        var folder = Path.Combine(Program.Env.HubRoot, "drive");
        if (!Directory.Exists(folder)) return;
        drive = folder;
        new Thread(() =>
        {
            while (Directory.Exists(drive))
            {
                foreach (var file in Directory.GetFiles(drive))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (Path.GetExtension(file) == ".js")
                    {
                        var script = $$"""
                            (async () => { {{File.ReadAllText(file)}} })().then(value => ({ value }), error => ({ error: String(error) }))
                              .then(answer => window.chrome.webview.postMessage({ id: '', action: 'testAnswer', args: { name: '{{name}}', ...answer } }))
                            """;
                        OnMainThread(() => Objc.Send(view, "evaluateJavaScript:completionHandler:", Objc.String(script), 0));
                    }
                    else if (Path.GetExtension(file) == ".shot")
                    {
                        OnMainThread(() =>
                        {
                            picture = Path.Combine(drive, name + ".png");
                            Objc.Send(view, "takeSnapshotWithConfiguration:completionHandler:", 0, PictureBlock());
                        });
                    }
                    else continue;
                    File.Delete(file);
                }
                Thread.Sleep(100);
            }
        }) { IsBackground = true }.Start();
    }

    private static void KeepAnswer(JsonElement args)
    {
        if (drive.Length == 0) return;
        var path = Path.Combine(drive, Path.GetFileName(args.GetProperty("name").GetString()!));
        File.WriteAllText(path + ".tmp", args.GetRawText());
        File.Move(path + ".tmp", path + ".json", overwrite: true);
    }

    // A screenshot on the macOS 27 runner leaves WebKit out, so the page draws itself.
    private static string picture = "";

    [StructLayout(LayoutKind.Sequential)]
    private struct Block { public IntPtr Type; public int Flags, Reserved; public IntPtr Invoke, Descriptor; }

    // An Objective-C block that captures nothing, laid out by hand; it lives as long as the process.
    private static IntPtr PictureBlock()
    {
        var descriptor = (nuint*)NativeMemory.Alloc(2, (nuint)sizeof(nuint));
        descriptor[0] = 0;
        descriptor[1] = (nuint)sizeof(Block);
        var block = (Block*)NativeMemory.Alloc((nuint)sizeof(Block));
        *block = new Block
        {
            Type = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock"),
            Flags = 1 << 28, // BLOCK_IS_GLOBAL
            Invoke = (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&PictureTaken,
            Descriptor = (IntPtr)descriptor
        };
        return (IntPtr)block;
    }

    [UnmanagedCallersOnly]
    private static void PictureTaken(IntPtr block, IntPtr image, IntPtr error)
    {
        try
        {
            if (image == 0) throw new InvalidOperationException("WKWebView made no picture.");
            var bitmap = Objc.Send(Objc.Class("NSBitmapImageRep"), "imageRepWithData:", Objc.Send(image, "TIFFRepresentation"));
            Objc.SendWrite(Objc.Send(bitmap, "representationUsingType:properties:", 4, Objc.New("NSDictionary")), picture);
        }
        catch (Exception problem) { Failed("picture", problem); }
    }
}
#endif
