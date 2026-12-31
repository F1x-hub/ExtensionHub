using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

internal static partial class Program
{
    // The hub UI is bundled HTML served from embedded resources on a private
    // origin. It talks to this window only through WebView2 web messages; the
    // page cannot pass a path or command that the host does not check itself.
    private sealed class HubWindow : Form
    {
        // .invalid never resolves; every request to it is answered here.
        private const string Origin = "https://extension-hub.invalid/";
        private const string Policy = "default-src 'none'; style-src 'self'; script-src 'self'; img-src 'self' data:; "
            + "connect-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        private readonly WebView2 view = new() { Dock = DockStyle.Fill };
        private readonly CancellationTokenSource closing = new();
        private readonly bool installBusy;
        private ComponentFeed? catalog;
        private int busy;

        public static bool IsRuntimeAvailable()
        {
            try { return !string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
            catch (Exception error) when (error is WebView2RuntimeNotFoundException or COMException or DllNotFoundException) { return false; }
        }

        public HubWindow(bool installBusy)
        {
            this.installBusy = installBusy;
            Text = "Extension Hub" + Channel.DisplaySuffix;
            Width = 980;
            Height = 760;
            MinimumSize = new Size(720, 540);
            StartPosition = FormStartPosition.CenterScreen;
            var light = IsLightTheme();
            BackColor = light ? Color.FromArgb(0xf3, 0xf4, 0xf6) : Color.FromArgb(0x10, 0x12, 0x16);
            view.DefaultBackgroundColor = BackColor;
            Icon = DrawIcon();
            Controls.Add(view);
            HandleCreated += (_, _) => ApplyTitleBarTheme(light);
            Load += async (_, _) => await InitializeViewAsync();
            FormClosed += (_, _) => closing.Cancel();
            SingleInstance.Listen(command =>
            {
                if (IsDisposed) return;
                try
                {
                    BeginInvoke(() =>
                    {
                        if (command == "quit") { Close(); return; }
                        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                        Activate();
                    });
                }
                catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { }
            }, closing.Token);
        }

        private async Task InitializeViewAsync()
        {
            try
            {
                var environment = await CoreWebView2Environment.CreateAsync(null, Env.WebViewDir);
                await view.EnsureCoreWebView2Async(environment);
            }
            catch (Exception error) when (error is WebView2RuntimeNotFoundException or COMException or IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, "Не удалось открыть окно Extension Hub: " + error.Message, "Extension Hub", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }
            var core = view.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreDevToolsEnabled = Debugger.IsAttached;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += ServeResource;
            core.NavigationStarting += (_, args) =>
            {
                if (!args.Uri.StartsWith(Origin, StringComparison.Ordinal)) args.Cancel = true;
            };
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.WebMessageReceived += (_, args) =>
            {
                // Messages are taken only from the hub's own page.
                if (args.Source.StartsWith(Origin, StringComparison.Ordinal)) HandleMessage(args.WebMessageAsJson);
            };
            core.Navigate(Origin + "index.html");
        }

        private void ServeResource(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            var path = new Uri(args.Request.Uri).AbsolutePath.TrimStart('/');
            var stream = path is "index.html" or "hub.css" or "hub.js"
                ? typeof(Program).Assembly.GetManifestResourceStream("hub/" + path) : null;
            if (stream is null)
            {
                args.Response = view.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                return;
            }
            var type = Path.GetExtension(path) switch
            {
                ".html" => "text/html; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                _ => "text/javascript; charset=utf-8"
            };
            args.Response = view.CoreWebView2.Environment.CreateWebResourceResponse(stream, 200, "OK",
                $"Content-Type: {type}\r\nContent-Security-Policy: {Policy}\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
        }

        private void HandleMessage(string json)
        {
            string? id = null, action = null;
            JsonElement args = default;
            try
            {
                using var document = JsonDocument.Parse(json);
                id = document.RootElement.GetProperty("id").GetString();
                action = document.RootElement.GetProperty("action").GetString();
                args = document.RootElement.TryGetProperty("args", out var value) ? value.Clone() : default;
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return;
            }

            // Dialogs and the clipboard need the UI thread; everything else runs
            // in the background so the network never freezes the window.
            switch (action)
            {
                case "chooseFolder":
                    Reply(id, ChooseFolder(args));
                    return;
                case "copyText":
                    Reply(id, CopyText(args));
                    return;
            }
            _ = Task.Run(() =>
            {
                object result;
                try { result = RunAction(action, args); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    HubLog.Write("window.action-failed", ("action", action), ("error", (error as ComponentFailure)?.Code ?? error.GetType().Name));
                    result = ErrorResponse((error as ComponentFailure)?.Code ?? "HUB_ACTION_FAILED", error.Message);
                }
                Reply(id, result);
            });
        }

        private object RunAction(string? action, JsonElement args)
        {
            var product = Products.Find(ReadString(args, "productId"));
            switch (action)
            {
                case "status":
                {
                    var refresh = ReadBoolean(args, "refresh");
                    // The catalog is the player's; without MovieList nobody asks for it.
                    if (refresh && LoadConfig(Products.MovieList) is not null) catalog = FetchComponentCatalog();
                    return HubStatus(catalog, refresh);
                }
                case "connectFolder":
                    if (product is null) return ErrorResponse("PRODUCT_UNKNOWN", "Unknown product.");
                    return Exclusive(() => WindowResult(ConnectFolder(product, ReadString(args, "folder"))));
                case "installTarget":
                {
                    if (product is null) return ErrorResponse("PRODUCT_UNKNOWN", "Unknown product.");
                    var target = InstallTarget(product, ReadString(args, "folder"), out var path);
                    return target.Ok ? new { success = true, path } : WindowResult(target);
                }
                case "installProduct":
                    if (product is null) return ErrorResponse("PRODUCT_UNKNOWN", "Unknown product.");
                    return Exclusive(() => WindowResult(InstallProduct(product, ReadString(args, "folder"))));
                case "updateProduct":
                    if (product is null) return ErrorResponse("PRODUCT_UNKNOWN", "Unknown product.");
                    return Exclusive(() => WindowResult(UpdateProductFromWindow(product)));
                case "rollback":
                    if (product is null) return ErrorResponse("PRODUCT_UNKNOWN", "Unknown product.");
                    return Exclusive(() => WindowResult(RollbackCore(product)));
                case "resolveRecovery":
                    if (product is null) return ErrorResponse("PRODUCT_UNKNOWN", "Unknown product.");
                    return Exclusive(() => WindowResult(ResolveManualRecovery(product, ReadBoolean(args, "restore"))));
                case "openExtensionsPage":
                    return OpenExtensionsPage(ReadString(args, "browser"))
                        ? new { success = true }
                        : ErrorResponse("BROWSER_NOT_FOUND", "The browser was not found.");
                case "openFolder":
                    return OpenKnownFolder(ReadString(args, "target"));
                case "installPlayer":
                case "updatePlayer":
                    return Exclusive(() =>
                    {
                        catalog ??= FetchComponentCatalog();
                        return StartPlayer(catalog, install: action == "installPlayer");
                    });
                case "updateHub":
                    return Exclusive(() => WindowResult(StartSelfUpdateFromFeed(null, force: true)));
                case "dismissComponent":
                    return DismissComponentOperationCore(ReadString(args, "operationId"));
                case "restartHub":
                    return RestartIntoInstalledHub();
                case "environment":
                    return new { success = true, installBusy };
                default:
                    return ErrorResponse("ACTION_UNSUPPORTED", "Unsupported hub action.");
            }
        }

        // One long-running hub action at a time; repeated clicks get a clear answer.
        private object Exclusive(Func<object> work)
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return ErrorResponse("HUB_BUSY", "Another hub action is running.");
            try { return work(); }
            finally { Volatile.Write(ref busy, 0); }
        }

        // After a self-update the installed executable is newer than this
        // window's image; start it and close this window.
        private object RestartIntoInstalledHub()
        {
            if (ComponentCatalogValidator.CompareVersions(InstalledHubVersion(), UpdaterVersion) <= 0)
                return ErrorResponse("HUB_NOT_UPDATED", "The installed hub is not newer than this window.");
            StartHubWindow(afterUpdate: true);
            BeginInvoke(Close);
            return new { success = true };
        }

        private object ChooseFolder(JsonElement args)
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = ReadString(args, "title") ?? "Выберите папку",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
                InitialDirectory = ReadString(args, "initial") ?? ""
            };
            return dialog.ShowDialog(this) == DialogResult.OK
                ? new { success = true, path = dialog.SelectedPath }
                : new { success = false, errorCode = "CANCELLED" };
        }

