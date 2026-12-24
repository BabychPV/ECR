<#
.SYNOPSIS
    Nightly heavy-data run on a FRESH COPY of live: restores the newest COPY_ONLY backup of EcrLandUi as EcrNightlyHeavy,
    starts the live build against it and measures: PI sync of one calc-subject stream (chosen from data), recalculation of documents 93 and 96,
    opening the largest document, an export (report). Always DROPs its copy at the end.

.DESCRIPTION
    Output (all under <SyncLocal>\nightly\): <yyyy-MM-dd>.tsv (metric, seconds, status, limit, prev, delta_pct, detail),
    <yyyy-MM-dd>.log, LATEST-FLAGS.txt (one "НІЧ: <що> <с> > <межа>" line per bad metric; empty file = all good, hourly reads it),
    and one morning line appended to <SyncLocal>\TRACKING.md (-TrackingFile).
    A metric is flagged when it is over its limit, failed, or more than 30 % (and at least 1 s) worse than the previous night's .tsv.

    Hard rules (enforced in code, not by trust):
      * ECR, EcrLandUi, FLERT, EcrLegacyProd, EcrDev ... are never restored over, written to or dropped: the only database this script
        touches is EcrNightly* (Assert-NightlyDbName). The live databases are only READ (msdb backup history, the .bak file).
      * The copy lives on C:\EcrData (-DataPath); free space is checked first.
      * Refuses to run inside the live-forbidden windows 02:00-02:45 and 03:15-04:15 (-IgnoreWindow for a daytime proof run).
      * Heavy: takes one slot of the shared machine budget (gates\slot.ps1) when it exists.
      * On the copy, before the app starts: every data source except the stream's one is deactivated, collection schedules are
        disabled, pending notifications cancelled. The PI sync itself is a READ from the PI server into the copy.
      * Login is the current Windows account (Negotiate) on the copy; no password is read, stored or printed.

    Exit code: 0 = ran, no flags; 2 = ran, at least one flag; 1 = the run itself failed (copy still dropped).

.EXAMPLE
    # proof of the plan, nothing is restored
    powershell -File tools\heavy\Invoke-HeavyNightly.ps1 -DryRun
.EXAMPLE
    # scheduled nightly (see the card for the schtasks command)
    powershell -NoProfile -ExecutionPolicy Bypass -File H:\ECR\tools\heavy\Invoke-HeavyNightly.ps1
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$IgnoreWindow,
    [string]$SyncLocal = 'H:\ECR\.sync-local',
    [string]$TrackingFile = '',
    [string]$Server = 'localhost',
    [string]$Backup = '',
    [string]$AppDir = '',
    [string]$Database = 'EcrNightlyHeavy',
    [string]$DataPath = 'C:\EcrData',
    [double]$RequireFreeGb = 20,
    [int]$ApiPort = 5199,
    [string]$StreamCode = '',            # calc-subject stream to sync; '' = the active stream with a source and the most rows (Select-NightlyStream)
    [string]$PlanDatabase = 'EcrLandUi', # -DryRun only: READ-only SELECT of the streams, to show which one a real run would pick
    [int[]]$RecalcDocuments = @(93, 96),
    [long]$OpenDocumentId = 0,           # 0 = the document with the most table rows
    [int]$JobTimeoutMin = 90,
    [string]$Dotnet = '',
    [string]$LiveEnvFile = 'F:\ecr-backup\land-ui\live-env.json',
    [hashtable]$LimitOverrides = @{},
    [switch]$SkipPiSync,
    [switch]$SkipRecalc,
    [switch]$SkipOpen,
    [switch]$SkipReport
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'HeavyNightly-Lib.ps1')
Assert-NightlyDbName $Database
$inv = [Globalization.CultureInfo]::InvariantCulture
$now = Get-Date
$today = $now.ToString('yyyy-MM-dd')
$OutDir = Join-Path $SyncLocal 'nightly'
if (-not $TrackingFile) { $TrackingFile = Join-Path $SyncLocal 'TRACKING.md' }
New-Item -ItemType Directory -Force $OutDir | Out-Null
$LogFile = Join-Path $OutDir "$today.log"
$Work = Join-Path $OutDir "work-$today"
New-Item -ItemType Directory -Force $Work | Out-Null

