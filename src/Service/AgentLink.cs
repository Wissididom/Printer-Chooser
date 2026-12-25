using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace PrinterChooser.Service;

/// <summary>
/// The local connection between the service and the agents. The agent greets with the protocol
/// version. The service then sends jobs, each as the length of its details, the details, the
/// length of the document and the document; the agent answers with one byte when the user is done.
/// </summary>
internal static class AgentLink
{
    public const byte ProtocolVersion = 1;
    private const string PipeName = "PrinterChooser";

    private static string SocketPath => OperatingSystem.IsMacOS()
        ? "/var/db/printer-chooser/agent.sock"
        : "/run/printer-chooser/agent.sock";

    /// <summary>Connects to the service as an agent.</summary>
    public static async Task<Stream> ConnectAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            // Identification lets the service see who we are, but not act on our behalf.
            var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(2000);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath));
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Accepts agents until something goes wrong.</summary>
    public static Task AcceptAsync(JobBroker broker) =>
        OperatingSystem.IsWindows() ? AcceptPipesAsync(broker) : AcceptSocketsAsync(broker);

    [UnsupportedOSPlatform("windows")]
    private static async Task AcceptSocketsAsync(JobBroker broker)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SocketPath)!);
        File.Delete(SocketPath); // left over from an earlier run
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        // Everyone may connect; who it is decides which jobs they get.
        const UnixFileMode everyone = (UnixFileMode)0b110_110_110;
        File.SetUnixFileMode(SocketPath, everyone);
        listener.Listen();
        while (true)
        {
            var socket = await listener.AcceptAsync();
            _ = new AgentConnection(new NetworkStream(socket, ownsSocket: true), () => UnixPeer.Of(socket)).RunAsync(broker);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task AcceptPipesAsync(JobBroker broker)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));

        var options = PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance; // nobody else may own the name
        while (true)
        {
            var pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options, 0, 0, security);
            options = PipeOptions.Asynchronous;
            try
            {
                await pipe.WaitForConnectionAsync();
            }
            catch (IOException) // the client is gone already
            {
                pipe.Dispose();
                continue;
            }
            _ = new AgentConnection(pipe, () => WindowsPeer.Of(pipe)).RunAsync(broker);
        }
    }
}

/// <summary>The service's end of the connection to one agent.</summary>
internal sealed class AgentConnection(Stream stream, Func<Peer> identify)
{
    private Peer? _peer;

    /// <summary>The user at the other end, according to the operating system.</summary>
    public Peer Peer => _peer!;

    public async Task RunAsync(JobBroker broker)
    {
        await using var _ = stream;
        try
        {
            var message = new byte[1];
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                if (await stream.ReadAsync(message, timeout.Token) == 0) return;
            if (message[0] != AgentLink.ProtocolVersion)
            {
                Log.Write("refused an agent of a different version; it has to be restarted");
                return;
            }

            _peer = identify(); // on Windows only possible after reading something
            broker.Connected(this);
            try
            {
                while (await stream.ReadAsync(message) > 0) broker.Finished(this);
            }
            finally
            {
                broker.Disconnected(this);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The agent is gone.
        }
        catch (Exception e)
        {
            Log.Write($"an agent connection failed: {e.Message}");
        }
    }

    /// <summary>Starts sending a job. Failing closes the connection, which returns the job.</summary>
    public void Send(PrintJob job) => _ = Task.Run(async () =>
    {
        try
        {
            await using var document = File.OpenRead(job.FilePath);
            var details = job.WriteDetails();
            await stream.WriteAsync(BitConverter.GetBytes(details.Length));
            await stream.WriteAsync(details);
            await stream.WriteAsync(BitConverter.GetBytes(document.Length));
            await document.CopyToAsync(stream);
            await stream.FlushAsync();
        }
        catch (Exception e)
        {
            Log.Write($"handing over a job failed: {e.Message}");
            stream.Dispose();
        }
    });
}
