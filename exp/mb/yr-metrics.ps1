# AC-P metrics of one run (scratch EcrScratch_yr1222 only): values snapshot, job rows/executions, XE round trips and claim calls.
param(
    [Parameter(Mandatory)] [string] $Tag,
    [Parameter(Mandatory)] [string] $Started,
    [Parameter(Mandatory)] [string] $Parent,
    [Parameter(Mandatory)] [double] $Wall,
    [Parameter(Mandatory)] [int] $MaxRunning,
    [string] $Out = 'C:\ecr-wt\tb-out\yr',
    [switch] $SkipXe)
$ErrorActionPreference = 'Stop'
$Db = 'EcrScratch_yr1222'

function Invoke-Sql([string] $Query, [string] $Database = $Db) {
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=localhost;Database=$Database;Integrated Security=true;TrustServerCertificate=True;Application Name=SQLCMD"
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandTimeout = 0; $cmd.CommandText = "SET NOCOUNT ON; $Query"
        $rd = $cmd.ExecuteReader(); $o = New-Object System.Collections.Generic.List[string]
        do { while ($rd.Read()) { $vals = for ($i = 0; $i -lt $rd.FieldCount; $i++) { if ($rd.IsDBNull($i)) { 'NULL' } else { [string]$rd.GetValue($i) } }; $o.Add(($vals -join '|')) } } while ($rd.NextResult())
        return , $o.ToArray()
    }
    finally { $cn.Close() }
}