function Log([string]$m) {
    $l = '{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $m
    [IO.File]::AppendAllText($LogFile, $l + "`r`n", (New-Object Text.UTF8Encoding $false)); Write-Host $l
}
function Sql([string]$db, [string]$q) {
    $o = @(& sqlcmd -S $Server -E -C -b -h -1 -W -s '|' -d $db -Q "SET NOCOUNT ON; $q" 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "sqlcmd rc $LASTEXITCODE : $($o -join ' ')" }
    return ,@($o | ForEach-Object { "$_".Trim() } | Where-Object { $_ })
}

$limits = Get-NightlyDefaultLimits
foreach ($k in @($LimitOverrides.Keys)) { $limits[[string]$k] = [double]$LimitOverrides[$k] }

# ---------------- guards ----------------
$win = Get-NightlyForbiddenWindow -Now $now
if ($win -and -not $IgnoreWindow -and -not $DryRun) { Log "REFUSED: now $($now.ToString('HH:mm')) is inside the live-forbidden window $win (start after 04:15)."; exit 1 }
if ($win) { Log "note: inside forbidden window $win (allowed only because -DryRun / -IgnoreWindow)" }

# streams (calc.CalcSubject) with the rows already synced - the input of Select-NightlyStream; SELECT only
function Get-NightlyStreams([string]$db) {
    $raw = Sql $db "SELECT CONCAT(cs.Id,'|',CAST(cs.IsActive AS int),'|',ISNULL(CAST(cs.DataSourceId AS varchar(12)),''),'|',(SELECT COUNT_BIG(*) FROM calc.CalcSubjectSourceRow r WHERE r.CalcSubjectId=cs.Id),'|',cs.Code) FROM calc.CalcSubject cs"
    return ,@($raw | ForEach-Object {
            $p = $_ -split '\|', 5
            [pscustomobject]@{ Id = [int]$p[0]; IsActive = [int]$p[1]; DataSourceId = $(if ($p[2]) { [int]$p[2] } else { $null }); Rows = [long]$p[3]; Code = $p[4] }
        })
}

# backup: newest COPY_ONLY full backup of EcrLandUi in msdb (read only), the file must exist
if (-not $Backup) {
    $cand = Sql 'msdb' "SELECT TOP 5 bmf.physical_device_name FROM dbo.backupset bs JOIN dbo.backupmediafamily bmf ON bmf.media_set_id=bs.media_set_id WHERE bs.database_name=N'EcrLandUi' AND bs.is_copy_only=1 AND bs.type='D' ORDER BY bs.backup_finish_date DESC"
    foreach ($c in $cand) { if (Test-Path -LiteralPath $c) { $Backup = $c; break } }
}
if (-not $Backup -or -not (Test-Path -LiteralPath $Backup)) { throw 'no COPY_ONLY backup of EcrLandUi found on disk (msdb history)' }
$bakAge = [int]((Get-Date) - (Get-Item -LiteralPath $Backup).LastWriteTime).TotalHours
Log "backup $Backup (age $bakAge h)"

