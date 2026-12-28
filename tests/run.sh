#!/bin/bash
# Tests the bridge against a throwaway SQL Server. Needs docker, mono (mcs) and python3.
set -euo pipefail
cd "$(dirname "$0")/.."
W=$(mktemp -d); NAME=acbridge-test-$$; PORT=${PORT:-18765}; SQLPORT=${SQLPORT:-14433}
PIDS=()
trap 'kill "${PIDS[@]}" 2>/dev/null || true; docker rm -f $NAME >/dev/null 2>&1 || true; rm -rf "$W"' EXIT
export SA="Aa1!$(python3 -c 'import secrets;print(secrets.token_hex(12))')" READER="Rr1!$(python3 -c 'import secrets;print(secrets.token_hex(12))')"
export KEY=$(python3 -c 'import secrets;print(secrets.token_hex(24))') URL=http://localhost:$PORT

docker run -d --name $NAME -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD="$SA" -p 127.0.0.1:$SQLPORT:1433 mcr.microsoft.com/mssql/server:2019-latest >/dev/null
mcs -langversion:5 -warnaserror -out:$W/AutoCountBridge.exe -r:System.Data.dll -r:System.ServiceProcess.dll -r:System.Web.Extensions.dll src/AutoCountBridge.cs
cp -r queries agent-guide.txt $W/
sql() { docker exec -i -e SQLCMDPASSWORD="$SA" $NAME /opt/mssql-tools18/bin/sqlcmd -C -b -I -f 65001 -U sa "$@"; }
for i in $(seq 60); do sql -Q "SELECT 1" >/dev/null 2>&1 && break; sleep 1; done
sql -Q "CREATE DATABASE TEST_COPY"
sql -d TEST_COPY < tests/fixture.sql >/dev/null
# The login script must refuse to run with its placeholder password, then work twice.
if sql -d TEST_COPY < sql/create-readonly-login.sql >/dev/null 2>&1; then echo "FAIL placeholder password accepted"; exit 1; fi
for i in 1 2; do sed "s/= N'CHANGE_ME';/= N'$READER';/" sql/create-readonly-login.sql | sql -d TEST_COPY; done

ini() { sed -e "s#^ListenOn.*#ListenOn = $URL/#" -e "s#^SqlServer.*#SqlServer = 127.0.0.1,$SQLPORT#" -e 's#^Database.*#Database = TEST_COPY#' \
  -e "s#^SqlUser.*#SqlUser = $1#" -e "s#^SqlPassword.*#SqlPassword = $2#" -e "s#^ApiKey.*#ApiKey = $KEY#" -e "s#^MaxRows.*#MaxRows = $3#" -e "s#^AllowAnySelect.*#AllowAnySelect = ${4:-no}#" bridge.ini.example > $W/bridge.ini; }
ini sa "$SA" 3
if mono $W/AutoCountBridge.exe --check 2>$W/err; then echo "FAIL sa accepted"; exit 1; fi
grep -q 'can change data' $W/err
sql -d TEST_COPY -Q "GRANT INSERT ON dbo.CS TO ai_reader"
ini ai_reader "$READER" 3
if mono $W/AutoCountBridge.exe --check 2>$W/err; then echo "FAIL writable login accepted"; exit 1; fi
grep -q 'can change data' $W/err
sql -d TEST_COPY -Q "REVOKE INSERT ON dbo.CS FROM ai_reader"
mono $W/AutoCountBridge.exe --check

mono $W/AutoCountBridge.exe & PIDS+=($!)
for i in $(seq 20); do curl -s -o /dev/null $URL/queries && break; sleep .5; done
python3 tests/check.py

# Any-question mode, on a second port.
if sql -d master < sql/allow-any-question.sql >/dev/null 2>&1; then echo "FAIL ran outside an account book"; exit 1; fi
for i in 1 2; do sql -d TEST_COPY < sql/allow-any-question.sql >/dev/null; done
kill "${PIDS[0]}"; URL=http://localhost:$((PORT + 1))
ini ai_reader "$READER" 3 yes
mono $W/AutoCountBridge.exe & PIDS+=($!)
for i in $(seq 20); do curl -s -o /dev/null $URL/queries && break; sleep .5; done
python3 tests/check_sql.py
if grep -rq "$KEY\|$READER" $W/logs; then echo "FAIL secret in log"; exit 1; fi
if docker exec -e SQLCMDPASSWORD="$READER" $NAME /opt/mssql-tools18/bin/sqlcmd -C -b -U ai_reader -d TEST_COPY -Q "SELECT * FROM dbo.Users" >/dev/null; then echo "FAIL login can read other tables"; exit 1; fi
echo "ALL PASSED"
