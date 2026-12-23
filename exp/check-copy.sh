# AC-0/AC-D of fx-cascade-skips-closed-months on EcrScratch_yr1222 with the fix (queue-1). ~25 min: full recalculation -> edit January of 98 -> what happens to its readers, then a full recalculation must give the same numbers.
# Needs built: queue-1 src/Ecr.Api (Release), exp/Edit (Release).
D=EcrScratch_yr1222; O=/c/ecr-wt/tb-out/ew; mkdir -p $O; cd /g/ecr-wt/exp-write/exp; export DOTNET_ROOT="C:\\Users\\Babyc\\AppData\\Local\\Microsoft\\dotnet"
q(){ sqlcmd -S localhost -E -d $D -I -b -h -1 -W "$@" | tr -d '\r'; }; one(){ sqlcmd -S localhost -E -d $D -h -1 -W -Q "SET NOCOUNT ON; $1" | tr -d '\r'; }
stop(){ powershell -NoProfile -ExecutionPolicy Bypass -File api.ps1 stop; }; trap stop EXIT
idle(){ n=0; for i in $(seq 1 ${1:-240}); do [ -e $O/safety ] && { echo "stopped for safety"; exit 1; }; b=$(one "SELECT COUNT(*) FROM itg.JobProgress WHERE State IN ('Queued','Running') AND CreatedAt>='$T' AND AvailableAt<'9000-01-01'"); [ "$b" = 0 ] && n=$((n+1)) || n=0; [ $n -ge 4 ] && return 0; sleep 5; done; echo "NOT IDLE after the limit: $b jobs"; return 1; }
cat > $O/full.sql <<'S'
SET NOCOUNT ON; DECLARE @now datetime2(3)=SYSUTCDATETIME();
INSERT INTO itg.JobProgress(JobId,JobCode,[State],[Percent],StartedAt,UpdatedAt,HeartbeatAt,CreatedAt,Lane,Payload,AvailableAt,TargetKey,ReclaimCount)
VALUES(CONCAT('IRecalculationJob-chk',REPLACE(NEWID(),'-','')),'Ecr.Application.Ports.IRecalculationJob','Queued',0,@now,@now,@now,@now,'recalc',N'{"projectId":1,"periodKey":null,"triggeredByUserId":null,"nightly":true,"nightlySkipUnchanged":false}',@now,'IRecalculationJob~project1-nightly-chk',0);
S
full(){ q -i "$(cygpath -w $O/full.sql)" || exit 1; sleep 10; idle 300 || exit 1; }
echo "== restore $(date +%T)"; sqlcmd -S localhost -E -b -Q "ALTER DATABASE [$D] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE [$D] FROM DISK=N'I:\\EcrData\\Yr1222\\dy-base.bak' WITH REPLACE; ALTER DATABASE [$D] SET MULTI_USER;" >/dev/null || exit 1
powershell -NoProfile -ExecutionPolicy Bypass -File api.ps1 start -Bin 'G:\ecr-wt\queue-1\src\Ecr.Api\bin\Release\net10.0' || exit 1
T=$(one "SELECT CONVERT(varchar(30),SYSUTCDATETIME(),126)"); idle 60; echo "== first full recalculation, so that nothing is behind before the edit $(date +%T)"; full; q -i state.sql > $O/s0.txt; q -i values.sql > $O/v0.txt
T=$(one "SELECT CONVERT(varchar(30),SYSUTCDATETIME(),126)"); echo "== edit $(date +%T)"
Edit/bin/Release/net10.0/Edit.exe 98 202601 ROW-2 73800 -50 || { echo "edit refused, no cascade tested"; exit 1; }
idle || exit 1; echo "== cascade done $(date +%T)"
one "SELECT CONCAT('job ',LEFT(TargetKey,70),' ',State,' ',DATEDIFF(ms,CreatedAt,UpdatedAt),' ms ',LEFT(Message,110)) FROM itg.JobProgress WHERE CreatedAt>='$T' AND (DocumentId IN (96,98) OR TargetKey LIKE 'IRegistryImpact%') ORDER BY CreatedAt"
one "SELECT CONCAT('runs per month: ',PeriodKey,', ',COUNT(DISTINCT DocumentId),' documents, ',COUNT(*),' runs, most for one document ',MAX(n)) FROM (SELECT r.PeriodKey,r.DocumentId,COUNT(*) OVER(PARTITION BY r.PeriodKey,r.DocumentId) n FROM calc.CalculationRun r WHERE r.StartedAt>='$T' AND r.DocumentId<>98) x GROUP BY PeriodKey ORDER BY PeriodKey"
one "SELECT CONCAT('jobs of readers: ',COUNT(*),' for ',COUNT(DISTINCT DocumentId),' documents') FROM itg.JobProgress WHERE CreatedAt>='$T' AND TargetKey LIKE '%dependents%'"
q -i state.sql > $O/s1.txt; q -i values.sql > $O/v1.txt; echo "== 96: before | after"; diff $O/s0.txt $O/s1.txt | head -40; echo "-- approved February sheet"; grep -h "approved" $O/s0.txt $O/s1.txt
echo "documents with other numbers after the cascade: $(diff $O/v0.txt $O/v1.txt | grep -c '^>') of $(wc -l < $O/v1.txt)"
T=$(one "SELECT CONVERT(varchar(30),SYSUTCDATETIME(),126)"); echo "== full recalculation $(date +%T)"
full
one "SELECT CONCAT('full recalculation: ',COUNT(*),' runs of ',COUNT(DISTINCT DocumentId),' documents') FROM calc.CalculationRun WHERE StartedAt>='$T'"; one "SELECT CONCAT('failed jobs: ',COUNT(*)) FROM itg.JobProgress WHERE State='Failed' AND CreatedAt>='$T'"
q -i state.sql > $O/s2.txt; q -i values.sql > $O/v2.txt; echo "after the cascade against the full recalculation: $(diff $O/v1.txt $O/v2.txt | grep -c '^>') of $(wc -l < $O/v2.txt) documents differ"; diff $O/v1.txt $O/v2.txt | head -8; diff $O/s1.txt $O/s2.txt | head; echo "== done $(date +%T)"
