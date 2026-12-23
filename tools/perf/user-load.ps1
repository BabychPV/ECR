<#
.SYNOPSIS
    AC-2 (integ-perf-budget-1000): N virtual users (default 1000) on a database COPY - document list, document open
    (card -> tables -> first page of the compact slice), Issues panel (whole year) and a one-cell PATCH; p50/p95/p99 per
    step against the budget of docs/reference/design/14-performance.md section 2.0.

.DESCRIPTION
    Unattended night run (the coordinator starts it on a quiet PC). The script:
      1. refuses protected databases (ECR, EcrLandUi, FLERT, EcrLegacyProd, PIFD) and any database without -ConfirmCopy;
      2. refuses a busy -Port (a foreign application there would receive the load and its database the writes);
      3. starts ONE application process (-AppDll) against the copy (own port, HTTP, Windows sign-in allowed over NTLM on
         localhost, queue mode -QueueMode) - so the load can only reach the copy;
      4. signs in -Sessions times (Windows sign-in of the current account, or local test accounts from -UsersCsv) and
         finds targets by data, not by codes: documents of -PeriodKey, a table with rows, a writable numeric column
         (no formula, no lookup, not read-only) on a sheet that is not Submitted/Approved;
      5. runs -Users virtual users for -DurationSeconds (ramp -RampSeconds), each in a loop with exponential think time
         (-ThinkMs mean): list -> open -> Issues -> PATCH (share -PatchShare, the row version comes from the slice it
         just opened, as the grid does);
      6. reports per step: count, errors by HTTP status (409 and 429 apart), p50/p95/p99/max and share within budget;
         JSON + Markdown in -OutDir;
      7. watches the run every -GuardIntervalSec: with -GuardUrl (a health address of an application that must not suffer)
         -GuardStrikes slow or failed answers in a row stop it, and so does a processor above -GuardCpuPercent for
         -GuardCpuSeconds. A stopped run writes its report too and ends with exit code 3 (2: over the budget);
      8. records the memory of the application with its child processes and of -WatchProcess (names, for example a browser):
         growth is the last quarter of the run against the first one after the ramp;
      9. stops ONLY the process it started (by PID). It never deletes data; PATCH writes synthetic numbers into the copy.
     10. refuses to start while the copy can reach the outside world: an active data source, an enabled collection schedule,
         an enabled notification channel or mail settings. It names them, prints the statement that turns them off and looks
         again after the application has started. It never changes them itself; the mail server of the configuration is hidden.
    -DryRun: no network, no database, no application - compiles the driver, checks the guards and runs the same engine on
    a fake transport (random delays and canned answers) to prove the statistics and the report end to end.

.EXAMPLE
    powershell -File tools\perf\user-load.ps1 -Server localhost -Database EcrScratch_load -ConfirmCopy -PeriodKey 202612 `
        -AppDll C:\ecr-wt\load-app\Ecr.Api.dll -Users 1000 -Sessions 50 -DurationSeconds 900 -OutDir C:\ecr-wt\load-out

.EXAMPLE
    powershell -File tools\perf\user-load.ps1 -DryRun -Database EcrScratch_load -ConfirmCopy -Users 200 -DurationSeconds 5
#>
[CmdletBinding()]
param(
    [string] $Server = 'localhost',
    [Parameter(Mandatory)] [string] $Database,
    [switch] $ConfirmCopy,
    [int] $PeriodKey,
    [string] $AppDll,
    [int] $Port = 5790,
    [ValidateSet('Quartz', 'Database')] [string] $QueueMode = 'Database',
    [hashtable] $AppEnv = @{},
    [string] $SqlLogin,   # SQL sign-in instead of the Windows account; its password comes only from ECR_SQL_PASSWORD
    # Text on purpose: PowerShell reads "25,50" as the number 2550. See Read-Count.
    $Users = '1000',
    [int] $MaxUsers = 2000,
    $Sessions = '50',
    [string] $UsersCsv,
    $DurationSeconds = '900',
    $RampSeconds = '120',
    [int] $ThinkMs = 2400,
    [ValidateRange(0.0, 1.0)] [double] $PatchShare = 0.5,
    [int] $FirstRows = 200,
    [int] $MaxTargets = 200,
    [switch] $AllowFewerTargets,
    [int] $ProbeLimit = 400,
    [int] $RequestTimeoutSec = 120,
    [int] $StartupTimeoutSec = 300,
    [int] $Seed = 20261221,
    [string] $GuardUrl,
    [int] $GuardSlowMs = 2000,
    [ValidateRange(1, 100)] [int] $GuardStrikes = 3,
    [ValidateRange(1, 600)] [int] $GuardIntervalSec = 10,
    [ValidateRange(1, 101)] [int] $GuardCpuPercent = 90,  # 101: the processor is not watched
    [int] $GuardCpuSeconds = 60,
    [string[]] $WatchProcess = @(),
    [ValidateSet('None', 'HealthFails', 'HealthSlow', 'Cpu')] [string] $DryRunFault = 'None',
    # Empty = tools/perf/out. Not a default value here: Windows PowerShell 5.1 started with -File has no $PSScriptRoot yet.
    [string] $OutDir,
    [switch] $DryRun
)

$ErrorActionPreference = 'Stop'
if (-not $OutDir) { $OutDir = Join-Path $PSScriptRoot 'out' }

# --- 1. Guards (before anything else, also in -DryRun) -------------------------------------------------------------
$protected = @('ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd', 'PIFD')
foreach ($p in $protected) {
    if ([string]::Equals($Database.Trim(), $p, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refused: $Database is a protected database. Use a copy."
    }
}
if (-not $ConfirmCopy) { throw "Refused: pass -ConfirmCopy to state that $Database is a disposable copy." }

# A count is digits only: a list or a number with a separator is refused instead of being read as another number.
function Read-Count([string] $name, $value, [int] $min) {
    $number = 0
    if (@($value).Count -ne 1 -or "$value" -notmatch '^[0-9]+$' -or -not [int]::TryParse("$value", [ref] $number) -or $number -lt $min) {
        throw "Refused: -$name is '$value'. Pass one whole number from $min, digits only (one run has one number of users)."
    }
    return $number
}

$Users = Read-Count 'Users' $Users 1
$Sessions = Read-Count 'Sessions' $Sessions 1
$DurationSeconds = Read-Count 'DurationSeconds' $DurationSeconds 1
$RampSeconds = Read-Count 'RampSeconds' $RampSeconds 0
if ($Users -gt $MaxUsers) { throw "Refused: -Users $Users is above -MaxUsers $MaxUsers. If you mean it, pass a bigger -MaxUsers." }
if ($SqlLogin -and -not $env:ECR_SQL_PASSWORD) { throw 'Refused: -SqlLogin needs the password in the environment variable ECR_SQL_PASSWORD.' }
if (-not $DryRun) {
    if (-not $AppDll -or -not (Test-Path $AppDll)) { throw "Application not found: '$AppDll' (pass -AppDll: Ecr.Api.dll of a Release build or Ecr.Api.exe of an unpacked MSI)." }
    if (-not $PeriodKey) { throw 'Pass -PeriodKey (an open period of the copy, e.g. 202612).' }
    if ($UsersCsv -and -not (Test-Path $UsersCsv)) { throw "Users file not found: $UsersCsv" }
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# Budget p95, ms (14-performance.md section 2.0; all are targets until this run measures them).
$budget = [ordered]@{
    'list'          = 300
    'document'      = 300
    'tables'        = 300
    'slice-first'   = 1200
    'open'          = 1500
    'issues-year'   = 1000
    'patch'         = 120
}

# --- Helpers (tests/Ecr.Architecture.Tests/UserLoadToolTests.cs runs them one by one) -----------------------------------

# Windows PowerShell 5.1 passes a JSON array on as ONE object, so @(... | ConvertFrom-Json) has one element.
function ConvertFrom-JsonItems([string] $json) {
    $parsed = ConvertFrom-Json $json
    foreach ($item in $parsed) { $item }
}

# The application reads appsettings.json from its working folder.
function Get-AppStartArguments([string] $dll, [string] $log) {
    $file = (Get-Item -LiteralPath $dll).FullName
    $a = @{ WorkingDirectory = (Split-Path $file); RedirectStandardOutput = $log; RedirectStandardError = "$log.err" }
    # Ecr.Api.exe of an unpacked MSI brings its own runtime; a build output is started by dotnet.
    if ($file -like '*.exe') { $a.FilePath = $file } else { $a.FilePath = 'dotnet'; $a.ArgumentList = "`"$file`"" }
    return $a
}

