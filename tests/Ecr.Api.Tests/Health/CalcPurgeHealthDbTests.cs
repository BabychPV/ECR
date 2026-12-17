// tests/Ecr.Api.Tests/Health/CalcPurgeHealthDbTests.cs
using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// fx-purge-logfull-degraded (огляд #1272, MED): картку <c>calcpurge</c> визначає останній прохід, що СПРАВДІ пробував
/// видаляти (<c>mode=delete</c>) або завершився не <c>Succeeded</c>. Проходи, що журнал не перевіряють (dry-run
/// вдень/на старті служби — <c>outsideWindow</c>, другий у вікні — <c>nightBudgetSpent</c>, вимкнений), її не гасять:
/// інакше зупинене прибирання знову ховалося б за першим денним «Succeeded».
/// Мутація: прибрати фільтр «delete або не Succeeded» у запиті — після dry-run картка зелена, тест червоніє.
/// </summary>
[Collection("SqlServer")]
public sealed class CalcPurgeHealthDbTests(SqlServerFixture sql)
{
    private static readonly DateTime Night = new(2026, 12, 16, 0, 15, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Зупинку_на_журналі_гасить_лише_наступний_прохід_видалення_а_не_dry_run()
    {
        await ClearAsync();
        try
        {
            Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);

            await AddRunAsync(Night, "Degraded", "{\"mode\":\"delete\",\"runCandidates\":52,\"batches\":0,\"stopReason\":\"logBackupRequired\"}");
            var stopped = await CheckAsync();
            Assert.Equal(HealthStatus.Degraded, stopped.Status);
            Assert.Equal(SupersededSweepOutcome.LogBackupRequired, stopped.Data["reason"]);

            // Пізніші проходи, що журнал не перевіряли: денний (наздоганяння/ручний), другий у вікні, вимкнений.
            await AddRunAsync(Night.AddHours(8), "Succeeded", "{\"mode\":\"dryRun\",\"deleteDeferred\":\"outsideWindow\",\"runCandidates\":52}");
            await AddRunAsync(Night.AddHours(1), "Succeeded", "{\"mode\":\"dryRun\",\"deleteDeferred\":\"nightBudgetSpent\",\"runCandidates\":52}");
            await AddRunAsync(Night.AddHours(9), "Succeeded", "{\"mode\":\"disabled\"}");
            var stillStopped = await CheckAsync();
            Assert.Equal(HealthStatus.Degraded, stillStopped.Status);
            Assert.Equal(SupersededSweepOutcome.LogBackupRequired, stillStopped.Data["reason"]);

            // Наступна ніч: прохід видалення відпрацював звичайно — картка зелена.
            await AddRunAsync(Night.AddDays(1), "Succeeded", "{\"mode\":\"delete\",\"runCandidates\":52,\"batches\":289,\"complete\":true,\"stopReason\":null}");
            Assert.Equal(HealthStatus.Healthy, (await CheckAsync(Night.AddDays(1).AddHours(1))).Status);
        }
        finally
        {
            await ClearAsync();
        }
    }

