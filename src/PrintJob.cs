namespace PrinterChooser;

internal enum Duplex { PrinterDefault, OneSided, LongEdge, ShortEdge }

internal enum ColorMode { PrinterDefault, Color, Grayscale }

/// <summary>A received PDF, stored in a private directory until it is disposed.</summary>
internal sealed class PrintJob : IDisposable
{
    private readonly DirectoryInfo _directory;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Name of the user who printed, as the print system reports it; empty if unknown.</summary>
    public string Owner { get; init; } = "";

    public DateTime Received { get; init; } = DateTime.UtcNow;
    public string Title { get; init; } = "Untitled document";
    public int Copies { get; init; } = 1;
    public Duplex Duplex { get; init; }
    public ColorMode Color { get; init; }

    /// <summary>PWG media name such as iso_a4_210x297mm, if the application chose one.</summary>
    public string? Media { get; init; }

    public string FilePath => Path.Combine(_directory.FullName, "job.pdf");

    /// <summary>Finishes when the user has printed or canceled the job.</summary>
    public Task Completion => _completion.Task;

    /// <param name="directory">Where to keep the job; by default a new temporary directory.</param>
    public PrintJob(DirectoryInfo? directory = null) =>
        _directory = directory ?? Directory.CreateTempSubdirectory("printer-chooser-"); // mode 0700 on Unix

    /// <summary>Stores the document. Returns false if it is not a PDF.</summary>
    public async Task<bool> ReceiveAsync(Stream source)
    {
        await using (var file = File.Create(FilePath)) await source.CopyToAsync(file);

        // The header may be preceded by a little junk, so look at the first KiB as PDF readers do.
        using var stored = File.OpenRead(FilePath);
        var head = new byte[1024];
        var length = stored.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        return head.AsSpan(0, length).IndexOf("%PDF-"u8) >= 0;
    }

    /// <summary>Everything about the job except the document.</summary>
    public byte[] WriteDetails()
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer))
        {
            writer.Write(Id.ToByteArray());
            writer.Write(Owner);
            writer.Write(Received.Ticks);
            writer.Write(Title);
            writer.Write(Copies);
            writer.Write((int)Duplex);
            writer.Write((int)Color);
            writer.Write(Media ?? "");
        }
        return buffer.ToArray();
    }

    public static PrintJob ReadDetails(byte[] details, DirectoryInfo? directory = null)
    {
        using var reader = new BinaryReader(new MemoryStream(details));
        return new PrintJob(directory)
        {
            Id = new Guid(reader.ReadBytes(16)),
            Owner = reader.ReadString(),
            Received = new DateTime(reader.ReadInt64(), DateTimeKind.Utc),
            Title = reader.ReadString(),
            Copies = reader.ReadInt32(),
            Duplex = (Duplex)reader.ReadInt32(),
            Color = (ColorMode)reader.ReadInt32(),
            Media = reader.ReadString() is { Length: > 0 } media ? media : null,
        };
    }

    public void Complete() => _completion.TrySetResult();

    public void Dispose()
    {
        try { _directory.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>What the user picked in the dialog.</summary>
internal sealed record PrintChoice(string Printer, int Copies, Duplex Duplex, ColorMode Color);