function Assert-Targets([int] $found, [int] $patchable, [int] $wanted, [double] $patchShare, [bool] $allowFewer) {
    if ($found -eq 0) { throw 'Refused: no table with rows was found in this period. Check -PeriodKey and the rights of the account.' }
    $problems = @()
    if ($found -lt $wanted) { $problems += "only $found of $wanted targets were found, so users would share documents and the result would describe another load" }
    if ($patchShare -gt 0 -and $patchable -eq 0) { $problems += 'no table with a writable number was found, so nothing would be saved' }
    if ($problems.Count -eq 0) { return }
    $text = $problems -join '; '
    if (-not $allowFewer) { throw "Refused: $text. Use a copy with more documents, a smaller -Users or -MaxTargets, or pass -AllowFewerTargets." }
    Write-Warning "$text (-AllowFewerTargets)."
}

# What of the copy could reach a real source or a mailbox during the run: one row per kind with the number of enabled ones.
$outsideSql = @'
SELECT N'ext.DataSource' AS What, N'IsActive' AS Switch, COUNT(*) AS Number FROM ext.DataSource WHERE IsActive = 1
UNION ALL SELECT N'ext.CollectionSchedule', N'IsEnabled', COUNT(*) FROM ext.CollectionSchedule WHERE IsEnabled = 1
UNION ALL SELECT N'sys_ecr.NotificationChannel', N'IsEnabled', COUNT(*) FROM sys_ecr.NotificationChannel WHERE IsEnabled = 1
UNION ALL SELECT N'sys_ecr.SmtpSettings', N'IsEnabled', COUNT(*) FROM sys_ecr.SmtpSettings WHERE IsEnabled = 1
'@

function Assert-NothingOutside($rows, [string] $database, [string] $when) {
    if (@($rows).Count -ne 4) { throw "Refused $($when): the sources and the mail of $database could not be checked." }
    $on = @($rows | Where-Object { [int]$_.Number -gt 0 })
    if ($on.Count -eq 0) { return }
    $names = ($on | ForEach-Object { "$($_.What) ($($_.Number))" }) -join ', '
    $sql = ($on | ForEach-Object { "UPDATE $($_.What) SET $($_.Switch) = 0 WHERE $($_.Switch) = 1;" }) -join ' '
    throw "Refused $($when): $database still has something switched on that reaches real sources or sends messages: $names. Run this in the COPY and start again: USE [$database]; $sql"
}

# -AppEnv is for settings of the application; the database and the address were checked above and stay as they are.
function Assert-AppEnv([hashtable] $values) {
    foreach ($k in $values.Keys) {
        if ("$k" -match '(?i)ConnectionStrings|^ASPNETCORE_|^(ECR_)?(Kestrel|URLS|Smtp)') { throw "Refused: -AppEnv may not set $k. Use -Server, -Database and -Port." }
    }
}

function Read-Rows([string] $connection, [string] $sql) {
    $c = New-Object System.Data.SqlClient.SqlConnection $connection
    try {
        $c.Open(); $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 60
        $table = New-Object System.Data.DataTable; $table.Load($cmd.ExecuteReader()); foreach ($row in $table.Rows) { $row }
    }
    finally { $c.Dispose() }
}

function New-Guard([int] $slowMs, [int] $strikes, [int] $cpuPercent, [int] $cpuSeconds) {
    return @{ slowMs = $slowMs; strikes = $strikes; cpuPercent = $cpuPercent; cpuSeconds = $cpuSeconds; bad = 0; busySince = $null }
}

