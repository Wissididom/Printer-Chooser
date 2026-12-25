#!/bin/bash
# End-to-end test for a disposable Mac, such as a CI runner. Needs sudo without a password.
# Usage: macos.sh <path to printer-chooser> <results directory>
set -u
exe=$1 out=$2 fail=0
mkdir -p "$out/spool"
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi; }
wait_for() { for _ in $(seq "${2:-150}"); do eval "$1" >/dev/null 2>&1 && return 0; sleep 0.2; done; return 1; }
target_has_job() { find "$out/spool" -type f -size +0 | grep -q .; }

sw_vers
# The stand-in for a real printer: Apple's IPP sample server, which keeps what it receives.
ippeveprinter -p 8631 -k -d "$out/spool" -f application/pdf,image/urf,image/pwg-raster "Test Target" >"$out/target.log" 2>&1 &
target=$!
trap 'kill $target $app 2>/dev/null' EXIT
app=
check "stand-in printer runs" "wait_for 'nc -z localhost 8631'"
sudo lpadmin -p Target -E -v ipp://localhost:8631/ipp/print -m everywhere
check "stand-in printer exists" "lpstat -e | grep -qx Target"

"$exe" install </dev/null
check "install succeeds" "[ $? = 0 ]"
check "virtual printer is the default" "lpstat -d | grep -q PrinterChooser"
check "list omits the virtual printer" '[ "$("$exe" list)" = Target ]'
check "launch agent is valid" 'plutil -lint ~/Library/LaunchAgents/printer-chooser.plist'

"$exe" >"$out/app.log" 2>&1 &
app=$!
check "app listens" "wait_for 'nc -z 127.0.0.1 8639'"
echo "Printer Chooser test page" > "$out/page.txt"
lp -t "Test job" "$out/page.txt"
check "job leaves the virtual queue" "wait_for '! lpstat -o PrinterChooser | grep -q .'"
sleep 5
screencapture -x "$out/dialog.png"
check "app is still running" "kill -0 $app"
windows=$(osascript -e "tell application \"System Events\" to get name of windows of (first process whose unix id is $app)" 2>&1)
echo "windows: $windows"
check "dialog opens" '[[ $windows == *"Choose a printer"* ]]'

osascript -e "tell application \"System Events\"
  set frontmost of (first process whose unix id is $app) to true
  delay 1
  key code 36
end tell"
check "chosen printer receives the job" "wait_for target_has_job 200"
screencapture -x "$out/after.png"

kill $app
"$exe" uninstall </dev/null
check "uninstall succeeds" "[ $? = 0 ]"
check "virtual printer is gone" "! lpstat -e | grep -q PrinterChooser"
check "launch agent is gone" "[ ! -e ~/Library/LaunchAgents/printer-chooser.plist ]"
cat "$out/app.log"
lpstat -t > "$out/lpstat.txt" 2>&1
exit $fail
