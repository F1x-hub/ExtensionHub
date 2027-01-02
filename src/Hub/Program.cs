using System.Diagnostics;

// Extension Hub: one program that installs and updates the unpacked browser
// extensions listed in Core/Products.cs. The same executable is the native
// messaging host the extensions talk to, the executor that swaps a folder,
// the worker that replaces the hub itself, and the window the user opens.
internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // --component-probe and --component-worker. The probe touches no file,
        // no registry key and no window.
        if (TryRunComponentMode(args, out var componentExitCode)) return componentExitCode;

        var mode = args.Length > 0 ? args[0] : "";
        if (Is(mode, "--self-update"))
        {
            HubLog.Start("selfupdate");
            return args.Length == 2 && Guid.TryParse(args[1], out var id) ? ExecuteSelfUpdate(id.ToString("D")) : 1;
        }

        if (Is(mode, "--recover") || Is(mode, "--execute"))
        {
            // The form without a product is the one hubs 1.x wrote, and it can
            // only mean MovieList.
            Product? product;
            string rawId;
            if (args.Length == 2) { product = Products.MovieList; rawId = args[1]; }
            else if (args.Length == 3) { product = Products.Find(args[1]); rawId = args[2]; }
            else return 1;
            if (product is null || !Guid.TryParse(rawId, out var operationId)) return 1;
            if (Is(mode, "--recover"))
            {
                // A RunOnce entry of a hub 1.x names the old place; a newer main
                // hub does the recovery.
                if (ShouldForwardToMain(out _) && RunMain(args) is { } exitCode) return exitCode;
                HubLog.Start("recover:" + product.Id);
                return RecoverOperationAtLogon(product, operationId.ToString("D"));
            }
            HubLog.Start("execute:" + product.Id);
            ExecuteOperation(product, operationId.ToString("D"));
            return 0;
        }

        if (Is(mode, "--migrate"))
        {
            HubLog.Start("migrate");
            return Migrate();
        }

        if (Is(mode, "--uninstall"))
        {
            HubLog.Start("uninstall");
            var result = Uninstall();
            if (!args.Any(arg => Is(arg, "--quiet")))
            {
                var texts = new Texts();
                Platform.Current.ShowMessage(result.Ok ? texts["host.uninstalled"] : texts.Get("host.removeFailed", ("reason", texts.Reason(result.Problem!))), warning: !result.Ok);
            }
            return result.Ok ? 0 : 2;
        }

        if (Is(mode, "--remove"))
        {
            HubLog.Start("remove");
            return args.Length == 2 && Guid.TryParse(args[1], out var removal) ? ExecuteRemoval(removal.ToString("D")) : 1;
        }

        if (args.Length == 0 || args.Any(arg => Is(arg, "--setup")))
            return RunWindow(args.Any(arg => Is(arg, "--after-update")));

        return RunNativeHost(args);
    }

    private static bool Is(string argument, string name) => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase);

    private static int RunWindow(bool afterUpdate)
    {
        HubLog.Start("window");
        // A restart after a self-update starts before the previous window has
        // closed; it waits for the lock instead of giving up.
        var window = SingleInstance.Acquire(afterUpdate ? TimeSpan.FromSeconds(15) : TimeSpan.Zero);
        try
        {
            if (!window.Held)
            {
                if (!SingleInstance.Send("show"))
                    Platform.Current.ShowMessage(new Texts()["host.running"], warning: false);
                return 0;
            }
            var outcome = EnsureInstalled();
            // Once only: a Mac may run even the installed app from another path.
            if (outcome == InstallOutcome.Relaunch && !afterUpdate)
            {
                // The installed hub is this version or newer: its window is the
                // one to show, and the downloaded file is no longer needed.
                window.Dispose();
                Platform.Current.OpenHub(afterUpdate: true);
                return 0;
            }
            return Platform.Current.RunWindow(busy: outcome == InstallOutcome.Busy);
        }
        finally
        {
            window.Dispose();
        }
    }

    // Runs the main hub with the same arguments and returns its exit code;
    // null when it could not be started.
    private static int? RunMain(string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(Env.MainExe) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in args) start.ArgumentList.Add(argument);
            using var child = Process.Start(start);
            if (child is null) return null;
            child.WaitForExit();
            return child.ExitCode;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
