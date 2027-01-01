using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;

// The hub's window on a Mac: WKWebView made from C# alone, through the
// Objective-C runtime. AppKit is called on the main thread only, and no
// exception may leave a method the system calls.
internal static unsafe partial class MacWindow
{
    private const string Scheme = "hub-app";
    private const string Policy = "default-src 'none'; style-src 'self'; script-src 'self'; img-src 'self' data:; connect-src 'none'; base-uri 'none'; form-action 'none'";

    // The page talks to window.chrome.webview, as in WebView2.
    private const string Bridge = """
        (() => {
          const listeners = [];
          const webview = {
            postMessage: value => window.webkit.messageHandlers.hub.postMessage(JSON.stringify(value)),
            addEventListener: (type, listener) => { if (type === 'message') listeners.push(listener); }
          };
          window.chrome = { webview };
          Object.defineProperty(window, '__fromHost', { value: data => listeners.forEach(listener => listener({ data })) });
        })();
        """;

    private static readonly ConcurrentQueue<Action> Queue = new();
    private static Program.WindowActions actions = null!;
    private static IntPtr application, window, view, target;

    public static int Run(bool installBusy)
    {
        actions = new Program.WindowActions(installBusy, () => OnMainThread(Quit));
        StartApplication();
        target = Objc.New(DefineTarget());
        Objc.Send(application, "setDelegate:", target);
        BuildMenu();
        BuildWindow();
        Objc.SendBool(application, "activateIgnoringOtherApps:", true);

        SingleInstance.Listen(command => OnMainThread(command == "quit" ? Quit : Show), CancellationToken.None);
#if HUB_TEST_CHANNEL
        StartDriver();
#endif
        Objc.Send(application, "run");
        return 0;
    }

    public static void ShowMessage(string text, bool warning)
    {
        StartApplication();
        Objc.SendBool(application, "activateIgnoringOtherApps:", true);
        var alert = Objc.New("NSAlert");
        Objc.SendInteger(alert, "setAlertStyle:", warning ? 0 : 1);
        Objc.Send(alert, "setMessageText:", Objc.String("Extension Hub"));
        Objc.Send(alert, "setInformativeText:", Objc.String(text));
        Objc.Send(alert, "runModal");
    }

    private static void StartApplication()
    {
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        NativeLibrary.Load("/System/Library/Frameworks/WebKit.framework/WebKit");
        _ = Objc.New("NSAutoreleasePool");
        application = Objc.Send(Objc.Class("NSApplication"), "sharedApplication");
        Objc.SendInteger(application, "setActivationPolicy:", 0); // a regular app with a menu bar and a Dock icon
    }

    private static void Show()
    {
        Objc.SendBool(application, "activateIgnoringOtherApps:", true);
        Objc.Send(window, "makeKeyAndOrderFront:", 0);
    }

    private static void Quit() => Objc.Send(application, "terminate:", 0);

    private static void BuildWindow()
    {
        const nuint titled = 1, closable = 2, miniaturizable = 4, resizable = 8;
        var frame = new Rect(0, 0, 820, 720);
        window = Objc.SendWindowInit(Objc.Send(Objc.Class("NSWindow"), "alloc"), frame, titled | closable | miniaturizable | resizable, 2, false);
        Objc.SendBool(window, "setReleasedWhenClosed:", false);
        Objc.Send(window, "setTitle:", Objc.String("Extension Hub" + Channel.DisplaySuffix));

        var configuration = Objc.New("WKWebViewConfiguration");
        var controller = Objc.Send(configuration, "userContentController");
        Objc.Send(controller, "addScriptMessageHandler:name:", target, Objc.String("hub"));
        Objc.Send(controller, "addUserScript:", Objc.SendScriptInit(Objc.Send(Objc.Class("WKUserScript"), "alloc"), Objc.String(Bridge), 0, true));
        Objc.Send(configuration, "setURLSchemeHandler:forURLScheme:", target, Objc.String(Scheme));
        view = Objc.SendViewInit(Objc.Send(Objc.Class("WKWebView"), "alloc"), frame, configuration);
        Objc.Send(view, "setNavigationDelegate:", target);
        Objc.Send(window, "setContentView:", view);
        Objc.Send(window, "center");
        Objc.Send(window, "makeKeyAndOrderFront:", 0);
        Objc.Send(window, "makeFirstResponder:", view);
        var url = Objc.Send(Objc.Class("NSURL"), "URLWithString:", Objc.String($"{Scheme}://app/index.html"));
        Objc.Send(view, "loadRequest:", Objc.Send(Objc.Class("NSURLRequest"), "requestWithURL:", url));
    }