# app build: the one live runs (pids file), unless -AppDir
if (-not $AppDir) {
    $pidsFile = Join-Path (Split-Path $LiveEnvFile -Parent) 'land-ui.pids.json'
    if (Test-Path $pidsFile) { $AppDir = [string](Get-Content $pidsFile -Raw | ConvertFrom-Json).app }
}
if (-not $AppDir -or -not (Test-Path (Join-Path $AppDir 'api\Ecr.Api.dll'))) { throw "app build not found (-AppDir '$AppDir'; expected <AppDir>\api\Ecr.Api.dll)" }
Log "app $AppDir"
if (-not $Dotnet) {
    # the first dotnet that has ASP.NET Core 10 (Program Files may carry only 6/7)
    $g = Get-Command dotnet -ErrorAction SilentlyContinue
    $cands = @("$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe", "$env:ProgramFiles\dotnet\dotnet.exe") + $(if ($g) { @($g.Source) } else { @() })
    foreach ($c in $cands) { if ((Test-Path $c) -and ((& $c --list-runtimes) -match 'Microsoft\.AspNetCore\.App 10\.')) { $Dotnet = $c; break } }
}
if (-not $Dotnet) { throw 'dotnet with ASP.NET Core 10 not found (use -Dotnet)' }

$drive = (Split-Path $DataPath -Qualifier)
$freeGb = [math]::Round((Get-PSDrive -Name $drive.TrimEnd(':')).Free / 1GB, 1)
Log "disk $drive free $freeGb GB (need $RequireFreeGb) ; data path $DataPath"
if ($freeGb -lt $RequireFreeGb) { throw "REFUSED: $drive has $freeGb GB free, need $RequireFreeGb GB" }
if ($DataPath -notmatch '^C:\\EcrData') { throw "REFUSED: the copy goes on C:\EcrData (got $DataPath)" }

$exists = [int](Sql 'master' "SELECT COUNT(*) FROM sys.databases WHERE name=N'$Database'")[0]
Log "plan: restore $Database from backup ; PI stream sync $(if ($StreamCode) { "'$StreamCode'" } else { '(largest active stream)' }) ; recalc docs $($RecalcDocuments -join ',') ; open largest document ; export ; DROP $Database ; copy already present: $exists"
if ($DryRun) {
    if (-not $SkipPiSync) {
        $pick = Select-NightlyStream -Streams (Get-NightlyStreams $PlanDatabase) -Code $StreamCode
        Log "DryRun: pi_sync would sync stream $($pick.Code) (id $($pick.Id), data source $($pick.DataSourceId), $($pick.Rows) rows in $PlanDatabase, read only)"
    }
    Log "DryRun: guards passed, nothing restored, nothing started. Limits: $((@($limits.Keys | ForEach-Object { "$_=$($limits[$_])" })) -join ' ')"
    exit 0
}

# ---------------- machine slot ----------------
$slotScript = 'H:\ECR\.sync-local\gates\slot.ps1'
$slot = $null
if (Test-Path $slotScript) { . $slotScript; $slot = Enter-HeavySlot -Minutes 120; Log 'heavy slot taken' }

$rows = New-Object System.Collections.ArrayList
$apiProc = $null
$runFailed = $false
$protected = 'ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd'
$protBefore = (Sql 'master' "SELECT name, state_desc FROM sys.databases WHERE name IN (N'ECR',N'EcrLandUi',N'FLERT',N'EcrLegacyProd') ORDER BY name") -join ','

function Add-Row([string]$metric, $sec, [string]$status, [string]$detail) {
    [void]$rows.Add([pscustomobject]@{ Metric = $metric; Seconds = $sec; Status = $status; Detail = $detail })
    Log ("MEASURE {0} = {1} s [{2}] {3}" -f $metric, $(if ($null -ne $sec) { ([double]$sec).ToString('0.0', $inv) } else { 'n/a' }), $status, $detail)
}

