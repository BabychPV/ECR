// tests/Ecr.Architecture.Tests/DeployLiveScriptTests.cs
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// deploy-live-script: постійний <c>tools/live/Deploy-Live.ps1</c> замість тулкіта bNN на кожне вікно. Сторожі, що
/// вирішують «відмовити / йти далі», живуть у <c>tools/live/DeployLive-Lib.ps1</c> без вводу-виводу — тут вони
/// виконуються справжнім pwsh (і на Linux CI), без live і без SQL.
/// </summary>
/// <remarks>
/// Мутаційний доказ (лише цей клас): зсунути межу тихого часу (120→121), прийняти ConfirmLive з bNN, пропустити
/// «невідому» міграцію в плані, дозволити відкат за наявності нової міграції, переставити Backup після Stop або
/// дописати у tools/live рядок відновлення бази — червоніє відповідний тест.
/// </remarks>
public sealed class DeployLiveScriptTests
{
    private static readonly string LiveDir = Path.Combine(SourceTree.Root, "tools", "live");
    private static readonly string Lib = Path.Combine(LiveDir, "DeployLive-Lib.ps1");

    [Theory]
    [InlineData("01:59", true)]
    [InlineData("02:00", false)]
    [InlineData("02:44", false)]
    [InlineData("02:45", true)]
    [InlineData("03:14", true)]
    [InlineData("03:15", false)]
    [InlineData("04:14", false)]
    [InlineData("04:15", true)]
    [InlineData("02:46", true)]
    [InlineData("04:16", true)]
    public void DL_01_тихий_час_live_0200_0245_і_0315_0415(string hhmm, bool allowed)
    {
        Assert.Contains($"Q {hhmm} {(allowed ? "ALLOWED" : "REFUSED")}", TimeTable.Value, StringComparer.Ordinal);
    }

