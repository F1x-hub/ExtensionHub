using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HubMacProbe;

/// <summary>
/// A native window with WKWebView made from C# alone, through the Objective-C
/// runtime: no extra library, nothing to compile on a Mac. run.mjs drives it:
/// commands arrive as files in "commands", events leave as lines of events.jsonl.
/// </summary>
internal static unsafe class MacWindow
{
    private const string Scheme = "probe-app";
    private const string Policy = "default-src 'none'; style-src 'self'; script-src 'self'; img-src 'self' data:; connect-src 'none'; base-uri 'none'; form-action 'none'";

    // The hub page talks to window.chrome.webview. This gives WKWebView the same object.
    private const string Bridge = """
        (() => {
          const listeners = [];
          const webview = {
            postMessage: value => window.webkit.messageHandlers.hub.postMessage(JSON.stringify(value)),
            addEventListener: (type, listener) => { if (type === 'message') listeners.push(listener); }
          };
          window.chrome = { webview };
          Object.defineProperty(window, '__fromHost', { value: data => listeners.forEach(listener => listener({ data })) });
          window.addEventListener('error', event => webview.postMessage({ id: '0', action: 'pageError', args: { text: String(event.message) } }));
          document.addEventListener('securitypolicyviolation', event => webview.postMessage({ id: '0', action: 'pageError', args: { text: 'CSP ' + event.violatedDirective } }));
        })();
        """;

    private static readonly ConcurrentQueue<Action> queue = new();
    private static readonly object writing = new();
    private static string folder = "";
    private static IntPtr application, window, view, target;

    public static int Run(string workFolder)
    {
        folder = workFolder;
        Directory.CreateDirectory(Path.Combine(folder, "commands"));
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        NativeLibrary.Load("/System/Library/Frameworks/WebKit.framework/WebKit");
        var pool = Objc.New("NSAutoreleasePool");

        application = Objc.Send(Objc.Class("NSApplication"), "sharedApplication");
        Objc.SendInteger(application, "setActivationPolicy:", 0); // a regular app with a menu bar and a Dock icon
        target = Objc.New(DefineTarget());
        Objc.Send(application, "setDelegate:", target);
        BuildMenu();
        BuildWindow();
        Objc.SendBool(application, "activateIgnoringOtherApps:", true);

        new Thread(ReadCommands) { IsBackground = true }.Start();
        Emit("started", new JsonObject { ["pid"] = Environment.ProcessId, ["executable"] = Environment.ProcessPath });
        Objc.Send(application, "run");
        Objc.Send(pool, "drain");
        return 0;
    }

    private static void BuildWindow()
    {
        const nuint titled = 1, closable = 2, miniaturizable = 4, resizable = 8, fullSizeContent = 1 << 15;
        var frame = new Rect(0, 0, 980, 760);
        window = Objc.SendWindowInit(Objc.Send(Objc.Class("NSWindow"), "alloc"), frame,
            titled | closable | miniaturizable | resizable | fullSizeContent, 2, false);
        Objc.SendBool(window, "setReleasedWhenClosed:", false);
        Objc.Send(window, "setTitle:", Objc.String("Extension Hub probe"));
        // The page runs under a transparent title bar; the three buttons stay.
        Objc.SendBool(window, "setTitlebarAppearsTransparent:", true);
        Objc.SendInteger(window, "setTitleVisibility:", 1);

        var configuration = Objc.New("WKWebViewConfiguration");
        var controller = Objc.Send(configuration, "userContentController");
        Objc.Send(controller, "addScriptMessageHandler:name:", target, Objc.String("hub"));
        var script = Objc.SendScriptInit(Objc.Send(Objc.Class("WKUserScript"), "alloc"), Objc.String(Bridge), 0, true);
        Objc.Send(controller, "addUserScript:", script);
        Objc.Send(configuration, "setURLSchemeHandler:forURLScheme:", target, Objc.String(Scheme));
        view = Objc.SendViewInit(Objc.Send(Objc.Class("WKWebView"), "alloc"), frame, configuration);
        Objc.Send(window, "setContentView:", view);
        Objc.Send(window, "center");
        Objc.Send(window, "makeKeyAndOrderFront:", 0);
        Objc.Send(window, "makeFirstResponder:", view);
        Navigate("probe/index.html");
    }

