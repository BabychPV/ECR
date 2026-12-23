# perf-chain-only-months-that-read-changes on EcrScratch_yr1222: cost of watching, then the same edit of January in Watch and in Skip.
# Needs built (Release): queue-1 src/Ecr.Api at the lane's head, exp/Edit. PC must have 5 GB free; the test application takes 1 GB. Time not measured yet.
# Part 1 (the question for the stand): the same two edits of January in Off and in Watch, a cascade over 50 documents each. Part 2: Skip against a full recalculation.
# usage: measure-later-months.sh [1|all]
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

start(){ powershell -NoProfile -ExecutionPolicy Bypass -File api.ps1 start -Later $1 -Bin 'G:\ecr-wt\queue-1\src\Ecr.Api\bin\Release\net10.0' || exit 1; mark; idle 60 || exit 1; }
mark(){ T=$(one "SELECT CONVERT(varchar(30),SYSUTCDATETIME(),126)"); C0=$(sqlcpu); S0=$(date +%s); }
sqlcpu(){ one "SELECT CONCAT(ISNULL(SUM(qs.total_worker_time)/1000,0),' ',ISNULL(SUM(qs.total_logical_reads),0)) FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) a WHERE a.attribute='dbid' AND CAST(a.value AS int)=DB_ID()"; }
cost(){ set -- "$1" $C0 $(sqlcpu); echo "$1: $(( $(date +%s) - S0 )) s, SQL CPU $(( ($4-$2)/1000 )) s, pages $(( ($5-$3)/1000 ))k (from the plan cache, rough)"; }
runs(){ one "SELECT CONCAT('$1: ',COUNT(*),' month runs, ',COUNT(DISTINCT DocumentId),' documents; January ',SUM(CASE WHEN PeriodKey=202601 THEN 1 ELSE 0 END),', later months ',SUM(CASE WHEN PeriodKey>202601 THEN 1 ELSE 0 END)) FROM calc.CalculationRun r JOIN doc.Document d ON d.Id=r.DocumentId WHERE r.StartedAt>='$T' AND d.TemplateId=1"; one "SELECT CONCAT('$1, failed jobs: ',COUNT(*)) FROM itg.JobProgress WHERE State='Failed' AND CreatedAt>='$T'"; }
# time of the calculation jobs = time under the lock of the document; one chain takes its months in one claim, a claim that is given back counts with its waiting
held(){ one "SELECT CONCAT('$1: jobs ',COUNT(*),', seconds in jobs ',SUM(DATEDIFF_BIG(ms,StartedAt,UpdatedAt))/1000,', average ms ',AVG(DATEDIFF_BIG(ms,StartedAt,UpdatedAt)),', longest ms ',MAX(DATEDIFF_BIG(ms,StartedAt,UpdatedAt))) FROM itg.JobProgress WHERE CreatedAt>='$T' AND State='Succeeded' AND JobId LIKE 'IRecalculationJob%'"; one "SELECT CONCAT('$1: month runs ',COUNT(*),', average ms ',AVG(DATEDIFF_BIG(ms,StartedAt,FinishedAt))) FROM calc.CalculationRun WHERE StartedAt>='$T' AND FinishedAt IS NOT NULL"; }
edit(){ mark; Edit/bin/Release/net10.0/Edit.exe 98 202601 ROW-2 73800 $1 || exit 1; sleep 10; idle || exit 1; cost "$2"; runs "$2"; held "$2"; }
watched(){ sed 's/^/  /' <(grep -ao 'Later months: document.*' $O/api.log | sed -E 's/document [0-9]+/document/' | sort | uniq -c | sort -rn | head -15 | cut -c1-420); echo "$1, log: chains $(grep -ac 'Later months: document [0-9]*: would' $O/api.log), chains with something not known or changed $(grep -ac 'CHANGED: ' $O/api.log), WRONGLY $(grep -ac 'would be left out WRONGLY' $O/api.log), not decided $(grep -ac 'was not decided' $O/api.log)"; }
# each new statement: how often, pages, CPU; 'changed cells/rows' and 'run of the month' are also asked after the commit, by the decision, so locked 1 is an upper bound. The first four run while the month and its sheets are locked, their elapsed time is what is added to the lock
price(){ q -Q "SET NOCOUNT ON; SELECT CONCAT('$1 | ',x.Name,' | locked ',x.InSwitch,' | runs ',SUM(s.execution_count),' | pages each ',SUM(s.total_logical_reads)/SUM(s.execution_count),' | CPU ms each ',CAST(SUM(s.total_worker_time)/1000.0/SUM(s.execution_count) AS decimal(9,1)),' | elapsed ms each ',CAST(SUM(s.total_elapsed_time)/1000.0/SUM(s.execution_count) AS decimal(9,1)),' | longest ms ',MAX(s.max_elapsed_time)/1000) FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) c JOIN (VALUES ('changed results','%@carried%',1),('changed cells','%SELECT DISTINCT TOP%c.ColumnDefId AS Value%',1),('changed rows','%SELECT TOP (1) 1 AS Value FROM aud.RowChange%',1),('run of the month','%InputsCellChangeWatermark%ModulesProfileJson%',1),('setup','%WITH used AS%',0),('own inputs','%ecr:month-input-change%',0)) x(Name,Pattern,InSwitch) ON c.text LIKE x.Pattern CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) a WHERE a.attribute='dbid' AND CAST(a.value AS int)=DB_ID() AND c.text NOT LIKE '%dm_exec_query_stats%' GROUP BY x.Name,x.InSwitch"; }
values(){ q -i state.sql > $O/$1.state; q -i values.sql | grep '|' > $O/$1.values; }
same(){ echo "$1: $(diff $O/$2.values $O/$3.values | grep -c '^>') of $(wc -l < $O/$3.values) documents differ; 96: $(diff $O/$2.state $O/$3.state | grep -c '^>') lines"; }
export ECR_Logging__LogLevel__Default=Information
echo "== restore $(date +%T)"; sqlcmd -S localhost -E -b -Q "ALTER DATABASE [$D] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE [$D] FROM DISK=N'I:\\EcrData\\Yr1222\\dy-base.bak' WITH REPLACE; ALTER DATABASE [$D] SET MULTI_USER;" >/dev/null || exit 1
start Off; mark; full; cost "full recalculation after the restore, Off"
edit -50 "Off, edit 1 (warm-up)"; edit 50 "Off, edit 2"; edit -50 "Off, edit 3"; stop
start Watch; mark; full; cost "full recalculation, Watch (starts the lists)"; held "full recalculation, Watch"
edit 50 "Watch, edit 1 (warm-up)"; edit -50 "Watch, edit 2"; edit 50 "Watch, edit 3"; watched Watch; price Watch
one "SELECT CONCAT('profile with the list: average ',AVG(LEN(ModulesProfileJson)),', largest ',MAX(LEN(ModulesProfileJson)),' characters') FROM calc.CalculationRun WHERE StartedAt>='$T'"; cp $O/api.log $O/api-watch.log; stop
echo "== part 1 done $(date +%T): compare edits 2 and 3 of Off with edits 2 and 3 of Watch; above 5 % - remember per run"; [ "${1:-all}" = 1 ] && exit 0
values w0; start Skip; edit -50 "Skip, edit 1"; values s1; mark; full; cost "full recalculation after Skip"; values s2; same "Skip against a full recalculation (0 wanted)" s1 s2
edit 50 "Skip, edit back"; values s3; same "Skip: back to the numbers before the edit (0 wanted)" w0 s3
echo "== done $(date +%T)"
