# Real write of the year engine on EcrScratch_yr1222 (restored before every part). ~25 min. MY_TURN=1 overrides the flag file. Parts: one b1 b4 b8 cells people
[ -e /g/ecr-wt/LOAD-RUNNING.txt ] && [ "$MY_TURN" != 1 ] && { echo "LOAD-RUNNING: not started"; exit 9; }
cd /g/ecr-wt/exp-write/exp/Batch; export DOTNET_ROOT="C:\\Users\\Babyc\\AppData\\Local\\Microsoft\\dotnet" DOTNET_gcServer=1 EXP_FAST=1
X=bin/Release/net10.0/Batch.exe; F="sql:SELECT Id FROM doc.Document WHERE ProjectId=1 AND TemplateId=1"; D=EcrScratch_yr1222; W="--db $D --write real"
restore(){ sqlcmd -S localhost -E -b -Q "ALTER DATABASE [$D] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE [$D] FROM DISK=N'I:\\EcrData\\Yr1222\\dy-base.bak' WITH REPLACE; ALTER DATABASE [$D] SET MULTI_USER;" > /dev/null || { echo "RESTORE FAILED"; exit 1; }; }
values(){ sqlcmd -S localhost -E -d $D -I -b -h -1 -W -i ..\\values.sql | tr -d '\r' > v_$1.txt; tr -d '\r' < /c/ecr-wt/tb-out/yr/values-a6queue.txt > v_today.txt; echo "checksums against today's path ($1): $(diff v_today.txt v_$1.txt | grep -c '^>') of $(wc -l < v_today.txt) documents differ"; diff v_today.txt v_$1.txt | head -6; }
r(){ o=$1; l=$2; shift 2; echo "== $o start $(date +%T)"; timeout $l $X $W "$@" 2>&1 | tee w_$o.txt | grep -vE "WARM-UP|STAGE|planned"; echo "== $o end $(date +%T)"; }
# Before every part: at least 6 GB free, and no product application on the copy.
for part in ${*:-one b1 b4 b8 cells people}; do case $part in
 one) restore; r one 180 --docs 96 --threads 1 --par 4 --chunk 1 --writers 1 --warm 2 --runs 5;;
 b1) restore; r b1 300 --docs "$F" --threads 8 --readers 2 --chunk 2 --writers 1 --warm 1 --runs 1; values b1;;
 b4) restore; r b4 300 --docs "$F" --threads 8 --readers 2 --chunk 2 --writers 4 --warm 1 --runs 2; values b4;;
 b8) restore; r b8 300 --docs "$F" --threads 8 --readers 2 --chunk 2 --writers 8 --warm 1 --runs 2;;
 cells) restore; r cells 300 --docs "$F" --threads 8 --readers 2 --chunk 2 --writers 4 --touch 2000 --warm 1 --runs 1;;
 people) restore; powershell -NoProfile -ExecutionPolicy Bypass -File ../api.ps1 start || exit 1; rm -f people.stop
   echo "-- people alone"; timeout 120 $X --db $D --people 1 --docs "$F" --seconds 60
   $X --db $D --people 1 --docs "$F" --seconds 600 > w_people.txt 2>&1 & P=$!; sleep 8; r with-people 400 --docs "$F" --threads 4 --readers 2 --chunk 2 --writers 2 --warm 1 --runs 2; touch people.stop; wait $P; echo "-- people during the batch"; cat w_people.txt
   powershell -NoProfile -ExecutionPolicy Bypass -File ../api.ps1 stop;;
esac; done
echo done $(date +%T)