# One look at the health answer (ms; -1 failed; $null not asked) and the processor (percent; $null unknown). Returns why to stop, or nothing.
function Update-Guard([hashtable] $guard, $healthMs, $cpu, [double] $atSeconds) {
    if ($null -ne $healthMs) {
        if ($healthMs -lt 0 -or $healthMs -gt $guard.slowMs) { $guard.bad++ } else { $guard.bad = 0 }
        if ($guard.bad -ge $guard.strikes) { return "the health address failed or needed more than $($guard.slowMs) ms $($guard.bad) times in a row" }
    }
    if ($null -eq $cpu -or $cpu -le $guard.cpuPercent) { $guard.busySince = $null; return }
    if ($null -eq $guard.busySince) { $guard.busySince = $atSeconds }
    if ($atSeconds - $guard.busySince -ge $guard.cpuSeconds) { return "the processor was above $($guard.cpuPercent) % for $($guard.cpuSeconds) s" }
}

function Get-HealthMs([string] $url, [int] $slowMs) {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    try { $null = Invoke-WebRequest -UseBasicParsing -TimeoutSec ([math]::Max(1, [math]::Ceiling($slowMs / 1000) + 1)) $url; return [int]$watch.ElapsedMilliseconds }
    catch { return -1 }
}

function Get-CpuPercent {
    try { return [int](Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'" -ErrorAction Stop).PercentProcessorTime } catch { return $null }
}

# Private memory now: the application with its child processes (the job worker), then every watched name.
function Get-MemorySample([int] $rootId, [string] $rootName, [string[]] $names, [double] $atSeconds) {
    $ids = @($rootId)
    try {
        $all = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId -ErrorAction Stop)
        for ($i = 0; $i -lt $ids.Count; $i++) { $ids += @($all | Where-Object { $_.ParentProcessId -eq $ids[$i] -and $ids -notcontains $_.ProcessId } | ForEach-Object { [int]$_.ProcessId }) }
    }
    catch { }  # no CIM here (Linux): the application alone
    $sum = { param($list) [math]::Round((@($list) | Measure-Object PrivateMemorySize64 -Sum).Sum / 1MB, 1) }
    $own = @(Get-Process -Id $ids[0] -ErrorAction SilentlyContinue)
    if ($own.Count -gt 0) { [pscustomobject]@{ at = $atSeconds; name = $rootName; mb = (& $sum $own) } }
    if ($ids.Count -gt 1) {
        $children = @(Get-Process -Id $ids[1..($ids.Count - 1)] -ErrorAction SilentlyContinue)
        if ($children.Count -gt 0) { [pscustomobject]@{ at = $atSeconds; name = "$rootName, child processes"; mb = (& $sum $children) } }
    }
    foreach ($name in $names) {
        $found = @(Get-Process -Name $name -ErrorAction SilentlyContinue)
        if ($found.Count -gt 0) { [pscustomobject]@{ at = $atSeconds; name = $name; mb = (& $sum $found) } }
    }
}

# Per process: the start, the biggest value, and the growth between the first and the last quarter of the samples after the ramp.
function Get-MemorySummary($samples, [double] $rampSeconds) {
    $average = { param($list) (@($list) | Measure-Object mb -Average).Average }
    foreach ($group in @($samples | Group-Object name)) {
        $all = @($group.Group | Sort-Object at)
        $steady = @($all | Where-Object { $_.at -ge $rampSeconds })
        $part = [math]::Max(1, [math]::Floor($steady.Count / 4))
        $growth = $null
        if ($steady.Count -ge 2) { $growth = [math]::Round((& $average ($steady | Select-Object -Last $part)) - (& $average ($steady | Select-Object -First $part)), 1) }
        [pscustomobject]@{ name = $group.Name; samples = $all.Count; startMb = $all[0].mb; maxMb = ($all | Measure-Object mb -Maximum).Maximum; endMb = $all[-1].mb; growthMb = $growth }
    }
}

# Runs the engine and looks at it from outside; the engine ends by its time or because of the guard.
function Invoke-Watched($engine, [int] $appId, [string] $appName, [double] $intervalSec, [scriptblock] $health, [scriptblock] $cpu) {
    $guard = New-Guard $GuardSlowMs $GuardStrikes $GuardCpuPercent $GuardCpuSeconds
    $memory = New-Object System.Collections.ArrayList
    $why = $null
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $engine.Start()
    do {
        $at = $watch.Elapsed.TotalSeconds
        foreach ($s in @(Get-MemorySample $appId $appName $WatchProcess $at)) { $null = $memory.Add($s) }
        if (-not $why) {
            $why = Update-Guard $guard (& $health) (& $cpu) $at
            if (-not $why -and -not (Get-Process -Id $appId -ErrorAction SilentlyContinue)) { $why = 'the application under load has ended by itself' }
            if ($why) { Write-Warning "Stopping the run: $why."; $engine.Stop() }
        }
    } while (-not $engine.Wait([int]($intervalSec * 1000)))
    foreach ($s in @(Get-MemorySample $appId $appName $WatchProcess $watch.Elapsed.TotalSeconds)) { $null = $memory.Add($s) }
    return @{ stopped = $why; memory = @($memory.ToArray()) }
}

Assert-AppEnv $AppEnv

# --- 2. Driver (C# 5: compiles on Windows PowerShell 5.1 and on PowerShell 7) ------------------------------------------
$driver = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace EcrUserLoad
{
    public sealed class Resp { public int Status; public string Body; }

    public abstract class Transport
    {
        public abstract Task<Resp> SendAsync(int session, string method, string path, string body, CancellationToken ct);
    }

    public sealed class Target
    {
        public long DocumentId;
        public int PeriodKey;
        public long TableInstanceId;
        public string RowKey;      // null: read-only target (no PATCH)
        public string ColumnCode;
        public bool IntColumn;
    }

    public sealed class Sample { public string Name; public double Ms; public int Status; }

    public sealed class OpStat
    {
        public string Name; public int Count; public int Ok; public double P50; public double P95; public double P99; public double Max;
        public double WithinBudgetShare; public int BudgetMs; public Dictionary<string, int> Errors;
    }

    public static class Json
    {
        public static string Escape(string s)
        {
            var b = new StringBuilder(s.Length + 8);
            foreach (var ch in s)
            {
                switch (ch)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    default:
                        if (ch < ' ') b.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else if (ch == '/') b.Append("/");
                        else b.Append(ch);
                        break;
                }
            }
            return b.ToString();
        }

        /// <summary>
        /// Regex for a JSON string value as a server may write it: System.Text.Json escapes non-ASCII and HTML-sensitive
        /// characters as \uXXXX by default, so every character outside [A-Za-z0-9 _.:-] matches its literal or escaped form.
        /// </summary>
        public static string Pattern(string s)
        {
            var b = new StringBuilder();
            foreach (var ch in s)
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == ' ' || ch == '_' || ch == '.' || ch == ':' || ch == '-')
                {
                    b.Append(ch);
                    continue;
                }
                var hex = ((int)ch).ToString("x4", CultureInfo.InvariantCulture);
                var literal = ch == '"' ? "\\\\\"" : ch == '\\' ? "\\\\\\\\" : Regex.Escape(ch.ToString());
                b.Append("(?:").Append(literal).Append("|\\\\u(?i:").Append(hex).Append("))");
            }
            return b.ToString();
        }
    }

    public sealed class HttpTransport : Transport
    {
        private readonly HttpClient[] clients;

        public HttpTransport(string baseUrl, int sessions, int timeoutSec)
        {
            // .NET Framework (Windows PowerShell 5.1): the default of 2 connections per host would serialise the load. By
            // reflection: on .NET (PowerShell 7) the type is obsolete and HttpClient has no such limit.
            var spm = typeof(HttpClient).Assembly.GetType("System.Net.ServicePointManager") ?? Type.GetType("System.Net.ServicePointManager, System");
            if (spm != null && typeof(object).Assembly.GetName().Name == "mscorlib")
            {
                var limit = spm.GetProperty("DefaultConnectionLimit");
                if (limit != null) limit.SetValue(null, 4096, null);
            }
            int w, io; ThreadPool.GetMinThreads(out w, out io);
            ThreadPool.SetMinThreads(Math.Max(w, 256), Math.Max(io, 256));
            clients = new HttpClient[sessions];
            for (var i = 0; i < sessions; i++)
            {
                var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true, UseDefaultCredentials = true, AllowAutoRedirect = false };
                clients[i] = new HttpClient(handler) { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(timeoutSec) };
            }
        }

        public int Sessions { get { return clients.Length; } }

        public override async Task<Resp> SendAsync(int session, string method, string path, string body, CancellationToken ct)
        {
            try
            {
                using (var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = body == null ? null : new StringContent(body, Encoding.UTF8, "application/json") })
                using (var response = await clients[session % clients.Length].SendAsync(request, ct).ConfigureAwait(false))
                {
                    var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return new Resp { Status = (int)response.StatusCode, Body = text };
                }
            }
            catch (TaskCanceledException)
            {
                return new Resp { Status = ct.IsCancellationRequested ? -2 : -1, Body = "timeout" };
            }
            catch (HttpRequestException e)
            {
                return new Resp { Status = -3, Body = e.Message };
            }
        }

        /// <summary>Windows sign-in (Negotiate) of the current account; the cookie stays in the session's container.</summary>
        public async Task<int> LoginWindowsAsync(int session)
        {
            var r = await SendAsync(session, "POST", "/api/v1/login/windows", null, CancellationToken.None).ConfigureAwait(false);
            return r.Status;
        }

        /// <summary>Local sign-in of a test account.</summary>
        public async Task<int> LoginLocalAsync(int session, string user, string password)
        {
            var body = "{\"userName\":\"" + Json.Escape(user) + "\",\"password\":\"" + Json.Escape(password) + "\"}";
            var r = await SendAsync(session, "POST", "/api/v1/login/local", body, CancellationToken.None).ConfigureAwait(false);
            return r.Status;
        }

        public string Get(int session, string path)
        {
            var r = SendAsync(session, "GET", path, null, CancellationToken.None).GetAwaiter().GetResult();
            if (r.Status != 200) throw new InvalidOperationException("GET " + path + " returned " + r.Status + ": " + Trim(r.Body));
            return r.Body;
        }

        private static string Trim(string s) { return s == null ? "" : (s.Length > 300 ? s.Substring(0, 300) : s); }
    }

    /// <summary>No network: random delays and canned answers in the shapes the engine parses (dry run).</summary>
    public sealed class FakeTransport : Transport
    {
        private int counter;

        public override async Task<Resp> SendAsync(int session, string method, string path, string body, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref counter);
            var delay = 2 + (n * 7919 % 40);
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (TaskCanceledException) { return new Resp { Status = -2, Body = "" }; }
            if (path.Contains("/compact"))
                // Row key as System.Text.Json writes it by default: non-ASCII and '+' escaped as \uXXXX, the quote as \".
                return new Resp { Status = 200, Body = "{\"cellColumns\":[\"N1\"],\"rows\":[{\"k\":\"\\u0420\\\"1\\u002B\",\"v\":\"AAAAAAAAB9E=\",\"c\":[0,1]}]}" };
            if (method == "PATCH")
            {
                if (body == null || !body.Contains("\"baseVersion\":\"AAAAAAAAB9E=\"")) return new Resp { Status = 400, Body = "bad body" };
                return n % 97 == 0
                    ? new Resp { Status = 409, Body = "{\"errorCode\":\"ECR-CELL-0409\"}" }
                    : new Resp { Status = 200, Body = "{\"appliedCells\":1,\"rowVersions\":{\"\\u0420\\\"1\\u002B\":\"AAAAAAAAB9I=\"}}" };
            }
            return new Resp { Status = n % 211 == 0 ? 429 : 200, Body = "{}" };
        }
    }

    public sealed class Engine
    {
        private readonly Transport transport;
        private readonly Target[] targets;
        private readonly int users, sessions, rampMs, durationMs, thinkMs, firstRows, seed;
        private readonly double patchShare;
        private readonly ConcurrentQueue<Sample> samples = new ConcurrentQueue<Sample>();
        private int iterations;

        public Engine(Transport transport, Target[] targets, int users, int sessions, int rampSeconds, int durationSeconds,
            int thinkMs, double patchShare, int firstRows, int seed)
        {
            if (targets == null || targets.Length == 0) throw new ArgumentException("no targets");
            this.transport = transport; this.targets = targets; this.users = users; this.sessions = Math.Max(1, sessions);
            this.rampMs = Math.Max(0, rampSeconds) * 1000; this.durationMs = durationSeconds * 1000; this.thinkMs = Math.Max(0, thinkMs);
            this.patchShare = patchShare; this.firstRows = Math.Max(1, firstRows); this.seed = seed;
        }

        public int Iterations { get { return iterations; } }
        public double WallSeconds { get; private set; }

        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly Stopwatch clock = new Stopwatch();
        private Task all;

        public void Start()
        {
            clock.Start();
            stop.CancelAfter(durationMs + rampMs);
            var tasks = new Task[users];
            for (var i = 0; i < users; i++)
            {
                var vu = i;
                tasks[i] = Task.Run(() => UserAsync(vu, stop.Token));
            }
            all = Task.WhenAll(tasks);
        }

        /// <summary>Ends the run early; what was measured so far stays.</summary>
        public void Stop() { stop.Cancel(); }

        /// <summary>True when every user has finished.</summary>
        public bool Wait(int milliseconds)
        {
            if (!all.Wait(milliseconds)) return false;
            if (clock.IsRunning) { clock.Stop(); WallSeconds = clock.Elapsed.TotalSeconds; stop.Dispose(); }
            return true;
        }

        private async Task UserAsync(int vu, CancellationToken ct)
        {
            var random = new Random(seed + vu);
            var target = targets[vu % targets.Length];
            var session = vu % sessions;
            var pk = target.PeriodKey.ToString(CultureInfo.InvariantCulture);
            var doc = target.DocumentId.ToString(CultureInfo.InvariantCulture);
            var table = target.TableInstanceId.ToString(CultureInfo.InvariantCulture);
            var versionPattern = target.RowKey == null ? null
                : new Regex("\"k\":\"" + Json.Pattern(target.RowKey) + "\",\"v\":\"([^\"]+)\"", RegexOptions.CultureInvariant);
            var patchVersionPattern = target.RowKey == null ? null
                : new Regex("\"rowVersions\":\\{[^}]*\"" + Json.Pattern(target.RowKey) + "\":\"([^\"]+)\"", RegexOptions.CultureInvariant);

            if (rampMs > 0 && !await Pause((int)((long)rampMs * vu / Math.Max(1, users)), ct).ConfigureAwait(false)) return;
            var iteration = 0;
            while (!ct.IsCancellationRequested)
            {
                iteration++;
                await Call(session, "list", "GET", "/api/v1/documents?periodKey=" + pk, null, ct).ConfigureAwait(false);
                if (!await Think(random, ct).ConfigureAwait(false)) break;

                var open = Stopwatch.StartNew();
                var a = await Call(session, "document", "GET", "/api/v1/documents/" + doc, null, ct).ConfigureAwait(false);
                var b = await Call(session, "tables", "GET", "/api/v1/documents/" + doc + "/tables?periodKey=" + pk, null, ct).ConfigureAwait(false);
                var c = await Call(session, "slice-first", "GET", "/api/v1/documents/" + doc + "/tables/" + table + "/compact?rows="
                    + firstRows.ToString(CultureInfo.InvariantCulture), null, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                Record("open", open.Elapsed.TotalMilliseconds, a.Status != 200 ? a.Status : b.Status != 200 ? b.Status : c.Status);
                string version = null;
                if (versionPattern != null && c.Status == 200)
                {
                    var m = versionPattern.Match(c.Body ?? "");
                    if (m.Success) version = m.Groups[1].Value;
                }
                if (!await Think(random, ct).ConfigureAwait(false)) break;

                await Call(session, "issues-year", "GET", "/api/v1/documents/" + doc + "/calculation-issues?periodKey=" + pk + "&year=true", null, ct).ConfigureAwait(false);
                if (!await Think(random, ct).ConfigureAwait(false)) break;

                if (version != null && random.NextDouble() < patchShare)
                {
                    // Synthetic value, unique per user and iteration (the copy only).
                    var value = target.IntColumn
                        ? (100000 + vu * 1000 + iteration % 1000).ToString(CultureInfo.InvariantCulture)
                        : (vu + iteration / 1000.0m).ToString("0.000", CultureInfo.InvariantCulture);
                    var body = "{\"tableInstanceId\":" + table + ",\"periodKey\":" + pk + ",\"origin\":\"UserEdit\",\"rows\":[{\"rowKey\":\""
                        + Json.Escape(target.RowKey) + "\",\"baseVersion\":\"" + Json.Escape(version) + "\",\"cells\":[{\"columnCode\":\""
                        + Json.Escape(target.ColumnCode) + "\",\"value\":" + value + "}]}]}";
                    var p = await Call(session, "patch", "PATCH", "/api/v1/documents/" + doc + "/cells", body, ct).ConfigureAwait(false);
                    if (p.Status == 200 && patchVersionPattern != null && !patchVersionPattern.IsMatch(p.Body ?? ""))
                        Record("patch-no-version", 0, 0);
                    if (!await Think(random, ct).ConfigureAwait(false)) break;
                }
                Interlocked.Increment(ref iterations);
            }
        }

        private async Task<Resp> Call(int session, string name, string method, string path, string body, CancellationToken ct)
        {
            var watch = Stopwatch.StartNew();
            var r = await transport.SendAsync(session, method, path, body, ct).ConfigureAwait(false);
            if (r.Status != -2) Record(name, watch.Elapsed.TotalMilliseconds, r.Status); // -2: stopped by the end of the run
            return r;
        }

        private void Record(string name, double ms, int status) { samples.Enqueue(new Sample { Name = name, Ms = ms, Status = status }); }

        private async Task<bool> Think(Random random, CancellationToken ct)
        {
            if (thinkMs == 0) return !ct.IsCancellationRequested;
            double u; lock (random) { u = random.NextDouble(); }
            var ms = (int)Math.Min(thinkMs * 10.0, -Math.Log(1.0 - u) * thinkMs);
            return await Pause(ms, ct).ConfigureAwait(false);
        }

        private static async Task<bool> Pause(int ms, CancellationToken ct)
        {
            try { await Task.Delay(ms, ct).ConfigureAwait(false); return true; }
            catch (TaskCanceledException) { return false; }
        }

        public List<OpStat> Summary(IDictionary<string, int> budgets)
        {
            var result = new List<OpStat>();
            foreach (var g in samples.ToArray().GroupBy(s => s.Name).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var ok = g.Where(s => s.Status >= 200 && s.Status < 300).Select(s => s.Ms).OrderBy(x => x).ToArray();
                var budget = 0;
                var hasBudget = budgets != null && budgets.TryGetValue(g.Key, out budget);
                result.Add(new OpStat
                {
                    Name = g.Key, Count = g.Count(), Ok = ok.Length,
                    P50 = Percentile(ok, 50), P95 = Percentile(ok, 95), P99 = Percentile(ok, 99), Max = ok.Length == 0 ? 0 : Math.Round(ok[ok.Length - 1], 1),
                    BudgetMs = budget,
                    WithinBudgetShare = hasBudget && g.Any() ? Math.Round(g.Count(s => s.Status >= 200 && s.Status < 300 && s.Ms <= budget) / (double)g.Count(), 4) : 0,
                    Errors = g.Where(s => s.Status < 200 || s.Status >= 300).GroupBy(s => s.Status.ToString(CultureInfo.InvariantCulture))
                        .ToDictionary(e => e.Key, e => e.Count()),
                });
            }
            return result;
        }

        private static double Percentile(double[] sorted, double p)
        {
            if (sorted.Length == 0) return 0;
            var rank = (int)Math.Ceiling(p / 100.0 * sorted.Length) - 1;
            return Math.Round(sorted[Math.Max(0, Math.Min(rank, sorted.Length - 1))], 1);
        }
    }
}
'@