# ---------------- HTTP (Windows login on the copy) ----------------
Add-Type -AssemblyName System.Net.Http
$script:jar = New-Object Net.CookieContainer
$script:http = $null
$Api = "http://localhost:$ApiPort"
function New-Http {
    $h = New-Object Net.Http.HttpClientHandler
    $h.UseDefaultCredentials = $true; $h.CookieContainer = $script:jar
    $c = New-Object Net.Http.HttpClient($h); $c.Timeout = [TimeSpan]::FromMinutes(30)
    return $c
}
function Call([string]$method, [string]$path, $body = $null) {
    $req = New-Object Net.Http.HttpRequestMessage([Net.Http.HttpMethod]::new($method), ($Api + $path))
    if ($null -ne $body) { $req.Content = New-Object Net.Http.StringContent((ConvertTo-Json -InputObject $body -Depth 8 -Compress), [Text.Encoding]::UTF8, 'application/json') }
    elseif ($method -eq 'POST') { $req.Content = New-Object Net.Http.StringContent('', [Text.Encoding]::UTF8, 'application/json') }
    $resp = $script:http.SendAsync($req).GetAwaiter().GetResult()
    try {
        $text = [string]$resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $json = $null; if ($text) { try { $json = $text | ConvertFrom-Json } catch { } }
        return [pscustomobject]@{ Status = [int]$resp.StatusCode; Text = $text; Json = $json }
    }
    finally { $resp.Dispose(); $req.Dispose() }
}
function Enable-HttpCookies {   # the session cookie is Secure; the loopback http client would not send it
    foreach ($c in @($script:jar.GetCookies([Uri]'https://localhost/'))) {
        if (-not $c.Secure) { continue }
        $copy = New-Object Net.Cookie($c.Name, $c.Value, $c.Path, $c.Domain); $copy.HttpOnly = $c.HttpOnly; $copy.Secure = $false
        $script:jar.Add($copy)
    }
}
function Wait-NightlyJob([string]$jobId, [string]$what) {
    $t0 = Get-Date; $deadline = $t0.AddMinutes($JobTimeoutMin)
    while ($true) {
        $r = Call 'GET' ('/api/v1/jobs/' + [uri]::EscapeDataString($jobId))
        if ($r.Status -ne 200) { return [pscustomobject]@{ Ok = $false; State = "HTTP $($r.Status)"; Code = ''; Sec = ((Get-Date) - $t0).TotalSeconds } }
        $s = $r.Json
        if ($s.state -in @('Succeeded', 'SucceededWithErrors', 'Failed', 'Cancelled', 'Dead', 'Unavailable')) {
            $code = if ($s.errorCode) { [string]$s.errorCode } else { '' }
            return [pscustomobject]@{ Ok = ($s.state -like 'Succeeded*'); State = [string]$s.state; Code = $code; Sec = ((Get-Date) - $t0).TotalSeconds }
        }
        if ((Get-Date) -gt $deadline) { return [pscustomobject]@{ Ok = $false; State = "timeout $JobTimeoutMin min ($($s.state) $($s.percent)%)"; Code = ''; Sec = ((Get-Date) - $t0).TotalSeconds } }
        Start-Sleep -Seconds 3
    }
}
# POST that returns a jobId (202); 429 is retried after Retry-After-ish pause
function Start-PostJob([string]$path, $body) {
    for ($i = 1; $i -le 6; $i++) {
        $t0 = Get-Date
        $r = Call 'POST' $path $body
        if ($r.Status -eq 429) { Start-Sleep -Seconds 20; continue }
        return [pscustomobject]@{ R = $r; T0 = $t0 }
    }
    return [pscustomobject]@{ R = $r; T0 = $t0 }
}
function Measure-JobCall([string]$metric, [string]$path, $body, [string]$detailPrefix) {
    $p = Start-PostJob $path $body
    if ($p.R.Status -eq 200 -and $p.R.Json -and -not $p.R.Json.jobId) { $s0 = ((Get-Date) - $p.T0).TotalSeconds; Add-Row $metric $s0 'OK' "$detailPrefix HTTP 200 nothing to do"; return }
    if ($p.R.Status -ne 202 -or -not $p.R.Json -or -not $p.R.Json.jobId) { Add-Row $metric $null "HTTP $($p.R.Status)" "$detailPrefix $($p.R.Text.Substring(0, [math]::Min(160, $p.R.Text.Length)))"; $script:runFailed = $true; return }
    $j = Wait-NightlyJob ([string]$p.R.Json.jobId) $metric
    $sec = ((Get-Date) - $p.T0).TotalSeconds
    if ($j.Ok) { Add-Row $metric $sec 'OK' "$detailPrefix job $($j.State)" }
    else { Add-Row $metric $sec "job $($j.State) $($j.Code)".Trim() "$detailPrefix job failed" }
}

