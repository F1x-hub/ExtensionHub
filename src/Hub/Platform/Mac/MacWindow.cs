using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

// The hub's windows on a Mac: WKWebView made from C# alone, through the
// Objective-C runtime. AppKit is called on the main thread only, and no
// exception may leave a method the system calls. Settings are a second window
// with the same page; the menu bar is in MacMenu.cs.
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

    private sealed class HubPage
    {
        public IntPtr Window, View;
    }

    private static readonly ConcurrentQueue<Action> Queue = new();
    private static Program.WindowActions actions = null!;
    private static IntPtr application, target;
    private static HubPage main = null!;
    private static HubPage? settings;
    private static bool settingsSized;

    public static int Run(bool installBusy)
    {
        actions = new Program.WindowActions(installBusy, () => OnMainThread(Quit), text =>
        {
            OnMainThread(() => Copy(text));
            return true;
        });
        StartApplication();
        target = Objc.New(DefineTarget());
        Objc.Send(application, "setDelegate:", target);
        ApplyTheme();
        BuildMenu();
        BuildMainWindow();
        Objc.SendBool(application, "activateIgnoringOtherApps:", true);

        SingleInstance.Listen(command => OnMainThread(command == "quit" ? Quit : () => Show(main)), CancellationToken.None);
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
        // The hub's window is gone by now and another program is in front.
        Objc.SendInteger(Objc.Send(alert, "window"), "setLevel:", 8); // NSModalPanelWindowLevel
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

    private static void Show(HubPage page)
    {
        Objc.SendBool(application, "activateIgnoringOtherApps:", true);
        Objc.Send(page.Window, "makeKeyAndOrderFront:", 0);
        Objc.Send(page.Window, "makeFirstResponder:", page.View);
    }

    private static void Quit() => Objc.Send(application, "terminate:", 0);

    // ---- the two windows ----

    private const nuint Titled = 1, Closable = 2, Miniaturizable = 4, Resizable = 8, FullScreen = 1 << 14, FullSizeContent = 1 << 15;
    private const nint UnifiedToolbar = 3, CompactToolbar = 4;

    private sealed record Place(string Frame);

    private static void BuildMainWindow()
    {
        main = BuildWindow("main", null, new Rect(0, 0, 680, 560), Titled | Closable | Miniaturizable | Resizable | FullSizeContent, UnifiedToolbar);
        Objc.SendPair(main.Window, "setMinSize:", new Pair(440, 420));
        Objc.Send(main.Window, "setDelegate:", target);
        Objc.Send(main.Window, "center");
        // The system moves it onto a screen when its own is gone.
        if (Program.ReadJson<Place>(Program.WindowPlacePath) is { Frame: { } frame }) Objc.Send(main.Window, "setFrameFromString:", Objc.String(frame));
        // Shown by Loaded, so that it never appears empty.
    }

    private static void OpenSettings(string? tab)
    {
        if (settings is null) settings = BuildWindow("settings", tab, new Rect(0, 0, 580, 420), Titled | Closable | FullSizeContent, CompactToolbar);
        else if (settingsSized)
        {
            if (tab is not null) Tell(settings, new { @event = "tab", tab });
            Show(settings);
        }
    }

    // As high as its page says, with the upper edge where it was. The first
    // time the window is also shown: before that nobody knows its height.
    private static void SizeSettings(double height)
    {
        if (settings is null) return;
        var old = FrameOf(settings.Window);
        height = Math.Clamp(height, 300, 620);
        Objc.SendFrame(settings.Window, new Rect(old.X, old.Y + old.Height - height, old.Width, height));
        if (settingsSized) return;
        settingsSized = true;
        Objc.Send(settings.Window, "center");
        Show(settings);
    }

    // "x y width height" and the same of the screen. Asking for the struct
    // itself needs another call on Intel than on Apple silicon.
    private static Rect FrameOf(IntPtr window)
    {
        var numbers = Objc.Text(Objc.Send(window, "stringWithSavedFrame")).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Take(4).Select(number => double.Parse(number, CultureInfo.InvariantCulture)).ToArray();
        return new Rect(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    // The page reaches under the title bar, which is transparent. An empty
    // toolbar gives the three buttons the height and the place they have in
    // other programs.
    private static HubPage BuildWindow(string page, string? tab, Rect frame, nuint style, nint toolbarStyle)
    {
        var window = Objc.SendWindowInit(Objc.Send(Objc.Class("NSWindow"), "alloc"), frame, style, 2, false);
        Objc.SendBool(window, "setReleasedWhenClosed:", false);
        Objc.Send(window, "setTitle:", Objc.String("Extension Hub" + Channel.DisplaySuffix));
        Objc.SendInteger(window, "setTitleVisibility:", 1);
        Objc.SendBool(window, "setTitlebarAppearsTransparent:", true);
        Objc.Send(window, "setToolbar:", Objc.Send(Objc.Send(Objc.Class("NSToolbar"), "alloc"), "initWithIdentifier:", Objc.String(page)));
        Objc.SendInteger(window, "setToolbarStyle:", toolbarStyle);
        Objc.SendInteger(window, "setTitlebarSeparatorStyle:", 1);

        var configuration = Objc.New("WKWebViewConfiguration");
        // Nothing of the page is kept on the disk.
        Objc.Send(configuration, "setWebsiteDataStore:", Objc.Send(Objc.Class("WKWebsiteDataStore"), "nonPersistentDataStore"));
        var controller = Objc.Send(configuration, "userContentController");
        Objc.Send(controller, "addScriptMessageHandler:name:", target, Objc.String("hub"));
        foreach (var script in new[] { Bridge, actions.StartScript(page, tab) })
            Objc.Send(controller, "addUserScript:", Objc.SendScriptInit(Objc.Send(Objc.Class("WKUserScript"), "alloc"), Objc.String(script), 0, true));
        Objc.Send(configuration, "setURLSchemeHandler:forURLScheme:", target, Objc.String(Scheme));
        var view = Objc.SendViewInit(Objc.Send(Objc.Class("WKWebView"), "alloc"), frame, configuration);
        Objc.Send(view, "setNavigationDelegate:", target);
        Objc.Send(window, "setContentView:", view);
        var url = Objc.Send(Objc.Class("NSURL"), "URLWithString:", Objc.String($"{Scheme}://app/index.html"));
        Objc.Send(view, "loadRequest:", Objc.Send(Objc.Class("NSURLRequest"), "requestWithURL:", url));
        return new HubPage { Window = window, View = view };
    }

    // The title bar, the menus and the lists of choices follow the setting too.
    private static void ApplyTheme()
    {
        var name = Program.ReadSettings().Theme switch { "light" => "NSAppearanceNameAqua", "dark" => "NSAppearanceNameDarkAqua", _ => null };
        Objc.Send(application, "setAppearance:", name is null ? 0 : Objc.Send(Objc.Class("NSAppearance"), "appearanceNamed:", Objc.String(name)));
    }

    private static void Copy(string text)
    {
        var board = Objc.Send(Objc.Class("NSPasteboard"), "generalPasteboard");
        Objc.Send(board, "clearContents");
        Objc.Send(board, "setString:forType:", Objc.String(text), Objc.String("public.utf8-plain-text"));
    }

    // Moves the window while the button that was pressed on its head is down.
    private static void Drag(HubPage page)
    {
        if (Objc.Send(Objc.Class("NSEvent"), "pressedMouseButtons") == 0) return;
        var now = Objc.Send(application, "currentEvent");
        if (now != 0) Objc.Send(page.Window, "performWindowDragWithEvent:", now);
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
        Add("webView:didFinishNavigation:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&Loaded, "v@:@@");
        Add("windowWillClose:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&MainWindowCloses, "v@:@");
        Add("applicationWillTerminate:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&Ending, "v@:@");
        Add("command:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&Command, "v@:@");
        Add("validateMenuItem:", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&MayCommand, "B@:@");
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

    [UnmanagedCallersOnly]
    private static void Loaded(IntPtr self, IntPtr selector, IntPtr webView, IntPtr navigation)
    {
        try { if (webView == main.View) Show(main); }
        catch (Exception error) { Failed("loaded", error); }
    }

    // The settings window alone is not the program.
    [UnmanagedCallersOnly]
    private static void MainWindowCloses(IntPtr self, IntPtr selector, IntPtr notification)
    {
        try { OnMainThread(Quit); }
        catch (Exception error) { Failed("close", error); }
    }

    [UnmanagedCallersOnly]
    private static void Ending(IntPtr self, IntPtr selector, IntPtr notification)
    {
        try
        {
            if (((nuint)Objc.Send(main.Window, "styleMask") & FullScreen) == 0)
                Program.WriteJsonAtomic(Program.WindowPlacePath, new Place(Objc.Text(Objc.Send(main.Window, "stringWithSavedFrame"))));
        }
        catch (Exception error) { Failed("ending", error); }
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
            var page = settings is not null && Objc.Send(message, "webView") == settings.View ? settings : main;
            using var document = JsonDocument.Parse(Objc.Text(Objc.Send(message, "body")));
            var id = document.RootElement.GetProperty("id").GetString();
            var action = document.RootElement.GetProperty("action").GetString();
            var args = document.RootElement.TryGetProperty("args", out var value) ? value.Clone() : default;
            switch (action)
            {
                // The dialog runs its own event loop, so it waits until this call is over.
                case "chooseFolder":
                    OnMainThread(() => Answer(page, id, ChooseFolder(args)));
                    return;
                case "saveSettings":
                    Answer(page, id, actions.Run(action, args));
                    SettingsChanged(page);
                    return;
                case "openSettings":
                    OpenSettings(Program.WindowActions.ReadString(args, "tab"));
                    break;
                case "closeSettings":
                    Objc.Send(page.Window, "orderOut:", 0);
                    break;
                case "resizeSettings":
                    SizeSettings(args.GetProperty("height").GetDouble());
                    break;
                case "updatable":
                    updatable = args.GetProperty("count").GetInt32();
                    break;
                case "dragWindow":
                    Drag(page);
                    break;
                case "zoomWindow":
                    Objc.Send(page.Window, "performZoom:", 0);
                    break;
#if HUB_TEST_CHANNEL
                case "testAnswer":
                    KeepAnswer(args);
                    return;
#endif
                default:
                    // Everything else runs in the background, so the network never freezes the window.
                    _ = Task.Run(() =>
                    {
                        var result = actions.Run(action, args);
                        OnMainThread(() =>
                        {
                            Answer(page, id, result);
                            if (Program.WindowActions.Changes(action, args)) TellOthers(page, new { @event = "changed" });
                        });
                    });
                    return;
            }
            Answer(page, id, new { success = true });
        }
        catch (Exception error) { Failed("received", error); }
    }

    private static void SettingsChanged(HubPage? by)
    {
        TellOthers(by, new { @event = "settings", settings = Program.ReadSettings() });
        ApplyTheme();
        BuildMenu();
    }

    private static void Answer(HubPage page, string? id, object result) => Tell(page, new { id, result });

    private static void TellOthers(HubPage? except, object message)
    {
        foreach (var page in new[] { main, settings }) if (page is not null && page != except) Tell(page, message);
    }

    // The serializer escapes everything outside ASCII, so the text is a safe script literal.
    private static void Tell(HubPage page, object message) =>
        Objc.Send(page.View, "evaluateJavaScript:completionHandler:", Objc.String($"__fromHost({JsonSerializer.Serialize(message, Program.JsonOptions)})"), 0);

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
