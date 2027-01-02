using System.Diagnostics;
using System.Text.Json;

// The native messaging host. Chrome starts the hub with the caller's origin as
// an argument; the product is found by that origin and by nothing else.
internal static partial class Program
{
    private const string OriginNotRecognized = "Native host caller origin was not recognized.";

    internal static int RunNativeHost(string[] args)
    {
        var product = Products.ByArguments(args);
        if (product is null)
        {
            Console.Error.WriteLine(OriginNotRecognized);
            return 1;
        }
        HubLog.Start("host:" + product.Id);
        Platform.Current.NoteCaller(product);

        // A registration or RunOnce entry written by a hub 1.x still names the
        // old place. The copy there hands the call to a newer main hub.
        if (ShouldForwardToMain(out var mainVersion))
        {
            var forwarded = ForwardToMain(args);
            if (forwarded is not null) return forwarded.Value;
            HubLog.Write("forward.failed", ("main", mainVersion));
        }
        if (NeedsMigration()) StartDetached("--migrate");

        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        return ServeNativeHost(product, input, output);
    }

    internal static int ServeNativeHost(Product product, Stream input, Stream output)
    {
        var config = LoadConfig(product);
        var answered = false;
        while (true)
        {
            byte[]? requestBytes;
            // Hubs 1.x refused a caller before reading anything when MovieList
            // was not connected. A v2 request is still answered: the shared
            // client asks an unconnected hub what to do.
            if (product.Legacy && config is null)
            {
                try
                {
                    requestBytes = ReadFrame(input);
                    if (requestBytes is null && answered) return 0;
                    if (requestBytes is not null)
                    {
                        using var first = JsonDocument.Parse(requestBytes);
                        if (IsV2Request(first.RootElement))
                        {
                            WriteFrame(output, HandleV2Request(product, first.RootElement));
                            answered = true;
                            config = LoadConfig(product);
                            continue;
                        }
                    }
                }
                catch (Exception error) when (error is JsonException or IOException or InvalidDataException) { }
                Console.Error.WriteLine(OriginNotRecognized);
                return 1;
            }

            requestBytes = ReadFrame(input);
            if (requestBytes is null) return 0;

            try
            {
                using var document = JsonDocument.Parse(requestBytes);
                var request = document.RootElement;
                if (IsV2Request(request))
                {
                    WriteFrame(output, HandleV2Request(product, request));
                    if (product.Legacy) config = LoadConfig(product);
                    continue;
                }
                if (!product.Legacy)
                {
                    WriteFrame(output, V2Error(product, null, "PROTOCOL_VERSION_UNSUPPORTED", "This product speaks protocol version 2 only."));
                    continue;
                }
                var response = HandleV1Request(request, config!);
                WriteFrame(output, response);
            }
            catch (Exception error)
            {
                WriteFrame(output, product.Legacy
                    ? ErrorResponse("HOST_REQUEST_FAILED", error.Message)
                    : V2Error(product, null, "HOST_REQUEST_FAILED", error.Message));
            }
        }
    }

    internal static byte[]? ReadFrame(Stream input)
    {
        var header = new byte[4];
        var firstByte = input.ReadByte();
        if (firstByte < 0) return null;
        header[0] = (byte)firstByte;
        if (!ReadExactly(input, header, 1)) throw new EndOfStreamException("Native message header ended early.");
        var length = BitConverter.ToInt32(header, 0);
        if (length <= 0 || length > 64 * 1024 * 1024) throw new InvalidDataException("Invalid native message length.");
        var body = new byte[length];
        if (!ReadExactly(input, body, 0)) throw new EndOfStreamException("Native message ended early.");
        return body;
    }

    internal static void WriteFrame(Stream output, object response)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(response, JsonOptions);
        output.Write(BitConverter.GetBytes(body.Length));
        output.Write(body);
        output.Flush();
    }

    private static bool ReadExactly(Stream input, byte[] buffer, int offset)
    {
        while (offset < buffer.Length)
        {
            var count = input.Read(buffer, offset, buffer.Length - offset);
            if (count == 0) return false;
            offset += count;
        }
        return true;
    }

    // The copy at the old place forwards only to a strictly newer main hub
    // that answers the probe, so two copies never pass a call back and forth.
    internal static bool ShouldForwardToMain(out string? mainVersion)
    {
        mainVersion = null;
        if (!Env.IsRunningFrom(Env.LegacyExe) || !File.Exists(Env.MainExe)) return false;
        var main = Platform.Current.ReadHubVersion(Env.MainExe);
        if (main is null) return false;
        mainVersion = main.ToString(3);
        return ComponentCatalogValidator.CompareVersions(mainVersion, UpdaterVersion) > 0
            && ProbeUpdater(Env.MainExe, mainVersion);
    }

    // Same arguments, same bytes in, same bytes out, same exit code.
    private static int? ForwardToMain(string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(Env.MainExe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            foreach (var argument in args) start.ArgumentList.Add(argument);
            using var child = Process.Start(start);
            if (child is null) return null;
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            var toChild = Task.Run(() =>
            {
                try
                {
                    input.CopyTo(child.StandardInput.BaseStream);
                    child.StandardInput.Close();
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException) { }
            });
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = child.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                output.Flush();
            }
            child.WaitForExit();
            return child.ExitCode;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static void StartDetached(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(Env.ProcessPath) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            Env.Spawn(start);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { }
    }
}
