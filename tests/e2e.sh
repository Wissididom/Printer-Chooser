#!/bin/bash
# Runs inside the container from tests/Dockerfile, as root.
# /app = published linux build, /out = results. Usage: e2e.sh flow|ipp
set -u
fail=0
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi; }
wait_for() { for _ in $(seq 100); do eval "$1" >/dev/null 2>&1 && return 0; sleep 0.1; done; return 1; }
as() { sudo -u tester DISPLAY=:9 HOME=/home/tester LANG=C.UTF-8 "$@"; }
window() { xdotool search --onlyvisible --name '^Choose a printer$'; }

export DISPLAY=:9
Xvfb :9 -screen 0 1000x800x24 >/dev/null 2>&1 &
wait_for 'xdotool getdisplaygeometry'
openbox >/dev/null 2>&1 &

# A backend that records what a real printer would have received.
cat > /usr/lib/cups/backend/capture <<'B'
#!/bin/bash
[ $# = 0 ] && exit 0
n="/var/spool/cups/tmp/captured-$PRINTER"
cat "${6:-/dev/stdin}" > "$n.data"
printf '%s\n' "title=$3" "copies=$4" "options=$5" > "$n.args"
B
chmod 700 /usr/lib/cups/backend/capture
cupsd; wait_for 'lpstat -r | grep -q "is running"'
for p in Kitchen Office; do lpadmin -p $p -E -v capture:/x -m drv:///sample.drv/generic.ppd 2>/dev/null; done

pdf=/usr/share/cups/data/default-testpage.pdf

if [ "$1" = ipp ]; then
  as /app/printer-chooser 2>/out/ipp-app.log & 
  wait_for 'ipptool -q ipp://127.0.0.1:8639/ipp/print get-printer-attributes.test'
  # Debian does not ship the sample documents that the suite refers to.
  for d in document-a4 document-letter onepage-a4 onepage-letter; do
    cp $pdf /usr/share/cups/ipptool/$d.pdf; gzip -c $pdf > /usr/share/cups/ipptool/$d.pdf.gz
  done
  ipptool -tI -f $pdf ipp://127.0.0.1:8639/ipp/print ipp-1.1.test > /out/ipp-1.1.txt 2>&1
  grep -E '\[(PASS|FAIL|SKIP)\]' /out/ipp-1.1.txt | grep -oE 'PASS|FAIL|SKIP' | sort | uniq -c
  grep -A8 FAIL /out/ipp-1.1.txt | head -60
  exec 3<>/dev/tcp/127.0.0.1/8639
  printf 'GET / HTTP/1.1\r\nHost: 127.0.0.1:8639\r\nConnection: close\r\n\r\n' >&3
  read -r -t 5 reply <&3; echo "GET reply: $reply"
  check "GET is rejected" '[[ $reply == *" 400 "* ]]'
  check "second instance refuses to start" '! as /app/printer-chooser 2>/dev/null'
  exit $fail
fi

as /app/printer-chooser install; check "install" "[ $? = 0 ]"
cat /home/tester/.config/autostart/printer-chooser.desktop
check "virtual printer is the default" 'as lpstat -d | grep -q "PrinterChooser"'
check "list omits the virtual printer" '[ "$(as /app/printer-chooser list | xargs)" = "Kitchen Office" ]'

as /app/printer-chooser 2>/out/flow-app.log &
wait_for 'ipptool -q ipp://127.0.0.1:8639/ipp/print get-printer-attributes.test'

# 1: job options reach the dialog and the chosen printer
as lp -n 3 -o sides=two-sided-long-edge -t 'Größe & "Test"' $pdf
check "dialog opens" "wait_for window"
sleep 1.5; import -window root /out/dialog.png
xdotool key Down; sleep 0.3; xdotool key Return
check "job reaches Office" 'wait_for "[ -s /var/spool/cups/tmp/captured-Office.args ]"'
cat /var/spool/cups/tmp/captured-Office.args
check "title kept" 'grep -qF "title=Größe & \"Test\"" /var/spool/cups/tmp/captured-Office.args'
check "three copies" 'grep -q "^copies=3$" /var/spool/cups/tmp/captured-Office.args'
check "duplex kept" 'grep -q "two-sided-long-edge" /var/spool/cups/tmp/captured-Office.args'
check "document has content" '[ $(stat -c %s /var/spool/cups/tmp/captured-Office.data) -gt 1000 ]'
check "dialog closed" 'wait_for "! window"'
check "choice remembered" '[ "$(cat /home/tester/.config/printer-chooser/last-printer)" = Office ]'

# 2: two more jobs queue up; the last printer is preselected; Escape cancels
rm -f /var/spool/cups/tmp/captured-*
as lp -t second $pdf; as lp -t third /etc/passwd
check "second dialog" "wait_for window"
sleep 1.5; import -window root /out/dialog2.png
xdotool key Escape; sleep 1.5
check "cancel prints nothing" '! ls /var/spool/cups/tmp/captured-* 2>/dev/null'
check "third dialog (text file)" "wait_for window"
xdotool key Return
check "preselected printer used" 'wait_for "grep -q title=third /var/spool/cups/tmp/captured-Office.args"'
check "temporary files removed" 'wait_for "! ls -d /tmp/printer-chooser-*"'

pkill -x printer-chooser
as /app/printer-chooser uninstall; check "uninstall" "[ $? = 0 ]"
check "queue removed" '! lpstat -v PrinterChooser 2>/dev/null'
check "autostart removed" '[ ! -e /home/tester/.config/autostart/printer-chooser.desktop ]'
cat /out/flow-app.log
exit $fail
