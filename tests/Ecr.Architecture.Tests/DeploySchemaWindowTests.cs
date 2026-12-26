using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// S2-04 (аудит 2026-10-09b, HU-13 Q3): <c>deploy-ecr.ps1</c> змінює схему лише після свіжої копії
/// бази (<c>-SkipBackupCheck</c> — для автоматизації) і без живого застосунку — EcrWorker, потім EcrApi
/// зупиняються (з обмеженим очікуванням) до першого <c>sqlcmd</c> зі зміною схеми.
/// </summary>
/// <remarks>
/// Предмет — справжні функції скрипта (вирізаються парсером, <see cref="DeployScriptHarness"/>);
/// <c>Get-Service</c>/<c>Stop-Service</c> підмінено функціями сценарію — служб і SQL тут немає.
/// Тести/мутація — CI, локально не запускались.
/// </remarks>
public sealed class DeploySchemaWindowTests
{
    private const string Body = """
        $script:calls = [System.Collections.Generic.List[string]]::new()
        $script:state = @{}
        $script:hang = ''
        function Get-Service {
            [CmdletBinding()] param([string] $Name)
            if (-not $script:state.ContainsKey($Name)) { return $null }
            $svc = [pscustomobject]@{ Name = $Name; Status = $script:state[$Name] }
            $svc | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value {
                param($status, $timeout)
                $script:calls.Add("wait:$($this.Name):${status}:$($timeout.TotalSeconds)")
                if ($script:hang -eq $this.Name) { throw 'timeout' }
            }
            return $svc
        }
        function Get-CimInstance { [CmdletBinding()] param([string] $ClassName, [string] $Filter) return $null }
        function Stop-Service {
            [CmdletBinding()] param([string] $Name, [switch] $Force, [switch] $NoWait)
            $script:calls.Add("stop:${Name}:force-${Force}:nowait-${NoWait}")
        }
        function Out-Stop([string] $key, [hashtable] $state, [string] $hang = '', [switch] $WhatIf) {
            $script:calls.Clear(); $script:state = $state; $script:hang = $hang
            try {
                $r = @(Stop-EcrServicesForSchema -TimeoutSeconds 7 -WhatIf:$WhatIf)
                "stop.$key.result=$($r -join ',')"
            }
            catch {
                $who = if ($_.Exception.Message -match 'EcrApi') { 'EcrApi' } elseif ($_.Exception.Message -match 'EcrWorker') { 'EcrWorker' } else { '?' }
                "stop.$key.result=threw:$who"
            }
            "stop.$key.calls=$($script:calls -join ';')"
        }
        Out-Stop 'both'    @{ EcrWorker = 'Running'; EcrApi = 'Running' }
        Out-Stop 'apiOnly' @{ EcrApi = 'Running' }
        Out-Stop 'stopped' @{ EcrWorker = 'Stopped'; EcrApi = 'Stopped' }
        Out-Stop 'none'    @{}
        Out-Stop 'hang'    @{ EcrWorker = 'Running'; EcrApi = 'Running' } 'EcrWorker'
        Out-Stop 'whatIf'  @{ EcrWorker = 'Running'; EcrApi = 'Running' } '' -WhatIf

        function Out-Backup([string] $key, [string] $age, [int] $max) {
            $p = Get-SchemaBackupProblem -AgeMinutes $age -MaxAgeHours $max -Database 'Ecr'
            "backup.$key.ok=$($null -eq $p)"
            "backup.$key.hint=$([bool] ($p -and $p.Contains('-SkipBackupCheck')))"
        }
        Out-Backup 'fresh'    '30'   24
        Out-Backup 'edge'     '1440' 24
        Out-Backup 'stale'    '1441' 24
        Out-Backup 'none'     'none' 24
        Out-Backup 'empty'    ''     24
        Out-Backup 'garbage'  'abc'  24
        Out-Backup 'custom'   '3000' 72
        Out-Backup 'skew'     '-5'   24
        """;

    private static readonly Lazy<Dictionary<string, string>> Results =
        new(() => DeployScriptHarness.Run(["Stop-EcrServicesForSchema", "Get-SchemaBackupProblem"], Body));

