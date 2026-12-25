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
# macOS may also discover the stand-in printer on the network and list it a second time.
printers=$("$exe" list)
check "list has the real printer" 'grep -qx Target <<<"$printers"'
check "list omits the virtual printer" '! grep -q PrinterChooser <<<"$printers"'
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

# The same for all users. A job of somebody else must not show up here.
service=/Library/PrinterChooser/printer-chooser
dialogs() { osascript -e "tell application \"System Events\" to get name of windows of (first process whose unix id is $app)" 2>&1; }
find "$out/spool" -type f -delete
"$exe" install --service </dev/null
check "service install succeeds" "[ $? = 0 ]"
check "service is not root" '[ "$(ps -o user= -p "$(pgrep -f "^$service service$")" | xargs)" = _lp ]'
check "property lists are valid" 'plutil -lint /Library/LaunchDaemons/printer-chooser-service.plist /Library/LaunchAgents/printer-chooser-agent.plist'
check "spool is private" "! ls /var/db/printer-chooser/spool 2>/dev/null"
"$service" agent >"$out/agent.log" 2>&1 &
app=$!
sleep 3
lp -U nobody -t "Foreign job" "$out/page.txt"
check "service holds the job of somebody else" "wait_for 'sudo find /var/db/printer-chooser/spool -name details | grep -q .'"
sleep 5
check "no dialog for it" '[[ $(dialogs) != *"Choose a printer"* ]]'
lp -t "Own job" "$out/page.txt"
check "dialog opens for my own job" "wait_for '[[ \$(dialogs) == *\"Choose a printer\"* ]]'"
sleep 2
screencapture -x "$out/service-dialog.png"
osascript -e "tell application \"System Events\"
  set frontmost of (first process whose unix id is $app) to true
  delay 1
  key code 36
end tell"
check "chosen printer receives it" "wait_for target_has_job 200"
sudo cat /var/db/printer-chooser/service.log
"$exe" uninstall </dev/null
check "service uninstall succeeds" "[ $? = 0 ]"
check "service is gone" "! pgrep -f '^$service service$'"
check "nothing left behind" '[ -z "$(ls -d /Library/PrinterChooser /var/db/printer-chooser /Library/LaunchDaemons/printer-chooser* /Library/LaunchAgents/printer-chooser* 2>/dev/null)" ]'
cat "$out/agent.log"
lpstat -t > "$out/lpstat.txt" 2>&1
exit $fail
