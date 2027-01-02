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

    public static string Selected => Program.TryReadText(SelectedPath, out var text) && text == "2" ? "2" : "1";

    public static void Select(string release) => File.WriteAllText(SelectedPath, release);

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
// while the hub's folder has a folder "drive", files that appear in it are
// orders. What came of <name>.<order> is written to <name>.json.
//   .js     runs in the page and returns its value
//   .shot   makes a picture of the page, <name>.png
//   .menu   chooses an item of the menu bar, "File/Close Window"; with "?"
//           before it only says whether the item may be chosen and is checked
//   .click  presses the mouse at "x y" from the upper left corner
// A name that ends with -settings is for the settings window.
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
                    var (name, order) = (Path.GetFileNameWithoutExtension(file), Path.GetExtension(file));
                    if (order is not (".js" or ".shot" or ".menu" or ".click")) continue;
                    var text = File.ReadAllText(file);
                    File.Delete(file);
                    OnMainThread(() =>
                    {
                        try { Obey(name, order, text); }
                        catch (Exception error) { KeepAnswer(JsonSerializer.SerializeToElement(new { name, error = error.Message })); }
                    });
                }
                Thread.Sleep(100);
            }
        }) { IsBackground = true }.Start();
    }

    private static void Obey(string name, string order, string text)
    {
        var page = name.EndsWith("-settings", StringComparison.Ordinal) ? settings ?? throw new InvalidOperationException("There is no settings window.") : main;
        switch (order)
        {
            case ".js":
                Objc.Send(page.View, "evaluateJavaScript:completionHandler:", Objc.String($$"""
                    (async () => { {{text}} })().then(value => ({ value }), error => ({ error: String(error) }))
                      .then(answer => window.chrome.webview.postMessage({ id: '', action: 'testAnswer', args: { name: '{{name}}', ...answer } }))
                    """), 0);
                return;
            case ".shot":
                picture = Path.Combine(drive, name + ".png");
                Objc.Send(page.View, "takeSnapshotWithConfiguration:completionHandler:", 0, PictureBlock());
                return;
            case ".menu":
                var path = text.TrimStart('?').Split('/');
                var menu = Objc.Send(Objc.Send(Objc.Send(application, "mainMenu"), "itemWithTitle:", Objc.String(path[0])), "submenu");
                Objc.Send(menu, "update");
                var item = Objc.Send(menu, "itemWithTitle:", Objc.String(path[1]));
                if (item == 0) throw new InvalidOperationException("No menu item " + text);
                var value = new { enabled = Objc.Ask(item, "isEnabled"), on = Objc.Send(item, "state") == 1 };
                if (text[0] != '?') Objc.SendInteger(menu, "performActionForItemAtIndex:", Objc.Send(menu, "indexOfItem:", item));
                KeepAnswer(JsonSerializer.SerializeToElement(new { name, value }));
                return;
            case ".click":
                var at = text.Split(' ').Select(double.Parse).ToArray();
                var point = new Pair(at[0], FrameOf(page.Window).Height - at[1]);
                var number = Objc.Send(page.Window, "windowNumber");
                foreach (var type in new nuint[] { 1, 2 }) // the button goes down and up
                    Objc.Send(page.Window, "sendEvent:", MouseEvent(Objc.Class("NSEvent"),
                        Objc.Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                        type, point, 0, Environment.TickCount64 / 1000.0, number, 0, 0, 1, 1));
                KeepAnswer(JsonSerializer.SerializeToElement(new { name, value = true }));
                return;
        }
    }

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr MouseEvent(IntPtr self, IntPtr selector, nuint type, Pair location, nuint modifiers, double time, nint window, IntPtr context, nint number, nint clicks, float pressure);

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
