namespace PrinterChooser.Service;

/// <summary>Gets this user's jobs from the service instead of listening for them.</summary>
internal sealed class AgentReceiver : JobReceiver
{
    private readonly CancellationTokenSource _stop = new();
    private PrintJob? _last;

    public AgentReceiver() => _ = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        var reported = false;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var stream = await AgentLink.ConnectAsync();
                await stream.WriteAsync(new[] { AgentLink.ProtocolVersion });
                await stream.FlushAsync();
                reported = false;
                while (true) await ReceiveJobAsync(stream);
            }
            catch (Exception e)
            {
                // The service may be starting or restarting, so keep trying.
                if (!reported) Log.Write($"no connection to the service, retrying: {e.Message}");
                reported = true;
            }
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }

    private async Task ReceiveJobAsync(Stream stream)
    {
        var length = BitConverter.ToInt32(await ReadAsync(stream, sizeof(int)));
        if (length is < 0 or > 1024 * 1024) throw new InvalidDataException("bad job details");
        var details = await ReadAsync(stream, length);
        var size = BitConverter.ToInt64(await ReadAsync(stream, sizeof(long)));

        var job = PrintJob.ReadDetails(details);
        try
        {
            await using (var file = File.Create(job.FilePath)) await CopyAsync(stream, file, size);
        }
        catch
        {
            job.Dispose();
            throw;
        }

        // After losing the connection the service sends an unfinished job again; its dialog may still be open.
        if (job.Id == _last?.Id)
        {
            job.Dispose();
        }
        else
        {
            _last = job;
            Publish(job);
        }
        await _last.Completion;
        await stream.WriteAsync(new byte[1]);
        await stream.FlushAsync();
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int length)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes);
        return bytes;
    }

    private static async Task CopyAsync(Stream source, Stream target, long length)
    {
        var buffer = new byte[81920];
        while (length > 0)
        {
            var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length, buffer.Length)));
            if (count == 0) throw new EndOfStreamException();
            await target.WriteAsync(buffer.AsMemory(0, count));
            length -= count;
        }
    }

    public override void Dispose() => _stop.Cancel();
}
