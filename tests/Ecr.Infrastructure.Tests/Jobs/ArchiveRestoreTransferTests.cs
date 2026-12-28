using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P8a, §10.5): нічне повернення року з архіву диригентом на справжній базі — справжні
/// черга <c>itg.ArchiveTransferRequest</c>, <c>arc.usp_RestoreYear</c>, ядро повернення в роботу і журнал. Кожен сценарій
/// знімає відбиток архіву (<see cref="ArchiveFingerprint"/>): змінюється лише рік, який повертають (рішення власника П1), у
/// сценаріях відмови й збою — нічого.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Власні далекі роки 2070–2079 (інші зайняті): <see cref="RestoreYear"/> — повернення; <see cref="OtherYear"/> — чужий рік
/// із даними архіву на час повернення; <see cref="FailYear"/>/<see cref="RefuseYear"/> — збій і відмова;
/// <see cref="ReArchiveYear"/>/<see cref="ReArchiveOtherYear"/> — повторна архівація після повернення. Межі — лише для
/// річних проєктів (SPLIT порожніх партицій). Планувальник і черга бачать лише свої проєкти. Перенесене повертається в
/// <c>finally</c>, рядки черги прибираються.
/// </para>
/// <para>
/// Мутації (локально, 15.12, усі червоні): <c>ClearStateAsync</c> прибрано з <c>finally</c> — червоні всі три;
/// <see cref="ArchiveRestoreExecutor.GuardErrorNumbers"/> без 50015 — червоний «Відмова_50015…» (Failed замість Refused);
/// <c>CompleteRestoreAsync</c> не викликається — червоний «Повернення…» (проєкт лишився <c>Archived</c>).
/// ✎ archive-tails: без повторного читання запиту в <c>RestoreYearAsync</c> — червоний «Скасований_після_читання…»
/// (процедура викликана, проєкт <c>Active</c>).
/// ✎ P8 (16.12): <c>usp_RestoreYear</c> без видалення знімка (<c>arc.CalcSnapshot*</c>, <c>arc.CalculationResult</c>) —
/// червоний «Повторна_архівація…» (знімок лишився після повернення); <c>usp_ArchiveYear</c> зі <c>@snapTaken = 1</c>
/// (знімок не копіюється) — той самий тест червоний уже після першого перенесення.
/// </para>
/// <para>
/// ✎ restore-tails: ще роки 2067 (<see cref="PreviewYear"/> — план із чергою), 2069 (<see cref="ExtendYear"/> — продовження вікна
/// П9) і 2078 (<see cref="DeferYear"/> — відкладене повернення); не запускались при написанні (ПК зайнятий) — перевірка в CI.
/// Мутації, що мають їх червонити: листи ночі повернення не шлються — червоні «Повернення…» і «Відкладене_повернення…»;
/// без <c>UnarchiveWindowRecheck</c> — червоний «Закоротке_вікно…»; планування без черги — червоний «План_із_чергою…».
/// </para>
/// <para>
/// ✎ restore-retry: роки 2068 (<see cref="FinalFailYear"/> — третій збій остаточний) і 2079 (<see cref="RetryCancelledYear"/> —
/// скасований запит, що чекав повтору); «Збій_повернення…» тепер чекає повтору. Не запускались при написанні (ПК зайнятий) —
/// перевірка в CI. Мутації: <c>ArchiveRestoreRetry.WillRetry</c> завжди <c>false</c> — червоний «Збій_повернення…»; завжди
/// <c>true</c> — червоні «Третій_збій…» і «Відмова_50015…».
/// </para>
/// </remarks>
// Its failed runs of the archive stay in the journal, where the digests of other tests find them: a database of its own.
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "project-window")]
public sealed class ArchiveRestoreTransferTests(SqlServerFixture sql) : IClassFixture<SqlServerFixture>
{
    private const int RestoreYear = 2070;
    private const int OtherYear = 2071;
    private const int FailYear = 2072;
    private const int RefuseYear = 2073;
    private const int CancelledYear = 2074;
    private const int CancelRaceYear = 2075;
    private const int ReArchiveYear = 2076;
    private const int ReArchiveOtherYear = 2077;
    private const int PreviewYear = 2067;
    private const int ExtendYear = 2069;
    private const int DeferYear = 2078;
    private const int FinalFailYear = 2068;
    private const int RetryCancelledYear = 2079;
    private const int MigratedYear = 2066;
    private const int CalculatedYear = 2062;
    private const int BusyYear = 2057;
    private const int BusyOtherYear = 2058;
    private const int Offset = 900; // кінець 2070 + 900 днів — далеко за «сьогодні» тестів.