if (-not ('EcrUserLoad.Engine' -as [type])) {
    if ($PSVersionTable.PSEdition -eq 'Core') {
        Add-Type -TypeDefinition $driver   # PowerShell 7 references the whole .NET reference set by default
    }
    else {
        Add-Type -TypeDefinition $driver -ReferencedAssemblies System.Net.Http, System.Core
    }
}

function Write-Report($engine, [string] $mode, [int] $targetCount, [int] $patchTargets, $watched) {
    $memory = @(Get-MemorySummary $watched.memory $RampSeconds)
    $budgetTable = New-Object 'System.Collections.Generic.Dictionary[string,int]'
    foreach ($k in $budget.Keys) { $budgetTable[$k] = [int]$budget[$k] }
    $stats = $engine.Summary($budgetTable)
    $requests = 0; foreach ($s in $stats) { if ($s.Name -ne 'open' -and $s.Name -ne 'patch-no-version') { $requests += $s.Count } }
    $run = (Get-Date).ToString('yyyyMMdd-HHmmss')
    $report = [ordered]@{
        run = $run; mode = $mode; database = $Database; periodKey = $PeriodKey; users = $Users; sessions = $Sessions
        durationSeconds = $DurationSeconds; rampSeconds = $RampSeconds; thinkMs = $ThinkMs; patchShare = $PatchShare
        firstRows = $FirstRows; queueMode = $QueueMode; targets = $targetCount; patchTargets = $patchTargets
        wallSeconds = [math]::Round($engine.WallSeconds, 1); iterations = $engine.Iterations
        stopped = $watched.stopped; memory = $memory; memorySamples = $watched.memory
        rps = if ($engine.WallSeconds -gt 0) { [math]::Round($requests / $engine.WallSeconds, 1) } else { 0 }
        steps = @($stats | ForEach-Object {
            [ordered]@{ name = $_.Name; count = $_.Count; ok = $_.Ok; p50 = $_.P50; p95 = $_.P95; p99 = $_.P99; max = $_.Max
                budgetP95 = $_.BudgetMs; withinBudget = $_.WithinBudgetShare; errors = $_.Errors } })
    }
    $json = Join-Path $OutDir "user-load-$run.json"
    $report | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 $json
    $md = @(
        "# User load $run ($mode, $Database, period $PeriodKey)", '',
        "$Users users, $Sessions sessions, $DurationSeconds s (+ramp $RampSeconds s), think $ThinkMs ms, PATCH share $PatchShare, queue $QueueMode; targets $targetCount (PATCH $patchTargets); wall $($report.wallSeconds) s, $($report.rps) RPS, iterations $($report.iterations)", '',
        '| step | count | ok | p50 ms | p95 ms | p99 ms | max ms | budget p95 ms | p95 within budget | within budget | errors |',
        '|---|---|---|---|---|---|---|---|---|---|---|'
    )
    foreach ($s in $stats) {
        $verdict = if ($s.BudgetMs -le 0) { '-' } elseif ($s.Ok -gt 0 -and $s.P95 -le $s.BudgetMs) { 'yes' } else { 'NO' }
        $errors = ($s.Errors.Keys | Sort-Object | ForEach-Object { "$($_)x$($s.Errors[$_])" }) -join ' '
        $md += "| $($s.Name) | $($s.Count) | $($s.Ok) | $($s.P50) | $($s.P95) | $($s.P99) | $($s.Max) | $($s.BudgetMs) | $verdict | $($s.WithinBudgetShare) | $errors |"
    }
    if ($watched.stopped) { $md = @($md[0], '', "**STOPPED early: $($watched.stopped).** The numbers cover only the part before it.") + $md[1..($md.Count - 1)] }
    $md += @('', '| memory | samples | start MB | max MB | end MB | growth after the ramp MB |', '|---|---|---|---|---|---|')
    foreach ($m in $memory) { $md += "| $($m.name) | $($m.samples) | $($m.startMb) | $($m.maxMb) | $($m.endMb) | $(if ($null -eq $m.growthMb) { 'too few samples' } else { $m.growthMb }) |" }
    $md += ''
    $md += 'Statuses: -1 client timeout, -3 connection error; 409 = row version conflict (users sharing a row), 429 = rate limit.'
    $md | Set-Content -Encoding utf8 (Join-Path $OutDir "user-load-$run.md")
    $md | ForEach-Object { Write-Host $_ }
    return $report
}