        private static object CopyText(JsonElement args)
        {
            var text = ReadString(args, "text");
            if (string.IsNullOrEmpty(text) || text.Length > 2048) return ErrorResponse("COPY_INVALID", "Nothing to copy.");
            try { Clipboard.SetText(text); return new { success = true }; }
            catch (ExternalException) { return ErrorResponse("CLIPBOARD_BUSY", "The clipboard is busy."); }
        }

        private void Reply(string? id, object result) =>
            Post(JsonSerializer.Serialize(new { id, result }, JsonOptions));

        private void Post(string json)
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) BeginInvoke(() => view.CoreWebView2?.PostWebMessageAsJson(json));
                else view.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { }
        }

        private static string? ReadString(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

        private static bool ReadBoolean(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

        private static bool IsLightTheme()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
        }

        // The hub has no artwork of its own yet: two stacked plates on a dark tile.
        private static Icon DrawIcon()
        {
            using var bitmap = new Bitmap(32, 32);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.Clear(Color.Transparent);
                using var tile = new SolidBrush(Color.FromArgb(0x1b, 0x1f, 0x27));
                graphics.FillRectangle(tile, 1, 1, 30, 30);
                using var top = new SolidBrush(Color.FromArgb(0x4c, 0x8d, 0xff));
                using var bottom = new SolidBrush(Color.FromArgb(0xe6, 0xe9, 0xef));
                graphics.FillRectangle(top, 7, 8, 18, 6);
                graphics.FillRectangle(bottom, 7, 18, 18, 6);
            }
            return Icon.FromHandle(bitmap.GetHicon());
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        private void ApplyTitleBarTheme(bool light)
        {
            var dark = light ? 0 : 1;
            try { _ = DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }

    // Shown when the WebView2 runtime is missing: connecting a folder stays
    // possible, everything else needs the full window.
    private sealed class SetupForm : Form
    {
        private readonly ComboBox productBox = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox pathBox = new() { Dock = DockStyle.Fill };
        private readonly Label status = new()
        {
            Dock = DockStyle.Fill, AutoSize = false, Padding = new Padding(0, 16, 0, 0),
            Text = "Выберите расширение и папку, которую загрузили в Chrome."
        };

        public SetupForm()
        {
            Text = "Extension Hub" + Channel.DisplaySuffix;
            Width = 640;
            Height = 380;
            MinimumSize = new Size(640, 380);
            StartPosition = FormStartPosition.CenterScreen;
            foreach (var product in Products.All) productBox.Items.Add(product.Name);
            productBox.SelectedIndex = 0;
            productBox.SelectedIndexChanged += (_, _) => pathBox.Text = LoadConfig(Selected)?.ExtensionPath ?? "";
            pathBox.Text = LoadConfig(Selected)?.ExtensionPath ?? "";

            var description = new Label
            {
                Text = "Для полного окна нужен Microsoft Edge WebView2 Runtime. Без него здесь можно подключить папку расширения, "
                    + "которую вы загрузили в Chrome через «Загрузить распакованное расширение».",
                AutoSize = true, MaximumSize = new Size(580, 0), Dock = DockStyle.Top, Padding = new Padding(0, 0, 0, 14)
            };
            var browse = new Button { Text = "Обзор…", AutoSize = true };
            browse.Click += (_, _) =>
            {
                using var dialog = new FolderBrowserDialog { Description = "Выберите папку распакованного расширения", UseDescriptionForTitle = true };
                if (dialog.ShowDialog(this) == DialogResult.OK) pathBox.Text = dialog.SelectedPath;
            };
            var pathRow = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true, Padding = new Padding(0, 10, 0, 0) };
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pathRow.Controls.Add(pathBox, 0, 0);
            pathRow.Controls.Add(browse, 1, 0);
            var connect = new Button { Text = "Подключить", AutoSize = true };
            connect.Click += (_, _) => Connect();
            var chrome = new Button { Text = "Открыть chrome://extensions", AutoSize = true };
            chrome.Click += (_, _) =>
            {
                if (!OpenExtensionsPage("chrome")) status.Text = "Chrome не найден. Откройте chrome://extensions вручную.";
            };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 16, 0, 0) };
            buttons.Controls.Add(connect);
            buttons.Controls.Add(chrome);

            var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(24), RowCount = 5, ColumnCount = 1 };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (var row = 0; row < 4; row++) panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            panel.Controls.Add(description, 0, 0);
            panel.Controls.Add(productBox, 0, 1);
            panel.Controls.Add(pathRow, 0, 2);
            panel.Controls.Add(buttons, 0, 3);
            panel.Controls.Add(status, 0, 4);
            Controls.Add(panel);
        }

        private Product Selected => Products.All[Math.Max(0, productBox.SelectedIndex)];

        // The locks are released before anything is shown: a dialog must never
        // hold up an update.
        private void Connect()
        {
            var product = Selected;
            var result = ConnectFolder(product, pathBox.Text);
            status.ForeColor = result.Ok ? Color.DarkGreen : Color.Firebrick;
            status.Text = result.Ok
                ? $"{product.Name} подключён. Загрузите эту папку в Chrome через «Загрузить распакованное расширение» и откройте расширение один раз."
                : result.Message ?? "Не удалось подключить папку.";
        }
    }
}
