#!/bin/bash
# Real-process rehearsal of the post-update health check and automatic rollback, on Linux, with synthetic builds. Not a Windows test.
#   usage: scenario.sh <healthy|settings|nofiles> <work dir>
# <work dir> must contain v1/ and v2/ = builds of the two agent projects with different versions, e.g.
#   for v in 1.0.0 2.0.0; do for p in LabelPrinter.Agent LabelPrinter.Agent.Background; do
#     dotnet build src/$p -c Release --no-restore -p:Version=$v -o <work dir>/v${v%%.*}; done; done
# Scenarios (the "new version" is installed over the old one by a stand-in installer process):
#   healthy  the new version runs and proves itself             -> guard exits Healthy, backup removed, new version stays
#   settings the new version cannot read its settings           -> guard rolls back, files byte-identical to v1, v2 never offered again
#   nofiles  a file of the new version is missing (never starts) -> guard rolls back after its deadline (about 6 minutes)
# Linux has no named stop event, so the guard's last-resort "end the process" path is what stops the agent here; on Windows it is graceful.
set -u
N=${1:?scenario}; E=$(cd "${2:?work dir}" && pwd); HERE=$(cd "$(dirname "$0")" && pwd); R=$E/run-$N
export LPAGENT_DEV_INSECURE=1 LPAGENT_DATA_DIR=$R/data
mkdir -p "$E/tools"; [ -x "$E/tools/fake-installer" ] || cp /bin/sleep "$E/tools/fake-installer"
pkill -f LabelPrinterAgentBg 2>/dev/null; sleep 1
rm -rf "$R"; mkdir -p "$R/app" "$R/data/update"; cp -a "$E/v1/." "$R/app/"; echo "uninstaller of the installer" > "$R/app/unins000.exe"
(cd "$R/app" && sha256sum $(find . -type f ! -name 'unins*' | sort)) > "$R/v1.sha256"
python3 -I "$HERE/make-transaction.py" "$R/app" "$R/data" 1.0.0 2.0.0
(cd "$R/app" && nohup ./LabelPrinterAgentBg --background > "$R/old-agent.out" 2>&1 &)          # the old program is running
sleep 3
(cd "$R/data/update/backup-1.0.0/files" && nohup dotnet LabelPrinterAgent.dll update-guard --data-dir "$R/data" > "$R/guard.out" 2>&1 &)  # the guard = the OLD program
sleep 1
( "$E/tools/fake-installer" 4                                                                     # the installer: busy, stops the old agent, replaces files, starts the new one
  pkill -f "LabelPrinterAgentBg --background"; sleep 1
  cp -a "$E/v2/." "$R/app/"
  [ "$N" = settings ] && echo '{ not json' > "$R/data/settings.json"
  [ "$N" = nofiles ] && rm -f "$R/app/LabelPrinter.Agent.Core.dll"
  cd "$R/app" && nohup ./LabelPrinterAgentBg --background > "$R/new-agent.out" 2>&1 &
) > "$R/installer.out" 2>&1 &
for i in $(seq 1 540); do pgrep -f "update-guard --data-dir $R/data" > /dev/null || break; sleep 1; done
echo "scenario $N: the guard ran about ${i}s"
echo "state:  $(python3 -I -c "import json;t=json.load(open('$R/data/update/transaction.json'));print(t['State'], t.get('Reason') or '')")"
echo "log:";  sed 's/^/  /' "$R/data/update-guard.log"
echo "files == v1: $( (cd "$R/app" && sha256sum -c "$R/v1.sha256" 2>&1 | grep -vc ': OK$') ) differing; version now $(cd "$R/app" && ./LabelPrinterAgent version 2>/dev/null)"
