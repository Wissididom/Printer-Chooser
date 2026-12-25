using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using PrinterChooser.Platform;

namespace PrinterChooser;

/// <summary>Listens on the loopback interface for jobs sent to the virtual printer.</summary>
internal abstract class JobReceiver : IDisposable
{
    private readonly Channel<PrintJob> _jobs = Channel.CreateUnbounded<PrintJob>();

    /// <summary>
    /// Received jobs; the reader takes ownership. Jobs that were waiting in the print queue can
    /// arrive before the user interface is up, so they are buffered rather than raised as events.
    /// </summary>
    public ChannelReader<PrintJob> Jobs => _jobs.Reader;

    public static JobReceiver Start()
    {
        try
        {
            return OperatingSystem.IsWindows() ? new RawReceiver() : new Ipp.IppReceiver();
        }
        catch (Exception e) when (e is SocketException or HttpListenerException)
        {
            throw new InvalidOperationException(
                $"cannot listen on port {Program.Port}; is printer-chooser already running? ({e.Message})");
        }
    }

    protected void Publish(PrintJob job) => _jobs.Writer.TryWrite(job);

    public abstract void Dispose();
}

/// <summary>
/// Windows: the queue uses the built-in "Microsoft Print To PDF" driver on a raw TCP port,
/// so every connection carries exactly one PDF.
/// </summary>
internal sealed class RawReceiver : JobReceiver
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, Program.Port);

    public RawReceiver()
    {
        _listener.ExclusiveAddressUse = true;
        _listener.Start();
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
            _ = Task.Run(() => ReceiveAsync(client));
        }
    }

    private async Task ReceiveAsync(TcpClient client)
    {
        using var _ = client;
        PrintJob? job = null;
        try
        {
            job = new PrintJob
            {
                Title = OperatingSystem.IsWindows() ? WindowsPrintSystem.GetCurrentJobTitle() ?? "Untitled document" : "Untitled document",
            };
            // Status probes connect without sending anything; those are dropped silently.
            if (await job.ReceiveAsync(client.GetStream()))
            {
                Publish(job);
                job = null;
            }
            else if (new FileInfo(job.FilePath).Length > 0)
            {
                Console.Error.WriteLine("printer-chooser: ignored a job that is not a PDF");
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"printer-chooser: receiving a job failed: {e.Message}");
        }
        finally
        {
            job?.Dispose();
        }
    }

    public override void Dispose() => _listener.Stop();
}