    /// <summary>
    /// ✎ debts-1216 (огляд #1272): прибирання зрізів подання, зупинене журналом (Degraded, stopReason), — жовта картка
    /// snapshotpurge з причиною; картку calcpurge воно не чіпає; dry-run її не гасить, наступне видалення — гасить.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Картка_snapshotpurge_жовта_за_зупиненим_журналом_прибиранням_зрізів()
    {
        await ClearAsync();
        try
        {
            Assert.Equal(HealthStatus.Healthy, (await SnapshotCheckAsync()).Status);

            await AddRunAsync(Night, "Degraded", "{\"mode\":\"delete\",\"deleted\":0,\"batches\":0,\"stopReason\":\"logBackupRequired\"}",
                SubmissionSnapshotRetentionJob.Code);
            var stopped = await SnapshotCheckAsync();
            Assert.Equal(HealthStatus.Degraded, stopped.Status);
            Assert.Equal(SupersededSweepOutcome.LogBackupRequired, stopped.Data["reason"]);
            Assert.Contains("submission snapshots", stopped.Description, StringComparison.Ordinal);
            Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);

            await AddRunAsync(Night.AddHours(8), "Succeeded", "{\"mode\":\"dryRun\",\"deleted\":0}", SubmissionSnapshotRetentionJob.Code);
            Assert.Equal(HealthStatus.Degraded, (await SnapshotCheckAsync()).Status);

            await AddRunAsync(Night.AddDays(1), "Succeeded", "{\"mode\":\"delete\",\"deleted\":3,\"stopReason\":null}", SubmissionSnapshotRetentionJob.Code);
            Assert.Equal(HealthStatus.Healthy, (await SnapshotCheckAsync()).Status);
        }
        finally
        {
            await ClearAsync();
        }
    }

    /// <summary>
    /// fx-calc-purge-schedule (AC-1, live 17.12): кандидати є, а видалення не було понад добу (проходи лише лічили —
    /// поза вікном, нічна ніч пропущена) — картка жовта з причиною <c>notDeleting</c>, а не «не заблоковано». Свіжі
    /// кандидати (менше доби від останнього звичайного проходу) — зелена; прохід, що видалив, — гасить.
    /// Мутація: прибрати правило «понад добу без видалення» — тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Кандидати_без_видалення_понад_добу_жовта_картка_з_причиною()
    {
        await ClearAsync();
        try
        {
            // 10.12: прохід видалення доїв усе (кандидатів 0) — звичайний стан.
            await AddRunAsync(Night.AddDays(-6), "Succeeded", "{\"mode\":\"delete\",\"runCandidates\":0,\"batches\":0,\"complete\":true,\"stopReason\":null}");

            // Того ж дня вдень з'явились кандидати, прохід поза вікном лише лічив: від останнього звичайного проходу
            // ще не минула доба — картка зелена.
            var candidatesAt = Night.AddDays(-6).AddHours(6);
            await AddRunAsync(candidatesAt, "Succeeded", "{\"mode\":\"dryRun\",\"deleteDeferred\":\"outsideWindow\",\"runCandidates\":52}");
            Assert.Equal(HealthStatus.Healthy, (await CheckAsync(candidatesAt.AddHours(2))).Status);

            // 17.12 06:28 (+02:00): і досі лише лічить — понад добу без видалення при кандидатах.
            var now = Night.AddDays(1).AddHours(4).AddMinutes(13);
            await AddRunAsync(now.AddMinutes(-2), "Succeeded", "{\"mode\":\"dryRun\",\"deleteDeferred\":\"outsideWindow\",\"runCandidates\":52}");
            var stale = await CheckAsync(now);
            Assert.Equal(HealthStatus.Degraded, stale.Status);
            Assert.Equal(CalcPurgeHealthCheck.NotDeleting, stale.Data["reason"]);

            // Наступна ніч: прохід видалення видалив — зелена.
            await AddRunAsync(now.AddHours(20), "Succeeded", "{\"mode\":\"delete\",\"runCandidates\":52,\"batches\":289,\"complete\":true,\"stopReason\":null}");
            Assert.Equal(HealthStatus.Healthy, (await CheckAsync(now.AddHours(21))).Status);
        }
        finally
        {
            await ClearAsync();
        }
    }

    /// <summary>
    /// Огляд L #1295 (MED ×2): поріг «немає видалення» — 48 год за замовчуванням (24 год збігаються з нічною каденцією:
    /// жовтий під час звичайного проходу й на 25-годинну ніч переходу часу), налаштовується ключем; а
    /// <c>DeleteEnabled=false</c> — свідомий dry-run: не <c>notDeleting</c>, а окремий інформаційний стан (зелена картка).
    /// Мутації: поріг назад у 24 год — червоніє перша половина; прибрати гілку dry-run — друга.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Поріг_48_год_налаштовується_а_вимкнене_видалення_не_notDeleting()
    {
        await ClearAsync();
        try
        {
            // Звичайний прохід 30 год тому, з того часу лише лічить — менше 48 год: зелена; з ключем 24 — жовта.
            await AddRunAsync(Night, "Succeeded", "{\"mode\":\"delete\",\"runCandidates\":0,\"batches\":0,\"complete\":true,\"stopReason\":null}");
            await AddRunAsync(Night.AddHours(29), "Succeeded", "{\"mode\":\"dryRun\",\"deleteDeferred\":\"outsideWindow\",\"runCandidates\":52}");
            var now = Night.AddHours(30);
            Assert.Equal(HealthStatus.Healthy, (await CheckAsync(now)).Status);
            var tight = await CheckAsync(now, new() { [SupersededPurgeOptions.NotDeletingAfterHoursKey] = "24" });
            Assert.Equal(HealthStatus.Degraded, tight.Status);
            Assert.Equal(CalcPurgeHealthCheck.NotDeleting, tight.Data["reason"]);

            // Понад 48 год, але видалення вимкнено ключем — інформаційний стан, не жовтий.
            var later = Night.AddHours(60);
            Assert.Equal(HealthStatus.Degraded, (await CheckAsync(later)).Status);
            var dryRun = await CheckAsync(later, new() { [SupersededPurgeOptions.DeleteEnabledKey] = "false" });
            Assert.Equal(HealthStatus.Healthy, dryRun.Status);
            Assert.Equal(CalcPurgeHealthCheck.DryRunOnly, dryRun.Data["reason"]);
        }
        finally
        {
            await ClearAsync();
        }
    }

    private async Task ClearAsync()
    {
        await using var db = sql.CreateContext();
        await db.MaintenanceRuns
            .Where(r => r.JobCode == SupersededResultsSweepJob.Code || r.JobCode == SubmissionSnapshotRetentionJob.Code)
            .ExecuteDeleteAsync();
    }

    private async Task<HealthCheckResult> SnapshotCheckAsync()
    {
        await using var db = sql.CreateContext();
        var check = new SnapshotPurgeHealthCheck(
            db, Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>(), NullLogger<SnapshotPurgeHealthCheck>.Instance);
        return await check.CheckHealthAsync(
            new HealthCheckContext
            {
                Registration = new HealthCheckRegistration("snapshotpurge", Substitute.For<IHealthCheck>(), null, null),
            },
            CancellationToken.None);
    }

    private async Task AddRunAsync(DateTime startedAt, string status, string details, string? jobCode = null)
    {
        await using var db = sql.CreateContext();
        var run = new MaintenanceRun(jobCode ?? SupersededResultsSweepJob.Code, startedAt);
        run.Complete(status, details, startedAt.AddMinutes(10));
        db.MaintenanceRuns.Add(run);
        await db.SaveChangesAsync();
    }

    private async Task<HealthCheckResult> CheckAsync(DateTime? utcNow = null, Dictionary<string, string?>? settings = null)
    {
        await using var db = sql.CreateContext();
        var check = new CalcPurgeHealthCheck(
            db, Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>(), NullLogger<CalcPurgeHealthCheck>.Instance,
            new TestClock(utcNow ?? Night.AddHours(1)),
            new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build());
        return await check.CheckHealthAsync(
            new HealthCheckContext
            {
                Registration = new HealthCheckRegistration("calcpurge", Substitute.For<IHealthCheck>(), null, null),
            },
            CancellationToken.None);
    }
}