    // Cmd+C and the rest work only while a menu item owns the shortcut.
    private static void BuildMenu()
    {
        var bar = Objc.New("NSMenu");
        AddMenu(bar, "Extension Hub", ("Завершить Extension Hub", "terminate:", "q"));
        AddMenu(bar, "Правка", ("Отменить", "undo:", "z"), ("Повторить", "redo:", "Z"), ("Вырезать", "cut:", "x"), ("Скопировать", "copy:", "c"),
            ("Вставить", "paste:", "v"), ("Выбрать все", "selectAll:", "a"));
        AddMenu(bar, "Окно", ("Свернуть", "performMiniaturize:", "m"), ("Закрыть", "performClose:", "w"));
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

    private static void OnMainThread(Action action)
    {
        Queue.Enqueue(action);
        Objc.SendPerform(target, "performSelectorOnMainThread:withObject:waitUntilDone:", Objc.Selector("drain:"), 0, false);
    }

    // ---- one Objective-C class answers as delegate, message handler and scheme handler ----

    private static string DefineTarget()
    {
        const string name = "ExtensionHubTarget";
        var type = Objc.objc_allocateClassPair(Objc.Class("NSObject"), name, 0);
        foreach (var protocol in new[] { "NSApplicationDelegate", "WKScriptMessageHandler", "WKURLSchemeHandler", "WKNavigationDelegate" })
        {
            var found = Objc.objc_getProtocol(protocol);
            if (found != 0) Objc.class_addProtocol(type, found);
        }
        Add("applicationShouldTerminateAfterLastWindowClosed:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&CloseMeansQuit, "B@:@");
        Add("userContentController:didReceiveScriptMessage:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&Received, "v@:@@");
        Add("webView:startURLSchemeTask:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&Serve, "v@:@@");
        Add("webView:stopURLSchemeTask:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&Ignore, "v@:@@");
        Add("webView:decidePolicyForNavigationAction:decisionHandler:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&Navigating, "v@:@@@?");
        Add("drain:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&Drain, "v@:@");
        Objc.objc_registerClassPair(type);
        return name;

        void Add(string selector, IntPtr method, string types)
        {
            if (Objc.class_addMethod(type, Objc.Selector(selector), method, types) == 0) throw new InvalidOperationException("class_addMethod " + selector);
        }
    }

    [UnmanagedCallersOnly] private static byte CloseMeansQuit(IntPtr self, IntPtr selector, IntPtr sender) => 1;
    [UnmanagedCallersOnly] private static void Ignore(IntPtr self, IntPtr selector, IntPtr webView, IntPtr task) { }

    [UnmanagedCallersOnly]
    private static void Drain(IntPtr self, IntPtr selector, IntPtr argument)
    {
        while (Queue.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception error) { Failed("drain", error); }
        }
    }

    private static void Failed(string where, Exception error) =>
        HubLog.Write("window.failed", ("where", where), ("error", error.GetType().Name), ("text", error.Message));

    // A file dropped on the window or a link must not put another page where
    // the hub's own page may give orders.
    [UnmanagedCallersOnly]
    private static void Navigating(IntPtr self, IntPtr selector, IntPtr webView, IntPtr action, IntPtr decision)
    {
        nint allowed = 0;
        try
        {
            var url = Objc.Text(Objc.Send(Objc.Send(Objc.Send(action, "request"), "URL"), "absoluteString"));
            if (url.StartsWith(Scheme + "://app/", StringComparison.Ordinal)) allowed = 1;
        }
        catch (Exception error) { Failed("navigating", error); }
        // The decision is a block: its function stands after the class pointer and two integers.
        ((delegate* unmanaged<IntPtr, nint, void>)Marshal.ReadIntPtr(decision, 16))(decision, allowed);
    }

    [UnmanagedCallersOnly]
    private static void Received(IntPtr self, IntPtr selector, IntPtr controller, IntPtr message)
    {
        try
        {
            using var document = JsonDocument.Parse(Objc.Text(Objc.Send(message, "body")));
            var id = document.RootElement.GetProperty("id").GetString();
            var action = document.RootElement.GetProperty("action").GetString();
            var args = document.RootElement.TryGetProperty("args", out var value) ? value.Clone() : default;
            switch (action)
            {
                // The dialog runs its own event loop, so it waits until this call is over.
                case "chooseFolder":
                    OnMainThread(() => Answer(id, ChooseFolder(args)));
                    return;
#if HUB_TEST_CHANNEL
                case "testKit":
                    Answer(id, TestKit.Select(Program.WindowActions.ReadString(args, "select")));
                    return;
                case "testAnswer":
                    KeepAnswer(args);
                    return;
#else
                case "testKit":
                    Answer(id, new { success = true });
                    return;
#endif
            }
            // Everything else runs in the background, so the network never freezes the window.
            _ = Task.Run(() =>
            {
                var result = actions.Run(action, args);
                OnMainThread(() => Answer(id, result));
            });
        }
        catch (Exception error) { Failed("received", error); }
    }

    // The serializer escapes everything outside ASCII, so the text is a safe script literal.
    private static void Answer(string? id, object result) =>
        Objc.Send(view, "evaluateJavaScript:completionHandler:", Objc.String($"__fromHost({JsonSerializer.Serialize(new { id, result }, Program.JsonOptions)})"), 0);

    private static object ChooseFolder(JsonElement args)
    {
        var panel = Objc.Send(Objc.Class("NSOpenPanel"), "openPanel");
        Objc.SendBool(panel, "setCanChooseDirectories:", true);
        Objc.SendBool(panel, "setCanChooseFiles:", false);
        Objc.SendBool(panel, "setCanCreateDirectories:", true);
        if (Program.WindowActions.ReadString(args, "title") is { } title) Objc.Send(panel, "setMessage:", Objc.String(title));
        if (Program.WindowActions.ReadString(args, "initial") is { } initial)
            Objc.Send(panel, "setDirectoryURL:", Objc.Send(Objc.Class("NSURL"), "fileURLWithPath:", Objc.String(initial)));
        return Objc.Send(panel, "runModal") == 1
            ? new { success = true, path = Objc.Text(Objc.Send(Objc.Send(panel, "URL"), "path")) }
            : new { success = false, errorCode = "CANCELLED" };
    }

    [UnmanagedCallersOnly]
    private static void Serve(IntPtr self, IntPtr selector, IntPtr webView, IntPtr task)
    {
        try
        {
            var url = Objc.Send(Objc.Send(task, "request"), "URL");
            var path = new Uri(Objc.Text(Objc.Send(url, "absoluteString"))).AbsolutePath.TrimStart('/');
            using var stream = typeof(MacWindow).Assembly.GetManifestResourceStream("hub/" + path);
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
        catch (Exception error) { Failed("serve", error); }
    }
}