    /// <remarks>
    /// Мутації (CI): прибрати <c>Stop-Service</c> → <c>both</c>/<c>apiOnly</c> червоні; поміняти порядок
    /// служб → <c>both</c> червоний; прибрати <c>WaitForStatus</c> → червоні виклики <c>wait:</c>; ковтати
    /// виняток очікування → <c>hang</c> червоний; без <c>ShouldProcess</c> → <c>whatIf</c> червоний.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("both", "EcrWorker,EcrApi",
        "stop:EcrWorker:force-True:nowait-True;wait:EcrWorker:Stopped:7;stop:EcrApi:force-True:nowait-True;wait:EcrApi:Stopped:7")]
    [InlineData("apiOnly", "EcrApi", "stop:EcrApi:force-True:nowait-True;wait:EcrApi:Stopped:7")]
    [InlineData("stopped", "", "")]
    [InlineData("none", "", "")]
    [InlineData("hang", "threw:EcrWorker", "stop:EcrWorker:force-True:nowait-True;wait:EcrWorker:Stopped:7")]
    [InlineData("whatIf", "", "")]
    public void Служби_зупиняються_воркер_першим_з_очікуванням_до_зміни_схеми(string key, string result, string calls)
    {
        Assert.Equal(result, DeployScriptHarness.Value(Results.Value, $"stop.{key}.result"));
        Assert.Equal(calls, DeployScriptHarness.Value(Results.Value, $"stop.{key}.calls"));
    }

    private const string WaitBody = """
        $script:waited = @()
        $script:serviceValue = $null
        function Get-ServiceEnvironmentValue {
            param([string] $ServiceName, [string] $Name)
            if ($ServiceName -eq 'EcrApi' -and $Name -eq 'ECR_Jobs__ShutdownTimeoutSeconds') { return $script:serviceValue }
            return $null
        }
        function Get-Service {
            [CmdletBinding()] param([string] $Name)
            $svc = [pscustomobject]@{ Name = $Name; Status = 'Running' }
            $svc | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value {
                param($status, $timeout)
                $script:waited += "$($this.Name):$($timeout.TotalSeconds)"
            }
            return $svc
        }
        function Stop-Service { [CmdletBinding()] param([string] $Name, [switch] $Force, [switch] $NoWait) }
        $script:polls = 0; $script:alive = 0
        function Get-CimInstance { [CmdletBinding()] param([string] $ClassName, [string] $Filter) return [pscustomobject]@{ ProcessId = 4711 } }
        function Get-Process {
            [CmdletBinding()] param([int] $Id)
            $script:polls++
            if ($script:polls -le $script:alive) { return [pscustomobject]@{ Id = $Id; ProcessName = 'Ecr.Api' } }
            return $null
        }
        function Start-Sleep { [CmdletBinding()] param([int] $Milliseconds, [int] $Seconds) }
        $configPath = Join-Path ([System.IO.Path]::GetTempPath()) ('ecr-stop-wait-' + [guid]::NewGuid().ToString('N') + '.json')
        function Out-Wait([string] $key, $service, [string] $file) {
            $script:waited = @(); $script:serviceValue = $service
            if ($file) { Set-Content -Path $configPath -Value $file -Encoding ASCII }
            elseif (Test-Path $configPath) { Remove-Item $configPath }
            $null = Stop-EcrServicesForSchema
            "wait.$key=$($script:waited -join ',')"
        }
        try {
            Out-Wait 'none'    $null ''
            Out-Wait 'service' '300' ''
            Out-Wait 'file'    $null '{ "Jobs": { "ShutdownTimeoutSeconds": 200 } }'
            Out-Wait 'both'    '300' '{ "Jobs": { "ShutdownTimeoutSeconds": 200 } }'
            Out-Wait 'garbage' 'abc' ''
            Out-Wait 'long'    '7200' ''
            $script:polls = 0; $script:alive = 3
            $r = @(Stop-EcrServicesForSchema -TimeoutSeconds 7)
            "gone.result=$($r -join ',')"
            "gone.polls=$($script:polls -ge 3)"
            $script:alive = 2147483647
            try { $null = Stop-EcrServicesForSchema -TimeoutSeconds 7; 'stays.result=stopped' }
            catch { "stays.result=threw:$($_.Exception.Message -match '4711')" }
        }
        finally { if (Test-Path $configPath) { Remove-Item $configPath } }
        """;

    private static readonly Lazy<Dictionary<string, string>> Waits =
        new(() => DeployScriptHarness.Run(["ConvertFrom-JsoncFile", "Get-ConfiguredValue", "Stop-EcrServicesForSchema"], WaitBody));

    /// <summary>
    /// A stop may use the whole <c>Jobs:ShutdownTimeoutSeconds</c> while a job does not end. The update waits a minute longer than that,
    /// otherwise it refuses although the service stops in time.
    /// </summary>
    /// <remarks>
    /// The value of the service environment wins over the file, as in the application; without both, the default of <c>appsettings.json</c>.
    /// Mutation: a wait of 120 s that does not know the setting - red.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("none", null)]
    [InlineData("service", 300)]
    [InlineData("file", 200)]
    [InlineData("both", 300)]
    [InlineData("garbage", null)]
    [InlineData("long", 7200)]
    public void The_update_waits_longer_than_a_stop_may_take(string key, int? limit)
    {
        using var settings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(SourceTree.Root, "src", "Ecr.Api", "appsettings.json")),
            new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var seconds = (limit ?? settings.RootElement.GetProperty("Jobs").GetProperty("ShutdownTimeoutSeconds").GetInt32()) + 60;

        Assert.Equal($"EcrWorker:{seconds},EcrApi:{seconds}", DeployScriptHarness.Value(Waits.Value, $"wait.{key}"));
    }

    /// <summary>
    /// A service may be reported as stopped a moment before its process is gone. The schema changes only after the process has ended, and a
    /// process that stays is a refusal that names it.
    /// </summary>
    /// <remarks>Mutation: no wait for the process after <c>WaitForStatus</c> - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_update_waits_until_the_process_of_the_service_is_gone()
    {
        Assert.Equal("EcrWorker,EcrApi", DeployScriptHarness.Value(Waits.Value, "gone.result"));
        Assert.Equal("True", DeployScriptHarness.Value(Waits.Value, "gone.polls"));
        Assert.Equal("threw:True", DeployScriptHarness.Value(Waits.Value, "stays.result"));
    }

    /// <remarks>
    /// Мутації (CI): прийняти відсутню копію (<c>none</c>) чи порівнювати з годинами замість хвилин →
    /// червоні <c>none</c>/<c>stale</c>/<c>custom</c>; прибрати підказку <c>-SkipBackupCheck</c> → червоні <c>hint</c>.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("fresh", "True", "False")]
    [InlineData("edge", "True", "False")]
    [InlineData("stale", "False", "True")]
    [InlineData("none", "False", "True")]
    [InlineData("empty", "False", "True")]
    [InlineData("garbage", "False", "True")]
    [InlineData("custom", "True", "False")]
    [InlineData("skew", "True", "False")]
    public void Схема_змінюється_лише_після_свіжої_копії_бази(string key, string ok, string hint)
    {
        Assert.Equal(ok, DeployScriptHarness.Value(Results.Value, $"backup.{key}.ok"));
        Assert.Equal(hint, DeployScriptHarness.Value(Results.Value, $"backup.{key}.hint"));
    }

    /// <remarks>
    /// ⛔ Порядок у тексті скрипта: «Крок 2/7» → перевірка копії (з обходом лише через
    /// <c>-FirstDeployment</c>/<c>-SkipBackupCheck</c>) → зупинка служб → перший <c>sqlcmd -i</c> → перезапуск
    /// на кроці 6. Мутація: перенести зупинку після першого <c>Invoke-DeploySql -File</c> → червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Копія_і_зупинка_служб_стоять_перед_першим_скриптом_схеми()
    {
        var script = File.ReadAllText(Path.Combine(SourceTree.Root, "tools", "deploy-ecr.ps1"));

        var skipped = script.IndexOf("Write-Step \"Крок 2/7: схема — ПРОПУЩЕНО", StringComparison.Ordinal);
        var step2 = script.IndexOf("Write-Step \"Крок 2/7: схема ($Database", StringComparison.Ordinal);
        var skipCheck = script.IndexOf("elseif ($SkipBackupCheck)", StringComparison.Ordinal);
        var query = script.IndexOf("FROM msdb.dbo.backupset WHERE database_name", StringComparison.Ordinal);
        var verdict = script.IndexOf("Get-SchemaBackupProblem -AgeMinutes", StringComparison.Ordinal);
        var stop = script.IndexOf("$stoppedForSchema = @(Stop-EcrServicesForSchema)", StringComparison.Ordinal);
        var firstFile = script.IndexOf("Invoke-DeploySql -TargetDb $Database -File", StringComparison.Ordinal);
        var restart = script.IndexOf("Restart-Service -Name EcrApi -Force", StringComparison.Ordinal);

        Assert.True(skipped > 0 && step2 > skipped, "гілки -SkipSchema / кроку 2 не знайдено");
        Assert.True(skipCheck > step2, "обходу -SkipBackupCheck у кроці 2 немає");
        Assert.True(query > skipCheck && verdict > query, "перевірки копії через msdb.dbo.backupset немає після обходу");
        Assert.True(stop > verdict, "служби зупиняються раніше, ніж перевірено копію (простій без копії)");
        Assert.True(firstFile > stop, "перший скрипт схеми виконується до зупинки служб");
        Assert.True(restart > firstFile, "служби не піднімаються після зміни схеми");

        var queryLine = script[query..script.IndexOf('\n', query)];
        Assert.Contains("type IN ('D', 'I')", queryLine, StringComparison.Ordinal);
    }
}
