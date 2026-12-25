using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using PrinterChooser.Platform;
using PrinterChooser.Service;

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
          uninstall   Undo "install", with or without --service
          list        List the printers that can be chosen

        For computers that several people use at the same time:

          install --service   Set up a system service for all users; needs administrator rights
          agent               Ask about this user's jobs; starts at login
          service             The service itself, started by the system
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        // The executable is a GUI program, so on Windows it has to attach to the calling console.
        if (args.Length > 0 && args[0] is not ("agent" or "service") && OperatingSystem.IsWindows()) AttachConsole(-1);

        try
        {
            switch (args.FirstOrDefault())
            {
                case null:
                    return RunApp(JobReceiver.Start());
                case "agent":
                    if (OperatingSystem.IsWindows()) ServiceInstaller.MakeDefaultOnce();
                    return RunApp(new AgentReceiver());
                case "service":
                    return ServiceHost.Run();
                case "install" when args is [_, "--service"]:
                    ServiceInstaller.Install();
                    return 0;
                case "install" when args.Length == 1:
                    Installer.Install();
                    return 0;
                case "uninstall":
                    if (ServiceInstaller.IsInstalled) ServiceInstaller.Uninstall();
                    else Installer.Uninstall();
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

    /// <param name="listener">Already listening, which guarantees that there is only one instance.</param>
    private static int RunApp(JobReceiver listener)
    {
        using var receiver = listener;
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