    private static void Navigate(string path)
    {
        var url = Objc.Send(Objc.Class("NSURL"), "URLWithString:", Objc.String($"{Scheme}://app/{path}"));
        Objc.Send(view, "loadRequest:", Objc.Send(Objc.Class("NSURLRequest"), "requestWithURL:", url));
    }

    // Cmd+C and the rest work only while a menu item owns the shortcut.
    private static void BuildMenu()
    {
        var bar = Objc.New("NSMenu");
        AddMenu(bar, "Extension Hub probe", ("Quit", "terminate:", "q"));
        AddMenu(bar, "Edit", ("Undo", "undo:", "z"), ("Redo", "redo:", "Z"), ("Cut", "cut:", "x"), ("Copy", "copy:", "c"),
            ("Paste", "paste:", "v"), ("Select All", "selectAll:", "a"));
        AddMenu(bar, "Window", ("Minimize", "performMiniaturize:", "m"), ("Close", "performClose:", "w"));
        Objc.Send(application, "setMainMenu:", bar);
    }

    private static void AddMenu(IntPtr bar, string title, params (string Title, string Action, string Key)[] items)
    {
        var menu = Objc.Send(Objc.Send(Objc.Class("NSMenu"), "alloc"), "initWithTitle:", Objc.String(title));
        foreach (var item in items)
            Objc.Send(menu, "addItemWithTitle:action:keyEquivalent:", Objc.String(item.Title), Objc.Selector(item.Action), Objc.String(item.Key));
        var holder = Objc.New("NSMenuItem");
        Objc.Send(holder, "setSubmenu:", menu);
        Objc.Send(bar, "addItem:", holder);
    }

    // ---- one Objective-C class answers as app delegate, message handler and scheme handler ----

