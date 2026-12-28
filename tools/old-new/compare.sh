#!/bin/bash
# Old against new on the generated database. compare.sh <new sha>   (old = the base in D:/ecr-measure/old, data = data/meas-old.bak)
# Restores both databases, updates the new one, measures the views and the API, prints one table. Nothing is pushed, nothing runs on afterwards.
export MSYS_NO_PATHCONV=1 DOTNET_CLI_UI_LANGUAGE=en; R=D:/ecr-measure; SHA=$1; [ -n "$SHA" ] || { echo "usage: compare.sh <sha>"; exit 2; }
OUT=$R/run-${SHA:0:9}; mkdir -p "$OUT"; cd $R/new || exit 1
git -C $R/new checkout -q -- tools/setup-dev-db.ps1 && git -C $R/new checkout -q --detach "$SHA" || exit 1
sed -i 's/Ecr\.sln/src\/Ecr.Api\/Ecr.Api.csproj/' tools/setup-dev-db.ps1
dotnet build src/Ecr.Api/Ecr.Api.csproj -v q --nologo -m:10 2>&1 | grep -E " error |Error\(s\)" | sort -u | head -5
sqlc(){ sqlcmd -S localhost -E -C -I -b -h -1 -W "$@"; }
restore(){ local d=$1 m="" f; for f in Ecr_hot Ecr_archive Ecr_audit Ecr_idx; do m="$m, MOVE N'$f' TO N'D:\\ecr-measure\\data\\${d}_$f.ndf'"; done
  sqlc -Q "IF DB_ID('$d') IS NOT NULL ALTER DATABASE $d SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE $d FROM DISK=N'D:\\ecr-measure\\data\\meas-old.bak' WITH REPLACE, MOVE N'EcrMeasOld' TO N'D:\\ecr-measure\\data\\$d.mdf', MOVE N'EcrMeasOld_log' TO N'D:\\ecr-measure\\data\\${d}_log.ldf'$m; ALTER DATABASE $d SET MULTI_USER" | tail -1; sqlc -d "$d" -i 'D:\ecr-measure\ptype.sql' | tail -1; }
restore EcrMeasOld && restore EcrMeasNew || exit 1
T=$(date +%s); powershell -NoProfile -ExecutionPolicy Bypass -File tools/setup-dev-db.ps1 -Server localhost -Database EcrMeasNew -Upgrade -DataPath 'D:\ecr-measure\data' -StartupTimeoutSec 900 > "$OUT/upgrade.log" 2>&1 || { echo "UPGRADE FAILED"; tail -5 "$OUT/upgrade.log"; exit 1; }
echo "upgrade $(( $(date +%s)-T )) s"
views(){ powershell -NoProfile -ExecutionPolicy Bypass -Command "& $R/measure-views.ps1 $1 -TimeoutSec 180 -Out $OUT/$2.csv" > "$OUT/$2.log" 2>&1; }
V="-Views 'v_CalculationResult','v_CalculationResultByPermit','v_DocumentCells','v_DocumentNumbersByPermit','v_DocumentCellsByPermit'"
views "$V -Where 'PeriodKey = 202603 AND DocumentId = 1'" v-live; views "$V -Rounds 1 -Where 'PeriodKey = 202703 AND DocumentId = 7'" v-arc
for c in PermitSource PermitNumber; do views "-Views 'v_CalculationResult' -Column $c -Where 'PeriodKey = 202603 AND DocumentId = 1'" "v-$c"; done
views "-Top 5 -Where '_PeriodKey = 202603'" v-wide
bash $R/api-up.sh old 5311 > "$OUT/api-old.log" 2>&1 & A=$!; bash $R/api-up.sh new 5312 > "$OUT/api-new.log" 2>&1 & B=$!; trap 'kill $A $B 2>/dev/null' EXIT
for p in 5311 5312; do for i in $(seq 60); do curl -sf -o /dev/null http://localhost:$p/health/live && break; sleep 2; done; done
sleep 150   # the jobs of the start (report views, use of registries) would be counted otherwise
for x in "reader ops-list" "months ops-list" "owner ops-list" "admin ops-read" "admin ops-y" "admin ops-s" "admin ops-write"; do set -- $x; bash $R/run-api.sh "$1" "$2" cmp 170 > "$OUT/a-$1-$2.log"; cp $R/api-cmp.csv "$OUT/a-$1-$2.csv"; done
PYTHONUTF8=1 python $R/table.py "$OUT"
