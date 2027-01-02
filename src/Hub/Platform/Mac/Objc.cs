using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Rect(double X, double Y, double Width, double Height);

// A point or a size.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Pair(double X, double Y);

// objc_msgSend with the exact signatures the window uses; a wrong one ends the
// process without an exception.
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

    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr CallPair(IntPtr self, IntPtr selector, Pair a);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern IntPtr CallFrame(IntPtr self, IntPtr selector, Rect frame, byte display);
    [DllImport(Library, EntryPoint = "objc_msgSend")] private static extern byte CallTrash(IntPtr self, IntPtr selector, IntPtr url, IntPtr result, IntPtr error);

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
    public static bool Ask(IntPtr self, string selector) => (Send(self, selector) & 0xff) != 0;
    public static IntPtr SendPair(IntPtr self, string selector, Pair value) => CallPair(self, Selector(selector), value);
    public static void SendFrame(IntPtr window, Rect frame) => CallFrame(window, Selector("setFrame:display:"), frame, 1);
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

    // ---- without a window ----

    private static void LoadFoundation() => NativeLibrary.Load("/System/Library/Frameworks/Foundation.framework/Foundation");

    // The language chosen for the system, whatever languages the app names.
    public static string PreferredLanguage()
    {
        LoadFoundation();
        return Text(Send(Send(Class("NSLocale"), "preferredLanguages"), "firstObject"));
    }

    public static bool MoveToTrash(string path)
    {
        LoadFoundation();
        var url = Send(Class("NSURL"), "fileURLWithPath:", String(path));
        return CallTrash(Send(Class("NSFileManager"), "defaultManager"), Selector("trashItemAtURL:resultingItemURL:error:"), url, 0, 0) != 0;
    }

    public static string Text(IntPtr text) => text == 0 ? "" : Marshal.PtrToStringUTF8(Send(text, "UTF8String")) ?? "";
}
