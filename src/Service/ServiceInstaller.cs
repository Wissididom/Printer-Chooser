using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Microsoft.Win32;
using PrinterChooser.Ipp;
using PrinterChooser.Platform;

namespace PrinterChooser.Service;

/// <summary>Sets Printer Chooser up for all users of the computer: a service, plus an agent at every login.</summary>
internal static class ServiceInstaller
{
    private const string DaemonLabel = "printer-chooser-service", AgentLabel = "printer-chooser-agent";
    private const string UnitFile = "/etc/systemd/system/printer-chooser.service";
    private const string LinuxData = "/var/lib/printer-chooser", LinuxPrivateData = "/var/lib/private/printer-chooser";
    private const string DaemonFile = $"/Library/LaunchDaemons/{DaemonLabel}.plist";
    private const string MacData = "/var/db/printer-chooser";
    private const string MacUser = "_lp"; // the account that CUPS itself uses for handling print data

    private static string AgentFile => OperatingSystem.IsMacOS()
        ? $"/Library/LaunchAgents/{AgentLabel}.plist"
        : "/etc/xdg/autostart/printer-chooser.desktop";

    /// <summary>
    /// The service runs from here, a place only administrators can write to. If it ran from the
    /// user's own folder, whoever can write there could take it over.
    /// </summary>
    private static string Target =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Printer Chooser")
        : OperatingSystem.IsMacOS() ? "/Library/PrinterChooser"
        : "/usr/local/libexec/printer-chooser";

    private static string TargetExecutable =>
        Path.Combine(Target, OperatingSystem.IsWindows() ? "printer-chooser.exe" : "printer-chooser");

