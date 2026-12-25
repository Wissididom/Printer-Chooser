using System.Diagnostics;

namespace PrinterChooser.Platform;

/// <summary>Access to the real printers of the operating system.</summary>
internal abstract class PrintSystem
{
    public static PrintSystem Current { get; } =
        OperatingSystem.IsWindows() ? new WindowsPrintSystem() : new CupsPrintSystem();

    /// <summary>All printers except the virtual one.</summary>
    public IReadOnlyList<string> GetPrinters() =>
        [.. ListAll().Where(p => !p.Equals(Program.QueueName, StringComparison.OrdinalIgnoreCase))
            .Distinct().Order(StringComparer.OrdinalIgnoreCase)];

    protected abstract IEnumerable<string> ListAll();

    /// <summary>Prints the job and returns once the spooler has its own copy.</summary>
    public abstract void Print(PrintJob job, PrintChoice choice);
}

/// <summary>Linux and macOS, using the CUPS command line tools.</summary>
internal sealed class CupsPrintSystem : PrintSystem
{
    // -e also lists network printers that CUPS discovered but that have no permanent queue.
    protected override IEnumerable<string> ListAll()
    {
        var (exitCode, output, _) = Command.Run("lpstat", "-e");
        // lpstat also fails when there simply are no printers.
        return exitCode == 0 ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
    }

    public override void Print(PrintJob job, PrintChoice choice)
    {
        List<string> args = ["-d", choice.Printer, "-n", choice.Copies.ToString(), "-t", job.Title];
        if (job.Media is { } media) args.AddRange(["-o", $"media={media}"]);
        if (choice.Duplex != Duplex.PrinterDefault)
            args.AddRange(["-o", "sides=" + choice.Duplex switch
            {
                Duplex.LongEdge => "two-sided-long-edge",
                Duplex.ShortEdge => "two-sided-short-edge",
                _ => "one-sided",
            }]);
        if (choice.Color != ColorMode.PrinterDefault)
            args.AddRange(["-o", "print-color-mode=" + (choice.Color == ColorMode.Color ? "color" : "monochrome")]);
        args.AddRange(["--", job.FilePath]);
        Command.RunChecked("lp", [.. args]);
    }
}

internal static class Command
{
    public static (int ExitCode, string Output, string Error) Run(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["LC_ALL"] = "C.UTF-8";
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error.Result.Trim());
    }

    public static void RunChecked(string file, params string[] args)
    {
        var (exitCode, _, error) = Run(file, args);
        if (exitCode != 0) throw new InvalidOperationException(error.Length > 0 ? error : $"{file} failed with exit code {exitCode}");
    }

    /// <summary>Runs a command on the user's terminal so that it can ask for a password.</summary>
    public static bool RunInteractive(string file, params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args))!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }
}
