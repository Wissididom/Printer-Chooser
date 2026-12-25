using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using System.Net.NetworkInformation;
using PrinterChooser.Platform;
using PrinterChooser.Service;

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

    private JobSpool? _spool;

    /// <summary>Where to put the next job's files.</summary>
    protected DirectoryInfo? NewJobDirectory() => _spool?.NewDirectory();

    /// <param name="spool">Where the service keeps jobs; otherwise they are temporary files.</param>
    public static JobReceiver Start(JobSpool? spool = null)
    {
        try
        {
            JobReceiver receiver = OperatingSystem.IsWindows() ? new RawReceiver() : new Ipp.IppReceiver();
            receiver._spool = spool;
            receiver.Listen();
            return receiver;
        }
        catch (Exception e) when (e is SocketException or HttpListenerException)
        {
            throw new InvalidOperationException(
                $"cannot listen on port {Program.Port}; is printer-chooser already running? ({e.Message})");
        }
    }

    protected void Publish(PrintJob job) => _jobs.Writer.TryWrite(job);

    protected virtual void Listen() { }

    public abstract void Dispose();
}

/// <summary>
/// Windows: the queue uses the built-in "Microsoft Print To PDF" driver on a raw TCP port,
/// so every connection carries exactly one PDF.
/// </summary>
internal sealed class RawReceiver : JobReceiver
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, Program.Port);

    protected override void Listen()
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
            var (title, owner) = GetJobInfo(client);
            job = new PrintJob(NewJobDirectory()) { Title = title ?? "Untitled document", Owner = owner ?? "" };
            // Status probes connect without sending anything; those are dropped silently.
            if (await job.ReceiveAsync(client.GetStream()))
            {
                Publish(job);
                job = null;
            }
            else if (new FileInfo(job.FilePath).Length > 0)
            {
                Log.Write("ignored a job that is not a PDF");
            }
        }
        catch (Exception e)
        {
            Log.Write($"receiving a job failed: {e.Message}");
        }
        finally
        {
            job?.Dispose();
        }
    }

    /// <summary>
    /// The data stream says nothing about the job, so ask the spooler which one it is sending.
    /// It sends one at a time, so that is ours for as long as it has not closed this connection.
    /// If it has, the answer may be about the next job and its owner must not be trusted.
    /// </summary>
    private static (string? Title, string? Owner) GetJobInfo(TcpClient client)
    {
        if (!OperatingSystem.IsWindows()) return default;
        var info = WindowsPrintSystem.GetCurrentJob();
        for (var i = 0; info.Title is null && i < 10 && IsOpen(client); i++)
        {
            Thread.Sleep(50);
            info = WindowsPrintSystem.GetCurrentJob();
        }
        return IsOpen(client) ? info : (info.Title, null);
    }

    private static bool IsOpen(TcpClient client) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Any(c =>
            c.State == TcpState.Established
            && c.LocalEndPoint.Equals(client.Client.LocalEndPoint) && c.RemoteEndPoint.Equals(client.Client.RemoteEndPoint));

    public override void Dispose() => _listener.Stop();
}