    public static bool IsInstalled
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return File.Exists(OperatingSystem.IsMacOS() ? DaemonFile : UnitFile);
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceHost.WindowsName}");
            return key is not null;
        }
    }

    public static void Install()
    {
        if (OperatingSystem.IsLinux() && !Directory.Exists("/run/systemd/system"))
            throw new InvalidOperationException("installing the service needs systemd");
        Installer.RemoveAutostart(); // replaced by the agent
        if (!Environment.IsPrivilegedProcess)
        {
            RunAsAdministrator("install", "--service");
            if (!OperatingSystem.IsWindows()) return; // sudo shares this terminal, so that has been said
        }
        else if (OperatingSystem.IsWindows())
        {
            InstallWindows();
        }
        else
        {
            if (OperatingSystem.IsMacOS()) StopMacDaemon();
            else if (IsInstalled) Command.RunChecked("systemctl", "stop", "printer-chooser.service");
            RequireFreePort();
            CopyProgram();
            if (OperatingSystem.IsMacOS()) StartMacDaemon();
            else StartSystemdUnit();
            WaitUntilListening(); // CUPS queries the printer while adding it
            Command.RunChecked("lpadmin", "-p", Program.QueueName, "-E", "-D", "Printer Chooser", "-m", "everywhere",
                "-v", $"ipp://127.0.0.1:{Program.Port}/ipp/print");
            Command.RunChecked("lpadmin", "-d", Program.QueueName);
        }
        Console.WriteLine($"""
            Installed for all users. Each user is asked about their own print jobs from their next login on.
            To use it in this session right away, run: "{TargetExecutable}" agent
            """);
    }

    public static void Uninstall()
    {
        Installer.RemoveAutostart();
        if (!Environment.IsPrivilegedProcess)
        {
            RunAsAdministrator("uninstall");
            return;
        }
        if (OperatingSystem.IsWindows())
        {
            UninstallWindows();
        }
        else
        {
            if (Command.Run("lpstat", "-v", Program.QueueName).ExitCode == 0)
                Command.RunChecked("lpadmin", "-x", Program.QueueName);
            File.Delete(AgentFile);
            if (OperatingSystem.IsMacOS())
            {
                StopMacDaemon();
                File.Delete(DaemonFile);
                if (Directory.Exists(MacData)) Directory.Delete(MacData, recursive: true);
            }
            else
            {
                Command.RunChecked("systemctl", "disable", "--now", "printer-chooser.service");
                // Jobs nobody took. DynamicUser makes the first one a symbolic link to the second.
                if (Directory.Exists(LinuxData)) Directory.Delete(LinuxData, recursive: true);
                if (Directory.Exists(LinuxPrivateData)) Directory.Delete(LinuxPrivateData, recursive: true);
                File.Delete(UnitFile);
                Command.RunChecked("systemctl", "daemon-reload");
            }
            Command.Run("pkill", "-f", $"^{TargetExecutable} agent$");
        }
        RemoveProgram();
        Console.WriteLine("Uninstalled for all users.");
    }

    private static void RunAsAdministrator(params string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                if (Command.RunInteractive("sudo", [Environment.ProcessPath!, .. args])) return;
            }
            catch (Win32Exception) { } // no sudo
            throw new InvalidOperationException("this needs administrator rights and did not succeed with sudo");
        }
        using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args)
        {
            UseShellExecute = true, // required for the elevation prompt
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        })!;
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("that failed; run it from a terminal opened as administrator to see why");
    }

    private static void RequireFreePort()
    {
        try { JobReceiver.Start().Dispose(); }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"port {Program.Port} is in use; quit Printer Chooser for every user who is running it, then try again");
        }
    }

    private static void WaitUntilListening()
    {
        for (var i = 0; ; i++)
        {
            try
            {
                using var client = new TcpClient("127.0.0.1", Program.Port);
                return;
            }
            catch (SocketException) when (i < 75) { Thread.Sleep(200); }
            catch (SocketException) { throw new InvalidOperationException("the service did not start; see the system log"); }
        }
    }

    // ---- Program files ----

    /// <summary>The executable and its libraries, but not whatever else is in the same folder.</summary>
    private static IEnumerable<string> ProgramFiles(string directory) =>
        Directory.EnumerateFiles(directory).Where(file =>
            Path.GetFileName(file) is var name
            && (name.StartsWith("printer-chooser") || Path.GetExtension(name) is ".dll" or ".so" or ".dylib" or ".old")
            && Path.GetExtension(name) is not (".dbg" or ".pdb"));

    private static void CopyProgram()
    {
        var source = AppContext.BaseDirectory;
        Directory.CreateDirectory(Target);
        if (Path.TrimEndingDirectorySeparator(source) != Target)
        {
            foreach (var file in ProgramFiles(Target).ToList()) RemoveFile(file);
            foreach (var file in ProgramFiles(source))
                if (Path.GetExtension(file) != ".old") File.Copy(file, Path.Combine(Target, Path.GetFileName(file)));
        }
        if (OperatingSystem.IsWindows()) return; // inherits the permissions of Program Files

        Command.RunChecked("chown", "-R", "0:0", Target);
        Command.RunChecked("chmod", "-R", "u=rwX,go=rX", Target);
    }

    private static void RemoveProgram()
    {
        if (!Directory.Exists(Target)) return;
        foreach (var file in ProgramFiles(Target).ToList()) RemoveFile(file);
        if (!Directory.EnumerateFileSystemEntries(Target).Any()) Directory.Delete(Target);
        else Console.WriteLine($"Some files are still in use or not ours. You can delete this folder later: {Target}");
    }

    /// <summary>Windows cannot delete a running program, such as another user's agent, but it can rename it.</summary>
    private static void RemoveFile(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            if (Path.GetExtension(file) != ".old") File.Move(file, $"{file}.{Guid.NewGuid():N}.old");
        }
    }

    // ---- Linux ----

    private static void StartSystemdUnit()
    {
        File.WriteAllText(UnitFile, $"""
            [Unit]
            Description=Printer Chooser, passes print jobs to the users who printed them

            [Service]
            ExecStart={TargetExecutable} service
            Restart=always
            RestartSec=2
            {(PaperLocale is { } locale ? $"Environment=LANG={locale}" : "")}
            DynamicUser=yes
            RuntimeDirectory=printer-chooser
            StateDirectory=printer-chooser
            StateDirectoryMode=0700
            CapabilityBoundingSet=
            ProtectHome=yes
            PrivateDevices=yes
            ProtectKernelTunables=yes
            ProtectKernelModules=yes
            ProtectControlGroups=yes
            RestrictNamespaces=yes
            RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK

            [Install]
            WantedBy=multi-user.target

            """);
        Directory.CreateDirectory(Path.GetDirectoryName(AgentFile)!);
        File.WriteAllText(AgentFile, $"""
            [Desktop Entry]
            Type=Application
            Name=Printer Chooser
            Comment=Asks for a printer on every print job
            Exec={TargetExecutable} agent

            """);
        Command.RunChecked("chmod", "644", UnitFile, AgentFile);
        Command.RunChecked("systemctl", "daemon-reload");
        Command.RunChecked("systemctl", "enable", "printer-chooser.service");
        Command.RunChecked("systemctl", "restart", "printer-chooser.service");
    }

    /// <summary>The service has no locale of its own to tell the default paper size from.</summary>
    private static string? PaperLocale =>
        IppReceiver.PaperLocale is { Length: > 0 } locale && locale.All(c => char.IsAsciiLetterOrDigit(c) || "_.@-".Contains(c))
            ? locale : null;

    // ---- macOS ----

    private static void StartMacDaemon()
    {
        Directory.CreateDirectory(MacData);
        Command.RunChecked("chown", MacUser, MacData);
        Command.RunChecked("chmod", "755", MacData); // everyone has to reach the socket; the spool in it is private

        var locale = PaperLocale is { } value
            ? $"<key>EnvironmentVariables</key><dict><key>LANG</key><string>{value}</string></dict>" : "";
        File.WriteAllText(DaemonFile, PropertyList(DaemonLabel, "service", $"""
            <key>UserName</key><string>{MacUser}</string>
              <key>KeepAlive</key><true/>
              <key>StandardErrorPath</key><string>{MacData}/service.log</string>
              {locale}
            """));
        File.WriteAllText(AgentFile, PropertyList(AgentLabel, "agent", "<key>RunAtLoad</key><true/>"));
        foreach (var file in (string[])[DaemonFile, AgentFile])
        {
            Command.RunChecked("chown", "0:0", file);
            Command.RunChecked("chmod", "644", file);
        }
        Command.RunChecked("launchctl", "bootstrap", "system", DaemonFile);
    }

    private static void StopMacDaemon()
    {
        Command.Run("launchctl", "bootout", $"system/{DaemonLabel}"); // fails if it is not loaded
        for (var i = 0; i < 50 && Command.Run("launchctl", "print", $"system/{DaemonLabel}").ExitCode == 0; i++)
            Thread.Sleep(200);
    }

    private static string PropertyList(string label, string command, string more) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
          <key>Label</key><string>{label}</string>
          <key>ProgramArguments</key><array><string>{SecurityElement.Escape(TargetExecutable)}</string><string>{command}</string></array>
          {more}
        </dict></plist>

        """;

    // ---- Windows ----

    [SupportedOSPlatform("windows")]
    private static void InstallWindows()
    {
        const string name = ServiceHost.WindowsName;
        RunScript($"if (Get-Service -Name '{name}' -ErrorAction SilentlyContinue) {{ Stop-Service -Name '{name}' -Force }}");
        RequireFreePort();
        CopyProgram();
        // The service needs to see other users' print jobs, hence the SYSTEM account, but it can
        // do without nearly all of its privileges.
        RunScript($$"""
            {{Installer.AddPrinterScript}}
            if (-not [Diagnostics.EventLog]::SourceExists('{{name}}')) { New-EventLog -LogName Application -Source '{{name}}' }
            $command = '"{{TargetExecutable}}" service'
            if (-not (Get-Service -Name '{{name}}' -ErrorAction SilentlyContinue)) {
              New-Service -Name '{{name}}' -DisplayName 'Printer Chooser' -BinaryPathName $command -StartupType Automatic -DependsOn Spooler `
                -Description 'Passes print jobs to the users who printed them.' | Out-Null
            }
            sc.exe failure '{{name}}' reset= 3600 actions= restart/2000/restart/2000/restart/30000 | Out-Null
            if ($LASTEXITCODE) { throw 'setting the recovery options failed' }
            sc.exe privs '{{name}}' SeChangeNotifyPrivilege/SeImpersonatePrivilege | Out-Null
            if ($LASTEXITCODE) { throw 'limiting the privileges failed' }
            Start-Service -Name '{{name}}'
            """);
        WaitUntilListening();
        using var key = Registry.LocalMachine.CreateSubKey(Installer.RunKey);
        key.SetValue(Program.QueueName, $"\"{TargetExecutable}\" agent");
    }

    [SupportedOSPlatform("windows")]
    private static void UninstallWindows()
    {
        const string name = ServiceHost.WindowsName;
        using (var key = Registry.LocalMachine.CreateSubKey(Installer.RunKey))
            key.DeleteValue(Program.QueueName, throwOnMissingValue: false);
        RunScript($$"""
            Stop-Service -Name '{{name}}' -Force
            Get-Process -Name printer-chooser -ErrorAction SilentlyContinue |
              Where-Object { $_.Path -eq '{{TargetExecutable}}' -and $_.Id -ne {{Environment.ProcessId}} } | Stop-Process -Force
            {{Installer.RemovePrinterScript}}
            if ([Diagnostics.EventLog]::SourceExists('{{name}}')) { Remove-EventLog -Source '{{name}}' }
            $jobs = "$env:SystemRoot\System32\config\systemprofile\AppData\Local\PrinterChooser"
            if (Test-Path $jobs) { Remove-Item -Recurse -Force $jobs }
            # Last, so that uninstalling can be repeated if something above fails.
            sc.exe delete '{{name}}' | Out-Null
            if ($LASTEXITCODE) { throw 'removing the service failed' }
            """);
        Installer.ReportLeftoverPort();
    }

    [SupportedOSPlatform("windows")]
    private static void RunScript(string script)
    {
        script = $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            try {
            {{script}}
            } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }
            exit 0
            """;
        Command.RunChecked("powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
    }

    /// <summary>
    /// The default printer is a per-user setting on Windows, so every agent has to see to it, but
    /// only once per installation: afterwards the user may have picked another one on purpose.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void MakeDefaultOnce()
    {
        var installation = Directory.GetCreationTimeUtc(AppContext.BaseDirectory).Ticks.ToString();
        var marker = Path.Combine(Program.ConfigDirectory, "printer-chooser", "default-set");
        try
        {
            if (File.Exists(marker) && File.ReadAllText(marker) == installation) return;
            Installer.MakeDefaultWindows();
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, installation);
        }
        catch (Exception e)
        {
            Log.Write($"could not set the default printer: {e.Message}"); // still useful without
        }
    }
}