    private static string DefineTarget()
    {
        const string name = "HubMacProbeTarget";
        var type = Objc.objc_allocateClassPair(Objc.Class("NSObject"), name, 0);
        foreach (var protocol in new[] { "NSApplicationDelegate", "WKScriptMessageHandler", "WKURLSchemeHandler" })
        {
            var found = Objc.objc_getProtocol(protocol);
            if (found != 0) Objc.class_addProtocol(type, found);
        }
        Add("applicationShouldTerminateAfterLastWindowClosed:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&CloseMeansQuit, "B@:@");
        Add("applicationWillTerminate:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&WillTerminate, "v@:@");
        Add("userContentController:didReceiveScriptMessage:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&Received, "v@:@@");
        Add("webView:startURLSchemeTask:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&Serve, "v@:@@");
        Add("webView:stopURLSchemeTask:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&Ignore, "v@:@@");
        Add("drain:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&Drain, "v@:@");
        Objc.objc_registerClassPair(type);
        return name;

        void Add(string selector, IntPtr method, string types)
        {
            if (Objc.class_addMethod(type, Objc.Selector(selector), method, types) == 0) throw new InvalidOperationException("class_addMethod " + selector);
        }
    }

    [UnmanagedCallersOnly] private static byte CloseMeansQuit(IntPtr self, IntPtr selector, IntPtr sender) => 1;
    [UnmanagedCallersOnly] private static void WillTerminate(IntPtr self, IntPtr selector, IntPtr notification) => Emit("terminating", new JsonObject());
    [UnmanagedCallersOnly] private static void Ignore(IntPtr self, IntPtr selector, IntPtr webView, IntPtr task) { }

    [UnmanagedCallersOnly]
    private static void Drain(IntPtr self, IntPtr selector, IntPtr argument)
    {
        // An exception must not leave managed code through an Objective-C frame.
        while (queue.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception error) { Emit("error", new JsonObject { ["text"] = error.ToString() }); }
        }
    }

    [UnmanagedCallersOnly]
    private static void Received(IntPtr self, IntPtr selector, IntPtr controller, IntPtr message)
    {
        try
        {
            var request = JsonNode.Parse(Objc.Text(Objc.Send(message, "body")))!.AsObject();
            Emit("page", request.DeepClone().AsObject());
            var result = (string?)request["action"] switch
            {
                // Everything that can break a script literal on the way to the page.
                "hello" => new JsonObject { ["text"] = Sample },
                _ => new JsonObject { ["success"] = false, ["errorCode"] = "PROBE" }
            };
            Answer(new JsonObject { ["id"] = request["id"]?.DeepClone(), ["result"] = result });
        }
        catch (Exception error) { Emit("error", new JsonObject { ["text"] = error.ToString() }); }
    }

    private const string Sample = "Кириллица \u2028 </script> \"'\\ \U0001F4E6";

    private static void Answer(JsonObject message) =>
        // JsonNode escapes everything outside ASCII, so the text is a safe script literal.
        Objc.Send(view, "evaluateJavaScript:completionHandler:", Objc.String($"__fromHost({message.ToJsonString()})"), 0);

    [UnmanagedCallersOnly]
    private static void Serve(IntPtr self, IntPtr selector, IntPtr webView, IntPtr task)
    {
        try
        {
            var url = Objc.Send(Objc.Send(task, "request"), "URL");
            var path = new Uri(Objc.Text(Objc.Send(url, "absoluteString"))).AbsolutePath.TrimStart('/');
            using var stream = typeof(MacWindow).Assembly.GetManifestResourceStream(path);
            using var body = new MemoryStream();
            stream?.CopyTo(body);
            var type = Path.GetExtension(path) switch { ".html" => "text/html", ".css" => "text/css", _ => "text/javascript" };
            var headers = Objc.New("NSMutableDictionary");
            Objc.Send(headers, "setObject:forKey:", Objc.String(type + "; charset=utf-8"), Objc.String("Content-Type"));
            Objc.Send(headers, "setObject:forKey:", Objc.String(Policy), Objc.String("Content-Security-Policy"));
            var response = Objc.SendResponseInit(Objc.Send(Objc.Class("NSHTTPURLResponse"), "alloc"), url, stream is null ? 404 : 200, Objc.String("HTTP/1.1"), headers);
            Objc.Send(task, "didReceiveResponse:", response);
            fixed (byte* bytes = body.ToArray().AsSpan())
                Objc.Send(task, "didReceiveData:", Objc.SendData(Objc.Class("NSData"), "dataWithBytes:length:", (IntPtr)bytes, (nuint)body.Length));
            Objc.Send(task, "didFinish");
        }
        catch (Exception error) { Emit("error", new JsonObject { ["text"] = error.ToString() }); }
    }

    // ---- commands of run.mjs ----

    private static void ReadCommands()
    {
        while (true)
        {
            foreach (var file in Directory.GetFiles(Path.Combine(folder, "commands"), "*.json"))
            {
                var command = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
                File.Delete(file);
                queue.Enqueue(() => Execute(command));
                Objc.SendPerform(target, "performSelectorOnMainThread:withObject:waitUntilDone:", Objc.Selector("drain:"), 0, false);
            }
            Thread.Sleep(100);
        }
    }

    private static void Execute(JsonObject command)
    {
        switch ((string?)command["command"])
        {
            case "appearance":
                var appearance = Objc.Send(Objc.Class("NSAppearance"), "appearanceNamed:", Objc.String((string)command["name"]!));
                Objc.Send(application, "setAppearance:", appearance);
                break;
            case "chooseFolder":
                var panel = Objc.Send(Objc.Class("NSOpenPanel"), "openPanel");
                Objc.SendBool(panel, "setCanChooseDirectories:", true);
                Objc.SendBool(panel, "setCanChooseFiles:", false);
                Objc.SendBool(panel, "setCanCreateDirectories:", true);
                Objc.Send(panel, "setDirectoryURL:", Objc.Send(Objc.Class("NSURL"), "fileURLWithPath:", Objc.String((string)command["path"]!)));
                Emit("panel", new JsonObject());
                var chosen = Objc.Send(panel, "runModal") == 1;
                Emit("folder", new JsonObject { ["path"] = chosen ? Objc.Text(Objc.Send(Objc.Send(panel, "URL"), "path")) : null });
                break;
            case "navigate":
                Navigate((string)command["path"]!);
                break;
            case "snapshot":
                snapshotFile = (string)command["path"]!;
                Objc.Send(view, "takeSnapshotWithConfiguration:completionHandler:", 0, SnapshotBlock());
                break;
        }
    }

    // ---- the page drawn by WebKit itself: screenshots on the macOS 27 runner leave WKWebView out ----

    private static string snapshotFile = "";

    [StructLayout(LayoutKind.Sequential)]
    private struct Block { public IntPtr Type; public int Flags, Reserved; public IntPtr Invoke, Descriptor; }

    /// <summary>An Objective-C block that captures nothing, laid out by hand; it lives as long as the process.</summary>
    private static IntPtr SnapshotBlock()
    {
        var descriptor = (nuint*)NativeMemory.Alloc(2, (nuint)sizeof(nuint));
        descriptor[0] = 0;
        descriptor[1] = (nuint)sizeof(Block);
        var block = (Block*)NativeMemory.Alloc((nuint)sizeof(Block));
        *block = new Block
        {
            Type = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock"),
            Flags = 1 << 28, // BLOCK_IS_GLOBAL
            Invoke = (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&SnapshotTaken,
            Descriptor = (IntPtr)descriptor
        };
        return (IntPtr)block;
    }

    [UnmanagedCallersOnly]
    private static void SnapshotTaken(IntPtr block, IntPtr image, IntPtr error)
    {
        try
        {
            if (image == 0) throw new InvalidOperationException("WKWebView made no snapshot.");
            var bitmap = Objc.Send(Objc.Class("NSBitmapImageRep"), "imageRepWithData:", Objc.Send(image, "TIFFRepresentation"));
            var png = Objc.Send(bitmap, "representationUsingType:properties:", 4, Objc.New("NSDictionary"));
            Objc.SendWrite(png, snapshotFile);
            Emit("snapshot", new JsonObject());
        }
        catch (Exception problem) { Emit("error", new JsonObject { ["text"] = problem.ToString() }); }
    }

    private static void Emit(string name, JsonObject data)
    {
        lock (writing) File.AppendAllText(Path.Combine(folder, "events.jsonl"), new JsonObject { ["event"] = name, ["data"] = data }.ToJsonString() + "\n");
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Rect(double X, double Y, double Width, double Height);

/// <summary>objc_msgSend with the exact signatures used above; a wrong one crashes the process.</summary>
internal static class Objc
{
    private const string Library = "/usr/lib/libobjc.A.dylib";

    [DllImport(Library)] private static extern IntPtr objc_getClass(string name);
    [DllImport(Library)] private static extern IntPtr sel_registerName(string name);
    [DllImport(Library)] public static extern IntPtr objc_getProtocol(string name);
    [DllImport(Library)] public static extern IntPtr objc_allocateClassPair(IntPtr super, string name, nuint extraBytes);
    [DllImport(Library)] public static extern void objc_registerClassPair(IntPtr type);
    [DllImport(Library)] public static extern byte class_addMethod(IntPtr type, IntPtr selector, IntPtr method, string types);
    [DllImport(Library)] public static extern byte class_addProtocol(IntPtr type, IntPtr protocol);

    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr Call(IntPtr self, IntPtr selector);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr Call(IntPtr self, IntPtr selector, IntPtr a);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr Call(IntPtr self, IntPtr selector, IntPtr a, IntPtr b);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr Call(IntPtr self, IntPtr selector, IntPtr a, IntPtr b, IntPtr c);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr CallBool(IntPtr self, IntPtr selector, byte a);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern byte CallWrite(IntPtr self, IntPtr selector, IntPtr a, byte b);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr CallPerform(IntPtr self, IntPtr selector, IntPtr a, IntPtr b, byte c);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr CallWindow(IntPtr self, IntPtr selector, Rect frame, nuint style, nuint backing, byte defer);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr CallView(IntPtr self, IntPtr selector, Rect frame, IntPtr configuration);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr CallScript(IntPtr self, IntPtr selector, IntPtr source, nint time, byte mainFrameOnly);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr CallResponse(IntPtr self, IntPtr selector, IntPtr url, nint status, IntPtr version, IntPtr headers);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr CallData(IntPtr self, IntPtr selector, IntPtr bytes, nuint length);

    public static IntPtr Class(string name)
    {
        var found = objc_getClass(name);
        return found != 0 ? found : throw new InvalidOperationException("No Objective-C class " + name);
    }

    public static IntPtr Selector(string name) => sel_registerName(name);
    public static IntPtr New(string type) => Send(Send(Class(type), "alloc"), "init");
    public static IntPtr Send(IntPtr self, string selector) => Call(self, Selector(selector));
    public static IntPtr Send(IntPtr self, string selector, IntPtr a) => Call(self, Selector(selector), a);
    public static IntPtr Send(IntPtr self, string selector, IntPtr a, IntPtr b) => Call(self, Selector(selector), a, b);
    public static IntPtr Send(IntPtr self, string selector, IntPtr a, IntPtr b, IntPtr c) => Call(self, Selector(selector), a, b, c);
    public static void SendInteger(IntPtr self, string selector, nint value) => Call(self, Selector(selector), value);
    public static void SendBool(IntPtr self, string selector, bool value) => CallBool(self, Selector(selector), value ? (byte)1 : (byte)0);
    public static void SendPerform(IntPtr self, string selector, IntPtr a, IntPtr b, bool wait) => CallPerform(self, Selector(selector), a, b, wait ? (byte)1 : (byte)0);
    public static void SendWrite(IntPtr data, string path) => CallWrite(data, Selector("writeToFile:atomically:"), String(path), 1);
    public static IntPtr SendData(IntPtr self, string selector, IntPtr bytes, nuint length) => CallData(self, Selector(selector), bytes, length);
    public static IntPtr SendWindowInit(IntPtr self, Rect frame, nuint style, nuint backing, bool defer) =>
        CallWindow(self, Selector("initWithContentRect:styleMask:backing:defer:"), frame, style, backing, defer ? (byte)1 : (byte)0);
    public static IntPtr SendViewInit(IntPtr self, Rect frame, IntPtr configuration) =>
        CallView(self, Selector("initWithFrame:configuration:"), frame, configuration);
    public static IntPtr SendScriptInit(IntPtr self, IntPtr source, nint time, bool mainFrameOnly) =>
        CallScript(self, Selector("initWithSource:injectionTime:forMainFrameOnly:"), source, time, mainFrameOnly ? (byte)1 : (byte)0);
    public static IntPtr SendResponseInit(IntPtr self, IntPtr url, nint status, IntPtr version, IntPtr headers) =>
        CallResponse(self, Selector("initWithURL:statusCode:HTTPVersion:headerFields:"), url, status, version, headers);

    public static IntPtr String(string text)
    {
        var bytes = Marshal.StringToCoTaskMemUTF8(text);
        try { return Send(Class("NSString"), "stringWithUTF8String:", bytes); }
        finally { Marshal.FreeCoTaskMem(bytes); }
    }

    public static string Text(IntPtr text) => Marshal.PtrToStringUTF8(Send(text, "UTF8String")) ?? "";
}