    [Fact]
    public void DL_02_ConfirmLive_лише_точне_слово_LIVE_EcrLandUi_h9()
    {
        const string sha = "1fb9a1589d82b1753d0f98b14f22994548703f16";
        var output = RunLib($$"""
            foreach ($c in 'LIVE:EcrLandUi:1fb9a1589', 'LIVE:EcrLandUi:b68:1fb9a1589', 'LIVE:EcrLandUi:1fb9a1580', 'live:EcrLandUi:1fb9a1589', 'LIVE:FLERT:1fb9a1589', '') {
              try { Assert-DeployConfirm '{{sha}}' $c; "OK [$c]" } catch { "NO [$c]" } }
            try { Get-DeployShortSha 'ABC' | Out-Null; 'SHA-OK' } catch { 'SHA-NO' }
            """);
        Assert.Contains("OK [LIVE:EcrLandUi:1fb9a1589]", output, StringComparison.Ordinal);
        foreach (var bad in new[] { "LIVE:EcrLandUi:b68:1fb9a1589", "LIVE:EcrLandUi:1fb9a1580", "live:EcrLandUi:1fb9a1589", "LIVE:FLERT:1fb9a1589", "" })
        {
            Assert.Contains($"NO [{bad}]", output, StringComparison.Ordinal);
        }

        Assert.Contains("SHA-NO", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DL_03_копія_лише_EcrReh_і_порти_5290_5299_захищені_бази_ніколи()
    {
        var output = RunLib("""
            foreach ($x in @('EcrReh_deploy:5291', 'ECR:5291', 'ecrlandui:5291', 'FLERT:5291', 'EcrLegacyProd:5291', 'EcrDev:5291', 'EcrReh_deploy:5094')) {
              $d, $p = $x -split ':'; try { Assert-DeployCopyTarget $d ([int]$p); "OK $x" } catch { "NO $x" } }
            """);
        Assert.Contains("OK EcrReh_deploy:5291", output, StringComparison.Ordinal);
        foreach (var bad in new[] { "ECR:5291", "ecrlandui:5291", "FLERT:5291", "EcrLegacyProd:5291", "EcrDev:5291", "EcrReh_deploy:5094" })
        {
            Assert.Contains($"NO {bad}", output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DL_04_план_міграцій_verify_apply_і_відмови()
    {
        var output = RunLib("""
            $p = Get-DeployMigrationPlan @('20261201000000_A', '20261202000000_B') @('20261201000000_A', '20261202000000_B'); "MODE1 $($p.Mode) [$($p.Pending -join ',')]"
            $p = Get-DeployMigrationPlan @('20261201000000_A', '20261202000000_B', '20261203000000_C') @('20261201000000_A'); "MODE2 $($p.Mode) from $($p.From) [$($p.Pending -join ',')]"
            try { Get-DeployMigrationPlan @('20261201000000_A') @('20261201000000_A', '20261209000000_Z') | Out-Null; 'UNKNOWN-OK' } catch { 'UNKNOWN-NO' }
            try { Get-DeployMigrationPlan @('20261201000000_A', '20261202000000_B', '20261203000000_C') @('20261201000000_A', '20261203000000_C') | Out-Null; 'GAP-OK' } catch { 'GAP-NO' }
            "NAMES $((Get-DeployMigrationNames @('src/x/Migrations/20261201000000_A.cs', 'src/x/Migrations/20261201000000_A.Designer.cs', 'src/x/Migrations/EcrDbContextModelSnapshot.cs')) -join ',')"
            """);
        Assert.Contains("MODE1 verify []", output, StringComparison.Ordinal);
        Assert.Contains("MODE2 apply from 20261201000000_A [20261202000000_B,20261203000000_C]", output, StringComparison.Ordinal);
        Assert.Contains("UNKNOWN-NO", output, StringComparison.Ordinal);
        Assert.Contains("GAP-NO", output, StringComparison.Ordinal);
        Assert.Contains("NAMES 20261201000000_A", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Designer", output.Split("NAMES")[1], StringComparison.Ordinal);
    }

    [Fact]
    public void DL_05_відкат_без_нової_міграції_так_із_нею_відмова_без_відновлення_бази()
    {
        var output = RunLib("""
            $a = Get-DeployRollbackPlan @('20261201000000_A', '20261202000000_B') @('20261201000000_A', '20261202000000_B'); "SAME $($a.Allowed)"
            $b = Get-DeployRollbackPlan @('20261201000000_A') @('20261201000000_A', '20261202000000_B'); "NEW $($b.Allowed) $($b.Reason)"
            $h = Get-DeployLiveHistory @(
              '09d88b4edc2ea90dcec536a2e2bfbf345cd46978 09d88b4ed 13.12 20:00 app-09d88b4ed api 1 (0 migrations; worker-09d88b4ed EcrWorker)',
              '1fb9a1589d82b1753d0f98b14f22994548703f16 b68 13.12 12:31 app-b68 api 46156 (0 migrations; seed upgrade UiString; worker-b68 EcrWorker; queue Database)')
            "CUR $($h.Current.App) $($h.Current.Worker) PREV $($h.Previous.Sha.Substring(0,9)) $($h.Previous.App) $($h.Previous.Worker)"
            """);
        Assert.Contains("SAME True", output, StringComparison.Ordinal);
        Assert.Contains("NEW False REFUSED", output, StringComparison.Ordinal);
        Assert.Contains("never restores", output, StringComparison.Ordinal);
        Assert.Contains("CUR app-09d88b4ed worker-09d88b4ed PREV 1fb9a1589 app-b68 worker-b68", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DL_06_порядок_кроків_b68_бекап_до_зупинки_і_міграції()
    {
        var output = RunLib("\"STEPS $((Get-DeploySteps) -join ' ')\"");
        Assert.Contains(
            "STEPS Guard Publish MigGen Pre Backup Stop WorkerStop BackupStopped Migrate Upgrade Grants WorkerSwitch Start Account Verify Post LiveSha Sweep Finish",
            output,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DL_07_у_теці_вікна_немає_відновлення_бази_а_скрипт_не_має_такого_кроку()
    {
        // Запускач gates\window\Invoke-EcrWindow.ps1 відмовляє теці з таким рядком; відновлення — лише словом людини, руками.
        var restore = new Regex("RESTORE" + @"\s+" + "DATABASE", RegexOptions.IgnoreCase);
        var files = Directory.GetFiles(LiveDir, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".psm1", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Contains(files, f => f.EndsWith("Deploy-Live.ps1", StringComparison.Ordinal));
        Assert.All(files, f => Assert.False(restore.IsMatch(File.ReadAllText(f)), $"{f}: рядок відновлення бази в теці вікна"));

        var deploy = File.ReadAllText(Path.Combine(LiveDir, "Deploy-Live.ps1"));
        Assert.Contains("COPY_ONLY, CHECKSUM", deploy, StringComparison.Ordinal);
        Assert.Contains("RESTORE VERIFYONLY", deploy, StringComparison.Ordinal);
    }

    [Fact]
    public void DL_08_гранти_з_блоку_інструкції_без_створення_принципала()
    {
        var guide = Path.Combine(SourceTree.Root, "docs", "build", "11-install-guide.md").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $s = Get-DeployGrantStatements (Get-Content '{{guide}}' -Raw -Encoding UTF8) 'NT SERVICE\EcrWorker'
            "COUNT $($s.Count)"; $s | ForEach-Object { "G $_" }
            """);
        Assert.Matches(@"COUNT [1-9]\d*", output);
        Assert.Contains("G GRANT SELECT ON OBJECT::rpt.fn_PermitWindows TO [NT SERVICE\\EcrWorker];", output, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE USER", output, StringComparison.Ordinal);
        Assert.DoesNotContain("<SERVICE_ACCOUNT>", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("01:29", 1800, true)]
    [InlineData("01:31", 1800, false)]
    [InlineData("02:30", 60, false)]
    [InlineData("02:50", 1800, false)]
    [InlineData("02:46", 1500, true)]
    [InlineData("04:15", 1800, true)]
    [InlineData("23:59", 1800, true)]

    // Межі вікон 02:00–02:45 і 03:15–04:15 з обох боків: старт із простоєм 60 с і простій, що впирається в межу (інтервал напіввідкритий).
    [InlineData("01:59", 60, true)]
    [InlineData("01:59", 61, false)]
    [InlineData("02:00", 60, false)]
    [InlineData("02:44", 60, false)]
    [InlineData("02:45", 60, true)]
    [InlineData("02:46", 60, true)]
    [InlineData("02:45", 1800, true)]
    [InlineData("02:45", 1801, false)]
    [InlineData("03:14", 60, true)]
    [InlineData("03:14", 61, false)]
    [InlineData("03:15", 60, false)]
    [InlineData("04:14", 60, false)]
    [InlineData("04:15", 60, true)]
    [InlineData("04:16", 60, true)]
    [InlineData("23:59", 7260, true)]
    [InlineData("23:59", 7261, false)]

    // Нульовий простій не перетинає вікна навіть від 02:00. Сам старт о 02:00 забороняє Test-DeployQuietTime (DL_01), а Deploy-Live викликає обидва.
    [InlineData("02:00", 0, true)]
    public void DL_09_бюджет_простою_не_заходить_у_тихий_час(string hhmm, int budget, bool fits)
    {
        Assert.Contains($"D {hhmm} {budget} {(fits ? "FITS" : "NOFIT")}", TimeTable.Value, StringComparer.Ordinal);
    }

    [Fact]
    public void DL_10_продовження_з_кроку_простою_лише_з_перевіреним_бекапом_цього_деплою()
    {
        const string sha = "1fb9a1589d82b1753d0f98b14f22994548703f16";
        var output = RunLib($$"""
            foreach ($x in @(@('Migrate'), @('BackupStopped'), @('Stop', 'WorkerStop'), @('Backup', 'Stop'), @('Account', 'Verify'), @('Guard', 'Publish'))) { "NEED $($x -join '+') $(Test-DeployNeedsBackupProof $x)" }
            $now = [datetime]'2026-12-13T21:00:00'
            $ok = [pscustomobject]@{ sha = '{{sha}}'; file = 'x.bak'; sha256 = 'AA'; at = '2026-12-13T16:30:00' }
            $old = [pscustomobject]@{ sha = '{{sha}}'; file = 'x.bak'; sha256 = 'AA'; at = '2026-12-12T23:00:00' }
            $future = [pscustomobject]@{ sha = '{{sha}}'; file = 'x.bak'; sha256 = 'AA'; at = '2026-12-14T09:00:00' }
            $noat = [pscustomobject]@{ sha = '{{sha}}'; file = 'x.bak'; sha256 = 'AA' }
            foreach ($c in @(@($null, $true, 'AA', 'none'), @($ok, $true, 'AA', 'good'), @($ok, $false, 'AA', 'gone'), @($ok, $true, 'BB', 'changed'), @($old, $true, 'AA', 'old'), @($future, $true, 'AA', 'future'), @($noat, $true, 'AA', 'noat'))) {
              try { Assert-DeployBackupRecord $c[0] '{{sha}}' $c[1] $c[2] $now 6; "REC $($c[3]) OK" } catch { "REC $($c[3]) NO" } }
            try { Assert-DeployBackupRecord $ok '09d88b4edc2ea90dcec536a2e2bfbf345cd46978' $true 'AA' $now 6; 'REC othersha OK' } catch { 'REC othersha NO' }
            """);
        Assert.Contains("NEED Migrate True", output, StringComparison.Ordinal);
        Assert.Contains("NEED BackupStopped True", output, StringComparison.Ordinal);
        Assert.Contains("NEED Stop+WorkerStop True", output, StringComparison.Ordinal);
        Assert.Contains("NEED Backup+Stop False", output, StringComparison.Ordinal);
        Assert.Contains("NEED Account+Verify False", output, StringComparison.Ordinal);
        Assert.Contains("NEED Guard+Publish False", output, StringComparison.Ordinal);
        Assert.Contains("REC good OK", output, StringComparison.Ordinal);
        foreach (var bad in new[] { "none", "gone", "changed", "othersha", "old", "future", "noat" })
        {
            Assert.Contains($"REC {bad} NO", output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DL_11_повтор_Migrate_після_часткового_застосування_приймає_той_самий_скрипт()
    {
        var output = RunLib("""
            $tree = @('20261201000000_A', '20261202000000_B', '20261203000000_C')
            "HALF $((Test-DeployMigScriptCovers @('20261202000000_B', '20261203000000_C') @('20261203000000_C') $tree).Ok)"
            "FULL $((Test-DeployMigScriptCovers @('20261202000000_B', '20261203000000_C') @('20261202000000_B', '20261203000000_C') $tree).Ok)"
            "MISS $((Test-DeployMigScriptCovers @('20261203000000_C') @('20261202000000_B', '20261203000000_C') $tree).Ok)"
            "FOREIGN $((Test-DeployMigScriptCovers @('20261203000000_C', '20261209000000_Z') @('20261203000000_C') $tree).Ok)"
            """);
        Assert.Contains("HALF True", output, StringComparison.Ordinal);
        Assert.Contains("FULL True", output, StringComparison.Ordinal);
        Assert.Contains("MISS False", output, StringComparison.Ordinal);
        Assert.Contains("FOREIGN False", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DL_12_після_відкату_попередня_збірка_не_та_що_відкочена()
    {
        var output = RunLib("""
            $h = Get-DeployLiveHistory @(
              '1fb9a1589d82b1753d0f98b14f22994548703f16 1fb9a1589 13.12 21:07 app-1fb9a1589 api 2 (ROLLBACK from 09d88b4ed in 88 s; worker-1fb9a1589; Deploy-Live.ps1 -Rollback)',
              '09d88b4edc2ea90dcec536a2e2bfbf345cd46978 09d88b4ed 13.12 20:56 app-09d88b4ed api 1 (0 migrations; worker-09d88b4ed)',
              '1fb9a1589d82b1753d0f98b14f22994548703f16 b68 13.12 12:31 app-b68 api 46156 (0 migrations; worker-b68 EcrWorker)',
              '1030a9aee792d4ec47122d1b9943d33680775023 b67 13.12 04:26 app-b67 api 48860 (1 migration PW01; worker-b67 EcrWorker)')
            "PREV $($h.Previous.App) $($h.Previous.Worker)"
            """);
        Assert.Contains("PREV app-b67 worker-b67", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DL_13_Deploy_Live_на_Live_відмовляє_без_точного_слова_і_з_чужим_принципалом()
    {
        var script = Path.Combine(LiveDir, "Deploy-Live.ps1");
        var (exit, output) = RunFile(script, "-Sha", "1fb9a1589", "-ConfirmLive", "LIVE:EcrLandUi:b68:1fb9a1589", "-DryRun");
        Assert.NotEqual(0, exit);
        Assert.Contains("REFUSED: -ConfirmLive must be exactly 'LIVE:EcrLandUi:1fb9a1589'", output, StringComparison.Ordinal);

        (exit, output) = RunFile(script, "-Sha", "1fb9a1589", "-ConfirmLive", "LIVE:EcrLandUi:1fb9a1589", "-GrantPrincipal", "public", "-DryRun");
        Assert.NotEqual(0, exit);
        Assert.Contains("REFUSED: Live grants go to NT SERVICE\\EcrWorker only", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DL_14_сторожі_підключені_в_Deploy_Live_тихий_час_бекап_відкат()
    {
        // Чисті функції перевірено вище; тут — що Deploy-Live.ps1 їх справді викликає там, де треба (огляд L, M4).
        var script = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{script}}', [ref]$null, [ref]$null)
            foreach ($c in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)) {
              $f = $c.Parent; while ($f -and -not ($f -is [System.Management.Automation.Language.FunctionDefinitionAst])) { $f = $f.Parent }
              "CALL $(if ($f) { $f.Name } else { '<main>' }):$($c.GetCommandName())" }
            foreach ($f in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)) {
              if ($f.Name -in 'Invoke-Rollback', 'Assert-StepTime') { "BODY $($f.Name) " + ($f.Body.Extent.Text -replace '\s+', ' ') } }
            foreach ($k in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CatchClauseAst] }, $true)) {
              $f = $k.Parent; while ($f -and -not ($f -is [System.Management.Automation.Language.FunctionDefinitionAst])) { $f = $f.Parent }
              if (-not $f) { foreach ($c in $k.Body.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)) { "CATCHCALL $($c.GetCommandName())" } } }
            """);
        foreach (var pair in new[]
                 {
                     "<main>:Assert-StepTime", "Assert-StepTime:Assert-DeployQuietTime", "Assert-StepTime:Assert-DeployDowntimeFits",
                     "Step-Guard:Assert-DeployQuietTime", "<main>:Test-DeployNeedsBackupProof", "<main>:Assert-BackupProof",
                     "Assert-BackupProof:Assert-DeployBackupRecord", "Step-Migrate:Confirm-WorkerStopped", "Step-Upgrade:Confirm-WorkerStopped",
                     "Invoke-Rollback:Assert-DeployQuietTime", "Invoke-Rollback:Get-DeployRollbackPlan", "<main>:Assert-DeployConfirm",
                     "<main>:Step-Finish",
                     // fx-deploy-live-deferred-jobs: the drain counts by the lib query (deferred Queued rows excluded;
                     // the query itself runs on SQL in Ecr.Infrastructure.Tests DeployLiveActiveJobsSqlTests).
                     "ActiveJobs:Get-DeployActiveJobsSql",
                 })
        {
            Assert.Contains("CALL " + pair, output, StringComparison.Ordinal);
        }

        // Повторний огляд R1/R3: збій у будь-якому кроці (і в продовженому прогоні) питає базу про тимчасовий акаунт і вимикає його.
        Assert.Contains("CATCHCALL Step-Finish", output, StringComparison.Ordinal);
        Assert.Contains("CATCHCALL Test-TempAccountActive", output, StringComparison.Ordinal);
        Assert.Contains("if (-not $rb.Allowed) { throw $rb.Reason }", output, StringComparison.Ordinal);
        Assert.Contains("if ($Step -in @('Backup', 'Stop')) { Assert-DeployQuietTime (Get-Date); Assert-DeployDowntimeFits", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// fx-sweep-count-human-edits (b74 15.12): «mass recalc 11» — усі перерахунки від правок людини (тестера) на трьох
    /// документах. Правило: для будь-якого вікна червоний прапор дають лише перерахунки, яких не спричинила людина
    /// (задача з автором або з насінням <c>humanEdit</c> на документі); людські лічаться окремо й названі в рядку.
    /// </summary>
    [Fact]
    public void DL_15_sweep_червоний_прапор_лише_від_системних_перерахунків()
    {
        var output = RunLib("""
            $v = Get-DeploySweepVerdict -CalcSubjectRuns 0 -SystemRecalcs 0 -HumanRecalcs 11 -HumanDocuments 3; "B74 $($v.Red) | $($v.Message)"
            $v = Get-DeploySweepVerdict -CalcSubjectRuns 0 -SystemRecalcs 11 -HumanRecalcs 0 -HumanDocuments 0; "SYS $($v.Red) | $($v.Message)"
            $v = Get-DeploySweepVerdict -CalcSubjectRuns 11 -SystemRecalcs 0 -HumanRecalcs 0 -HumanDocuments 0; "SUBJ $($v.Red)"
            $v = Get-DeploySweepVerdict -CalcSubjectRuns 10 -SystemRecalcs 10 -HumanRecalcs 40 -HumanDocuments 1; "EDGE $($v.Red)"
            $v = Get-DeploySweepVerdict -CalcSubjectRuns 0 -SystemRecalcs 39 -HumanRecalcs 1 -HumanDocuments 1; "FANOUT $($v.Red)"
            "SQL " + ((Get-DeploySweepRecalcSql '2026-12-15T05:00:00') -replace '\s+', ' ')
            """);
        Assert.Contains("B74 False | ", output, StringComparison.Ordinal);
        Assert.Contains("11 after user edits in 3 document(s)", output, StringComparison.Ordinal);
        Assert.Contains("SYS True | ", output, StringComparison.Ordinal);
        Assert.Contains("RED FLAG", output, StringComparison.Ordinal);
        Assert.Contains("SUBJ True", output, StringComparison.Ordinal);
        Assert.Contains("EDGE False", output, StringComparison.Ordinal);
        // Огляд #1257: одна правка людини, що розійшлася каскадом на 39 чужих документів, — системні перерахунки, прапор червоний.
        Assert.Contains("FANOUT True", output, StringComparison.Ordinal);
        Assert.Contains("CHAR(34) + 'humanEdit' + CHAR(34) + ':true%'", output, StringComparison.Ordinal);
        Assert.DoesNotContain("\"", output.Split("SQL ")[1], StringComparison.Ordinal);
        // Пряма правка — правило черги DbJobQueue.ManualFilter: автор є, не дитина розкладу, не прохід читача; документ — стовпець DocumentId.
        Assert.Contains("CreatedByUserId IS NOT NULL AND FanOutParentJobId IS NULL", output, StringComparison.Ordinal);
        Assert.Contains("'$.foreignOwnerPass'", output, StringComparison.Ordinal);
        Assert.Contains("ISNULL(DocumentId, 0)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("'$.documentId'", output, StringComparison.Ordinal);
        Assert.Contains("'2026-12-15T05:00:00'", output, StringComparison.Ordinal);
        Assert.DoesNotContain("B74 True", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DL_20_пакет_CI_лише_з_повним_SHA_цілим_хешем_і_без_секретів()
    {
        const string sha = "1fb9a1589d82b1753d0f98b14f22994548703f16";
        var output = RunLib($$"""
            $h = 'a' * 64
            $files = 'Ecr.Api.exe', 'Ecr.Api.dll', 'Ecr.Worker.exe', 'Ecr.Worker.dll', 'worker.settings.json', 'appsettings.json', 'appsettings.Production.json', 'wwwroot\index.html'
            $good = @{ 'Ecr.Api.dll' = '0.0.7+{{sha}}'; 'Ecr.Worker.dll' = '0.0.7+{{sha}}' }
            function T($name, $line, $actual, $full, $list, $ver) { try { Assert-DeployPackage $line $actual $full $list $ver; "$name OK" } catch { "$name NO $($_.Exception.Message)" } }
            T 'GOOD' "$h  Ecr.msi" $h.ToUpperInvariant() '{{sha}}' $files $good
            T 'HASH' "$h  Ecr.msi" ('b' * 64) '{{sha}}' $files $good
            T 'MERGE' $h $h '{{sha}}' $files @{ 'Ecr.Api.dll' = '0.0.7+ffffffffffffffffffffffffffffffffffffffff'; 'Ecr.Worker.dll' = '0.0.7+{{sha}}' }
            T 'SHORT' $h $h '{{sha}}' $files @{ 'Ecr.Api.dll' = '0.0.7+1fb9a1589' }
            T 'PART' $h $h '1fb9a1589' $files $good
            T 'MISSING' $h $h '{{sha}}' @($files | Where-Object { $_ -ne 'Ecr.Worker.exe' }) $good
            T 'SECRET' $h $h '{{sha}}' @($files + 'keys\stand.pfx') $good
            T 'ENV' $h $h '{{sha}}' @($files + 'appsettings.Live.json') $good
            T 'NOVER' $h $h '{{sha}}' $files @{}
            """);
        Assert.Contains("GOOD OK", output, StringComparison.Ordinal);
        foreach (var bad in new[] { "HASH", "MERGE", "SHORT", "PART", "MISSING", "SECRET", "ENV", "NOVER" })
        {
            Assert.Contains($"{bad} NO REFUSED", output, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Nothing is compiled while the stand is down: the functions reached from the steps after the stop (and from the
    /// rollback) call no <c>dotnet</c> and no <c>npm</c>, and the setup script they start compiles only without
    /// <c>-PrebuiltApp</c>. Mutation: a <c>dotnet build</c> or <c>dotnet ef</c> in Step-Upgrade, Invoke-Setup or the
    /// prebuilt path of setup-dev-db.ps1 makes it red.
    /// </summary>
    [Fact]
    public void DL_21_після_зупинки_стенда_нічого_не_компілюється()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var setup = Path.Combine(SourceTree.Root, "tools", "setup-dev-db.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            function Ast($p) { $t = $null; $e = $null; $a = [System.Management.Automation.Language.Parser]::ParseFile($p, [ref]$t, [ref]$e); if ($e.Count) { throw "parse $p" }; $a }
            $deploy = Ast '{{deploy}}'
            $funcs = @{}
            foreach ($f in $deploy.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)) { $funcs[$f.Name] = $f }
            $queue = New-Object Collections.Generic.Queue[string]
            foreach ($s in (Get-DeploySteps)[[array]::IndexOf((Get-DeploySteps), 'Stop')..((Get-DeploySteps).Count - 1)]) { $queue.Enqueue($(if ($s -in 'Pre', 'Post') { 'Step-Counters' } else { "Step-$s" })) }
            $queue.Enqueue('Invoke-Rollback')
            $seen = @{}
            while ($queue.Count) {
              $name = $queue.Dequeue()
              if ($seen[$name]) { continue }
              $seen[$name] = $true
              if (-not $funcs[$name]) { "UNKNOWN $name"; continue }
              foreach ($c in $funcs[$name].FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)) {
                $cmd = $c.GetCommandName()
                $tool = if ($cmd) { $cmd } else { $c.CommandElements[0].Extent.Text }
                if ($cmd -in 'dotnet', 'npm', 'dotnet.exe', 'npm.cmd', 'npx', 'npx.cmd', 'msbuild', 'msbuild.exe' -or (-not $cmd -and $tool -match 'dotnet|msbuild')) { "COMPILES $name $($c.Extent.Text)" }
                elseif ($cmd -in 'Invoke-Heavy', 'Enter-HeavySlot') { "WAITS $name $($c.Extent.Text)" }
                elseif ($cmd -and $funcs[$cmd]) { $queue.Enqueue($cmd) }
                if ($c.Extent.Text -like '*-File tools\setup-dev-db.ps1*') { "SETUP prebuilt=$($c.Extent.Text -like '*-PrebuiltApp*')" }
              }
            }
            "REACHED $($seen.Keys -join ' ')"
            $sd = Ast '{{setup}}'
            $compiles = $sd.FindAll({ param($n) ($n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'dotnet') -or ($n -is [System.Management.Automation.Language.ExpandableStringExpressionAst] -and $n.Value -like 'run --project*') }, $true)
            "SETUP-SITES $(@($compiles).Count)"
            foreach ($c in $compiles) {
              $guarded = $false
              for ($p = $c.Parent; $p; $p = $p.Parent) {
                if ($p -isnot [System.Management.Automation.Language.IfStatementAst]) { continue }
                $inside = { param($x) $x -and $c.Extent.StartOffset -ge $x.Extent.StartOffset -and $c.Extent.EndOffset -le $x.Extent.EndOffset }
                # The only branches a prebuilt run never enters: under `-not $PrebuiltApp`, or the else of $PrebuiltApp / $Upgrade.
                if (@($p.Clauses | Where-Object { $_.Item1.Extent.Text -eq '-not $PrebuiltApp' -and (& $inside $_.Item2) }).Count) { $guarded = $true; break }
                if ($p.Clauses[0].Item1.Extent.Text -in '$PrebuiltApp', '$Upgrade' -and (& $inside $p.ElseClause)) { $guarded = $true; break }
              }
              if (-not $guarded) { "UNGUARDED $($c.Extent.Text)" }
            }
            """);
        Assert.DoesNotContain("COMPILES", output, StringComparison.Ordinal);
        Assert.DoesNotContain("WAITS", output, StringComparison.Ordinal);
        Assert.DoesNotContain("UNKNOWN", output, StringComparison.Ordinal);
        Assert.DoesNotContain("UNGUARDED", output, StringComparison.Ordinal);
        Assert.Contains("SETUP prebuilt=True", output, StringComparison.Ordinal);
        Assert.DoesNotContain("SETUP prebuilt=False", output, StringComparison.Ordinal);
        Assert.Matches("SETUP-SITES [3-9]", output);
        Assert.Contains("Invoke-Setup", output, StringComparison.Ordinal);
        Assert.Contains("Assert-ReadyToStop", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// The order that makes the checks count: the package hash before <c>msiexec</c>, the whole package before its folders
    /// appear, and <c>Assert-ReadyToStop</c> before the stop. Mutation: drop or move one of these calls.
    /// </summary>
    [Fact]
    public void DL_22_перевірки_стоять_перед_дією_яку_вони_боронять()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{deploy}}', [ref]$null, [ref]$null)
            function Calls($fn) {
              $f = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $fn }, $true)
              ($f.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true) | Sort-Object { $_.Extent.StartOffset } |
                Where-Object { $_.Extent.Text -notlike '* -Check' } | ForEach-Object { if ($_.GetCommandName() -eq 'Start-Process' -and $_.Extent.Text -like '*msiexec*') { 'msiexec' } else { $_.GetCommandName() } }) -join ' ' }
            "PACKAGE $(Calls 'Install-Package')"
            "STOP $(Calls 'Step-Stop')"
            """);
        Assert.Matches("PACKAGE .*Assert-DeployPackageHash .*msiexec .*Assert-DeployPackage .*Rename-Item", output);
        Assert.Matches("STOP .*Assert-ReadyToStop .*Stop-App", output);
    }

    /// <summary>With -PrebuiltApp no migration script is made, so a database that lacks a migration of the tree is refused.</summary>
    [Fact]
    public void DL_23_setup_з_PrebuiltApp_відмовляє_за_незастосованої_міграції()
    {
        var setup = Path.Combine(SourceTree.Root, "tools", "setup-dev-db.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{setup}}', [ref]$null, [ref]$null)
            $if = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.IfStatementAst] -and $n.Clauses[0].Item1.Extent.Text -eq '$PrebuiltApp' -and $n.Extent.Text -like '*__EFMigrationsHistory*' }, $true)
            $root = Join-Path $PSScriptRoot 'tree'; $PrebuiltApp = Join-Path $PSScriptRoot 'app'
            $m = Join-Path $root 'src/Ecr.Infrastructure/Persistence/Migrations'
            New-Item -ItemType Directory -Force $m, $PrebuiltApp | Out-Null
            foreach ($f in '20261201000000_A.cs', '20261201000000_A.Designer.cs', '20261202000000_B.cs') { Set-Content (Join-Path $m $f) '' }
            Set-Content (Join-Path $PrebuiltApp 'Ecr.Api.dll') ''
            $Upgrade = $true; $Server = 'none'; $Database = 'none'; $sqlAuth = @()
            foreach ($case in 'ALL', 'ONE') {
              $script:rows = @('20261201000000_A'); if ($case -eq 'ALL') { $script:rows += '20261202000000_B' }
              function sqlcmd { $global:LASTEXITCODE = 0; $script:rows }
              try { & ([scriptblock]::Create($if.Extent.Text)); "$case OK" } catch { "$case NO $($_.Exception.Message)" } }
            """);
        Assert.Contains("ALL OK", output, StringComparison.Ordinal);
        Assert.Contains("ONE NO", output, StringComparison.Ordinal);
        Assert.Contains("pending: 20261202000000_B", output, StringComparison.Ordinal);
    }

    /// <summary>A self-contained build is started by its exe, a framework-dependent one through dotnet: all three starters.</summary>
    [Theory]
    [InlineData("tools/setup-dev-db.ps1")]
    [InlineData("tools/live/Start-LiveApp.ps1")]
    [InlineData("tools/heavy/Invoke-HeavyNightly.ps1")]
    public void DL_24_самодостатня_збірка_запускається_exe(string file)
    {
        var script = Path.Combine(SourceTree.Root, file).Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$$$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{{{script}}}}', [ref]$null, [ref]$null)
            $if = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.IfStatementAst] -and $n.Clauses[0].Item1.Extent.Text -like '*includedFrameworks*' }, $true)
            foreach ($case in 'SELF', 'SHARED') {
              $AppDir = Join-Path $PSScriptRoot $case; $PrebuiltApp = Join-Path $AppDir 'api'
              New-Item -ItemType Directory -Force $PrebuiltApp | Out-Null
              $rc = $runtimeConfig = Join-Path $PrebuiltApp 'Ecr.Api.runtimeconfig.json'
              Set-Content $rc $(if ($case -eq 'SELF') { '{"runtimeOptions":{"includedFrameworks":[]}}' } else { '{"runtimeOptions":{"framework":{}}}' })
              $exe = Join-Path $PrebuiltApp 'Ecr.Api.exe'; $startArgs = @{}; $run = @{ FilePath = 'dotnet' }
              . ([scriptblock]::Create($if.Extent.Text))
              $file = if ($startArgs.FilePath) { $startArgs.FilePath } else { $run.FilePath }
              "$case $(Split-Path $file -Leaf)" }
            """);
        Assert.Contains("SELF Ecr.Api.exe", output, StringComparison.Ordinal);
        Assert.Contains("SHARED dotnet", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// The update doesn't wait for anything after the stop, so memory, builds, slots and disk are asked before it.
    /// Mutation: drop a condition or the call in <c>Assert-ReadyToStop</c>.
    /// </summary>
    [Fact]
    public void DL_25_без_памʼяті_слота_чи_диска_стенд_не_зупиняють()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            function T($name, $ram, $builders, $busy, $disk) { try { Assert-DeployStopConditions $ram $builders $busy $disk; "$name OK" } catch { "$name NO $($_.Exception.Message)" } }
            T 'GOOD' 6 @() 0 @{ 'E:\' = 40 }
            T 'RAM' 1.2 @() 0 @{ 'E:\' = 40 }
            T 'BUILD' 6 @('dotnet.exe pid 7') 0 @{ 'E:\' = 40 }
            T 'SLOT' 6 @() 2 @{ 'E:\' = 40 }
            T 'DISK' 6 @() 0 @{ 'E:\' = 40; 'database volume F:\' = 1.5 }
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{deploy}}', [ref]$null, [ref]$null)
            foreach ($f in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in 'Assert-ReadyToStop', 'Test-StopConditions' }, $true)) {
              foreach ($c in $f.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)) { "CALL $($f.Name):$($c.GetCommandName())" } }
            $gate = Select-String -Path '{{deploy}}' -SimpleMatch '(Test-PortListen $W.Port)) { Test-StopConditions }' -Quiet
            "GATE $gate"
            """);
        Assert.Contains("GOOD OK", output, StringComparison.Ordinal);
        Assert.Contains("RAM NO REFUSED: the stand is not stopped: free memory 1.2 GB", output, StringComparison.Ordinal);
        Assert.Contains("BUILD NO REFUSED", output, StringComparison.Ordinal);
        Assert.Contains("SLOT NO REFUSED", output, StringComparison.Ordinal);
        Assert.Contains("DISK NO REFUSED", output, StringComparison.Ordinal);
        Assert.Contains("has 1.5 GB free", output, StringComparison.Ordinal);
        Assert.Contains("CALL Assert-ReadyToStop:Test-StopConditions", output, StringComparison.Ordinal);
        Assert.Contains("CALL Test-StopConditions:Assert-DeployStopConditions", output, StringComparison.Ordinal);
        Assert.Contains("GATE True", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DL_26_звіт_перед_відновленням_прямо_каже_про_зміни_людей()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $r = [pscustomobject]@{ file = 'E:\x.bak'; at = '2026-12-24T04:19:49'; sha256 = 'AB' }
            "CHANGED $((Format-DeployRestoreReport $r $true $true @('cell values|12', 'rows|0', 'publications|1')) -join ' / ')"
            "NONE $((Format-DeployRestoreReport $r $true $true @('cell values|0', 'rows|0')) -join ' / ')"
            "BROKEN $((Format-DeployRestoreReport $r $false $false @()) -join ' / ')"
            "NOBACKUP $((Format-DeployRestoreReport $null $false $false @()) -join ' / ')"
            "SQL $(Get-DeployChangesSql ([datetime]'2026-12-24T00:19:49') 'f13-abc-sa')"
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{deploy}}', [ref]$null, [ref]$null)
            "LINES $(@(Format-DeployRestoreReport $r $true $true @('rows|0') | ForEach-Object { $_ }).Count)"
            $started = [pscustomobject]@{ file = 'E:\x.bak'; at = 'a'; sha256 = 'AB'; standStartedAt = '2026-12-24T05:00:00' }
            "STARTED $((Format-DeployRestoreReport $started $true $true @('permits|1', 'permits|2')) -join ' / ')"
            $f = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-Rollback' }, $true)
            "ORDER $($f.Extent.Text.IndexOf('Show-RestoreFacts') -gt 0 -and $f.Extent.Text.IndexOf('Show-RestoreFacts') -lt $f.Extent.Text.IndexOf('throw $rb.Reason'))"
            """);
        Assert.Contains("CHANGES BY PEOPLE SINCE THE BACKUP: 13 (cell values 12; publications 1). A restore would LOSE them.", output, StringComparison.Ordinal);
        Assert.Contains("NONE restore facts", output, StringComparison.Ordinal);
        Assert.Contains("counted 0 changes by people in what was looked at", output, StringComparison.Ordinal);
        Assert.Contains("Anything else is NOT KNOWN", output, StringComparison.Ordinal);
        Assert.DoesNotContain("no change", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LINES 6", output, StringComparison.Ordinal);
        Assert.Contains("the stand has been started again since (2026-12-24T05:00:00)", output, StringComparison.Ordinal);
        Assert.Contains("SINCE THE BACKUP: 3 (permits 3)", output, StringComparison.Ordinal);
        foreach (var table in new[] { "wf.ApprovalEvent", "doc.TableDiscussionMessage", "doc.PermitSegment", "dic.RegistryValue", "sys_ecr.SystemSetting" })
        {
            Assert.Contains($"FROM {table} WHERE", output, StringComparison.Ordinal);
        }

        Assert.Contains("do not use it", output, StringComparison.Ordinal);
        Assert.Contains("NOT COUNTED", output, StringComparison.Ordinal);
        Assert.Contains("while people could still work", output, StringComparison.Ordinal);
        Assert.Contains("there is NO backup", output, StringComparison.Ordinal);
        Assert.Contains("ChangedAt >= '2026-12-24T00:19:49.000'", output, StringComparison.Ordinal);
        Assert.Contains("UserName = N'f13-abc-sa'", output, StringComparison.Ordinal);
        Assert.Contains("ORDER True", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// The steps themselves, with stubs instead of SQL and services. Mutation: drop the restart, start the worker before
    /// the app, take a new backup over a migrated database, or restart after a committed migration.
    /// </summary>
    [Fact]
    public void DL_27_збій_до_міграції_повертає_стару_версію()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{deploy}}', [ref]$null, [ref]$null)
            foreach ($name in 'Step-BackupStopped', 'Step-WorkerStop', 'Restore-PreviousVersion', 'Test-MigrationsCommitted') {
              . ([scriptblock]::Create($ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true).Extent.Text)) }
            function Log($m) { }
            function Assert-AppOff { }
            function Confirm-WorkerStopped { }
            function Get-Service($n) { [pscustomobject]@{ Status = $script:svc } }
            function Start-Service($n) { if ($script:case -eq 'NOSERVICE') { throw 'no service' }; $script:svc = 'Running'; $script:did += "worker;" }
            function Start-App($dir, $hash, [switch]$WithoutWorker) { $script:did += "app $dir $hash$(if ($WithoutWorker) { ' noworker' });" }
            function Stop-Worker { throw 'queue not idle' }
            function Get-TreeMigrations($sha) { @('20261201000000_A') }
            function Get-DbMigrations { $script:db }
            function New-Backup($suffix) { if ($script:case -in 'FAIL', 'NOSERVICE') { throw 'VERIFYONLY failed' }; $script:did += "backup$suffix;"; Set-Content (Join-Path $W.Out 'backup.json') '{}' }
            $DryRun = $false; $StateDir = $PSScriptRoot
            $W = [pscustomobject]@{ Target = 'Live'; Db = 'x'; Out = $PSScriptRoot; BackupDir = $PSScriptRoot }
            $script:cur = [pscustomobject]@{ Sha = 'abcdef0123456789'; App = 'old' }
            $kept = Join-Path $PSScriptRoot 'backup-stopped.json'
            foreach ($c in 'OK', 'FAIL', 'NOSERVICE', 'MIGRATED', 'MIGRATEDNONE', 'WORKERSTOP') {
              $script:case = $c; $script:svc = 'Stopped'; $script:did = ''; $script:downAt = Get-Date
              $script:db = @('20261201000000_A'); if ($c -like 'MIGRATED*') { $script:db += '20261202000000_B' }
              if ($c -eq 'MIGRATED') { Set-Content $kept '{}' }
              if ($c -eq 'MIGRATEDNONE') { Remove-Item $kept }
              try { if ($c -eq 'WORKERSTOP') { Step-WorkerStop } else { Step-BackupStopped }; "$c OK [$($script:did)] kept=$(Test-Path $kept)" }
              catch { "$c NO [$($script:did)] down=$([bool]$script:downAt) $($_.Exception.Message)" } }
            """);
        Assert.Contains("OK OK [backup-stopped;] kept=True", output, StringComparison.Ordinal);
        Assert.Contains("FAIL NO [worker;app old abcdef012;] down=False", output, StringComparison.Ordinal);
        Assert.Contains("NOSERVICE NO [app old abcdef012 noworker;] down=False", output, StringComparison.Ordinal);
        Assert.Contains("did NOT fully start (worker: no service)", output, StringComparison.Ordinal);
        Assert.Contains("MIGRATED OK [] kept=True", output, StringComparison.Ordinal);
        Assert.Contains("MIGRATEDNONE NO [] down=True REFUSED", output, StringComparison.Ordinal);
        Assert.Contains("WORKERSTOP NO [worker;app old abcdef012;] down=False worker did not stop: queue not idle", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// The restore point belongs to one stop of one deploy: once the stand has run it no longer lets a migration start,
    /// once a migration is committed it stays good whatever its age. A stand that is down is not held by the quiet time.
    /// </summary>
    [Fact]
    public void DL_28_точка_відновлення_не_старіє_після_міграції_і_не_живе_після_роботи_людей()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{deploy}}', [ref]$null, [ref]$null)
            foreach ($name in 'Assert-StoppedBackup', 'Get-BackupMaxAgeHours', 'Test-MigrationsCommitted', 'Close-StoppedRecord', 'Assert-StepTime') {
              . ([scriptblock]::Create($ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true).Extent.Text)) }
            function Log($m) { }
            function Get-TreeMigrations($sha) { @('20261201000000_A') }
            function Get-DbMigrations { $script:db }
            $W = [pscustomobject]@{ Target = 'Live'; Port = 1; Out = $PSScriptRoot }
            $script:cur = [pscustomobject]@{ Sha = 'abcdef0123456789' }; $script:full = 'f' * 40
            $bak = Join-Path $PSScriptRoot 'x.bak'; Set-Content $bak 'x'; $kept = Join-Path $PSScriptRoot 'backup-stopped.json'
            function Put($hours) { [ordered]@{ sha = $script:full; file = $bak; sha256 = (Get-FileHash $bak).Hash; at = (Get-Date).AddHours(-$hours).ToString('s') } | ConvertTo-Json | Set-Content $kept }
            function Try-It($name) { try { Assert-StoppedBackup; "$name accepted" } catch { "$name refused $($_.Exception.Message)" } }
            foreach ($c in 'CLEAN', 'MIGRATED') {
              $script:db = @('20261201000000_A'); if ($c -eq 'MIGRATED') { $script:db += '20261202000000_B' }
              Put 10; Try-It "OLD-$c"
              Put 1; Try-It "FRESH-$c"
              Close-StoppedRecord; Try-It "RAN-$c" }
            function Assert-DeployQuietTime($now) { throw 'quiet' }
            function Assert-DeployDowntimeFits { }
            function Test-DeployQuietTime($now) { $false }
            foreach ($up in $true, $false) { function Test-PortListen($p) { $up }; try { Assert-StepTime 'Stop'; "TIME up=$up passed" } catch { "TIME up=$up refused" } }
            foreach ($name in 'Start-App', 'Step-Stop', 'Step-Guard', 'Invoke-Rollback') {
              "BODY $name $($ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true).Body.Extent.Text -replace '\s+', ' ')" }
            """);
        foreach (var expected in new[]
                 {
                     "OLD-CLEAN refused", "FRESH-CLEAN accepted", "RAN-CLEAN refused REFUSED: the stand has run",
                     "OLD-MIGRATED accepted", "FRESH-MIGRATED accepted", "RAN-MIGRATED accepted", "TIME up=True refused", "TIME up=False passed",
                 })
        {
            Assert.Contains(expected, output, StringComparison.Ordinal);
        }

        Assert.Matches(@"BODY Start-App \{[^\n]*Close-StoppedRecord", output);
        Assert.Matches(@"BODY Step-Stop \{[^\n]*if \(Test-PortListen \$W\.Port\) \{ Close-StoppedRecord", output);
        Assert.Matches(@"BODY Step-Guard \{[^\n]*\(-not \$Resume -or \(Test-PortListen \$W\.Port\)\)\) \{ Assert-DeployQuietTime", output);
        Assert.Matches(@"BODY Invoke-Rollback \{[^\n]*\(Test-PortListen \$W\.Port\)\) \{ Assert-DeployQuietTime[^\n]*WORKER FAILED, the API is started anyway[^\n]*Start-App \$prevApp", output);
    }

    [Fact]
    public void DL_29_воркер_не_перемкнувся_а_стенд_усе_одно_запускається()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{deploy}}', [ref]$null, [ref]$null)
            . ([scriptblock]::Create($ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Step-WorkerSwitch' }, $true).Extent.Text))
            function Log($m) { "LOG $m" | Add-Content (Join-Path $PSScriptRoot 'log.txt') }
            function Get-Service($n) { [pscustomobject]@{ Status = 'Stopped' } }
            function Get-Version($f) { '1.0+abc' }
            function icacls { $global:LASTEXITCODE = 0 }
            function Set-Worker($d) { throw 'no --child processes' }
            function Stop-Worker([switch]$NoDrain) { $script:stopped = $true }
            function Test-MigrationsCommitted { $script:committed }
            $DryRun = $false; $h9 = 'abc'; $W = [pscustomobject]@{ Target = 'Live'; WorkerDir = 'w' }
            foreach ($c in $false, $true) {
              $script:committed = $c; $script:stopped = $false; $script:workerFailed = ''
              try { Step-WorkerSwitch; "COMMITTED=$c goes on stopped=$($script:stopped) :: $($script:workerFailed)" } catch { "COMMITTED=$c THROWS" } }
            "LOGGED $(@(Get-Content (Join-Path $PSScriptRoot 'log.txt') | Where-Object { $_ -like 'LOG !!!*' }).Count)"
            $main = $ast.Extent.Text
            "END $($main.IndexOf('if ($script:workerFailed) { throw $script:workerFailed }') -gt $main.IndexOf('foreach ($s in $steps)'))"
            """);
        Assert.Contains("COMMITTED=False goes on stopped=True :: EcrWorker did NOT switch: no --child processes", output, StringComparison.Ordinal);
        Assert.Contains("BACKGROUND JOBS (recalculation) DO NOT RUN", output, StringComparison.Ordinal);
        Assert.Contains("or go back: Deploy-Live.ps1 -Rollback -Sha abc", output, StringComparison.Ordinal);
        Assert.Contains("COMMITTED=True goes on stopped=True", output, StringComparison.Ordinal);
        Assert.Contains("there is no way back by script", output, StringComparison.Ordinal);
        Assert.Contains("LOGGED 2", output, StringComparison.Ordinal);
        Assert.Contains("END True", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// After a failed switch the deploy goes on and writes LIVE-SHA, so the whole guard would refuse a second run: the
    /// repair asks only which build runs. Also: the stand-down notice asks the port, and a damaged restore record does not
    /// keep the API down.
    /// </summary>
    [Fact]
    public void DL_30_воркер_ремонтується_після_записаного_LIVE_SHA_а_простій_видно_з_порту()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{deploy}}', [ref]$null, [ref]$null)
            foreach ($name in 'Invoke-RepairWorker', 'Write-DownNotice', 'Test-StandUp', 'Test-DeployFinished', 'Close-StoppedRecord') {
              . ([scriptblock]::Create($ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true).Extent.Text)) }
            function Log($m) { $script:log += "$m;" }
            function Get-Current { throw "REFUSED: LIVE-SHA worker is this deploy's" }
            function Test-Elevated { $true }
            function Get-Version($f) { '1.0+abc' }
            function icacls { $global:LASTEXITCODE = 0 }
            function Stop-Worker([switch]$NoDrain) { $script:did += 'stop;' }
            function Set-Worker($d) { $script:did += "set $d;" }
            $DryRun = $false; $h9 = 'abc'
            $W = [pscustomobject]@{ Target = 'Live'; AppDir = 'app-abc'; WorkerDir = 'worker-abc'; PidsFile = (Join-Path $PSScriptRoot 'pids.json'); Port = 1; Out = $PSScriptRoot }
            foreach ($running in 'app-abc', 'app-old') {
              @{ app = $running } | ConvertTo-Json | Set-Content $W.PidsFile; $script:did = ''; $script:log = ''
              try { Invoke-RepairWorker; "REPAIR $running [$($script:did)]" } catch { "REPAIR $running NO [$($script:did)]" } }
            function Get-LiveShaLines { @() }
            function Get-DeployLiveHistory($lines) { [pscustomobject]@{ Current = [pscustomobject]@{ Sha = $script:liveSha } } }
            function Invoke-WebRequest($u) { [pscustomobject]@{ StatusCode = $script:ready } }
            $W | Add-Member WebPort 2; $W | Add-Member Base 'http://x'
            foreach ($c in 'UP', 'NOAPI', 'NOWEB', 'UNREADY', 'FINISHED') {
              function Test-PortListen($p) { -not (($c -in 'NOAPI', 'FINISHED' -and $p -eq 1) -or ($c -eq 'NOWEB' -and $p -eq 2)) }
              $script:ready = if ($c -eq 'UNREADY') { 503 } else { 200 }; $script:liveSha = if ($c -eq 'FINISHED') { 'abcdef' } else { 'eee' }
              $script:log = ''; $script:downAt = $null; Write-DownNotice; "DOWN $c [$($script:log)]" }
            $script:workerFailed = 'x'; $script:liveSha = 'eee'; function Test-PortListen($p) { $false }
            $script:log = ''; Write-DownNotice; "DOWN WORKER [$($script:log)]"; $script:workerFailed = ''
            $f = Join-Path $PSScriptRoot 'backup-stopped.json'; Set-Content $f '{ not json'
            try { Close-StoppedRecord; "BAD goes on, kept=$(Test-Path $f), aside=$(@(Get-ChildItem "$f.bad-*").Count)" } catch { 'BAD throws' }
            $main = $ast.Extent.Text
            "ROUTE $($main.IndexOf('if ($RepairWorker) { Invoke-RepairWorker') -lt $main.IndexOf('Step-Guard -Resume -Downtime'))"
            "CATCH $($main -match 'try \{ Write-DownNotice \} catch')"
            """);
        Assert.Contains("REPAIR app-abc [stop;set worker-abc;]", output, StringComparison.Ordinal);
        Assert.Contains("REPAIR app-old NO []", output, StringComparison.Ordinal);
        Assert.Contains("DOWN UP []", output, StringComparison.Ordinal);
        foreach (var down in new[] { "NOAPI", "NOWEB", "UNREADY" })
        {
            Assert.Contains($"DOWN {down} [live is DOWN (the API is not ready or the web port is closed). Go on: Deploy-Live.ps1 -Sha abc", output, StringComparison.Ordinal);
        }

        Assert.Contains("-From WorkerSwitch (-From Start is refused", output, StringComparison.Ordinal);
        Assert.Contains("DOWN FINISHED [live is DOWN (the API is not ready or the web port is closed). This deploy is written as finished (-From is refused)", output, StringComparison.Ordinal);
        Assert.Contains("BAD goes on, kept=False, aside=1", output, StringComparison.Ordinal);
        Assert.Contains("ROUTE True", output, StringComparison.Ordinal);
        Assert.Contains("CATCH True", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// On Live the API starts only beside a running worker - except in the three cases where the worker itself failed and
    /// people would stay without the stand: the failed switch, the automatic return and the rollback.
    /// </summary>
    [Fact]
    public void DL_31_без_воркера_API_стартує_лише_з_явним_перемикачем()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var start = Path.Combine(LiveDir, "Start-LiveApp.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $live = [System.Management.Automation.Language.Parser]::ParseFile('{{start}}', [ref]$null, [ref]$null)
            "PARAM $(@($live.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'WithoutWorker' }).Count)"
            $if = $live.Find({ param($n) $n -is [System.Management.Automation.Language.IfStatementAst] -and $n.Clauses[0].Item1.Extent.Text -like '$QueueMode -eq*Database*' }, $true)
            function Get-Service($n) { [pscustomobject]@{ Status = 'Stopped' } }
            function W($m) { $script:log += "$m;" }
            $QueueMode = 'Database'
            foreach ($WithoutWorker in $false, $true) { $script:log = ''
              try { . ([scriptblock]::Create($if.Extent.Text)); "GATE $WithoutWorker starts $($script:log)" } catch { "GATE $WithoutWorker $($_.Exception.Message)" } }
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{deploy}}', [ref]$null, [ref]$null)
            . ([scriptblock]::Create($ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Start-App' }, $true).Extent.Text.Replace('$PSScriptRoot', '$PWD.Path')))
            function Close-StoppedRecord { }
            function Log($m) { }
            function fake-shell { $script:passed = "$args"; $global:LASTEXITCODE = 0 }
            function Invoke-WebRequest { [pscustomobject]@{ StatusCode = 200 } }
            $Shell = 'fake-shell'
            foreach ($target in 'Live', 'Copy') { foreach ($without in $false, $true) {
              $W = [pscustomobject]@{ Target = $target; Db = 'x'; Server = 's'; Port = 1; WebPort = 2; Base = 'b'; PidsFile = 'p'; Out = $PSScriptRoot; QueueMode = 'Database'; ApiLogDir = (Join-Path $PSScriptRoot 'l'); KeyDir = 'k' }
              Start-App 'app' 'abc' -WithoutWorker:$without
              "ARGS $target $without $($script:passed.Contains(' -WithoutWorker'))" } }
            foreach ($c in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Start-App' }, $true)) { "CALLER $($c.Extent.Text)" }
            """);
        foreach (var expected in new[]
                 {
                     "PARAM 1", "GATE False REFUSED: QueueMode Database needs the EcrWorker service Running first",
                     "GATE True starts !!! STARTED WITHOUT A RUNNING EcrWorker",
                     "ARGS Live False False", "ARGS Live True True", "ARGS Copy False False", "ARGS Copy True False",
                     "CALLER Start-App $W.AppDir $h9 -WithoutWorker:([bool]$script:workerFailed)",
                     "CALLER Start-App $script:cur.App $script:cur.Sha.Substring(0, 9) -WithoutWorker:$noWorker",
                     "CALLER Start-App $prevApp $p9 -WithoutWorker:([bool]$workerFailed)",
                 })
        {
            Assert.Contains(expected, output, StringComparison.Ordinal);
        }

        Assert.Equal(3, Regex.Matches(output, "CALLER ").Count);
    }

    /// <summary>
    /// The way back skips the start only when the previous build is really usable (ready API and web), and a missing
    /// worker service does not stop it.
    /// </summary>
    [Fact]
    public void DL_32_відкат_перезапускає_нездоровий_стенд_і_не_падає_без_служби()
    {
        var deploy = Path.Combine(LiveDir, "Deploy-Live.ps1").Replace("'", "''", StringComparison.Ordinal);
        var output = RunLib($$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{deploy}}', [ref]$null, [ref]$null)
            . ([scriptblock]::Create($ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-Rollback' }, $true).Extent.Text))
            $full = 'f' * 40; $old = 'abcdef012' + ('0' * 31)
            function Invoke-Git { $full }
            function Get-LiveShaLines { @() }
            function Get-DeployLiveHistory($l) { [pscustomobject]@{ Current = [pscustomobject]@{ Sha = $full }; Previous = [pscustomobject]@{ Sha = $old; App = 'app-old'; Worker = 'worker-old' } } }
            function Get-Version($f) { 'abcdef012' }
            function Test-Path($p) { $true }
            function Get-Content { param([Parameter(Position = 0)]$Path, [switch]$Raw, $Encoding) if ($Path -eq 'pids') { "{`"app`":$(ConvertTo-Json $script:app),`"api`":7,`"web`":8}" } else { '' } }
            function Get-DeployRollbackPlan($a, $b) { [pscustomobject]@{ Allowed = $true; Reason = 'ok' } }
            function Get-TreeMigrations($s) { }
            function Get-DbMigrations { }
            function Test-Elevated { $true }
            function Assert-DeployQuietTime($d) { }
            function Assert-DeployDowntimeFits($d, $s, $w) { }
            function Test-PortListen($p) { $true }
            function Test-StandUp { $script:up }
            function Stop-App($d) { $script:did += "stop $(Split-Path $d -Leaf);" }
            function Start-App($d, $h, [switch]$WithoutWorker) { $script:did += "start$(if ($WithoutWorker) { ' noworker' });" }
            function Get-WorkerDir { if ($script:svc) { 'x' } else { throw 'REFUSED: no EcrWorker service' } }
            function Get-Service($n) { [pscustomobject]@{ Status = 'Stopped' } }
            function Stop-Worker([switch]$NoDrain) { }
            function Set-Worker($d) { }
            function New-DeployLiveShaLine { 'line' }
            function Log($m) { }
            $Sha = 'f'; $h9 = 'fffffffff'; $DryRun = $false; $StateDir = $PSScriptRoot
            $W = [pscustomobject]@{ Target = 'Live'; Port = 1; WebPort = 2; Out = $PSScriptRoot; AppsRoot = $PSScriptRoot; PidsFile = 'pids'; LiveShaFile = (Join-Path $PSScriptRoot 'rb-sha.txt') }
            foreach ($c in 'UP', 'UNREADY', 'NOSERVICE') {
              $script:up = $c -eq 'UP'; $script:svc = $c -ne 'NOSERVICE'; $script:did = ''
              $script:app = Join-Path $PSScriptRoot $(if ($c -eq 'NOSERVICE') { 'app-new' } else { 'app-old' })
              try { Invoke-Rollback; "RB $c [$($script:did)]" } catch { "RB $c [$($script:did)] $($_.Exception.Message)" } }
            """);
        Assert.Contains("RB UP []", output, StringComparison.Ordinal);
        Assert.Contains("RB UNREADY [stop app-old;start;]", output, StringComparison.Ordinal);
        Assert.Contains("RB NOSERVICE [stop app-new;start noworker;] the previous API runs, but EcrWorker did NOT start", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Усі випадки DL_01 і DL_09 (зі своїх <c>InlineData</c>) — в ОДНОМУ процесі PowerShell; кожен випадок читає свій рядок.
    /// </summary>
    /// <remarks>
    /// CI 50871617965 (21.12): <c>DL_09("01:29", 1800)</c> упав з «PowerShell не завершився за 1 хв» о 19:22 UTC — поза
    /// вікнами; час доби тут ні до чого (усі дати фіксовані). На Linux <see cref="DeployScriptHarness.FindPowerShell"/>
    /// пускає не більше двох pwsh одночасно на всі класи, тож межа рахує й чергу, і холодний старт (що саме з'їло хвилину,
    /// лог не показує). Один запуск на таблицю замість запуску на випадок.
    /// </remarks>
    private static readonly Lazy<string[]> TimeTable = new(() =>
    {
        static IEnumerable<object[]> Cases(string test)
        {
            var method = typeof(DeployLiveScriptTests).GetMethods().Single(m => m.Name.StartsWith(test, StringComparison.Ordinal));
            return method.GetCustomAttributes<InlineDataAttribute>(inherit: false).SelectMany(a => a.GetData(method));
        }

        var quiet = string.Join(", ", Cases("DL_01_").Select(c => $"'{c[0]}'").Distinct(StringComparer.Ordinal));
        var downtime = string.Join(", ", Cases("DL_09_").Select(c => $"'{c[0]}/{c[1]}'").Distinct(StringComparer.Ordinal));
        var output = RunLib($$"""
            foreach ($c in @({{quiet}})) { "Q $c $(if (Test-DeployQuietTime ([datetime]"2026-12-13T$($c):00")) { 'ALLOWED' } else { 'REFUSED' })" }
            foreach ($c in @({{downtime}})) { $h, $b = $c -split '/'; "D $h $b $(if (Test-DeployDowntimeFits ([datetime]"2026-12-13T$($h):00") ([int]$b)) { 'FITS' } else { 'NOFIT' })" }
            """);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    });

    // Межа на запуск — як у DeployScriptHarness.Run: на Linux вона включає чергу за слотом pwsh і холодний старт, не лише скрипт.
    private static readonly TimeSpan PowerShellTimeout = TimeSpan.FromMinutes(2);

    private static (int Exit, string Output) RunFile(string file, params string[] args)
    {
        var start = new ProcessStartInfo(DeployScriptHarness.FindPowerShell())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file }.Concat(args))
        {
            start.ArgumentList.Add(a);
        }

        using var p = Process.Start(start) ?? throw new InvalidOperationException("PowerShell не запустився");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(PowerShellTimeout))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException($"PowerShell не завершився за {PowerShellTimeout.TotalMinutes} хв");
        }

        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    private static string RunLib(string body)
    {
        var dir = Directory.CreateTempSubdirectory("ecr-deploy-live-").FullName;
        try
        {
            var script = Path.Combine(dir, "t.ps1");
            File.WriteAllText(script, $"$ErrorActionPreference = 'Stop'\n. '{Lib.Replace("'", "''", StringComparison.Ordinal)}'\n{body}\n", new UTF8Encoding(true));
            var start = new ProcessStartInfo(DeployScriptHarness.FindPowerShell())
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
            {
                start.ArgumentList.Add(a);
            }

            using var p = Process.Start(start) ?? throw new InvalidOperationException("PowerShell не запустився");
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(PowerShellTimeout))
            {
                p.Kill(entireProcessTree: true);
                throw new TimeoutException($"PowerShell не завершився за {PowerShellTimeout.TotalMinutes} хв");
            }

            var output = stdout.Result + stderr.Result;
            Assert.True(p.ExitCode == 0, output);
            return output;
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
