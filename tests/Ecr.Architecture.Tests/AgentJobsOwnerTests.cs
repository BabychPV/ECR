using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// OPS-5 (аудит 2026-12): власник завдань SQL Agent — явний логін без sysadmin, а не той, хто виконав скрипт.
/// </summary>
/// <remarks>
/// ⛔ Власник-sysadmin означав, що крок <c>EXEC arc.usp_EnsurePartitions</c> щомісяця виконується з правами sysadmin,
/// а процедуру може переписати будь-хто з <c>ALTER</c> на схемі <c>arc</c> (db_owner бази ECR) — підвищення прав від
/// адміністратора бази до адміністратора інстансу.
/// ⚠ Перевірка ТЕКСТУ скриптів: SQL Server Agent у середовищі розробки й CI немає (як і в
/// <see cref="AgentJobsPerDatabaseTests"/>); живе створення завдань — перевірка DBA.
/// </remarks>
public sealed class AgentJobsOwnerTests
{
    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine([SourceTree.Root, .. parts])).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Script() => Read("src", "Ecr.Infrastructure", "Persistence", "Sql", "14-agent-jobs.sql");

    /// <remarks>Мутація: прибрати <c>@owner_login_name = @owner</c> з будь-якого <c>sp_add_job</c> → червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Кожне_завдання_створюється_з_явним_власником_зі_змінної()
    {
        var script = Script();

        Assert.Equal(2, Regex.Count(script, @"EXEC msdb\.dbo\.sp_add_job\s"));
        Assert.Equal(2, Regex.Count(script, @"EXEC msdb\.dbo\.sp_add_job\s+@job_name = @job,\s+@owner_login_name = @owner,"));
        Assert.Equal(3, Regex.Count(script, @"DECLARE @owner sysname = N'\$\(EcrAgentJobOwner\)';"));
        Assert.DoesNotContain("той, під ким виконано скрипт", script, StringComparison.Ordinal);
    }

    /// <remarks>
    /// Мутація: прибрати перевірку <c>IS_SRVROLEMEMBER</c> або <c>SET NOEXEC ON</c> у ній, чи перенести блок після
    /// першого <c>sp_add_job</c> → червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Sysadmin_і_невідомий_власник_відхиляються_до_змін_у_msdb()
    {
        var script = Script();
        var check = script.IndexOf("-- ── 0. Власник завдань (OPS-5)", StringComparison.Ordinal);
        var firstJob = script.IndexOf("EXEC msdb.dbo.sp_", StringComparison.Ordinal);

        Assert.True(check > 0 && check < firstJob, "перевірка власника має стояти до першого виклику msdb");

        var block = script[check..script.IndexOf("\nGO\n", check, StringComparison.Ordinal)];
        Assert.Contains("SUSER_ID(@owner) IS NULL", block, StringComparison.Ordinal);
        Assert.Contains("ISNULL(IS_SRVROLEMEMBER(N'sysadmin', @owner), 1) <> 0 AND @allowSysadmin = 0", block, StringComparison.Ordinal);
        Assert.Contains("N'$(EcrAllowSysadminJobOwner)' = N'1'", block, StringComparison.Ordinal);
        Assert.Matches(@"RAISERROR\(N'%s', 16, 1, @ownerProblem\);\s+SET NOEXEC ON;", block);
    }

    /// <remarks>
    /// Мутація: прибрати зняття скрипта без <c>-AgentJobOwner</c> або не передати
    /// змінну власника → червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Розгортання_виконує_скрипт_завдань_лише_з_явним_власником()
    {
        var deploy = Read("tools", "deploy-ecr.ps1");

        Assert.Contains("[string] $AgentJobOwner,", deploy, StringComparison.Ordinal);
        Assert.Contains("[switch] $AllowSysadminAgentJobOwner,", deploy, StringComparison.Ordinal);
        // Рядок FirstDeployment лишається (з нього gen-install-docs будує порядок скриптів), але без власника скрипт знімається.
        Assert.Matches(@"if \(\$FirstDeployment -and -not \$AgentJobOwner\) \{\s+\[void\] \$scripts\.Remove\('14-agent-jobs\.sql'\)", deploy);
        Assert.Matches(@"EcrAgentJobOwner\s+= \$AgentJobOwner", deploy);
        Assert.Matches(@"EcrAllowSysadminJobOwner = \$\(if \(\$AllowSysadminAgentJobOwner\) \{ '1' \} else \{ '0' \}\)", deploy);
    }
}
