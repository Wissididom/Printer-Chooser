using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using PrinterChooser.Platform;

namespace PrinterChooser;

internal static partial class Program
{
    /// <summary>Name of the virtual printer as it appears in other applications.</summary>
    public const string QueueName = "PrinterChooser";

    /// <summary>Loopback port on which the virtual printer receives jobs.</summary>
    public const int Port = 8639;

    /// <summary>
    /// The user's configuration directory. DoNotVerify matters: without it the result is empty
    /// when ~/.config does not exist yet.
    /// </summary>
    public static string ConfigDirectory => Environment.GetFolderPath(
        Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);

    private const string Usage = """
        Usage: printer-chooser [command]

          (none)      Run in the background and ask for a printer on every job
          install     Add the virtual printer, make it your default, start at login
          uninstall   Undo "install"
          list        List the printers that can be chosen
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        // The executable is a GUI program, so on Windows it has to attach to the calling console.
        if (args.Length > 0 && OperatingSystem.IsWindows()) AttachConsole(-1);

        try
        {
            switch (args.FirstOrDefault())
            {
                case null:
                    return RunApp();
                case "install":
                    Installer.Install();
                    return 0;
                case "uninstall":
                    Installer.Uninstall();
                    return 0;
                case "list":
                    foreach (var printer in PrintSystem.Current.GetPrinters()) Console.WriteLine(printer);
                    return 0;
                case "-h" or "--help" or "help":
                    Console.WriteLine(Usage);
                    return 0;
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"printer-chooser: {e.Message}");
            return 1;
        }
    }

    private static int RunApp()
    {
        // Binding the port first also guarantees there is only one instance.
        using var receiver = JobReceiver.Start();
        return AppBuilder.Configure(() => new App(receiver))
            .UsePlatformDetect()
            .With(new MacOSPlatformOptions { ShowInDock = false })
            // One small dialog now and then does not justify keeping a GPU device open.
            .With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Software],
                CompositionMode = [Win32CompositionMode.RedirectionSurface],
            })
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);
}