    private static readonly DateTime Now = new(2072, 1, 10, 3, 45, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Повернення_під_паузою_дані_як_до_перенесення_проєкт_у_роботі_інші_роки_побайтно_ті_самі()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(OtherYear), Key(OtherYear));
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(RestoreYear), Key(RestoreYear));
        var other = await ReadyProjectAsync(OtherYear, 71.5m);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {other.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Key(OtherYear)}, @ToPeriodKey = {Key(OtherYear)};");
        var target = await ReadyProjectAsync(RestoreYear, 70.25m);
        // ✎ restore-tails: рік проєкту — 2070 (а не 2026 будівника): вікно «кінець 2070 + 900 днів» досить довге на ніч
        // повернення, нічна перевірка П9 його не продовжує.
        await PinYearAsync(target.ProjectId, RestoreYear);
        var hot = await HotJsonAsync(RestoreYear);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {target.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Key(RestoreYear)}, @ToPeriodKey = {Key(RestoreYear)};");
        long? requestId = null;
        try
        {
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {Key(RestoreYear)}"));
            requestId = await EnqueueAsync(target.ProjectId, RestoreYear, Offset);
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            Assert.Contains(before.Buckets, b => b.Table == "arc.CellValue" && b.PeriodKey == Key(RestoreYear) && b.Count > 0);
            Assert.Contains(before.Buckets, b => b.Table == "arc.CellValue" && b.PeriodKey == Key(OtherYear) && b.Count > 0);
            var fromId = await LastStepIdAsync();
            var run = Arrange(RestoreYear, [requestId.Value]);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            // Архів: змінився лише рік повернення, його рядки arc.* видалено; гарячі дані — рядок у рядок як до перенесення.
            var after = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            ArchiveFingerprint.AssertUnchanged(before, after, exceptYear: RestoreYear);
            Assert.All(ArchiveFingerprint.Diff(before, after), d => Assert.Equal((int?)RestoreYear, d.PeriodKey / 100));
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM arc.CellValue WHERE PeriodKey = {Key(RestoreYear)}"));
            Assert.Equal(hot, await HotJsonAsync(RestoreYear));

            // Процедура йшла під паузою свого року; після — стану немає; кожен крок у журналі.
            Assert.Equal((MaintenanceWindowState.Paused, RestoreYear), Assert.Single(run.Executor.SeenStates));
            Assert.Null(await StateAsync());
            run.Window.Received().Invalidate();
            Assert.Equal(
                [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("restored", "Succeeded"), ("unarchived", "Succeeded"), ("cleared", "Succeeded")],
                await StepsAsync(fromId));

            // Проєкт у роботі з новим вікном, запит закрито, лист «повернуто», журнал від імені того, хто просив.
            Assert.Equal((int)ProjectStatus.Active, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {target.ProjectId}"));
            Assert.Equal(Offset, await ScalarAsync<int>($"SELECT WindowOffsetDays FROM doc.Project WHERE Id = {target.ProjectId}"));
            Assert.Equal(ArchiveRestoreStatus.Done, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal(1, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {target.ProjectId} AND Operation = N'{ProjectUnarchiving.AuditOperation}' AND ChangedByUserId = 1"));
            Assert.Equal(ArchiveTransferMail.Unarchived, Assert.Single(run.Mails).Kind);
            Assert.DoesNotContain("window extended", await ScalarAsync<string>(
                $"SELECT TOP 1 ChangeReason FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {target.ProjectId} AND Operation = N'{ProjectUnarchiving.AuditOperation}' ORDER BY Id DESC"), StringComparison.Ordinal);

            // ✎ restore-tails: ніч лише з поверненням теж оголошена листом — тому, хто просив (1), про цей проєкт.
            var announced = Assert.Single(run.RestoreMails);
            Assert.Equal((ArchiveTransferMail.RestoreAnnounced, target.ProjectId, 1), (announced.Kind, announced.ProjectId, announced.RequestedBy));
            Assert.Equal(RestoreYear.ToString(CultureInfo.InvariantCulture), announced.Args["year"]);
            Assert.Equal("2072-01-10 04:00 UTC", announced.Args["startsAt"]);

            // ⛔ Повторної позначки/перенесення тієї ж ночі не буде: рік більше не кандидат (повернутий проєкт активний).
            var replan = await run.Planning.PlanAsync(Now.AddHours(1), CancellationToken.None);
            Assert.DoesNotContain(replan.Candidates, c => c.Year == RestoreYear);
        }
        finally
        {
            await CleanupAsync(requestId);
            await RestoreAsync(target.ProjectId, RestoreYear);
            await RestoreAsync(other.ProjectId, OtherYear);
        }
    }

    /// <summary>
    /// ✎ restore-retry: перший технічний збій — запит лишається <c>Pending</c> (спроба 1, остання помилка), лист «буде повтор,
    /// спроба 2 з 3» тому, хто просив; листа «не вдалося» немає; решта ночі не робиться, пауза знята, архів той самий.
    /// </summary>
    [Fact]
    public async Task Збій_повернення_пауза_знята_запит_у_черзі_на_повтор_проєкт_в_архіві_архів_не_змінено()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(FailYear), Key(FailYear));
        var doc = await ReadyProjectAsync(FailYear, 72m);
        var requestId = await EnqueueAsync(doc.ProjectId, FailYear, Offset);
        try
        {
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            var fromId = await LastStepIdAsync();
            var run = Arrange(FailYear, [requestId], behavior: (_, _, _) => throw new InvalidOperationException("boom"));

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Equal((MaintenanceWindowState.Paused, FailYear), Assert.Single(run.Executor.SeenStates));
            Assert.Null(await StateAsync());
            Assert.Equal(
                [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("restoreFailed", "Failed"), ("cleared", "Succeeded")],
                await StepsAsync(fromId));
            Assert.Equal(1, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM itg.MaintenanceRun WHERE Id > {fromId} AND JobCode = N'{ArchiveTransferJob.Code}' AND JSON_VALUE(DetailsJson, '$.step') = N'restoreFailed' AND JSON_VALUE(DetailsJson, '$.details.attempt') = N'1' AND JSON_VALUE(DetailsJson, '$.details.retryNextNight') = N'true'"));
            Assert.Equal(ArchiveRestoreStatus.Pending, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal(1, await ScalarAsync<int>($"SELECT Attempts FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal(nameof(InvalidOperationException), await ScalarAsync<string>($"SELECT Error FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Null(await ScalarAsync<DateTime?>($"SELECT DoneAt FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal((int)ProjectStatus.Archived, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {doc.ProjectId}"));
            Assert.Empty(run.Mails);
            Assert.Equal([ArchiveTransferMail.RestoreAnnounced, ArchiveTransferMail.RestoreRetrying], run.RestoreMails.Select(m => m.Kind));
            var retrying = run.RestoreMails[^1];
            Assert.Equal((doc.ProjectId, 1), (retrying.ProjectId, retrying.RequestedBy));
            Assert.Equal(("2", "3", nameof(InvalidOperationException)), (retrying.Args["attempt"], retrying.Args["maxAttempts"], retrying.Args["error"]));
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));

            // Наступна ніч бачить той самий запит у черзі — зі спробою.
            await using var db = sql.CreateContext();
            var again = await new ArchiveRestoreQueue(db).FindPendingAsync(doc.ProjectId, CancellationToken.None);
            Assert.Equal((requestId, 1), (again!.Id, again.Attempts));
        }
        finally
        {
            await CleanupAsync(requestId);
        }
    }

    /// <summary>
    /// ✎ restore-retry: третій технічний збій (дві спроби вже були) — запит <c>Failed</c> остаточно (спроб 3), лист «не вдалося»
    /// зі спробами власнику; листа «буде повтор» немає; архів той самий, проєкт в архіві.
    /// </summary>
    [Fact]
    public async Task Третій_збій_повернення_остаточний_Failed_і_лист_не_вдалося()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(FinalFailYear), Key(FinalFailYear));
        var doc = await ReadyProjectAsync(FinalFailYear, 68m);
        var requestId = await EnqueueAsync(doc.ProjectId, FinalFailYear, Offset);
        try
        {
            await ExecuteAsync($"UPDATE itg.ArchiveTransferRequest SET Attempts = 2, Error = N'SQL 1205' WHERE Id = {requestId};");
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            var fromId = await LastStepIdAsync();
            var run = Arrange(FinalFailYear, [requestId], behavior: (_, _, _) => throw new TimeoutException("boom"));

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Single(run.Executor.Calls);
            Assert.Null(await StateAsync());
            Assert.Equal(1, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM itg.MaintenanceRun WHERE Id > {fromId} AND JobCode = N'{ArchiveTransferJob.Code}' AND JSON_VALUE(DetailsJson, '$.step') = N'restoreFailed' AND JSON_VALUE(DetailsJson, '$.details.attempt') = N'3' AND JSON_VALUE(DetailsJson, '$.details.retryNextNight') = N'false'"));
            Assert.Equal(ArchiveRestoreStatus.Failed, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal(3, await ScalarAsync<int>($"SELECT Attempts FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal(nameof(TimeoutException), await ScalarAsync<string>($"SELECT Error FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal((int)ProjectStatus.Archived, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {doc.ProjectId}"));
            Assert.Equal(ArchiveTransferMail.RestoreFailed, Assert.Single(run.Mails).Kind);
            Assert.DoesNotContain(run.RestoreMails, m => m.Kind == ArchiveTransferMail.RestoreRetrying);
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await CleanupAsync(requestId);
        }
    }

    /// <summary>
    /// ✎ restore-retry: запит, що чекав повтору (спроба 1), людина скасувала до ночі — скасування проходить, остання помилка
    /// лишається для історії, диригент запит не бере: ні процедури, ні паузи, ні листів.
    /// </summary>
    [Fact]
    public async Task Скасований_запит_що_чекав_повтору_диригент_не_бере()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(RetryCancelledYear), Key(RetryCancelledYear));
        var doc = await ReadyProjectAsync(RetryCancelledYear, 79m);
        var requestId = await EnqueueAsync(doc.ProjectId, RetryCancelledYear, Offset);
        try
        {
            await ExecuteAsync($"UPDATE itg.ArchiveTransferRequest SET Attempts = 1, Error = N'SQL 1205' WHERE Id = {requestId};");
            await using (var db = sql.CreateContext())
            {
                var queue = new ArchiveRestoreQueue(db);
                Assert.Equal(1, (await queue.FindPendingAsync(doc.ProjectId, CancellationToken.None))!.Attempts);
                Assert.True(await queue.CompleteAsync(requestId, ArchiveRestoreStatus.Cancelled, Now.AddHours(-1), null, CancellationToken.None));
            }

            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            var fromId = await LastStepIdAsync();
            var run = Arrange(RetryCancelledYear, [requestId], transferEnabled: false);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Empty(run.Executor.Calls);
            Assert.Null(await StateAsync());
            Assert.DoesNotContain(await StepsAsync(fromId), s => s.Step.StartsWith("restore", StringComparison.Ordinal) || s.Step == "paused");
            Assert.Equal(ArchiveRestoreStatus.Cancelled, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal(1, await ScalarAsync<int>($"SELECT Attempts FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal("SQL 1205", await ScalarAsync<string>($"SELECT Error FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal((int)ProjectStatus.Archived, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {doc.ProjectId}"));
            Assert.Empty(run.Mails);
            Assert.Empty(run.RestoreMails);
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await CleanupAsync(requestId);
        }
    }

    [Fact]
    public async Task Відмова_50015_запобіжника_це_рядок_Refused_а_не_аварія()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(RefuseYear), Key(RefuseYear));
        var doc = await ReadyProjectAsync(RefuseYear, 73m);
        var requestId = await EnqueueAsync(doc.ProjectId, RefuseYear, Offset);
        try
        {
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            var fromId = await LastStepIdAsync();

            // Справжня процедура з нульовим пакетом: запобіжник 50015 до будь-якого запису.
            var run = Arrange(RefuseYear, [requestId], batchSize: 0);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Null(await StateAsync());
            var steps = await StepsAsync(fromId);
            Assert.Contains(("restoreRefused", ArchiveTransferJob.RefusedStatus), steps);
            Assert.Equal(("cleared", "Succeeded"), steps[^1]);
            Assert.Equal(ArchiveRestoreStatus.Refused, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal("SQL 50015", await ScalarAsync<string>($"SELECT Error FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            // ✎ restore-retry: відмова запобіжника не повторюється й спробою не рахується.
            Assert.Equal(0, await ScalarAsync<int>($"SELECT Attempts FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.DoesNotContain(run.RestoreMails, m => m.Kind == ArchiveTransferMail.RestoreRetrying);
            Assert.Equal((int)ProjectStatus.Archived, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {doc.ProjectId}"));
            Assert.Equal(ArchiveTransferMail.RestoreFailed, Assert.Single(run.Mails).Kind);
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await CleanupAsync(requestId);
        }
    }

    /// <summary>
    /// H04: another session transfers, returns or removes at this moment (50025). The request waits for the next night, no attempt is counted, and
    /// the night goes on with the next request. The requester is told once, not every night; a night with another outcome begins a new series.
    /// </summary>
    [Fact]
    [Trait("Finding", "H04")]
    public async Task A_return_that_finds_another_session_at_work_waits_costs_no_attempt_and_is_told_once()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(BusyYear), Key(BusyOtherYear));
        var first = await ReadyProjectAsync(BusyYear, 57m);
        var second = await ReadyProjectAsync(BusyOtherYear, 58m);
        long[] requests = [await EnqueueAsync(first.ProjectId, BusyYear, Offset), await EnqueueAsync(second.ProjectId, BusyOtherYear, Offset)];
        try
        {
            await using var other = new SqlConnection(sql.ConnectionString + ";Pooling=false");
            await other.OpenAsync();
            await using var hold = other.CreateCommand();
            hold.CommandText = "EXEC sp_getapplock @Resource = N'arc.transfer', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;";
            await hold.ExecuteNonQueryAsync();
            var fromId = await LastStepIdAsync();
            var run = Arrange(BusyYear, requests);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Equal([first.ProjectId, second.ProjectId], run.Executor.Calls.Order());
            Assert.Equal(
                [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("restoreDeferred", ArchiveTransferJob.DeferredStatus), ("restoreDeferred", ArchiveTransferJob.DeferredStatus), ("cleared", "Succeeded")],
                await StepsAsync(fromId));
            foreach (var id in requests)
            {
                Assert.Equal(ArchiveRestoreStatus.Pending, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {id}"));
                Assert.Equal(0, await ScalarAsync<int>($"SELECT Attempts FROM itg.ArchiveTransferRequest WHERE Id = {id}"));
            }

            Assert.Empty(run.Mails);
            Assert.Equal(2, run.RestoreMails.Count(m => m.Kind == ArchiveTransferMail.RestoreDeferred && m.Args["reason"] == "SQL 50025"));
            Assert.Equal(2, run.RestoreMails.Count(m => m.Kind == ArchiveTransferMail.RestoreAnnounced));
            Assert.Null(await StateAsync());

            // The next night the session still holds the lock: both requests are tried, nobody gets a mail again.
            run.RestoreMails.Clear();
            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Equal(4, run.Executor.Calls.Count);
            Assert.Empty(run.RestoreMails.Select(m => m.Kind));

            // A night with another outcome lies between: the first request is told again, the second is not.
            await ExecuteAsync($$$"""
                INSERT itg.MaintenanceRun (JobCode, StartedAt, FinishedAt, Status, DetailsJson)
                VALUES (N'{{{ArchiveTransferJob.Code}}}', SYSUTCDATETIME(), SYSUTCDATETIME(), N'Failed', N'{"step":"restoreFailed","details":{"requestId":{{{requests[0]}}},"year":2057}}');
                """);
            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Equal(
                [(ArchiveTransferMail.RestoreAnnounced, first.ProjectId), (ArchiveTransferMail.RestoreDeferred, first.ProjectId)],
                run.RestoreMails.Select(m => (m.Kind, m.ProjectId)));
        }
        finally
        {
            foreach (var id in requests)
            {
                await CleanupAsync(id);
            }
        }
    }

    /// <summary>
    /// ✎ archive-tails: скасований до ночі запит диригент не бере — ні процедури, ні паузи, проєкт в архіві, рядок
    /// лишається <c>Cancelled</c>; архів побайтно той самий. Перенесення вимкнене — рік проєкту не переїде замість повернення.
    /// </summary>
    [Fact]
    public async Task Скасований_до_ночі_запит_диригент_не_бере()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(CancelledYear), Key(CancelledYear));
        var doc = await ReadyProjectAsync(CancelledYear, 74m);
        var requestId = await EnqueueAsync(doc.ProjectId, CancelledYear, Offset);
        try
        {
            await using (var db = sql.CreateContext())
            {
                Assert.True(await new ArchiveRestoreQueue(db).CompleteAsync(
                    requestId, ArchiveRestoreStatus.Cancelled, Now.AddHours(-1), null, CancellationToken.None));
            }

            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            var fromId = await LastStepIdAsync();
            var run = Arrange(CancelledYear, [requestId], transferEnabled: false);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Empty(run.Executor.Calls);
            Assert.Null(await StateAsync());
            Assert.DoesNotContain(await StepsAsync(fromId), s => s.Step.StartsWith("restore", StringComparison.Ordinal) || s.Step == "paused");
            Assert.Equal(ArchiveRestoreStatus.Cancelled, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal((int)ProjectStatus.Archived, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {doc.ProjectId}"));
            Assert.Empty(run.Mails);
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await CleanupAsync(requestId);
        }
    }

    /// <summary>
    /// ✎ archive-tails: запит скасовано ПІСЛЯ того, як диригент прочитав чергу (до оголошення) — перед процедурою диригент
    /// перечитує запит і пропускає його: крок <c>restoreSkipped</c>, процедури немає, проєкт в архіві, пауза знята.
    /// </summary>
    [Fact]
    public async Task Скасований_після_читання_черги_запит_пропускається_перед_процедурою()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(CancelRaceYear), Key(CancelRaceYear));
        var doc = await ReadyProjectAsync(CancelRaceYear, 75m);
        var requestId = await EnqueueAsync(doc.ProjectId, CancelRaceYear, Offset);
        try
        {
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            var fromId = await LastStepIdAsync();
            var run = Arrange(
                CancelRaceYear, [requestId], transferEnabled: false,
                afterList: () => ExecuteAsync(
                    $"UPDATE itg.ArchiveTransferRequest SET Status = N'{ArchiveRestoreStatus.Cancelled}', DoneAt = SYSUTCDATETIME() WHERE Id = {requestId};"));

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Empty(run.Executor.Calls);
            Assert.Null(await StateAsync());
            var steps = await StepsAsync(fromId);
            Assert.Contains(("restoreSkipped", "Succeeded"), steps);
            Assert.DoesNotContain(steps, s => s.Step is "restored" or "unarchived" or "restoreFailed" or "restoreRefused");
            Assert.Equal(("cleared", "Succeeded"), steps[^1]);
            Assert.Equal(ArchiveRestoreStatus.Cancelled, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal((int)ProjectStatus.Archived, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {doc.ProjectId}"));
            Assert.Empty(run.Mails);
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await CleanupAsync(requestId);
        }
    }

    /// <summary>
    /// ✎ P8 (§4 плану, «повторна архівація відновлює знімок»): рік перенесено справжнім диригентом (зі знімком обчислених
    /// значень), повернуто нічним запитом, проєкт знову заархівовано — і наступне перенесення знімає знімок ЗАНОВО: ті самі
    /// рядки <c>arc.CalcSnapshotRun</c>/<c>arc.CalculationResult</c>/<c>arc.CalcSnapshotBinding</c> і <c>arc.CellValue</c>,
    /// що після першого перенесення, без дублів; маркер <c>arc.CalcSnapshotPeriod</c> один і від нового прогону. Інші роки
    /// архіву — побайтно ті самі, пауза знята.
    /// </summary>
    [Fact]
    public async Task Повторна_архівація_після_повернення_знімає_знімок_заново_без_дублів()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(ReArchiveOtherYear), Key(ReArchiveOtherYear));
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(ReArchiveYear), Key(ReArchiveYear));
        var other = await ReadyProjectAsync(ReArchiveOtherYear, 77.5m);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {other.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Key(ReArchiveOtherYear)}, @ToPeriodKey = {Key(ReArchiveOtherYear)};");
        var target = await ReadyProjectAsync(ReArchiveYear, 76.25m);
        _ = await CalcSnapshotSeed.CreateAsync(sql, target);
        var hot = await HotJsonAsync(ReArchiveYear);
        long? requestId = null;
        try
        {
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            Assert.Contains(before.Buckets, b => b.Table == "arc.CellValue" && b.PeriodKey == Key(ReArchiveOtherYear) && b.Count > 0);

            // 1. Перенесення справжнім диригентом: дані й знімок у архіві.
            var fromId = await LastStepIdAsync();
            var first = Arrange(ReArchiveYear, []);
            await first.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
            Assert.Contains(("transferred", "Succeeded"), await StepsAsync(fromId));
            Assert.Null(await StateAsync());
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {Key(ReArchiveYear)}"));
            var cells = await ArchivedCellsJsonAsync(ReArchiveYear);
            var snapshot = await SnapshotJsonAsync(ReArchiveYear);
            var counts = await SnapshotCountsAsync(ReArchiveYear);
            // Знімок: прогін Current (1), лише його результати (2, сума 3.75), обидві прив'язки таблиці (2), маркер (1).
            Assert.Equal((1, 2, 3.75m, 2, 1), counts);
            var firstMarker = await ScalarAsync<long>($"SELECT ArchiveRunId FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {Key(ReArchiveYear)}");

            // 2. Повернення нічним запитом: архів року порожній (знімок теж), гарячі дані як до перенесення.
            requestId = await EnqueueAsync(target.ProjectId, ReArchiveYear, Offset);
            fromId = await LastStepIdAsync();
            var restore = Arrange(ReArchiveYear, [requestId.Value]);
            await restore.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
            Assert.Contains(("restored", "Succeeded"), await StepsAsync(fromId));
            Assert.Null(await StateAsync());
            Assert.Equal((int)ProjectStatus.Active, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {target.ProjectId}"));
            Assert.Equal((0, 0, 0m, 0, 0), await SnapshotCountsAsync(ReArchiveYear));
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM arc.CellValue WHERE PeriodKey = {Key(ReArchiveYear)}"));
            Assert.Equal(hot, await HotJsonAsync(ReArchiveYear));

            // 3. Проєкт знову заархівовано — наступна ніч переносить рік ще раз.
            await ExecuteAsync($"UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived}, ClosedAt = SYSUTCDATETIME() WHERE Id = {target.ProjectId};");
            fromId = await LastStepIdAsync();
            var again = Arrange(ReArchiveYear, []);
            await again.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Equal(
                [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("transferred", "Succeeded"), ("cleared", "Succeeded"), ("resultsRemoved", "Succeeded")],
                await StepsAsync(fromId));
            Assert.Null(await StateAsync());

            // Знімок знято заново (маркер від нового прогону), не задвоєно: рядки ті самі, що після першого перенесення.
            Assert.Equal(counts, await SnapshotCountsAsync(ReArchiveYear));
            Assert.Equal(snapshot, await SnapshotJsonAsync(ReArchiveYear));
            Assert.Equal(cells, await ArchivedCellsJsonAsync(ReArchiveYear));
            Assert.NotEqual(firstMarker, await ScalarAsync<long>($"SELECT ArchiveRunId FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {Key(ReArchiveYear)}"));
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {Key(ReArchiveYear)}"));

            // Інші роки архіву — побайтно ті самі, що до першого перенесення.
            ArchiveFingerprint.AssertUnchanged(
                before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None), exceptYear: ReArchiveYear);
        }
        finally
        {
            await CleanupAsync(requestId);
            await RestoreAsync(target.ProjectId, ReArchiveYear);
            await RestoreAsync(other.ProjectId, ReArchiveOtherYear);
        }
    }

    /// <summary>
    /// ✎ restore-tails: ніч лише з поверненням, задача не завершилась до 04:30 — «відкладено»: процедури немає, пауза знята,
    /// запит лишається <c>Pending</c> на наступну ніч, проєкт в архіві; листи тому, хто просив: «оголошено», тоді «відкладено» з
    /// переліком задач. Архів побайтно той самий.
    /// </summary>
    [Fact]
    public async Task Відкладене_повернення_лист_оголошення_і_відкладення_запит_лишається_в_черзі()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(DeferYear), Key(DeferYear));
        var doc = await ReadyProjectAsync(DeferYear, 78m);
        var requestId = await EnqueueAsync(doc.ProjectId, DeferYear, Offset);
        var jobId = $"RecalculationJob-{Guid.NewGuid():N}";
        const string code = "Ecr.Infrastructure.Jobs.RecalculationJob";
        await using (var db = sql.CreateContext())
        {
            db.JobProgresses.Add(new JobProgress(jobId, code, Now));
            await db.SaveChangesAsync();
        }

        try
        {
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            var fromId = await LastStepIdAsync();
            var run = Arrange(DeferYear, [requestId], transferEnabled: false, heartbeatJobId: jobId);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Empty(run.Executor.Calls);
            Assert.Null(await StateAsync());
            Assert.Equal(
                [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("deferred", ArchiveTransferJob.DeferredStatus), ("cleared", "Succeeded")],
                await StepsAsync(fromId));
            Assert.Equal(ArchiveRestoreStatus.Pending, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal((int)ProjectStatus.Archived, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {doc.ProjectId}"));
            Assert.Equal(
                [ArchiveTransferMail.RestoreAnnounced, ArchiveTransferMail.RestoreDeferred],
                run.RestoreMails.Select(m => m.Kind));
            Assert.All(run.RestoreMails, m => Assert.Equal((doc.ProjectId, 1), (m.ProjectId, m.RequestedBy)));
            Assert.Contains(code, run.RestoreMails[1].Args["reason"], StringComparison.Ordinal);
            Assert.Empty(run.Mails);
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.JobProgress WHERE JobId = N'{jobId}';");
            await CleanupAsync(requestId);
        }
    }

    /// <summary>
    /// ✎ restore-tails (П9, нічна перевірка): запит просив вікно «кінець 2069 + 10 днів», а рік повертається 10.01.2072 о 04:00 —
    /// зміщення продовжено мінімально (747 днів: останній день 17.01.2072), журнал із суфіксом і прапорцем, лист «повернуто,
    /// вікно продовжено».
    /// </summary>
    [Fact]
    public async Task Закоротке_вікно_запиту_продовжується_вночі_до_дня_повернення_плюс_7()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(ExtendYear), Key(ExtendYear));
        var target = await ReadyProjectAsync(ExtendYear, 69.5m);
        await PinYearAsync(target.ProjectId, ExtendYear);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {target.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Key(ExtendYear)}, @ToPeriodKey = {Key(ExtendYear)};");
        long? requestId = null;
        try
        {
            requestId = await EnqueueAsync(target.ProjectId, ExtendYear, 10);
            var run = Arrange(ExtendYear, [requestId.Value], transferEnabled: false);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            var restoredAt = Now + TimeSpan.FromMinutes(15);
            Assert.Equal((int)ProjectStatus.Active, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {target.ProjectId}"));
            var offset = await ScalarAsync<int>($"SELECT WindowOffsetDays FROM doc.Project WHERE Id = {target.ProjectId}");
            Assert.Equal(747, offset);
            var facts = new ProjectWindowFacts(new DateOnly(ExtendYear, 1, 1), new DateOnly(ExtendYear, 12, 31), null, "UTC");
            Assert.True(ProjectWindowResolver.Instance.Resolve(facts with { WindowOffsetDays = offset }, 45).EndsAtUtc >= restoredAt.AddDays(7));
            Assert.True(ProjectWindowResolver.Instance.Resolve(facts with { WindowOffsetDays = offset - 1 }, 45).EndsAtUtc < restoredAt.AddDays(7));
            Assert.Equal(
                "P8a test restore" + ProjectUnarchiving.ExtendedReasonSuffix("2072-01-17"),
                await ScalarAsync<string>(
                    $"SELECT TOP 1 ChangeReason FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {target.ProjectId} AND Operation = N'{ProjectUnarchiving.AuditOperation}' ORDER BY Id DESC"));
            Assert.Contains("\"requestedWindowOffsetDays\":10", await ScalarAsync<string>(
                $"SELECT TOP 1 NewJson FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {target.ProjectId} AND Operation = N'{ProjectUnarchiving.AuditOperation}' ORDER BY Id DESC"), StringComparison.Ordinal);
            Assert.Equal(ArchiveTransferMail.UnarchivedWindowExtended, Assert.Single(run.Mails).Kind);
            Assert.Equal(ArchiveRestoreStatus.Done, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
        }
        finally
        {
            await CleanupAsync(requestId);
            await RestoreAsync(target.ProjectId, ExtendYear);
        }
    }

    /// <summary>
    /// ✎ restore-tails: план із чергою повернень — готовий рік, на який чекає запит повернення, не кандидат і не «було б
    /// перенесено»: причина <see cref="ArchiveTransferBlocker.RestorePending"/>, у попередньому перегляді — окремим рядком.
    /// Без черги той самий рік — кандидат. Нічого не змінює.
    /// </summary>
    [Fact]
    public async Task План_із_чергою_повернень_рік_заблокований_у_перегляді_окремо()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(PreviewYear), Key(PreviewYear));
        var doc = await ReadyProjectAsync(PreviewYear, 67m);
        var requestId = await EnqueueAsync(doc.ProjectId, PreviewYear, Offset);
        try
        {
            await using var db = sql.CreateContext();
            var readiness = new ArchiveReadinessStore(db);
            var settings = Substitute.For<IProjectWindowStore>();
            var store = new OnlyYear(new ArchiveTransferStore(db), PreviewYear);

            var without = await new ArchiveTransferPlanning(store, readiness, readiness, settings).PlanAsync(Now, CancellationToken.None);
            Assert.Contains(without.WouldTransfer, y => y.Year == PreviewYear);

            var plan = await new ArchiveTransferPlanning(
                    store, readiness, readiness, settings, restores: new OnlyRequests(new ArchiveRestoreQueue(db), [requestId]))
                .PlanAsync(Now, CancellationToken.None);

            Assert.DoesNotContain(plan.WouldTransfer, y => y.Year == PreviewYear);
            Assert.DoesNotContain(plan.Candidates, y => y.Year == PreviewYear);
            var year = Assert.Single(plan.Years, y => y.Year == PreviewYear);
            Assert.Contains(year.Issues, i => i.Kind == ArchiveTransferBlocker.RestorePending && i.ProjectId == doc.ProjectId);
            var view = ArchiveTransferPreviewView.Of(plan);
            Assert.DoesNotContain(view.Years, y => y.Year == PreviewYear);
            var blocked = Assert.Single(view.Blocked, y => y.Year == PreviewYear);
            Assert.Equal(ArchiveTransferPreviewView.RestorePendingReasonKey, blocked.ReasonKey);
            Assert.Contains(blocked.Projects, p => p.ProjectId == doc.ProjectId);
            Assert.Equal(ArchiveRestoreStatus.Pending, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
        }
        finally
        {
            await CleanupAsync(requestId);
        }
    }

    /// <summary>
    /// fx-reopen-after-version-migration: a year returned from the archive partition. A template row that a migration added after
    /// the last calculation comes back with its times, so the return marks the month and queues it once; nothing when the last
    /// calculation is newer. The jobs belong to the transaction of the return (queue in the database).
    /// </summary>
    /// <param name="calculatedAfterMigration">The last calculation of the document is newer than the migration.</param>
    /// <remarks>Mutation proof (not committed): drop <c>MarkUnlockedAsync</c> in <c>CompleteRestoreAsync</c> - the first case is red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Returned_year_is_queued_when_it_was_migrated_after_its_last_calculation(bool calculatedAfterMigration)
    {
        var year = calculatedAfterMigration ? CalculatedYear : MigratedYear;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(year), Key(year));
        var doc = await ReadyProjectAsync(year, 1m);
        await PinYearAsync(doc.ProjectId, year);
        _ = await CalcSnapshotSeed.CreateAsync(sql, doc);
        const string Profile = """{"inputsScope":"doc"}""";
        const string Label = """{"en":"Added"}""";
        await ExecuteAsync($"""
            UPDATE calc.CalculationRun SET StartedAt = '{(calculatedAfterMigration ? "2026-04-01" : "2026-02-01")}', ModulesProfileJson = N'{Profile}'
             WHERE DocumentId = {doc.DocumentId} AND Status = N'Current';
            UPDATE doc.TableInstance SET CreatedAt = '2026-01-01', ModifiedAt = '2026-03-01' WHERE PeriodKey = {Key(year)} AND Id = {doc.TableInstanceId};
            INSERT cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind) VALUES ({doc.TableDefId}, N'ADDED', 9, N'{Label}', 1);
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            VALUES ({Key(year)}, NEXT VALUE FOR doc.TableRowSeq, {doc.TableInstanceId}, N'ADDED', SCOPE_IDENTITY(), 9, 0, 0, '2026-03-01');
            EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Key(year)}, @ToPeriodKey = {Key(year)};
            """);
        long? requestId = null;
        try
        {
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.TableRow WHERE PeriodKey = {Key(year)}"));
            Assert.Equal(1, await ScalarAsync<int>($"SELECT COUNT(*) FROM arc.TableRow WHERE PeriodKey = {Key(year)} AND RowKey = N'ADDED'"));
            requestId = await EnqueueAsync(doc.ProjectId, year, Project.MaxWindowOffsetDays);
            var queued = new List<string>();
            var run = Arrange(year, [requestId.Value], transferEnabled: false, queued: queued);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Equal((int)ProjectStatus.Active, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {doc.ProjectId}"));
            Assert.Equal(
                calculatedAfterMigration
                    ? []
                    : [ProjectMonthsRecalculationTarget.Of(Assert.Single(ProjectMonthsRecalculationRequest.Of(
                        doc.ProjectId, [new CalculationTarget(doc.DocumentId, doc.PeriodKey)])))],
                queued);
            Assert.Equal(calculatedAfterMigration ? 0 : 1, await ScalarAsync<int>($"""
                SELECT COUNT(*) FROM aud.RowChange
                 WHERE DocumentId = {doc.DocumentId} AND PeriodKey = {Key(year)} AND TableInstanceId = {doc.TableInstanceId}
                   AND TableRowId = 0 AND Action = 3 AND Origin = N'VersionMigration'
                """));
        }
        finally
        {
            await CleanupAsync(requestId);
            await RestoreAsync(doc.ProjectId, year);
        }
    }

    // ── Збирання ─────────────────────────────────────────────────────────────

    private static int Key(int year) => (year * 100) + 1;

    private Arranged Arrange(
        int year,
        IReadOnlyCollection<long> requestIds,
        Func<Func<int, int, int, CancellationToken, Task<ArchiveYearRun?>>, int, CancellationToken, Task<ArchiveYearRun?>>? behavior = null,
        int batchSize = 100_000,
        bool transferEnabled = true,
        Func<Task>? afterList = null,
        string? heartbeatJobId = null,
        List<string>? queued = null)
    {
        var clock = new TestClock(Now);
        var db = sql.CreateContext();
        var capabilities = Substitute.For<ISqlCapabilities>();
        capabilities.ArchiveBatchSize.Returns(batchSize);
        var settings = Substitute.For<IProjectWindowStore>();
        if (!transferEnabled)
        {
            settings.ReadSettingAsync(ProjectArchiveSettings.TransferEnabledKey, Arg.Any<CancellationToken>()).Returns("0");
        }

        var readiness = new ArchiveReadinessStore(db);
        var planning = new ArchiveTransferPlanning(new OnlyYear(new ArchiveTransferStore(db), year), readiness, readiness, settings);
        var window = Substitute.For<IMaintenanceWindow>();
        var mails = new List<Mail>();
        var notifier = Substitute.For<IArchiveTransferNotifier>();
        notifier.TransferAsync(Arg.Any<ArchiveTransferMail>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                mails.Add(new Mail(call.ArgAt<ArchiveTransferMail>(0), call.ArgAt<IReadOnlyList<int>>(1)));
                return Task.CompletedTask;
            });
        var restoreMails = new List<RestoreMail>();
        notifier.RestoreAsync(Arg.Any<ArchiveTransferMail>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                restoreMails.Add(new RestoreMail(
                    call.ArgAt<ArchiveTransferMail>(0), call.ArgAt<int>(1), call.ArgAt<int>(2),
                    new Dictionary<string, string>(call.ArgAt<IReadOnlyDictionary<string, string>>(3), StringComparer.Ordinal)));
                return Task.CompletedTask;
            });
        var queue = new OnlyRequests(new ArchiveRestoreQueue(db), requestIds, afterList);
        var unarchiving = new ProjectUnarchiving(
            new PeriodStore(db, clock), new ProjectWindowStore(db), queue, new UnitOfWork(db, clock), new AuditWriter(db), notifier,
            unlocked: queued is null ? null : Unlocked(db, clock, queued));
        var executor = new ProbeRestoreExecutor(db, capabilities, sql.ConnectionString, behavior);
        var timing = new ArchiveTransferTiming(
            TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(15), async (delay, _) =>
            {
                clock.Advance(delay);
                if (heartbeatJobId is not null)
                {
                    // ✎ restore-tails: задача жива — її процес підтверджує це, поки диригент чекає (відкладення).
                    await ExecuteAsync(string.Create(
                        CultureInfo.InvariantCulture,
                        $"UPDATE itg.JobProgress SET HeartbeatAt = '{clock.UtcNow:yyyy-MM-ddTHH:mm:ss}' WHERE JobId = N'{heartbeatJobId}';"));
                }
            });
        var job = new ArchiveTransferJob(
            db, capabilities, planning, window, notifier, clock, timing: timing,
            restores: queue, unarchiving: unarchiving, restoreExecutor: executor);
        return new Arranged(job, executor, window, mails, planning, restoreMails);
    }

    /// <summary>The real recalculation of opened months over a queue that takes part in the transaction and records the targets.</summary>
    private static UnlockedMonthRecalculation Unlocked(EcrDbContext db, TestClock clock, List<string> queued)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(true);
        jobs.EnqueueCoalescedDelayedAsync<IProjectMonthsRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(call =>
            {
                Assert.NotNull(db.Database.CurrentTransaction);
                queued.Add(call.ArgAt<string>(0));
                return Task.FromResult("job");
            });
        var trigger = new CalculationTrigger(
            jobs, new PeriodStore(db, clock), new WorkflowStore(db), new DocumentStore(db), new DocumentSheetCopyStore(db));
        return new UnlockedMonthRecalculation(db, trigger, jobs, Substitute.For<IRecalcOutbox>(), clock);
    }

    /// <summary>Заархівований річний проєкт з однією клітинкою й рядком; закриті періоди.</summary>
    private async Task<TestDocument> ReadyProjectAsync(int year, decimal value)
    {
        var period = Key(year);
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(periodKey: period, rowCount: 1, ct: CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId},
                    {value.ToString(CultureInfo.InvariantCulture)}, 0, 0);
            UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived}, PeriodKind = {(int)PeriodKind.Yearly}, ClosedAt = SYSUTCDATETIME() WHERE Id = {doc.ProjectId};
            UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {doc.ProjectId};
            """);
        return doc;
    }

    /// <summary>Гарячі рядки року (екземпляри, рядки, комірки) — упорядкований JSON для звірки «рядок у рядок».</summary>
    private Task<string> HotJsonAsync(int year)
        => ScalarAsync<string>($"""
            SELECT
              (SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId FROM doc.TableInstance
                WHERE PeriodKey = {Key(year)} ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) AS i,
              (SELECT PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt FROM doc.TableRow
                WHERE PeriodKey = {Key(year)} ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) AS r,
              (SELECT PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate, ValueBool,
                      ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty FROM doc.CellValue
                WHERE PeriodKey = {Key(year)} ORDER BY TableRowId, ColumnDefId FOR JSON PATH, INCLUDE_NULL_VALUES) AS c
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
            """);

    /// <summary>Рядки <c>arc.CellValue</c> року — упорядкований JSON для звірки «рядок у рядок».</summary>
    private Task<string> ArchivedCellsJsonAsync(int year)
        => ScalarAsync<string>($"""
            SELECT * FROM arc.CellValue WHERE PeriodKey = {Key(year)}
             ORDER BY TableRowId, ColumnDefId FOR JSON PATH, INCLUDE_NULL_VALUES
            """);

    /// <summary>Знімок обчислених значень року (прогони, результати, прив'язки) — упорядкований JSON.</summary>
    private Task<string> SnapshotJsonAsync(int year)
        => ScalarAsync<string>($"""
            SELECT
              (SELECT * FROM arc.CalcSnapshotRun WHERE PeriodKey = {Key(year)} ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) AS r,
              (SELECT * FROM arc.CalculationResult WHERE PeriodKey = {Key(year)} ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) AS c,
              (SELECT * FROM arc.CalcSnapshotBinding WHERE PeriodKey = {Key(year)} ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) AS b
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
            """);

    /// <summary>Прогони, результати (кількість і сума), прив'язки й маркери знімка року.</summary>
    private async Task<(int Runs, int Results, decimal Sum, int Bindings, int Markers)> SnapshotCountsAsync(int year)
        => (await ScalarAsync<int>($"SELECT COUNT(*) FROM arc.CalcSnapshotRun WHERE PeriodKey = {Key(year)}"),
            await ScalarAsync<int>($"SELECT COUNT(*) FROM arc.CalculationResult WHERE PeriodKey = {Key(year)}"),
            await ScalarAsync<decimal>($"SELECT ISNULL(SUM(Value), 0) FROM arc.CalculationResult WHERE PeriodKey = {Key(year)}"),
            await ScalarAsync<int>($"SELECT COUNT(*) FROM arc.CalcSnapshotBinding WHERE PeriodKey = {Key(year)}"),
            await ScalarAsync<int>($"SELECT COUNT(*) FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {Key(year)}"));

    private async Task<long> EnqueueAsync(int projectId, int year, int offset)
    {
        await using var db = sql.CreateContext();
        return await new ArchiveRestoreQueue(db).EnqueueAsync(
            new ArchiveRestoreRequest(0, year, projectId, 1, "P8a test restore", offset, Now.AddDays(-1)), CancellationToken.None);
    }

    /// <summary>✎ restore-tails: рік проєкту — рік тесту (будівник ставить 2026), пояс UTC: вікно рахується від кінця цього року.</summary>
    private Task PinYearAsync(int projectId, int year)
        => ExecuteAsync($"UPDATE doc.Project SET PeriodStart = '{year}-01-01', PeriodEnd = '{year}-12-31', TimeZoneId = N'UTC' WHERE Id = {projectId};");

    private Task CleanupAsync(long? requestId)
        => requestId is null ? Task.CompletedTask : ExecuteAsync($"DELETE FROM itg.ArchiveTransferRequest WHERE Id = {requestId};");

    private Task RestoreAsync(int projectId, int year)
        => ExecuteAsync($"""
            IF EXISTS (SELECT 1 FROM arc.CellValue WHERE PeriodKey = {Key(year)})
                EXEC arc.usp_RestoreYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {Key(year)}, @ToPeriodKey = {Key(year)};
            """);

    private async Task<MaintenanceWindowStatus?> StateAsync()
        => MaintenanceWindowSettings.Parse(await ScalarAsync<string?>(
            $"SELECT Value FROM sys_ecr.SystemSetting WHERE [Key] = N'{MaintenanceWindowSettings.Key}'"));

    private Task<long> LastStepIdAsync() => ScalarAsync<long>("SELECT ISNULL(MAX(Id), 0) FROM itg.MaintenanceRun");

    private async Task<List<(string Step, string Status)>> StepsAsync(long fromId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT JSON_VALUE(DetailsJson, '$.step'), Status FROM itg.MaintenanceRun
             WHERE Id > {fromId} AND JobCode = N'{ArchiveTransferJob.Code}' ORDER BY Id;
            """;
        var steps = new List<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            steps.Add((reader.GetString(0), reader.GetString(1)));
        }

        return steps;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
    }

    private sealed record Mail(ArchiveTransferMail Kind, IReadOnlyList<int> Projects);

    private sealed record RestoreMail(ArchiveTransferMail Kind, int ProjectId, int RequestedBy, IReadOnlyDictionary<string, string> Args);

    private sealed record Arranged(
        ArchiveTransferJob Job, ProbeRestoreExecutor Executor, IMaintenanceWindow Window, List<Mail> Mails, ArchiveTransferPlanning Planning,
        List<RestoreMail> RestoreMails);

    /// <summary>Справжнє сховище, але бачить лише проєкти свого року.</summary>
    private sealed class OnlyYear(IArchiveTransferStore inner, int year) : IArchiveTransferStore
    {
        public async Task<IReadOnlyList<Project>> ListProjectsWithPeriodsAsync(CancellationToken ct)
            => [.. (await inner.ListProjectsWithPeriodsAsync(ct)).Where(p => p.Periods.All(x => x.PeriodKeyValue / 100 == year))];

        public Task<IReadOnlyList<int>> PartitionBoundsAsync(int fromKey, int toKey, CancellationToken ct)
            => inner.PartitionBoundsAsync(fromKey, toKey, ct);
    }

    /// <summary>Справжня черга, але диригент бачить лише свої запити (спільна тестова база).</summary>
    private sealed class OnlyRequests(IArchiveRestoreQueue inner, IReadOnlyCollection<long> ids, Func<Task>? afterList = null)
        : IArchiveRestoreQueue
    {
        public Task<ArchiveRestoreRequest?> FindPendingAsync(int projectId, CancellationToken ct) => inner.FindPendingAsync(projectId, ct);

        /// <summary>Справжнє читання черги; <c>afterList</c> — подія «людина скасувала одразу після читання».</summary>
        public async Task<IReadOnlyList<ArchiveRestoreRequest>> ListPendingAsync(CancellationToken ct)
        {
            IReadOnlyList<ArchiveRestoreRequest> list = [.. (await inner.ListPendingAsync(ct)).Where(r => ids.Contains(r.Id))];
            if (afterList is not null)
            {
                await afterList();
            }

            return list;
        }

        public Task<long> EnqueueAsync(ArchiveRestoreRequest request, CancellationToken ct) => inner.EnqueueAsync(request, ct);

        public Task<bool> CompleteAsync(long id, string status, DateTime at, string? errorCode, CancellationToken ct)
            => inner.CompleteAsync(id, status, at, errorCode, ct);

        public Task<bool> RetryAsync(long id, string errorCode, CancellationToken ct) => inner.RetryAsync(id, errorCode, ct);

        public Task<bool> IsReturnUnfinishedAsync(int year, CancellationToken ct) => inner.IsReturnUnfinishedAsync(year, ct);
    }

    /// <summary>Справжній виконавець повернення; запам'ятовує стан вікна на момент виклику й дає підмінити поведінку.</summary>
    private sealed class ProbeRestoreExecutor(
        EcrDbContext db,
        ISqlCapabilities capabilities,
        string connectionString,
        Func<Func<int, int, int, CancellationToken, Task<ArchiveYearRun?>>, int, CancellationToken, Task<ArchiveYearRun?>>? behavior)
        : ArchiveRestoreExecutor(db, capabilities)
    {
        public List<(MaintenanceWindowState State, int Year)> SeenStates { get; } = [];

        /// <summary>Виклики процедури (проєкт).</summary>
        public List<int> Calls { get; } = [];

        public override async Task<ArchiveYearRun?> ExecuteAsync(int projectId, int fromPeriodKey, int toPeriodKey, CancellationToken ct)
        {
            Calls.Add(projectId);
            await using (var connection = new SqlConnection(connectionString))
            {
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT Value FROM sys_ecr.SystemSetting WHERE [Key] = N'{MaintenanceWindowSettings.Key}'";
                if (MaintenanceWindowSettings.Parse(await command.ExecuteScalarAsync(ct) as string) is { } state)
                {
                    SeenStates.Add((state.State, state.Year));
                }
            }

            return behavior is null
                ? await base.ExecuteAsync(projectId, fromPeriodKey, toPeriodKey, ct)
                : await behavior(base.ExecuteAsync, projectId, ct);
        }
    }
}
