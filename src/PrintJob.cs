namespace PrinterChooser;

internal enum Duplex { PrinterDefault, OneSided, LongEdge, ShortEdge }

internal enum ColorMode { PrinterDefault, Color, Grayscale }

/// <summary>A received PDF, stored in a private temporary directory until it is disposed.</summary>
internal sealed class PrintJob : IDisposable
{
    private readonly DirectoryInfo _directory;

    public string Title { get; init; } = "Untitled document";
    public int Copies { get; init; } = 1;
    public Duplex Duplex { get; init; }
    public ColorMode Color { get; init; }

    /// <summary>PWG media name such as iso_a4_210x297mm, if the application chose one.</summary>
    public string? Media { get; init; }

    public string FilePath { get; }

    public PrintJob()
    {
        _directory = Directory.CreateTempSubdirectory("printer-chooser-"); // mode 0700 on Unix
        FilePath = Path.Combine(_directory.FullName, "job.pdf");
    }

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

    public void Dispose()
    {
        try { _directory.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>What the user picked in the dialog.</summary>
internal sealed record PrintChoice(string Printer, int Copies, Duplex Duplex, ColorMode Color);
