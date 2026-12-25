using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Text;
using Microsoft.Win32;
using System.Runtime.Versioning;
using PrinterChooser.Service;

namespace PrinterChooser.Platform;

/// <summary>Registers the virtual printer with the system and starts the app at login.</summary>
internal static class Installer
{
    private static string Executable => Environment.ProcessPath!;
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static void Install()
    {
        if (ServiceInstaller.IsInstalled)
            throw new InvalidOperationException("already installed as a service for all users; uninstall that first");
        if (OperatingSystem.IsWindows()) InstallWindows();
        else InstallCups();
        Console.WriteLine($"""
            Installed: "{Program.QueueName}" is now your default printer.
            Printer Chooser starts at your next login. To use it right away, run: {Executable}
            """);
    }

    public static void Uninstall()
    {
        if (OperatingSystem.IsWindows()) UninstallWindows();
        else UninstallCups();
        Console.WriteLine("Uninstalled. Pick a new default printer in your system settings if you need one.");
    }

    /// <summary>Stops starting the app at this user's login.</summary>
    public static void RemoveAutostart()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            key.DeleteValue(Program.QueueName, throwOnMissingValue: false);
        }
        else if (File.Exists(AutostartFile))
        {
            File.Delete(AutostartFile);
        }
    }

    // ---- Linux and macOS ----

    private static string AutostartFile => OperatingSystem.IsMacOS()
        ? Path.Combine(Home, "Library/LaunchAgents/printer-chooser.plist")
        : Path.Combine(Program.ConfigDirectory, "autostart/printer-chooser.desktop");

    private static void InstallCups()
    {
        if (Environment.UserName == "root")
            throw new InvalidOperationException("run this as your normal user; it asks for a password if it needs one");

        // CUPS queries the printer while adding it, so it has to be reachable now.
        JobReceiver? receiver = null;
        try { receiver = JobReceiver.Start(); }
        catch (InvalidOperationException) { /* already running, which is just as good */ }

        using (receiver)
        {
            if (!Admin("lpadmin", "-p", Program.QueueName, "-E", "-D", "Printer Chooser", "-m", "everywhere",
                    "-v", $"ipp://127.0.0.1:{Program.Port}/ipp/print"))
                throw new InvalidOperationException("adding the printer failed");
        }
        // Per-user default: needs no privileges and leaves other users alone.
        Command.RunChecked("lpoptions", "-d", Program.QueueName);

        Directory.CreateDirectory(Path.GetDirectoryName(AutostartFile)!);
        File.WriteAllText(AutostartFile, OperatingSystem.IsMacOS()
            ? $"""
              <?xml version="1.0" encoding="UTF-8"?>
              <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
              <plist version="1.0"><dict>
                <key>Label</key><string>printer-chooser</string>
                <key>ProgramArguments</key><array><string>{SecurityElement.Escape(Executable)}</string></array>
                <key>RunAtLoad</key><true/>
              </dict></plist>

              """
            : $"""
              [Desktop Entry]
              Type=Application
              Name=Printer Chooser
              Comment=Asks for a printer on every print job
              Exec="{EscapeExec(Executable)}"

              """);
    }

    private static void UninstallCups()
    {
        if (Command.Run("lpstat", "-v", Program.QueueName).ExitCode == 0 && !Admin("lpadmin", "-x", Program.QueueName))
            throw new InvalidOperationException("removing the printer failed");
        RemoveAutostart();
    }

    /// <summary>Tries as the current user first; members of the CUPS admin group need nothing more.</summary>
    private static bool Admin(string file, params string[] args)
    {
        if (Command.RunInteractive(file, args)) return true;
        Console.WriteLine($"{file} was not permitted or failed; trying again with sudo.");
        try { return Command.RunInteractive("sudo", [file, .. args]); }
        catch (Win32Exception) { return false; } // no sudo
    }

    /// <summary>Quoting rules of the Desktop Entry specification for Exec.</summary>
    private static string EscapeExec(string path)
    {
        var result = new StringBuilder();
        foreach (var c in path)
            result.Append(c switch
            {
                '\\' => @"\\\\",
                '"' or '`' or '$' => $@"\\{c}",
                '%' => "%%",
                _ => c.ToString(),
            });
        return result.ToString();
    }

    // ---- Windows ----

    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string WindowsKey = @"Software\Microsoft\Windows NT\CurrentVersion\Windows";

    public static readonly string AddPrinterScript = $$"""
        $name = '{{Program.QueueName}}'
        if (-not (Get-PrinterPort -Name $name -ErrorAction SilentlyContinue)) {
          Add-PrinterPort -Name $name -PrinterHostAddress '127.0.0.1' -PortNumber {{Program.Port}}
        }
        if (-not (Get-Printer -Name $name -ErrorAction SilentlyContinue)) {
          Add-Printer -Name $name -DriverName 'Microsoft Print To PDF' -PortName $name
        }
        """;

    public static readonly string RemovePrinterScript = $$"""
        $name = '{{Program.QueueName}}'
        if (Get-Printer -Name $name -ErrorAction SilentlyContinue) { Remove-Printer -Name $name }
        if (Get-PrinterPort -Name $name -ErrorAction SilentlyContinue) {
          # The spooler may hold on to the port for a while. Without a printer it does no harm.
          for ($i = 0; ; $i++) {
            try { Remove-PrinterPort -Name $name; break } catch { if ($i -ge 10) { break }; Start-Sleep 1 }
          }
        }
        """;

    [SupportedOSPlatform("windows")]
    private static void InstallWindows()
    {
        RunElevated($$"""
            $ErrorActionPreference = 'Stop'
            try {
            {{AddPrinterScript}}
            } catch { exit 1 }
            """, "adding the printer failed; is the Windows feature \"Microsoft Print to PDF\" turned on?");

        MakeDefaultWindows();
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        key.SetValue(Program.QueueName, $"\"{Executable}\"");
    }

    [SupportedOSPlatform("windows")]
    public static void MakeDefaultWindows()
    {
        // Otherwise Windows makes the last used printer the default.
        using (var key = Registry.CurrentUser.CreateSubKey(WindowsKey)) key.SetValue("LegacyDefaultPrinterMode", 1);
        WindowsPrintSystem.SetDefault(Program.QueueName);
    }

    [SupportedOSPlatform("windows")]
    private static void UninstallWindows()
    {
        RunElevated($$"""
            $ErrorActionPreference = 'Stop'
            try {
            {{RemovePrinterScript}}
            } catch { exit 1 }
            """, "removing the printer failed");
        ReportLeftoverPort();
        RemoveAutostart();
    }

    [SupportedOSPlatform("windows")]
    public static void ReportLeftoverPort()
    {
        using var port = Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Control\Print\Monitors\Standard TCP/IP Port\Ports\{Program.QueueName}");
        if (port is not null)
            Console.WriteLine($"Windows is still holding on to the unused printer port \"{Program.QueueName}\". It does no harm.");
    }

    private static void RunElevated(string script, string failure)
    {
        // Without an explicit exit code, an error that the script has handled can still count as a failure.
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script + "\nexit 0"));
        using var process = Process.Start(new ProcessStartInfo("powershell.exe",
            $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}")
        {
            UseShellExecute = true, // required for the elevation prompt
            Verb = "runas",
        })!;
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException(failure);
    }
}
