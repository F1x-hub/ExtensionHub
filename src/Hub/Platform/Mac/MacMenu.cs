using System.Runtime.InteropServices;
using System.Text.Json;

// The menu bar. Cmd+C and the rest work only while a menu item owns the
// shortcut, so the whole Edit menu is here. The bar is built again when the
// language or the list of hidden components changes.
internal static unsafe partial class MacWindow
{
    private const nuint ShiftKey = 1 << 17, OptionKey = 1 << 19, CommandKey = 1 << 20;
    private static int updatable;

    private static void BuildMenu()
    {
        var texts = new Texts();
        var hidden = Program.ReadSettings().Hidden;
        var bar = Objc.New("NSMenu");

        var app = AddMenu(bar, "Extension Hub");
        Add(app, texts["mac.about"], "about");
        AddLine(app);
        Add(app, texts["action.check"], "check", "r");
        Add(app, texts["action.settings"], "settings", ",");
        AddLine(app);
        AddSystem(app, texts["mac.hideApp"], "hide:", "h");
        AddSystem(app, texts["mac.hideOthers"], "hideOtherApplications:", "h", CommandKey | OptionKey);
        AddSystem(app, texts["mac.showAll"], "unhideAllApplications:");
        AddLine(app);
        AddSystem(app, texts["mac.quit"], "terminate:", "q");

        var file = AddMenu(bar, texts["mac.file"]);
        Add(file, texts["action.updateAll"], "updateAll");
        AddLine(file);
        AddSystem(file, texts["mac.closeWindow"], "performClose:", "w");

        var edit = AddMenu(bar, texts["mac.edit"]);
        AddSystem(edit, texts["mac.undo"], "undo:", "z");
        AddSystem(edit, texts["mac.redo"], "redo:", "z", CommandKey | ShiftKey);
        AddLine(edit);
        AddSystem(edit, texts["mac.cut"], "cut:", "x");
        AddSystem(edit, texts["mac.copy"], "copy:", "c");
        AddSystem(edit, texts["mac.paste"], "paste:", "v");
        AddSystem(edit, texts["mac.pastePlain"], "pasteAsPlainText:", "v", CommandKey | OptionKey | ShiftKey);
        AddSystem(edit, texts["mac.delete"], "delete:");
        AddSystem(edit, texts["mac.selectAll"], "selectAll:", "a");

        var view = AddMenu(bar, texts["mac.view"]);
        foreach (var product in Products.All.OrderBy(product => product.Legacy ? 0 : 1))
            Check(Add(view, texts.Get("set.components.show", ("name", texts.NameIn(product.Id))), "show:" + product.Id), !hidden.Contains(product.Id));
#if HUB_TEST_CHANNEL
        if (TestKit.Exists) Check(Add(AddMenu(bar, "Проверка"), "Показать второй выпуск", "kit"), TestKit.Selected == "2");
#endif
        var window = AddMenu(bar, texts["mac.window"]);
        AddSystem(window, texts["mac.minimize"], "performMiniaturize:", "m");
        AddSystem(window, texts["mac.zoom"], "performZoom:");
        AddLine(window);
        AddSystem(window, texts["mac.front"], "arrangeInFront:");
        var help = AddMenu(bar, texts["mac.help"]);
        Add(help, texts["about.releases"], "releases");

        Objc.Send(application, "setMainMenu:", bar);
        Objc.Send(application, "setWindowsMenu:", window);
        Objc.Send(application, "setHelpMenu:", help);
    }

    private static IntPtr AddMenu(IntPtr bar, string title)
    {
        var menu = Objc.Send(Objc.Send(Objc.Class("NSMenu"), "alloc"), "initWithTitle:", Objc.String(title));
        var holder = Objc.New("NSMenuItem");
        Objc.Send(holder, "setTitle:", Objc.String(title));
        Objc.Send(holder, "setSubmenu:", menu);
        Objc.Send(bar, "addItem:", holder);
        return menu;
    }

    // What macOS does itself, in whatever has the keyboard.
    private static IntPtr AddSystem(IntPtr menu, string title, string action, string key = "", nuint modifiers = CommandKey)
    {
        var item = Objc.Send(menu, "addItemWithTitle:action:keyEquivalent:", Objc.String(title), Objc.Selector(action), Objc.String(key));
        Objc.SendInteger(item, "setKeyEquivalentModifierMask:", (nint)modifiers);
        return item;
    }

    // What the hub does.
    private static IntPtr Add(IntPtr menu, string title, string command, string key = "")
    {
        var item = AddSystem(menu, title, "command:", key);
        Objc.Send(item, "setTarget:", target);
        Objc.Send(item, "setRepresentedObject:", Objc.String(command));
        return item;
    }

    private static void AddLine(IntPtr menu) => Objc.Send(menu, "addItem:", Objc.Send(Objc.Class("NSMenuItem"), "separatorItem"));
    private static void Check(IntPtr item, bool on) => Objc.SendInteger(item, "setState:", on ? 1 : 0);

    [UnmanagedCallersOnly]
    private static byte MayCommand(IntPtr self, IntPtr selector, IntPtr item)
    {
        try { return Objc.Text(Objc.Send(item, "representedObject")) != "updateAll" || updatable > 1 ? (byte)1 : (byte)0; }
        catch (Exception error) { Failed("menu", error); return 1; }
    }

    [UnmanagedCallersOnly]
    private static void Command(IntPtr self, IntPtr selector, IntPtr item)
    {
        try
        {
            switch (Objc.Text(Objc.Send(item, "representedObject")))
            {
                case "about": OpenSettings("about"); break;
                case "settings": OpenSettings(null); break;
                case "check": Tell(main, new { @event = "check" }); break;
                case "updateAll": Tell(main, new { @event = "updateAll" }); break;
                case "releases": _ = Task.Run(() => actions.Run("openReleases", default)); break;
#if HUB_TEST_CHANNEL
                case "kit":
                    TestKit.Select(TestKit.Selected == "2" ? "1" : "2");
                    OnMainThread(BuildMenu);
                    Tell(main, new { @event = "check" });
                    break;
#endif
                case ['s', 'h', 'o', 'w', ':', .. var id]:
                    var hidden = Program.ReadSettings().Hidden;
                    if (!hidden.Remove(id)) hidden.Add(id);
                    actions.Run("saveSettings", JsonSerializer.SerializeToElement(new { hidden }));
                    // The menu that is open now is replaced after it has closed.
                    OnMainThread(() => SettingsChanged(null));
                    break;
            }
        }
        catch (Exception error) { Failed("command", error); }
    }
}
