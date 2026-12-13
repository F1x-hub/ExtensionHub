using System.IO.Pipes;
using System.Text;

// One hub window per user, whichever copy of the hub was started. A second
// start hands its command to the first window through a named pipe and exits.
internal static class SingleInstance
{
    // Hubs 1.x guarded their window with this name; holding it too keeps a
    // 1.x window and this one from being open together.
    private const string OldMutexName = @"Local\MovieListExtensionUpdater.Setup";

    private static string MutexName => @"Local\ExtensionHub.Window" + Program.Env.NameTag;
    private static string PipeName => $"ExtensionHub.Window{Program.Env.NameTag}.{Program.Env.UserSid}";

    // Takes the window lock on the calling thread, which must also release it.
    public static HeldLocks Acquire(TimeSpan wait)
    {
        var locks = new HeldLocks();
        if (locks.Add(HeldMutex.Take(MutexName, wait))) locks.Add(HeldMutex.Take(OldMutexName, wait));
        return locks;
    }

    // Sends "show" or "quit" to the open window. False when no window answered.
    public static bool Send(string command)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(1500);
            var bytes = Encoding.UTF8.GetBytes(command + "\n");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return reader.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult() == "ok";
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    // Serves commands until the token is cancelled. Only the known commands
    // reach the window; anything else is dropped.
    public static void Listen(Action<string> onCommand, CancellationToken cancel)
    {
        var thread = new Thread(() =>
        {
            while (!cancel.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                        PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                    pipe.WaitForConnectionAsync(cancel).GetAwaiter().GetResult();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var buffer = new byte[64];
                    var length = 0;
                    while (length < buffer.Length)
                    {
                        var read = pipe.ReadAsync(buffer.AsMemory(length, buffer.Length - length), timeout.Token).AsTask().GetAwaiter().GetResult();
                        if (read == 0) break;
                        length += read;
                        if (Array.IndexOf(buffer, (byte)'\n', 0, length) >= 0) break;
                    }
                    var command = Encoding.UTF8.GetString(buffer, 0, length).Trim();
                    if (command is "show" or "quit")
                    {
                        var reply = Encoding.UTF8.GetBytes("ok\n");
                        pipe.Write(reply, 0, reply.Length);
                        pipe.Flush();
                        onCommand(command);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    if (!cancel.IsCancellationRequested) Thread.Sleep(500);
                }
            }
        })
        { IsBackground = true, Name = "hub-window-pipe" };
        thread.Start();
    }
}
