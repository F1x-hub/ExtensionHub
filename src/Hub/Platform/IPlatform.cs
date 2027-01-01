using System.Diagnostics;
using System.Text.Json;

// Everything Windows and macOS do differently. A build holds one
// implementation: Platform/Windows or Platform/Mac. The rest of the hub asks
// this interface and never the system.
internal interface IPlatform
{
    // The user the locks and the window channel belong to.
    string UserId { get; }
    string? DownloadsFolder { get; }
    // "windows" or "macos", for the page.
    string Os { get; }
    // The language the person reads the system in: "ru", "en"...
    string SystemLanguage { get; }

    // ---- files ----

    // Takes a lock other processes of this user see too. Order and lifetime
    // are decided in Core/Locks.cs.
    HeldLock TakeLock(string name, TimeSpan wait);
    // Gives a finished temporary file its name: after a power loss either the
    // old or the new file is there, and it is complete.
    void ReplaceFile(string temporary, string path);
    // Puts the folder next in the place of live and keeps what was there as
    // old. When it fails, live is what it was before.
    void ReplaceFolder(string next, string live, string old);
    // Creates a folder only this user can write to.
    void ProtectFolder(string path);
    // The path without links in it. A missing tail stays as it is written.
    string RealPath(string path);
    FolderIdentity? Identify(string path);
    // The rules for the place of an extension folder. What lies in the folder
    // is judged in Core/FolderRules.cs.
    Problem? CheckPlace(HubEnvironment env, string full, FolderUse use);

    // ---- processes ----

    // Starts a program that outlives this process and the browser.
    SpawnedProcess? Spawn(ProcessStartInfo start);
    // Repeats a command of the hub after a crash or a power loss, where the
    // system needs that; name is unique per kind of work.
    void RunAfterCrash(string name, string executable, string arguments);
    void ForgetAfterCrash(string name, string operationId);

    // ---- the browsers ----

    IReadOnlyList<BrowserLink> ReadRegistration(Product product, string executable);
    IReadOnlyList<BrowserLink> Register(Product product, string executable);
    void Unregister(Product product);
    // A browser has just started the hub for this product.
    void NoteCaller(Product product);

    // ---- the hub's own files ----

    string HubFeedName { get; }
    string HubAssetName { get; }
    // Fills the fields of the one file this system needs, or refuses the feed.
    void ReadHubAsset(JsonElement feed, Program.HubFeedDocument document);
    // True when this window runs from a place the hub must not be used from
    // and the user has to install it first.
    bool NeedsInstall { get; }
    // Copies the running app to its permanent place, for the button of a
    // window that needs it.
    Program.EngineResult InstallHub();
    // Brings the installed copies to this version when a window starts.
    void UpdateInstalledCopies();
    void TidyInstallation();
    // A registration must never name a file the user may throw away.
    void EnsureInstalledCopy();
    Version? ReadHubVersion(string? executable);
    // A copy of the running hub inside a self-update's folder; it replaces the
    // installed one, so a program never replaces its own file.
    string WorkerPath(string work);
    void CopyWorker(string work);
    string DownloadPath(string work);
    // Turns the verified download into a hub that has answered its probe.
    string UnpackHub(string download, string work, string version);
    string HubToMoveByHand(string work);
    void ReplaceHub(string candidate, string work, string version);
    void OpenHub(bool afterUpdate);
    void RemoveHubTraces();
    // Removes the program itself, except what lies in the hub's folder. Null
    // when it is gone; otherwise the text that says so and what to show.
    (string Text, string Path)? RemoveProgram();
    // Deletes a folder this process runs from, once it has ended.
    void DeleteAfterExit(string folder);

    // ---- the media player ----

    Program.SuiteInventory ReadPlayer();
    JsonElement AskPlayerService(object request);
    int RunPlayerWorker(string operationId);

    // ---- the window ----

    string WindowPipe { get; }
    int RunWindow(bool busy);
    void ShowMessage(string text, bool warning);
    void OpenFolder(string path);
    bool OpenExtensionsPage(string? browser);
    void OpenAddress(string url);
}

internal static class Platform
{
#if HUB_MAC
    public static readonly IPlatform Current = new MacPlatform();
#else
    public static readonly IPlatform Current = new WindowsPlatform();
#endif
}

internal abstract class HeldLock : IDisposable
{
    public bool Held { get; protected set; }
    public abstract void Dispose();
}

// What is known about one browser and one product. "absent" is not an error:
// the browser is not installed.
internal sealed record BrowserLink(string Browser, string State)
{
    public const string Registered = "registered";
    public const string Missing = "missing";
    public const string Absent = "absent";
    // macOS only: the manifest cannot be read; the browser was never opened,
    // so its folder does not exist; the system did not let the hub write it.
    public const string Unknown = "unknown";
    public const string NeverOpened = "never_opened";
    public const string Refused = "refused";
}
