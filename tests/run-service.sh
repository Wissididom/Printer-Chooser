#!/bin/bash
# Runs service.sh in a container with systemd.
# Usage: run-service.sh <published linux build> <results directory>
set -eu
mkdir -p "$2"
app=$(realpath "$1") out=$(realpath "$2") tests=$(realpath "$(dirname "$0")")
id=$(docker run -d --rm --cgroupns=private --tmpfs /run --tmpfs /tmp:exec \
  --cap-add SYS_ADMIN --security-opt seccomp=unconfined --security-opt apparmor=unconfined \
  --security-opt writable-cgroups=true \
  -v "$app:/app:ro" -v "$tests:/t:ro" -v "$out:/out" printer-chooser-test /sbin/init)
trap 'docker stop -t 3 "$id" >/dev/null' EXIT
docker exec "$id" /t/service.sh
