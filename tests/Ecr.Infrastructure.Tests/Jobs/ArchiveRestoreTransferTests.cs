using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Entities.Documents;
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
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "project-window")]
public sealed class ArchiveRestoreTransferTests(SqlServerFixture sql)
{
    private const int RestoreYear = 2070;
    private const int OtherYear = 2071;
    private const int FailYear = 2072;
    private const int RefuseYear = 2073;
    private const int CancelledYear = 2074;
    private const int CancelRaceYear = 2075;
    private const int ReArchiveYear = 2076;
    private const int ReArchiveOtherYear = 2077;
    private const int Offset = 900; // кінець 2070 + 900 днів — далеко за «сьогодні» тестів.

    private static readonly DateTime Now = new(2072, 1, 10, 3, 45, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Повернення_під_паузою_дані_як_до_перенесення_проєкт_у_роботі_інші_роки_побайтно_ті_самі()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(OtherYear), Key(OtherYear));
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(RestoreYear), Key(RestoreYear));
        var other = await ReadyProjectAsync(OtherYear, 71.5m);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {other.ProjectId}, @FromPeriodKey = {Key(OtherYear)}, @ToPeriodKey = {Key(OtherYear)};");
        var target = await ReadyProjectAsync(RestoreYear, 70.25m);
        var hot = await HotJsonAsync(RestoreYear);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {target.ProjectId}, @FromPeriodKey = {Key(RestoreYear)}, @ToPeriodKey = {Key(RestoreYear)};");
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

    [Fact]
    public async Task Збій_повернення_пауза_знята_запит_Failed_проєкт_в_архіві_архів_не_змінено()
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
            Assert.Equal(ArchiveRestoreStatus.Failed, await ScalarAsync<string>($"SELECT Status FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal(nameof(InvalidOperationException), await ScalarAsync<string>($"SELECT Error FROM itg.ArchiveTransferRequest WHERE Id = {requestId}"));
            Assert.Equal((int)ProjectStatus.Archived, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {doc.ProjectId}"));
            Assert.Equal(ArchiveTransferMail.RestoreFailed, Assert.Single(run.Mails).Kind);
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
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {other.ProjectId}, @FromPeriodKey = {Key(ReArchiveOtherYear)}, @ToPeriodKey = {Key(ReArchiveOtherYear)};");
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
                [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("transferred", "Succeeded"), ("cleared", "Succeeded")],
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

    // ── Збирання ─────────────────────────────────────────────────────────────

    private static int Key(int year) => (year * 100) + 1;

    private Arranged Arrange(
        int year,
        IReadOnlyCollection<long> requestIds,
        Func<Func<int, int, int, CancellationToken, Task<ArchiveYearRun?>>, int, CancellationToken, Task<ArchiveYearRun?>>? behavior = null,
        int batchSize = 100_000,
        bool transferEnabled = true,
        Func<Task>? afterList = null)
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
        var queue = new OnlyRequests(new ArchiveRestoreQueue(db), requestIds, afterList);
        var unarchiving = new ProjectUnarchiving(
            new PeriodStore(db, clock), new ProjectWindowStore(db), queue, new UnitOfWork(db, clock), new AuditWriter(db), notifier);
        var executor = new ProbeRestoreExecutor(db, capabilities, sql.ConnectionString, behavior);
        var timing = new ArchiveTransferTiming(
            TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(15), (delay, _) =>
            {
                clock.Advance(delay);
                return Task.CompletedTask;
            });
        var job = new ArchiveTransferJob(
            db, capabilities, planning, window, notifier, clock, timing: timing,
            restores: queue, unarchiving: unarchiving, restoreExecutor: executor);
        return new Arranged(job, executor, window, mails, planning);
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

    private Task CleanupAsync(long? requestId)
        => requestId is null ? Task.CompletedTask : ExecuteAsync($"DELETE FROM itg.ArchiveTransferRequest WHERE Id = {requestId};");

    private Task RestoreAsync(int projectId, int year)
        => ExecuteAsync($"""
            IF EXISTS (SELECT 1 FROM arc.CellValue WHERE PeriodKey = {Key(year)})
                EXEC arc.usp_RestoreYear @ProjectId = {projectId}, @FromPeriodKey = {Key(year)}, @ToPeriodKey = {Key(year)};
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

    private sealed record Arranged(
        ArchiveTransferJob Job, ProbeRestoreExecutor Executor, IMaintenanceWindow Window, List<Mail> Mails, ArchiveTransferPlanning Planning);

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