# --- 3. Dry run: same engine, fake transport ------------------------------------------------------------------------------
if ($DryRun) {
    if (-not $PeriodKey) { $now = Get-Date; $PeriodKey = $now.Year * 100 + $now.Month }  # synthetic targets: the current month
    $t = New-Object EcrUserLoad.Target
    $t.DocumentId = 1; $t.PeriodKey = $PeriodKey; $t.TableInstanceId = 1; $t.RowKey = [string][char]0x0420 + '"1+'; $t.ColumnCode = 'N1'; $t.IntColumn = $false
    $ro = New-Object EcrUserLoad.Target
    $ro.DocumentId = 2; $ro.PeriodKey = $PeriodKey; $ro.TableInstanceId = 2
    $RampSeconds = [math]::Min($RampSeconds, 1); $ThinkMs = [math]::Min($ThinkMs, 50)  # fake transport: short ramp and think
    $engine = New-Object EcrUserLoad.Engine ((New-Object EcrUserLoad.FakeTransport), [EcrUserLoad.Target[]]@($t, $ro), $Users, $Sessions,
        $RampSeconds, $DurationSeconds, $ThinkMs, $PatchShare, $FirstRows, $Seed)
    # The fake run is short, so the guard looks often; -DryRunFault gives it the answers of a server in trouble.
    $GuardCpuSeconds = [math]::Min($GuardCpuSeconds, 1)
    $watched = Invoke-Watched $engine $PID 'this script' 0.2 { switch ($DryRunFault) { 'HealthFails' { -1 } 'HealthSlow' { $GuardSlowMs + 1 } default { 1 } } } `
        { if ($DryRunFault -eq 'Cpu') { 100 } else { 0 } }
    $report = Write-Report $engine 'dry-run' 2 1 $watched
    if ($watched.stopped) { Write-Host 'Dry run: the guard stopped the run.'; exit 3 }
    $names = @($report.steps | ForEach-Object { $_.name })
    foreach ($need in 'list', 'document', 'tables', 'slice-first', 'open', 'issues-year') {
        if ($names -notcontains $need) { throw "Dry run: step '$need' was never recorded." }
    }
    if ($PatchShare -gt 0 -and $names -notcontains 'patch') { throw 'Dry run: no PATCH was sent (row version not parsed from the slice?).' }
    if ($names -contains 'patch-no-version') { throw 'Dry run: PATCH answers did not carry the new row version.' }
    $bad = @($report.steps | Where-Object { $_.errors.ContainsKey('400') })
    if ($bad.Count -gt 0) { throw 'Dry run: the PATCH body was malformed (fake transport answered 400).' }
    Write-Host 'Dry run OK: guards, driver compilation, engine, statistics and report.'
    return
}

# --- 4. Application against the copy -------------------------------------------------------------------------------------
$busy = $null
try { $l = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $Port); $l.Start(); $l.Stop() }
catch { $busy = $_.Exception.Message }
if ($busy) { throw "Port $Port is busy (a foreign process): the load would go to a foreign application. Pass another -Port." }

$base = "http://localhost:$Port"
$csb = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$csb['Server'] = $Server; $csb['Database'] = $Database; $csb['TrustServerCertificate'] = $true; $csb['Application Name'] = 'ecr-user-load'
if ($SqlLogin) { $csb['User ID'] = $SqlLogin; $csb['Password'] = $env:ECR_SQL_PASSWORD } else { $csb['Integrated Security'] = $true }
$cs = $csb.ConnectionString
Assert-NothingOutside @(Read-Rows $cs $outsideSql) $Database 'before the start'
$envs = @{
    'ECR_ConnectionStrings__Ecr'                    = $cs
    'ASPNETCORE_URLS'                               = $base
    'ECR_Auth__RequireHttps'                        = 'false'  # HTTP on localhost: a Secure cookie would not be sent back
    'ECR_Auth__DataProtection__AllowUnprotectedKeys' = 'true'  # one-off process, no certificate
    'ECR_Auth__Negotiate__AllowNtlm'                = 'true'   # Negotiate to localhost goes over NTLM
    'ECR_Jobs__Queue__Mode'                         = $QueueMode
    'ECR_Jobs__NightlyRecalculation__Enabled'       = 'false'
    'ECR_Smtp__Host'                                = ' '      # hides a mail server of the configuration file of this PC
}
foreach ($k in $AppEnv.Keys) { $envs["$k"] = "$($AppEnv[$k])" }
foreach ($k in $envs.Keys) { [Environment]::SetEnvironmentVariable($k, $envs[$k], 'Process') }

$log = Join-Path $OutDir 'user-load-app.log'
$start = Get-AppStartArguments $AppDll $log
if ($PSVersionTable.PSEdition -ne 'Core' -or $IsWindows) { $start.WindowStyle = 'Hidden' }  # not supported elsewhere
$app = Start-Process @start -PassThru
try {
    $deadline = (Get-Date).AddSeconds($StartupTimeoutSec)
    while ($true) {
        if ($app.HasExited) { throw "Application exited with code $($app.ExitCode) (see $log)." }
        try { if ((Invoke-WebRequest -UseBasicParsing -TimeoutSec 5 "$base/health/live").StatusCode -eq 200) { break } } catch { }
        if ((Get-Date) -gt $deadline) { throw "Application did not start in $StartupTimeoutSec s (see $log)." }
        Start-Sleep -Seconds 2
    }

    Assert-NothingOutside @(Read-Rows $cs $outsideSql) $Database 'after the start of the application'  # its seed may switch something on

    # --- 5. Sessions -------------------------------------------------------------------------------------------------------
    $http = New-Object EcrUserLoad.HttpTransport ($base, $Sessions, $RequestTimeoutSec)
    $accounts = if ($UsersCsv) { @(Import-Csv $UsersCsv) } else { @() }
    for ($s = 0; $s -lt $Sessions; $s++) {
        $code = if ($accounts.Count -gt 0) {
            $a = $accounts[$s % $accounts.Count]
            $http.LoginLocalAsync($s, $a.userName, $a.password).GetAwaiter().GetResult()
        }
        else { $http.LoginWindowsAsync($s).GetAwaiter().GetResult() }
        if ($code -lt 200 -or $code -ge 300) { throw "Sign-in of session $s returned $code (Windows account not an ECR user of the copy, or wrong test account)." }
        if ($accounts.Count -eq 0 -and $s % 100 -eq 99) { Start-Sleep -Seconds 10 } # Windows sign-in limit: 600/min by default
    }

    # --- 6. Targets by data (no codes, no ids) -------------------------------------------------------------------------------
    $documents = ($http.Get(0, "/api/v1/documents?periodKey=$PeriodKey") | ConvertFrom-Json).items
    if (-not $documents -or @($documents).Count -eq 0) { throw "No documents in period $PeriodKey." }
    $targets = New-Object 'System.Collections.Generic.List[EcrUserLoad.Target]'
    $probes = 0; $patchTargets = 0
    :docs foreach ($doc in @($documents)) {
        if ($targets.Count -ge $MaxTargets) { break }
        $tables = @(ConvertFrom-JsonItems $http.Get(0, "/api/v1/documents/$($doc.id)/tables?periodKey=$PeriodKey"))
        $readOnly = $null
        foreach ($t in $tables) {
            if ($probes -ge $ProbeLimit) { break docs }
            $probes++
            $head = $null
            try { $head = $http.Get(0, "/api/v1/documents/$($doc.id)/tables/$($t.tableInstanceId)/compact?rows=$FirstRows") | ConvertFrom-Json } catch { continue }
            if (@($head.rows).Count -eq 0) { continue }
            if (-not $readOnly) {
                $readOnly = New-Object EcrUserLoad.Target
                $readOnly.DocumentId = [long]$doc.id; $readOnly.PeriodKey = $PeriodKey; $readOnly.TableInstanceId = [long]$t.tableInstanceId
            }
            $state = $null
            if ($doc.sheetStates) { $state = $doc.sheetStates.($t.sheetCode) }
            if ($state -in @('Submitted', 'Approved')) { continue }
            # Permissions of the first row: the full slice (small tables only, it has no paging).
            if ($head.totalRows -and [int]$head.totalRows -gt 2000) { continue }
            $full = $null
            try { $full = $http.Get(0, "/api/v1/documents/$($doc.id)/tables/$($t.tableInstanceId)?periodKey=$PeriodKey") | ConvertFrom-Json } catch { continue }
            if (@($full.rows).Count -eq 0) { continue }
            $firstKey = $full.rows[0].rowKey
            if (@($head.rows | Where-Object { $_.k -eq $firstKey }).Count -eq 0) { continue }
            $denied = @(); if ($full.cellPermissions) { $denied = @($full.cellPermissions.PSObject.Properties.Name) }
            $writable = @($full.columns | Where-Object {
                -not $_.isReadOnly -and -not $_.expression -and -not $_.lookupRegistryDefId -and -not $_.calculatedBy `
                    -and ($denied -notcontains "${firstKey}:$($_.code)") })
            $num = $writable | Where-Object { $_.dataType -in @('Decimal', '2') } | Select-Object -First 1
            $isInt = $false
            if (-not $num) { $num = $writable | Where-Object { $_.dataType -in @('Int', '1') } | Select-Object -First 1; $isInt = [bool]$num }
            if (-not $num) { continue }
            $x = New-Object EcrUserLoad.Target
            $x.DocumentId = [long]$doc.id; $x.PeriodKey = $PeriodKey; $x.TableInstanceId = [long]$t.tableInstanceId
            $x.RowKey = [string]$firstKey; $x.ColumnCode = [string]$num.code; $x.IntColumn = $isInt
            $targets.Add($x); $patchTargets++
            continue docs
        }
        if ($readOnly) { $targets.Add($readOnly) }
    }
    Write-Host "Targets: $($targets.Count) ($patchTargets with a PATCH) among $probes probed tables of $(@($documents).Count) documents."
    # -MaxTargets is the number asked for: with more users than that they share documents by choice (a 409 on a shared row is reported apart).
    Assert-Targets $targets.Count $patchTargets ([math]::Min($Users, $MaxTargets)) $PatchShare $AllowFewerTargets

    # --- 7. Load ---------------------------------------------------------------------------------------------------------------
    $engine = New-Object EcrUserLoad.Engine ($http, $targets.ToArray(), $Users, $Sessions, $RampSeconds, $DurationSeconds, $ThinkMs,
        $PatchShare, $FirstRows, $Seed)
    $health = if ($GuardUrl) { { Get-HealthMs $GuardUrl $GuardSlowMs } } else { { $null } }
    $watched = Invoke-Watched $engine $app.Id 'application' $GuardIntervalSec $health { Get-CpuPercent }
    $report = Write-Report $engine 'http' $targets.Count $patchTargets $watched
    if ($watched.stopped) { exit 3 }
    $failed = @($report.steps | Where-Object { $_.budgetP95 -gt 0 -and ($_.ok -eq 0 -or $_.p95 -gt $_.budgetP95) })
    if ($failed.Count -gt 0) { exit 2 }
}
finally {
    if (-not $app.HasExited) { Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue }
}