# 1. Values: per document of project 1 — current runs, results/issues counts and checksums, report cells checksum.
Invoke-Sql @"
SELECT r.Id, r.DocumentId INTO #cur FROM calc.CalculationRun r JOIN doc.Document d ON d.Id = r.DocumentId
WHERE d.ProjectId = 1 AND r.Status = 'Current';
SELECT d.Id, ISNULL(c.n, 0) AS runs INTO #doc FROM doc.Document d
LEFT JOIN (SELECT DocumentId, COUNT(*) n FROM #cur GROUP BY DocumentId) c ON c.DocumentId = d.Id WHERE d.ProjectId = 1;
SELECT c.DocumentId, COUNT(*) n, CHECKSUM_AGG(BINARY_CHECKSUM(x.PeriodKey, x.MethodologyVersionId, x.TableInstanceId, x.SourceRowKey,
       x.OutputCode, x.SubstanceEntryId, x.Value, x.UnitId, x.Kind)) k
INTO #res FROM calc.CalculationResult x JOIN #cur c ON c.Id = x.CalculationRunId GROUP BY c.DocumentId;
SELECT c.DocumentId, COUNT(*) n, CHECKSUM_AGG(BINARY_CHECKSUM(i.PeriodKey, i.TableDefId, i.RowKey, i.Kind, i.ErrorCode, i.StepCode,
       i.AffectedCount)) k
INTO #iss FROM calc.CalculationIssue i JOIN #cur c ON c.Id = i.CalculationRunId GROUP BY c.DocumentId;
CREATE TABLE #cel (DocumentId bigint, n int, k int);
DECLARE @id bigint = (SELECT MIN(Id) FROM #doc);
WHILE @id IS NOT NULL
BEGIN
    INSERT INTO #cel SELECT @id, COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM rpt.v_DocumentCells v WHERE v.DocumentId = @id OPTION (RECOMPILE);
    SET @id = (SELECT MIN(Id) FROM #doc WHERE Id > @id);
END;
SELECT CONCAT(d.Id, '|', d.runs, '|', ISNULL(r.n, 0), '|', r.k, '|', ISNULL(i.n, 0), '|', i.k, '|', ISNULL(c.n, 0), '|', c.k)
FROM #doc d LEFT JOIN #res r ON r.DocumentId = d.Id LEFT JOIN #iss i ON i.DocumentId = d.Id LEFT JOIN #cel c ON c.DocumentId = d.Id
ORDER BY d.Id;
"@ | Set-Content "$Out\values-$Tag.txt"

# 2. Queue: rows created by the run (system = no user), executions, period runs.
$rows = (Invoke-Sql "SELECT CONCAT(SUM(CASE WHEN CreatedByUserId IS NULL THEN 1 ELSE 0 END), '|', SUM(CASE WHEN CreatedByUserId IS NOT NULL THEN 1 ELSE 0 END)) FROM itg.JobProgress WHERE CreatedAt >= '$Started' AND (Lane = 'recalc' OR JobCode LIKE '%Recalc%')")[0].Split('|')
$states = Invoke-Sql "SELECT CONCAT(REPLACE(JobCode, 'Ecr.Application.Ports.', ''), ':', State, '=', COUNT(*)) FROM itg.JobProgress WHERE CreatedAt >= '$Started' AND CreatedByUserId IS NULL AND (Lane = 'recalc' OR JobCode LIKE '%Recalc%') GROUP BY JobCode, State"
$execs = (Invoke-Sql "SELECT COUNT(*) FROM itg.JobRunHistory WHERE StartedAt >= '$Started' AND CreatedByUserId IS NULL AND JobCode LIKE '%Recalc%'")[0]
$periodRuns = (Invoke-Sql "SELECT COUNT(*) FROM calc.CalculationRun r JOIN doc.Document d ON d.Id = r.DocumentId WHERE d.ProjectId = 1 AND r.StartedAt >= '$Started' AND r.DocumentId <> 98")[0]

# 3. Presses (fairness).
$presses = @(Get-Content "$Out\presses-$Tag.txt" | ForEach-Object { $f = $_.Split('|'); [pscustomobject]@{ Wait = [double]$f[2] - [double]$f[1]; Done = [double]$f[3] - [double]$f[1] } })
function P([double[]] $v, [double] $q) { $s = @($v | Sort-Object); if ($s.Count -eq 0) { return 'n/a' }; $s[[math]::Min($s.Count - 1, [math]::Ceiling($q * $s.Count) - 1)] }

# 4. XE: round trips, SQL time, claim calls (UPDATE ... InstanceId = @owner).
$xe = @('skipped','','','','')
if (-not $SkipXe) {
$xe = (Invoke-Sql @"
WITH x AS (SELECT CAST(event_data AS xml) d FROM sys.fn_xe_file_target_read_file(N'$Out\xe\$Tag*.xel', NULL, NULL, NULL)),
y AS (SELECT d.value('(event/data[@name="duration"]/value)[1]','bigint') dur, d.value('(event/data[@name="cpu_time"]/value)[1]','bigint') cpu,
             d.value('(event/data[@name="logical_reads"]/value)[1]','bigint') rd,
             CASE WHEN CAST(d.query('event/data[@name="statement" or @name="batch_text"]/value/text()') AS nvarchar(max)) LIKE N'%InstanceId = @owner%' THEN 1 ELSE 0 END claim
      FROM x)
SELECT CONCAT(COUNT(*), '|', SUM(dur)/1000, '|', SUM(cpu)/1000, '|', SUM(rd), '|', SUM(claim)) FROM y
"@ 'master')[0].Split('|')
}

$line = "$Tag wall_s=$Wall period_runs=$periodRuns rows_system=$($rows[0]) rows_press=$($rows[1]) execs=$execs claim_calls=$($xe[4]) " +
    "roundtrips=$($xe[0]) sql_ms=$($xe[1]) sql_cpu_ms=$($xe[2]) reads=$($xe[3]) max_running=$MaxRunning presses=$($presses.Count) " +
    "press_wait_p50=$(P $presses.Wait 0.5) press_wait_p95=$(P $presses.Wait 0.95) press_done_p50=$(P $presses.Done 0.5) press_done_p95=$(P $presses.Done 0.95) " +
    "states=[$($states -join ',')]"
$line | Tee-Object -Append "$Out\results.txt"

# 5. Query store: the cross-document doc.CellValue read (perf-cellvalue-cross-doc-scan) during this run.
Invoke-Sql @"
SELECT CONCAT(p.plan_id, '|', SUM(rs.count_executions), '|', CAST(SUM(rs.avg_duration * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) / 1000 AS int), '|',
       CAST(SUM(rs.avg_cpu_time * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) / 1000 AS int), '|',
       CAST(SUM(rs.avg_logical_io_reads * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) AS bigint), '|', MAX(rs.max_dop))
FROM sys.query_store_query q JOIN sys.query_store_query_text t ON t.query_text_id = q.query_text_id
JOIN sys.query_store_plan p ON p.query_id = q.query_id JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id
WHERE t.query_sql_text LIKE N'%FROM \[doc\].\[CellValue\] AS \[c\]%' ESCAPE N'\' AND t.query_sql_text LIKE N'%@monthColumnIds1%'
  AND i.end_time > '$Started'
GROUP BY p.plan_id
"@ | Set-Content "$Out\qs-cellvalue-$Tag.txt"

# 6. Everything this run did, from Query Store: totals and statements (compared between runs).
Invoke-Sql @"
EXEC sys.sp_query_store_flush_db;
SELECT CONCAT('TOTAL|',SUM(rs.count_executions),'|',CAST(SUM(rs.avg_duration*rs.count_executions)/1000 AS bigint),'|',CAST(SUM(rs.avg_cpu_time*rs.count_executions)/1000 AS bigint),'|',CAST(SUM(rs.avg_logical_io_reads*rs.count_executions) AS bigint),'|',CAST(SUM(rs.avg_physical_io_reads*rs.count_executions) AS bigint)) FROM sys.query_store_runtime_stats rs WHERE rs.last_execution_time>'$Started';
SELECT CONCAT('WAIT|',w.wait_category_desc,'|',SUM(w.total_query_wait_time_ms)) FROM sys.query_store_wait_stats w JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id=w.runtime_stats_interval_id WHERE i.end_time>'$Started' GROUP BY w.wait_category_desc ORDER BY SUM(w.total_query_wait_time_ms) DESC;
SELECT TOP 60 CONCAT(SUM(rs.count_executions),'|',CAST(SUM(rs.avg_duration*rs.count_executions)/1000 AS bigint),'|',CAST(SUM(rs.avg_cpu_time*rs.count_executions)/1000 AS bigint),'|',CAST(SUM(rs.avg_logical_io_reads*rs.count_executions) AS bigint),'|',CAST(SUM(rs.avg_physical_io_reads*rs.count_executions) AS bigint),'|',REPLACE(REPLACE(LEFT(t.query_sql_text,700),CHAR(10),' '),CHAR(13),' ')) FROM sys.query_store_runtime_stats rs JOIN sys.query_store_plan p ON p.plan_id=rs.plan_id JOIN sys.query_store_query q ON q.query_id=p.query_id JOIN sys.query_store_query_text t ON t.query_text_id=q.query_text_id WHERE rs.last_execution_time>'$Started' GROUP BY LEFT(t.query_sql_text,700) ORDER BY SUM(rs.avg_cpu_time*rs.count_executions) DESC;
"@ | Set-Content "$Out\qs-all-$Tag.txt"

# 7. Plans of the owner-year prefetch in this run (it can compile to a cheap or an expensive plan).
Invoke-Sql @"
SELECT CONCAT(q.query_id,'|',p.plan_id,'|',SUM(rs.count_executions),'|',CAST(SUM(rs.avg_cpu_time*rs.count_executions)/SUM(rs.count_executions)/1000 AS int),'|',CAST(SUM(rs.avg_logical_io_reads*rs.count_executions)/SUM(rs.count_executions) AS bigint),'|',CONVERT(varchar(19),MIN(p.initial_compile_start_time),120),'|',MIN(CAST(p.query_plan AS nvarchar(max))))
FROM sys.query_store_runtime_stats rs JOIN sys.query_store_plan p ON p.plan_id=rs.plan_id JOIN sys.query_store_query q ON q.query_id=p.query_id JOIN sys.query_store_query_text t ON t.query_text_id=q.query_text_id
WHERE rs.last_execution_time>'$Started' AND t.query_sql_text LIKE N'%\[u\].\[OwnerPeriodKey\]%' ESCAPE N'\' GROUP BY q.query_id,p.plan_id;
"@ | Set-Content "$Out\owner-plan-$Tag.txt"
