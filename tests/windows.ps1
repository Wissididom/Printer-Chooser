# End-to-end test for a disposable Windows VM. Run as a normal user in a desktop session,
# via windows.cmd. Expects app\printer-chooser.exe next to this script.
# The results end up in "PrinterChooserTest" on the desktop.
$ErrorActionPreference = 'Continue'
$out = Join-Path ([Environment]::GetFolderPath('Desktop')) 'PrinterChooserTest'
New-Item -ItemType Directory -Force $out | Out-Null
Start-Transcript -Force (Join-Path $out 'log.txt') | Out-Null
$script:failed = 0

function Check($name, [scriptblock]$test) {
    $ok = $false
    try { $ok = [bool](& $test) } catch { Write-Host "     $_" }
    if ($ok) { Write-Host "ok   $name" } else { Write-Host "FAIL $name"; $script:failed++ }
}
function WaitFor([scriptblock]$test, $seconds = 30) {
    $end = (Get-Date).AddSeconds($seconds)
    do { if (& $test) { return $true }; Start-Sleep -Milliseconds 250 } while ((Get-Date) -lt $end)
    return $false
}
function Run($arguments) {
    $p = Start-Process $exe -ArgumentList $arguments -PassThru -Wait
    return $p.ExitCode
}
function DefaultPrinter { (Get-CimInstance Win32_Printer -Filter 'Default=TRUE').Name }
function Screenshot($name) {
    $b = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $image = New-Object Drawing.Bitmap $b.Width, $b.Height
    $g = [Drawing.Graphics]::FromImage($image)
    $g.CopyFromScreen(0, 0, 0, 0, $image.Size)
    $image.Save((Join-Path $out $name)); $g.Dispose(); $image.Dispose()
}
Add-Type -AssemblyName System.Drawing, System.Windows.Forms, UIAutomationClient, UIAutomationTypes
$ui = [Windows.Automation.AutomationElement]
function Dialog {
    $ui::RootElement.FindFirst('Children', (New-Object Windows.Automation.PropertyCondition $ui::NameProperty, 'Choose a printer'))
}
function Child($parent, $name) {
    $parent.FindFirst('Descendants', (New-Object Windows.Automation.PropertyCondition $ui::NameProperty, $name))
}
function PrintTestPage($title) {
    # Prints to the default printer without asking, just like the applications this is meant for.
    $doc = New-Object Drawing.Printing.PrintDocument
    $doc.DocumentName = $title
    $doc.PrintController = New-Object Drawing.Printing.StandardPrintController
    $doc.add_PrintPage({ param($s, $e)
        $e.Graphics.DrawString('Printer Chooser test page', (New-Object Drawing.Font 'Arial', 24), [Drawing.Brushes]::Black, 100, 100)
        $e.Graphics.FillRectangle([Drawing.Brushes]::Red, 100, 200, 300, 100)
    })
    $doc.Print()
}

Get-CimInstance Win32_OperatingSystem | ForEach-Object { Write-Host "$($_.Caption) $($_.Version)" }
$app = Join-Path $env:LOCALAPPDATA 'PrinterChooserTest'
Copy-Item -Recurse -Force (Join-Path $PSScriptRoot 'app') $app
$exe = Join-Path $app 'printer-chooser.exe'
$target = 'Chooser Test Target'
$result = 'C:\Users\Public\chooser-target.pdf'
Remove-Item $result -ErrorAction SilentlyContinue