try {
    # ---------------- restore the copy ----------------
    if ($exists -eq 1) {
        Log "stale copy $Database from a previous run: dropping it (it is ours: EcrNightly*)"
        Sql 'master' "ALTER DATABASE [$Database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$Database];" | Out-Null
    }
    New-Item -ItemType Directory -Force $DataPath | Out-Null
    $t0 = Get-Date
    $fl = @(& sqlcmd -S $Server -E -C -b -h -1 -W -s '|' -Q "SET NOCOUNT ON; RESTORE FILELISTONLY FROM DISK=N'$Backup'") | Where-Object { $_ -and $_ -match '\|' }
    $moves = @(); $i = 0
    foreach ($l in $fl) { $p = $l -split '\|'; $i++; $ext = if ($p[2] -eq 'L') { 'ldf' } else { 'ndf' }; $moves += "MOVE N'$($p[0])' TO N'$DataPath\${Database}_$i.$ext'" }
    & sqlcmd -S $Server -E -C -b -t 0 -Q "RESTORE DATABASE [$Database] FROM DISK=N'$Backup' WITH $($moves -join ', '), CHECKSUM, RECOVERY, STATS=50" -o (Join-Path $Work 'restore.out')
    if ($LASTEXITCODE -ne 0) { throw "RESTORE rc $LASTEXITCODE (see $Work\restore.out)" }
    Log ("restored $Database in {0:0} s" -f ((Get-Date) - $t0).TotalSeconds)

    # stream under test: chosen from the copy's data (Select-NightlyStream), never a fixed id
    $stream = $null; $dsId = $null
    if (-not $SkipPiSync) { $stream = Select-NightlyStream -Streams (Get-NightlyStreams $Database) -Code $StreamCode; $dsId = $stream.DataSourceId }

    # neutralise everything except the source under test (copy only)
    $keep = if ($dsId) { "AND Id<>$dsId" } else { '' }
    Sql $Database "UPDATE ext.DataSource SET IsActive=0 WHERE IsActive=1 $keep; UPDATE ext.CollectionSchedule SET IsEnabled=0 WHERE IsEnabled=1; UPDATE itg.NotificationOutbox SET State='Cancelled' WHERE State='Pending';" | Out-Null
    Log "neutralised copy: other data sources off, collection schedules off, pending notifications cancelled; stream under test $(if ($stream) { "$($stream.Code) id=$($stream.Id)" }) data source id=$dsId"

    # documents
    $periods = @{}
    foreach ($d in $RecalcDocuments) {
        $pk = Sql $Database "SELECT MAX(PeriodKey) FROM calc.CalculationRun WHERE DocumentId=$d AND PeriodKey IS NOT NULL"
        if ($pk.Count -ne 1 -or $pk[0] -notmatch '^\d{6}$') { throw "document $d has no calculation period on the copy" }
        $periods[$d] = [int]$pk[0]
    }
    if ($OpenDocumentId -le 0) {
        $big = Sql $Database "SELECT TOP 1 CONCAT(ti.DocumentId,'|',ti.PeriodKey,'|',ti.Id) FROM doc.TableRow tr JOIN doc.TableInstance ti ON ti.Id=tr.TableInstanceId GROUP BY ti.DocumentId, ti.PeriodKey, ti.Id ORDER BY COUNT_BIG(*) DESC"
    }
    else {
        $big = Sql $Database "SELECT TOP 1 CONCAT(ti.DocumentId,'|',ti.PeriodKey,'|',ti.Id) FROM doc.TableRow tr JOIN doc.TableInstance ti ON ti.Id=tr.TableInstanceId WHERE ti.DocumentId=$OpenDocumentId GROUP BY ti.DocumentId, ti.PeriodKey, ti.Id ORDER BY COUNT_BIG(*) DESC"
    }
    if ($big.Count -ne 1) { throw 'no document with table rows on the copy' }
    $bigDoc, $bigPeriod, $bigTable = $big[0] -split '\|'

    # ---------------- start the API on the copy ----------------
    $env:ECR_ConnectionStrings__Ecr = "Server=$Server;Database=$Database;Trusted_Connection=True;TrustServerCertificate=True"
    $env:ECR_Bootstrap__Password = 'unused-after-first-start-Aa1'
    $env:ASPNETCORE_URLS = $Api
    $env:ECR_Auth__RequireHttps = 'false'
    $env:ECR_Auth__DataProtection__AllowUnprotectedKeys = 'true'
    $env:ECR_Collection__MonthColumnRouting = 'true'
    $env:ECR_Calculations__SupersededPurge__Enabled = 'true'; $env:ECR_Calculations__SupersededPurge__DeleteEnabled = 'true'; $env:ECR_Calculations__SupersededPurge__RebuildAfter = 'false'
    $env:ECR_Documents__VersionMigration__FromMonthEnabled = 'true'
    $env:ECR_Jobs__Queue__Mode = 'Quartz'   # fx-recalc-queue-mode-fail-closed: Production needs an explicit mode; the copy has no EcrWorker
    Remove-Item Env:ECR_Retention__SubmissionSnapshots__DeleteEnabled -ErrorAction SilentlyContinue
    if (Test-Path $LiveEnvFile) {
        $le = Get-Content $LiveEnvFile -Raw | ConvertFrom-Json
        foreach ($pr in $le.PSObject.Properties) { if ($pr.Name -like 'ECR_*' -and $pr.Name -notlike '*SubmissionSnapshots*') { [Environment]::SetEnvironmentVariable($pr.Name, [string]$pr.Value) } }
    }
    if (Get-NetTCPConnection -State Listen -LocalPort $ApiPort -ErrorAction SilentlyContinue) { throw "port $ApiPort is busy" }
    $run = @{ FilePath = $Dotnet; ArgumentList = ('"{0}"' -f (Join-Path $AppDir 'api\Ecr.Api.dll')) }
    # An app laid out from the CI package is self-contained and runs its exe (as Start-LiveApp.ps1 does).
    $rc = Join-Path $AppDir 'api\Ecr.Api.runtimeconfig.json'
    if ((Test-Path $rc) -and (Get-Content $rc -Raw) -match '"includedFrameworks"') { $run = @{ FilePath = (Join-Path $AppDir 'api\Ecr.Api.exe') } }
    $apiProc = Start-Process @run -WorkingDirectory (Join-Path $AppDir 'api') `
        -RedirectStandardOutput (Join-Path $Work 'api.log') -RedirectStandardError (Join-Path $Work 'api.err.log') -WindowStyle Hidden -PassThru
    Log "api started pid $($apiProc.Id) on $Api"
    $up = $false; $t0 = Get-Date
    while (((Get-Date) - $t0).TotalMinutes -lt 15) {
        if ($apiProc.HasExited) { throw "api exited (see $Work\api.err.log) (see $Work\api.err.log)" }
        try { if ((Invoke-WebRequest "$Api/health/live" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { $up = $true; break } } catch { }
        Start-Sleep -Seconds 3
    }
    if (-not $up) { throw 'api did not become live in 15 min' }
    Log ("api live after {0:0} s" -f ((Get-Date) - $t0).TotalSeconds)

    $script:http = New-Http
    $lr = Call 'POST' '/api/v1/login/windows'
    if ($lr.Status -ne 200) { throw "Windows login on the copy failed: HTTP $($lr.Status)" }
    Enable-HttpCookies
    $me = Call 'GET' '/api/v1/me'
    if ($me.Status -ne 200) { throw "session not accepted after login: GET me HTTP $($me.Status)" }
    Log 'logged in (Windows, current account)'

    # ---------------- measures ----------------
    if (-not $SkipPiSync) {
        # stream sync (the same job as the "Synchronise" button): rows of the stream before/after tell what the read brought
        $before = [long](Sql $Database "SELECT COUNT_BIG(*) FROM calc.CalcSubjectSourceRow WHERE CalcSubjectId=$($stream.Id)")[0]
        Measure-JobCall 'pi_sync' "/api/v1/calc-subjects/$($stream.Id)/sync" $null "stream $($stream.Code) (id $($stream.Id))"
        $after = Sql $Database "SELECT CONCAT(COUNT_BIG(*),'|',SUM(CASE WHEN SyncedAt >= DATEADD(HOUR,-3,SYSUTCDATETIME()) THEN 1 ELSE 0 END)) FROM calc.CalcSubjectSourceRow WHERE CalcSubjectId=$($stream.Id)"
        $pi = $rows | Where-Object { $_.Metric -eq 'pi_sync' } | Select-Object -Last 1
        if ($pi -and $after.Count -eq 1) {
            $ap = $after[0] -split '\|'
            $pi.Detail = "$($pi.Detail) ; rows before $before after $($ap[0]) touched by this sync $($ap[1])"
        }
    }
    if (-not $SkipRecalc) {
        foreach ($d in $RecalcDocuments) {
            Measure-JobCall "recalc_$d" "/api/v1/documents/$d/recalculate" @{ periodKey = $periods[$d]; full = $true } "doc $d period $($periods[$d]) full"
        }
    }
    if (-not $SkipOpen) {
        # ✎ perf-open (all1217): what the user waits for first — document + tables + first screen of the largest table
        # (the grid asks `compact?rows=100` before the whole slice); open_doc below stays the whole slice.
        $t0 = Get-Date; $bad = ''
        foreach ($path in "/api/v1/documents/${bigDoc}?periodKey=$bigPeriod", "/api/v1/documents/$bigDoc/tables?periodKey=$bigPeriod", "/api/v1/documents/$bigDoc/tables/$bigTable/compact?rows=100") {
            $r = Call 'GET' $path
            if ($r.Status -ne 200) { $bad = "HTTP $($r.Status) on $path"; break }
        }
        $sec = ((Get-Date) - $t0).TotalSeconds
        if ($bad) { Add-Row 'open_head' $sec $bad "doc $bigDoc period $bigPeriod"; $runFailed = $true }
        else { Add-Row 'open_head' $sec 'OK' "doc $bigDoc period $bigPeriod table $bigTable (document + tables + first screen, cold)" }

        $t0 = Get-Date; $bad = ''
        foreach ($path in "/api/v1/documents/${bigDoc}?periodKey=$bigPeriod", "/api/v1/documents/$bigDoc/tables?periodKey=$bigPeriod", "/api/v1/documents/$bigDoc/tables/$bigTable") {
            $r = Call 'GET' $path
            if ($r.Status -ne 200) { $bad = "HTTP $($r.Status) on $path"; break }
        }
        $sec = ((Get-Date) - $t0).TotalSeconds
        if ($bad) { Add-Row 'open_doc' $sec $bad "doc $bigDoc period $bigPeriod"; $runFailed = $true }
        else {
            $t1 = Get-Date; [void](Call 'GET' "/api/v1/documents/$bigDoc/tables/$bigTable"); $warm = ((Get-Date) - $t1).TotalSeconds
            Add-Row 'open_doc' $sec 'OK' ("doc $bigDoc period $bigPeriod table $bigTable (document + tables + largest table slice, cold); slice warm {0:0.00} s" -f $warm)
        }
    }
    if (-not $SkipReport) {
        Measure-JobCall 'report' "/api/v1/documents/$bigDoc/export" @{ includeFormulas = $false; includeStyles = $false; language = 'en'; periodKey = [int]$bigPeriod } "export xlsx doc $bigDoc period $bigPeriod"
    }
}
catch {
    $runFailed = $true
    Log "RUN FAILED: $($_.Exception.Message)"
    Add-Row 'run' $null "FAILED" ($_.Exception.Message -replace '\s+', ' ')
}
finally {
    # ---------------- stop our API (only the process we started) ----------------
    if ($apiProc -and -not $apiProc.HasExited) {
        try { $apiProc.Kill(); [void]$apiProc.WaitForExit(30000) } catch { Log "api stop: $($_.Exception.Message)" }
        Log "api pid $($apiProc.Id) stopped"
    }
    # ---------------- DROP the copy (only EcrNightly*) ----------------
    $dropRc = -1
    try {
        Assert-NightlyDbName $Database
        & sqlcmd -S $Server -E -C -b -Q "IF DB_ID(N'$Database') IS NOT NULL BEGIN ALTER DATABASE [$Database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$Database]; END" | Out-Null
        $dropRc = $LASTEXITCODE
        $left = [int](Sql 'master' "SELECT COUNT(*) FROM sys.databases WHERE name=N'$Database'")[0]
        $files = @(Get-ChildItem $DataPath -Filter "${Database}_*" -ErrorAction SilentlyContinue).Count
        $protAfter = (Sql 'master' "SELECT name, state_desc FROM sys.databases WHERE name IN (N'ECR',N'EcrLandUi',N'FLERT',N'EcrLegacyProd') ORDER BY name") -join ','
        Log "DROP $Database rc=$dropRc ; database left=$left ; files left in $DataPath=$files ; protected databases unchanged=$($protBefore -eq $protAfter) [$protAfter]"
        if ($dropRc -ne 0 -or $left -ne 0) { $runFailed = $true }
    }
    catch { Log "DROP FAILED: $($_.Exception.Message)"; $runFailed = $true }
    if ($slot) { Exit-HeavySlot $slot; Log 'heavy slot released' }
}

# ---------------- results, flags, TRACKING ----------------
$dataRows = @($rows | Where-Object { $_.Metric -ne 'run' })
$prevFile = Get-NightlyPreviousFile -Dir $OutDir -Today $today
$prev = if ($prevFile) { Read-NightlyTsv $prevFile } else { $null }
$flags = @(Get-NightlyFlags -Rows @($rows) -Previous $prev -Limits $limits)
$tsv = Join-Path $OutDir "$today.tsv"
Write-NightlyTsv -Path $tsv -Rows @($rows) -Limits $limits -Previous $prev
[IO.File]::WriteAllText((Join-Path $OutDir 'LATEST-FLAGS.txt'), $(if ($flags.Count) { ($flags -join "`r`n") + "`r`n" } else { '' }), (New-Object Text.UTF8Encoding $false))
$summary = (@($dataRows | ForEach-Object { '{0} {1}' -f $_.Metric, $(if ($null -ne $_.Seconds) { ([double]$_.Seconds).ToString('0', $inv) + ' с' } else { $_.Status }) }) -join ', ')
$line = "- НІЧ-прогін $today (копія live, бекап $bakAge год): $summary. " + $(if ($flags.Count) { "[!] $($flags.Count): $($flags -join ' | ')" } else { 'межі в нормі.' }) + " . Файли: nightly\$today.tsv"
if (Test-Path -LiteralPath $TrackingFile) { [IO.File]::AppendAllText($TrackingFile, $line + "`r`n", (New-Object Text.UTF8Encoding $false)) }
Log "tsv $tsv ; flags $($flags.Count) ; tracking line written to $TrackingFile"
foreach ($f in $flags) { Log $f }
if ($runFailed) { exit 1 }
if ($flags.Count) { exit 2 }
exit 0
