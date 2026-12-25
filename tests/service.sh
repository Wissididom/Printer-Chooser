#!/bin/bash
# Tests "install --service" with two users. Runs as root inside the container from
# tests/Dockerfile, which has to be started with systemd; see tests/run-service.sh.
# /app = published linux build, /out = results.
set -u
fail=0
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi; }
wait_for() { for _ in $(seq 100); do eval "$1" >/dev/null 2>&1 && return 0; sleep 0.1; done; return 1; }
as() { local user=$1; shift; sudo -u "$user" HOME="/home/$user" LANG=C.UTF-8 "$@"; }
window() { DISPLAY=:$1 xdotool search --onlyvisible --name '^Choose a printer$'; }
key() { sleep 1.5; DISPLAY=:$1 xdotool key "$2"; }
exe=/usr/local/libexec/printer-chooser/printer-chooser
agent() { as "$1" DISPLAY=":$2" $exe agent 2>>"/out/agent-$1-$2.log" & }
stop_agents() { pkill -f "^$exe agent$"; wait_for "! pgrep -f '^$exe agent$'"; }
captured=/var/spool/cups/tmp/captured-Kitchen
held() { find /var/lib/printer-chooser/spool/ -name details | wc -l; }
pdf=/usr/share/cups/data/default-testpage.pdf

wait_for 'lpstat -r | grep -q "is running"'
useradd -m bob
for d in 9 10 11; do
  Xvfb :$d -screen 0 1000x800x24 >/dev/null 2>&1 &
  wait_for "DISPLAY=:$d xdotool getdisplaygeometry"
  DISPLAY=:$d openbox >/dev/null 2>&1 &
done
cat > /usr/lib/cups/backend/capture <<'B'
#!/bin/bash
[ $# = 0 ] && exit 0
n="/var/spool/cups/tmp/captured-$PRINTER"
cat "${6:-/dev/stdin}" > "$n.data"
printf '%s\n' "title=$3" "user=$2" > "$n.args"
B
chmod 700 /usr/lib/cups/backend/capture
lpadmin -p Kitchen -E -v capture:/x -m drv:///sample.drv/generic.ppd 2>/dev/null

as tester /app/printer-chooser install --service; check "install" "[ $? = 0 ]"
check "service runs" 'systemctl is-active -q printer-chooser'
check "service is enabled" 'systemctl is-enabled -q printer-chooser'
check "service is not root" '[ "$(ps -o user= -p "$(systemctl show -P MainPID printer-chooser)")" != root ]'
check "program belongs to root" '[ -z "$(find ${exe%/*} ! -user root -o -perm /022)" ]'
check "spool is private" '! as bob ls /var/lib/printer-chooser/spool 2>/dev/null'
check "virtual printer is everyone's default" 'as bob lpstat -d | grep -q PrinterChooser'
check "personal install is refused" '! as bob /app/printer-chooser install 2>/dev/null'

# A job waits for its owner, and nobody else is asked about it.
agent tester 9
as bob lp -t "of bob" $pdf; as tester lp -U nosuchuser -t "of nobody" $pdf
check "jobs are held" 'wait_for "[ \$(held) = 2 ]"'
sleep 2; check "no dialog for others" '! window 9'
systemctl restart printer-chooser; sleep 1
check "held jobs survive a restart" '[ "$(held)" = 2 ]'
agent bob 10
check "owner gets the dialog" 'wait_for "window 10"'
check "still no dialog for others" '! window 9'
stop_agents
check "undecided job stays" '[ "$(held)" = 2 ]'

# Both users at once.
agent tester 9; agent bob 10
check "undecided job returns" 'wait_for "window 10"'
as tester lp -t "of tester" $pdf
check "second user gets a dialog too" 'wait_for "window 9"'
sleep 1.5; DISPLAY=:9 import -window root /out/service-dialog.png
key 10 Return
check "first job is printed" 'wait_for "grep -qx \"title=of bob\" $captured.args"'
check "printed as its owner" 'grep -qx user=bob $captured.args'
check "document is intact" '[ $(stat -c %s $captured.data) -gt 1000 ]'

# Losing the service while a dialog is open.
systemctl restart printer-chooser; sleep 5
key 9 Return
check "job is printed after a restart" 'wait_for "grep -qx \"title=of tester\" $captured.args"'
sleep 5; check "and not offered twice" '! window 9'
check "finished jobs are gone" '[ "$(held)" = 1 ]'

# The newest session gets the dialog.
agent tester 11; sleep 1.5
as tester lp -t "newest" $pdf
check "newest session is asked" 'wait_for "window 11"'
check "older session is not" '! window 9'
key 11 Escape
check "canceled job is gone" 'wait_for "[ \$(held) = 1 ]"'

as tester /app/printer-chooser install --service; check "installing again" "[ $? = 0 ]"
as tester $exe uninstall; check "uninstall" "[ $? = 0 ]"
check "queue removed" '! lpstat -v PrinterChooser 2>/dev/null'
check "nothing left behind" '[ -z "$(ls -d ${exe%/*} /etc/xdg/autostart/printer-chooser.desktop /etc/systemd/system/printer-chooser.service /var/lib/printer-chooser /var/lib/private/printer-chooser /run/printer-chooser 2>/dev/null)" ]'
check "agents stopped" '! pgrep -f "^$exe agent$"'
journalctl -u printer-chooser --no-pager -o cat > /out/service.log 2>&1
cat /out/agent-*.log
exit $fail