# A stand-in for a real printer: writes what it prints to a file. Needs one elevation prompt.
Write-Host 'Please confirm the administrator prompts (six in total).'
$setup = "Add-PrinterPort -Name '$result'; Add-Printer -Name '$target' -DriverName 'Microsoft Print To PDF' -PortName '$result'"
Start-Process powershell -Verb RunAs -Wait -ArgumentList '-NoProfile', '-Command', "`"$setup`""
Check 'stand-in printer exists' { Get-Printer -Name $target }

Check 'install succeeds' { (Run 'install') -eq 0 }
Check 'virtual printer exists' { Get-Printer -Name PrinterChooser }
Check 'virtual printer is the default' { (DefaultPrinter) -eq 'PrinterChooser' }
Check 'starts at login' { (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run').PrinterChooser -like '*printer-chooser.exe*' }

# Print before the app runs: the job has to wait and then arrive.
PrintTestPage 'Waiting job'
Start-Sleep 3
Start-Process $exe
Check 'dialog opens for a job that was waiting' { WaitFor { Dialog } 120 }
Start-Sleep 3
Screenshot 'dialog.png'
$dialog = Dialog
Check 'dialog shows the document title' { Child $dialog 'Waiting job' }
Check 'virtual printer is not offered' { -not (Child $dialog 'PrinterChooser') }
Check 'choose printer and print' {
    (Child $dialog $target).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep 1
    (Child $dialog 'Print').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $true
}
Check 'chosen printer received a PDF' { WaitFor { (Test-Path $result) -and (Get-Item $result).Length -gt 1000 } }
Check 'dialog closed' { WaitFor { -not (Dialog) } }
Start-Sleep 2
Screenshot 'after.png'
Copy-Item $result (Join-Path $out 'printed.pdf') -ErrorAction SilentlyContinue

PrintTestPage 'Second job'
Check 'dialog opens while the app is running' { WaitFor { Dialog } 60 }
Start-Sleep 2
Remove-Item $result -ErrorAction SilentlyContinue
Check 'cancel closes the dialog' {
    (Child (Dialog) 'Cancel').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    WaitFor { -not (Dialog) }
}
Start-Sleep 3
Check 'cancel prints nothing' { -not (Test-Path $result) }
Check 'print queue is empty' { WaitFor { -not (Get-PrintJob -PrinterName PrinterChooser) } }

Get-Process printer-chooser -ErrorAction SilentlyContinue | Stop-Process
Check 'uninstall succeeds' { (Run 'uninstall') -eq 0 }
Check 'virtual printer is gone' { -not (Get-Printer -Name PrinterChooser -ErrorAction SilentlyContinue) }
# Not a failure: the spooler sometimes does not let go of the port, which uninstall tolerates.
if (Get-PrinterPort -Name PrinterChooser -ErrorAction SilentlyContinue) { Write-Host 'note the port is still there' }
Check 'login entry is gone' { -not (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run').PrinterChooser }

# The same for all users, with a second user whose jobs must not show up here.
$service = Join-Path $env:ProgramFiles 'Printer Chooser\printer-chooser.exe'
$second = 'chooser-test-2'
$password = 'Cho0ser!' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$setup = "New-LocalUser -Name '$second' -Password (ConvertTo-SecureString '$password' -AsPlainText -Force)"
Start-Process powershell -Verb RunAs -Wait -ArgumentList '-NoProfile', '-Command', "`"$setup`""
Check 'service install succeeds' { (Run @('install', '--service')) -eq 0 }
Check 'service runs' { (Get-Service PrinterChooser).Status -eq 'Running' }
Check 'agent starts at every login' { (Get-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run').PrinterChooser -like '*agent' }
Start-Process $service -ArgumentList 'agent'
Check 'agent sets the default printer' { WaitFor { (DefaultPrinter) -eq 'PrinterChooser' } }

$print = "Add-Type -AssemblyName System.Drawing; `$d = New-Object Drawing.Printing.PrintDocument; " +
    "`$d.PrinterSettings.PrinterName = 'PrinterChooser'; `$d.DocumentName = 'Foreign job'; " +
    "`$d.PrintController = New-Object Drawing.Printing.StandardPrintController; " +
    "`$d.add_PrintPage({ param(`$s, `$e) `$e.Graphics.FillRectangle([Drawing.Brushes]::Red, 100, 200, 300, 100) }); `$d.Print()"
$credential = New-Object Management.Automation.PSCredential $second, (ConvertTo-SecureString $password -AsPlainText -Force)
Check 'second user can print' {
    # A file, because command lines for other users are limited to 1024 characters.
    $script = 'C:\Users\Public\chooser-print.ps1'
    Set-Content $script $print
    $p = Start-Process powershell -Credential $credential -WorkingDirectory 'C:\' -PassThru -Wait -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $script
    Remove-Item $script
    $p.ExitCode -eq 0
}
Start-Sleep 3
Check 'service takes the job' { WaitFor { -not (Get-PrintJob -PrinterName PrinterChooser) } 60 }
Check 'no dialog for the job of somebody else' { -not (WaitFor { Dialog } 8) }

PrintTestPage 'Own job'
Check 'dialog opens for my own job' { WaitFor { Dialog } 60 }
Start-Sleep 2
Screenshot 'service-dialog.png'
Check 'and it is the right one' { Child (Dialog) 'Own job' }
Check 'print through the agent' {
    (Child (Dialog) $target).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep 1
    (Child (Dialog) 'Print').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    WaitFor { (Test-Path $result) -and (Get-Item $result).Length -gt 1000 }
}
$events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PrinterChooser' } -ErrorAction SilentlyContinue)
$events | ForEach-Object { Write-Host "event: $($_.Message)" }
Check 'service knew the owner of every job' { -not ($events | Where-Object { $_.Message -like '*without a known owner*' }) }

Check 'service uninstall succeeds' { (Run 'uninstall') -eq 0 }
Check 'service is gone' { -not (Get-Service PrinterChooser -ErrorAction SilentlyContinue) }
Check 'virtual printer is gone again' { -not (Get-Printer -Name PrinterChooser -ErrorAction SilentlyContinue) }
Check 'program is gone' { -not (Test-Path $service) }
Start-Process powershell -Verb RunAs -Wait -ArgumentList '-NoProfile', '-Command', "`"Remove-LocalUser -Name '$second'`""

Write-Host "`nDone, $script:failed failed. Results: $out"
Stop-Transcript | Out-Null
exit $script:failed
