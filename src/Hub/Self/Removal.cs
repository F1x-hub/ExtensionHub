using System.ComponentModel;
using System.Diagnostics;

// "Remove the hub" in the settings. A program cannot delete itself, so a copy
// of it does that from a temporary folder after the window has closed. The
// folders of the extensions and what the hub knows about them stay.
internal static partial class Program
{
    private static string RemovalWork(string id) => Path.Combine(Env.TempFolder, "ExtensionHub-remove-" + id);

    internal static EngineResult StartRemoval()
    {
        if (Platform.Current.NeedsInstall) return EngineResult.Fail(new Problem("HUB_NOT_INSTALLED"));
        using (var locks = TakeEverything(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)))
        {
            if (!locks.Held) return EngineResult.Fail(new Problem("UPDATE_IN_PROGRESS"));
            if (UnfinishedWork() is { } unfinished) return EngineResult.Fail(unfinished);
        }
        var id = Guid.NewGuid().ToString("D");
        var work = RemovalWork(id);
        try
        {
            Platform.Current.ProtectFolder(work);
            Platform.Current.CopyWorker(work);
            var start = new ProcessStartInfo(Platform.Current.WorkerPath(work)) { UseShellExecute = false, WorkingDirectory = Env.TempFolder };
            start.ArgumentList.Add("--remove");
            start.ArgumentList.Add(id);
            Env.Spawn(start);
            HubLog.Write("remove.started");
            return EngineResult.Done();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception)
        {
            HubLog.Write("remove.failed", ("error", error.GetType().Name));
            TryDeleteDirectory(work);
            return EngineResult.Fail(new Problem("HUB_ACTION_FAILED"));
        }
    }

    // --remove, the copy. It says how it went, because the window is gone.
    internal static int ExecuteRemoval(string id)
    {
        var work = RemovalWork(id);
        if (!Env.IsRunningFrom(Platform.Current.WorkerPath(work))) return 1;
        // The language is in the settings, which are about to go.
        var texts = new Texts();
        using (var window = SingleInstance.Acquire(TimeSpan.FromSeconds(30)))
        {
            var (result, left) = window.Held ? RemoveHub() : (EngineResult.Fail(new Problem("HUB_BUSY")), null);
            Platform.Current.ShowMessage(!result.Ok ? texts.Get("host.removeFailed", ("reason", texts.Reason(result.Problem!)))
                : texts.Get(left?.Text ?? "host.removed", ("path", left?.Path)), warning: !result.Ok || left is not null);
            if (left is { Path: var path }) Platform.Current.OpenFolder(File.Exists(path) ? Path.GetDirectoryName(path)! : path);
            Platform.Current.DeleteAfterExit(work);
            return result.Ok ? 0 : 2;
        }
    }

    // What could not be removed, with the text that says so.
    internal static (EngineResult Result, (string Text, string Path)? Left) RemoveHub()
    {
        var result = Uninstall();
        if (!result.Ok) return (result, null);
        // Nothing is logged from here on: that would bring the folder back.
        var left = Platform.Current.RemoveProgram();
        return (result, RemoveHubFolder() ? left : left ?? ("host.removed.partly", Env.HubRoot));
    }

    // Everything of the hub's own folder but products\, which is what it knows
    // about the extensions. A browser that is still ending a call, or the
    // window's own browser, may hold files for some seconds.
    private static bool RemoveHubFolder()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var root = new DirectoryInfo(Env.HubRoot);
                if (!root.Exists) return true;
                foreach (var file in root.GetFiles()) file.Delete();
                foreach (var folder in root.GetDirectories().Where(folder => folder.Name != "products")) folder.Delete(recursive: true);
                if (!root.EnumerateFileSystemInfos().Any()) root.Delete();
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == 20) return false;
                Thread.Sleep(500);
            }
        }
    }
}
