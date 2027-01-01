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
    internal sealed class HubWindow : Form
    {
        // .invalid never resolves; every request to it is answered here.
        private const string Origin = "https://extension-hub.invalid/";
        private const string Policy = "default-src 'none'; style-src 'self'; script-src 'self'; img-src 'self' data:; "
            + "connect-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        private readonly WebView2 view = new() { Dock = DockStyle.Fill };
        private readonly CancellationTokenSource closing = new();
        private readonly WindowActions actions;

        // At 100 % scaling, without the title bar.
        private static readonly Size FirstSize = new(680, 528), SmallestSize = new(440, 388);

        public static bool IsRuntimeAvailable()
        {
            try { return !string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
            catch (Exception error) when (error is WebView2RuntimeNotFoundException or COMException or DllNotFoundException) { return false; }
        }

        public HubWindow(bool installBusy)
        {
            actions = new WindowActions(installBusy, () => BeginInvoke(Close), CopyText);
            Text = "Extension Hub" + Channel.DisplaySuffix;
            Icon = DrawIcon();
            Controls.Add(view);
            TakePlace();
            HandleCreated += (_, _) =>
            {
                MinimumSize = SizeFromClientSize(LogicalToDeviceUnits(SmallestSize));
                ApplyTheme();
            };
            Load += async (_, _) => await InitializeViewAsync();
            FormClosing += (_, _) => KeepPlace();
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
                MessageBox.Show(this, new Texts().Get("host.windowFailed", ("reason", error.Message)), "Extension Hub", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
            // The keyboard belongs to the page from the start.
            core.NavigationCompleted += (_, _) => view.Focus();
            await core.AddScriptToExecuteOnDocumentCreatedAsync(actions.StartScript("main"));
            core.Navigate(Origin + "index.html");
        }

        // ---- size and place ----

        private sealed record Place(int X, int Y, int Width, int Height, bool Maximized);

        // Where the window stood, unless that screen is gone.
        private void TakePlace()
        {
            if (ReadJson<Place>(WindowPlacePath) is { } place)
            {
                var bounds = new Rectangle(place.X, place.Y, place.Width, place.Height);
                var title = new Rectangle(bounds.X, bounds.Y, bounds.Width, SystemInformation.CaptionHeight);
                if (Screen.AllScreens.Any(screen => Rectangle.Intersect(screen.WorkingArea, title) is { Width: >= 100, Height: >= 10 }))
                {
                    StartPosition = FormStartPosition.Manual;
                    Bounds = bounds;
                    if (place.Maximized) WindowState = FormWindowState.Maximized;
                    return;
                }
            }
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = LogicalToDeviceUnits(FirstSize);
        }

        private void KeepPlace()
        {
            var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            try { WriteJsonAtomic(WindowPlacePath, new Place(bounds.X, bounds.Y, bounds.Width, bounds.Height, WindowState == FormWindowState.Maximized)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        protected override void OnDpiChanged(DpiChangedEventArgs args)
        {
            MinimumSize = Size.Empty;
            base.OnDpiChanged(args);
            MinimumSize = SizeFromClientSize(LogicalToDeviceUnits(SmallestSize));
        }

        private void ServeResource(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            var path = new Uri(args.Request.Uri).AbsolutePath.TrimStart('/');
            var stream = typeof(Program).Assembly.GetManifestResourceStream("hub/" + path);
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

            // Dialogs need the UI thread, and settings are kept in the order they
            // were chosen; everything else runs in the background so the network
            // never freezes the window.
            switch (action)
            {
                case "chooseFolder":
                    Reply(id, ChooseFolder(args));
                    return;
                case "saveSettings":
                    Reply(id, actions.Run(action, args));
                    ApplyTheme();
                    return;
            }
            _ = Task.Run(() => Reply(id, actions.Run(action, args)));
        }

        private object ChooseFolder(JsonElement args)
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = WindowActions.ReadString(args, "title") ?? "",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
                InitialDirectory = WindowActions.ReadString(args, "initial") ?? ""
            };
            return dialog.ShowDialog(this) == DialogResult.OK
                ? new { success = true, path = dialog.SelectedPath }
                : new { success = false, errorCode = "CANCELLED" };
        }

        private bool CopyText(string text)
        {
            try { Invoke(() => Clipboard.SetText(text)); return true; }
            catch (ExternalException) { return false; }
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

        // ---- theme ----

        private const int SettingChanged = 0x001A;

        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            // The person may switch Windows to another theme meanwhile.
            if (message.Msg == SettingChanged) ApplyTheme();
        }

        // The title bar and what shows before the page is drawn have the page's
        // own colour, --base in hub.css. Windows 10 knows a dark and a light bar only.
        private void ApplyTheme()
        {
            var theme = ReadSettings().Theme;
            var light = theme == "system" ? IsLightTheme() : theme == "light";
            BackColor = light ? Color.FromArgb(0xf3, 0xf3, 0xf3) : Color.FromArgb(0x20, 0x20, 0x20);
            view.DefaultBackgroundColor = BackColor;
            SetTitleBar(UseDarkTitleBar, light ? 0 : 1);
            SetTitleBar(CaptionColor, SystemInformation.HighContrast ? SystemDefault : ColorTranslator.ToWin32(BackColor));
        }

        private static bool IsLightTheme()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("AppsUseLightTheme") is not 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return true; }
        }

        private const int UseDarkTitleBar = 20, CaptionColor = 35, SystemDefault = -1;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        private void SetTitleBar(int attribute, int value)
        {
            try { _ = DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int)); }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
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
    }

    // Shown when the WebView2 runtime is missing: connecting a folder stays
    // possible, everything else needs the full window.
    internal sealed class SetupForm : Form
    {
        private readonly Texts texts = new();
        private readonly ComboBox productBox = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox pathBox = new() { Dock = DockStyle.Fill };
        private readonly Label status = new()
        {
            Dock = DockStyle.Fill, AutoSize = false, Padding = new Padding(0, 16, 0, 0)
        };

        public SetupForm()
        {
            Text = "Extension Hub" + Channel.DisplaySuffix;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            Width = 640;
            Height = 380;
            MinimumSize = new Size(640, 380);
            StartPosition = FormStartPosition.CenterScreen;
            status.Text = texts["host.setup.choose"];
            foreach (var product in Products.All) productBox.Items.Add(texts["name." + product.Id]);
            productBox.SelectedIndex = 0;
            productBox.SelectedIndexChanged += (_, _) => pathBox.Text = LoadConfig(Selected)?.ExtensionPath ?? "";
            pathBox.Text = LoadConfig(Selected)?.ExtensionPath ?? "";

            var description = new Label
            {
                Text = texts["host.webview"],
                AutoSize = true, MaximumSize = new Size(580, 0), Dock = DockStyle.Top, Padding = new Padding(0, 0, 0, 14)
            };
            var browse = new Button { Text = texts["host.setup.browse"], AutoSize = true };
            browse.Click += (_, _) =>
            {
                using var dialog = new FolderBrowserDialog { Description = texts.Get("host.pick.connect", ("name", texts.NameIn(Selected.Id))), UseDescriptionForTitle = true };
                if (dialog.ShowDialog(this) == DialogResult.OK) pathBox.Text = dialog.SelectedPath;
            };
            var pathRow = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true, Padding = new Padding(0, 10, 0, 0) };
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pathRow.Controls.Add(pathBox, 0, 0);
            pathRow.Controls.Add(browse, 1, 0);
            var connect = new Button { Text = texts["host.setup.connect"], AutoSize = true };
            connect.Click += (_, _) => Connect();
            var extensions = new Button { Text = texts["menu.extensions"], AutoSize = true };
            extensions.Click += (_, _) =>
            {
                if (!Platform.Current.OpenExtensionsPage(ReadSettings().Browser)) status.Text = texts["error.BROWSER_NOT_FOUND"];
            };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 16, 0, 0) };
            buttons.Controls.Add(connect);
            buttons.Controls.Add(extensions);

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
            status.Text = result.Ok ? texts.Get("host.setup.done", ("name", texts.NameIn(product.Id))) : texts.Reason(result.Problem!);
        }
    }
}
