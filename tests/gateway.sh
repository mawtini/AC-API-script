#!/bin/bash
# Tests AutoCountGateway and the service part of AutoCountReports, with AutoCount, Google and the
# bridge replaced by fakes. Needs mono (mcs) and python3.
set -euo pipefail
cd "$(dirname "$0")/.."
W=$(mktemp -d); P=${PORT:-28770}
PIDS=()
trap 'kill "${PIDS[@]}" 2>/dev/null || true; wait; rm -rf "$W"' EXIT
key() { python3 -c 'import secrets;print(secrets.token_hex(24))'; }
export URL=http://localhost:$P REPORTS=http://localhost:$((P + 1)) BRIDGE_PORT=$((P + 2)) GOOGLE_PORT=$((P + 3)) BRIDGE_KEY=$(key) REPORTS_KEY=$(key) FOLDER=$W
R="-r:System.ServiceProcess.dll -r:System.Web.Extensions.dll"
mcs -langversion:5 -warnaserror -out:$W/AutoCountGateway.exe $R src/Common.cs src/AutoCountGateway.cs &
mcs -langversion:5 -warnaserror -out:$W/AutoCountReports.exe $R -r:System.Windows.Forms.dll src/Common.cs src/AutoCountReports.cs tests/fake/FakeEngine.cs
wait $!
mkdir $W/ac; touch $W/ac/AutoCount.MainEntry.dll; echo $W/ac > $W/autocount-folder.txt
cp agent-guide.txt hidden-reports.txt $W/; echo "secret margin" >> $W/hidden-reports.txt
sed -e "s#^ListenOn.*#ListenOn = $REPORTS/#" -e "s#^ApiKey.*#ApiKey = $REPORTS_KEY#" -e 's#CHANGE_ME#test#' reports.ini.example > $W/reports.ini
sed -e "s#^ListenOn.*#ListenOn = $URL/#" -e 's#^PublicUrl.*#PublicUrl = https://ac.example.com/#' -e 's#^GoogleClientId.*#GoogleClientId = our-client#' \
  -e 's#^AllowedUsers.*#AllowedUsers = other@example.com, Boss@example.com#' -e "s#^BridgeUrl.*#BridgeUrl = http://localhost:$BRIDGE_PORT/#" -e "s#^BridgeKey.*#BridgeKey = $BRIDGE_KEY#" \
  -e "s#^ReportsUrl.*#ReportsUrl = $REPORTS/#" -e "s#^ReportsKey.*#ReportsKey = $REPORTS_KEY#" -e 's#^WaitSeconds.*#WaitSeconds = 2#' gateway.ini.example > $W/gateway.ini
echo "TokenCheckUrl = http://localhost:$GOOGLE_PORT/" >> $W/gateway.ini

mono $W/AutoCountReports.exe make "Aging 6 Months" --to 2026-01-31 > $W/out; grep -q 'As at 2026-01-31' $W/out
grep -q x $W/logout.txt || { echo "FAIL worker did not log out"; exit 1; }
if mono $W/AutoCountReports.exe make Budget --bogus 1 2>/dev/null; then echo "FAIL bad option accepted"; exit 1; fi
mono $W/AutoCountReports.exe test-all > $W/out
grep -q '"Crash","Test","FAILED"' $W/test-results.csv; grep -q '"Empty","Test","NO DATA"' $W/test-results.csv
grep -q '"Invoice (Plain) ""A""","Invoice Document","OK"' $W/test-results.csv; grep -q '"Budget","Budget","ONLY IN AUTOCOUNT"' $W/test-results.csv
mono $W/AutoCountReports.exe test-all > $W/out; grep -q '^1/5 ' $W/out || { echo "FAIL second run should skip the 4 that passed"; cat $W/out; exit 1; }
echo "ok command line and test-all"

python3 tests/fake/servers.py & PIDS+=($!)
mono $W/AutoCountReports.exe & PIDS+=($!)
mono $W/AutoCountGateway.exe & PIDS+=($!)
for i in $(seq 40); do curl -s -o /dev/null $URL/ && curl -s -o /dev/null $REPORTS/ && curl -s -o /dev/null http://localhost:$BRIDGE_PORT/ && break; sleep .25; done
mono $W/AutoCountGateway.exe --check
python3 tests/check_gateway.py
if grep -rqE "$BRIDGE_KEY|$REPORTS_KEY|access_token|\bgood\b" $W/logs; then echo "FAIL secret in log"; exit 1; fi
echo "GATEWAY PASSED"
