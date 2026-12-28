using System.Globalization;
using Ecr.Application.Ports;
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
/// ✎ project-window (етап 7, порція 2, P7a): нічний диригент перенесення на справжній базі — справжні планувальник,
/// сховища, <c>arc.usp_ArchiveYear</c> і журнал; кожен сценарій знімає відбиток архіву (<see cref="ArchiveFingerprint"/>):
/// змінюється лише перенесений рік, у решті сценаріїв — нічого.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Власні далекі роки (не зайняті іншими тестами): <see cref="TargetYear"/> — перенесення; <see cref="OtherYear"/> — чужий рік
/// із даними архіву на час перенесення; <see cref="IdleYear"/> — кандидат для сценаріїв без змін даних (відкладення, збій,
/// відмова, вимкнений перемикач); <see cref="BlockedYear"/> — рік із неготовим сусідом; <see cref="NoBoundsYear"/> — без меж
/// партицій (запобіжник 50017). Межі — лише для річних проєктів (дві межі на рік, SPLIT порожніх партицій). Планувальник
/// бачить лише свій рік (<see cref="OnlyYears"/>): чужі проєкти бази не чіпаються. Перенесене повертається в <c>finally</c>.
/// </para>
/// <para>
/// Мутації (локально, 15.12): <c>ClearStateAsync</c> не в <c>finally</c> — червоні «Збій…» і «Відкладення…»; відмова
/// запобіжника не перехоплюється — червоний «Відмова_50017…»; очікування задач завжди «порожньо» — червоний «Відкладення…»;
/// планувальник без перевірки <c>Status != Archived</c> — червоний «Неготовий_сусід…» (процедура відмовила б 50012 уже під
/// паузою).
/// </para>
/// </remarks>
// Its failed runs of the archive stay in the journal, where the digests of other tests find them: a database of its own.
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "project-window")]
public sealed class ArchiveTransferJobTests(SqlServerFixture sql) : IClassFixture<SqlServerFixture>
{
    private const int TargetYear = 2060;
    private const int IdleYear = 2061;
    private const int OtherYear = 2063;
    private const int BlockedYear = 2064;
    private const int NoBoundsYear = 2065;

    private static readonly DateTime Now = new(2066, 1, 10, 3, 45, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Готовий_рік_переноситься_під_паузою_інші_роки_побайтно_ті_самі()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(OtherYear), Key(OtherYear));
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(TargetYear), Key(TargetYear));
        var other = await ReadyProjectAsync(OtherYear, 41.5m);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {other.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Key(OtherYear)}, @ToPeriodKey = {Key(OtherYear)};");
        var target = await ReadyProjectAsync(TargetYear, 42.25m);
        try
        {
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            Assert.Contains(before.Buckets, b => b.Table == "arc.CellValue" && b.PeriodKey == Key(OtherYear) && b.Count > 0);
            var fromId = await LastStepIdAsync();
            var run = Arrange(TargetYear);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            var after = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            ArchiveFingerprint.AssertUnchanged(before, after, exceptYear: TargetYear);
            var diff = ArchiveFingerprint.Diff(before, after);
            Assert.Contains(diff, d => d.Table == "arc.CellValue" && d.PeriodKey == Key(TargetYear) && d.Measure == "COUNT_BIG");
            Assert.All(diff, d => Assert.Equal((int?)TargetYear, d.PeriodKey / 100));
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {Key(TargetYear)}"));

            // Процедура йшла під паузою свого року; після — стану немає.
            Assert.Equal((MaintenanceWindowState.Paused, TargetYear), Assert.Single(run.Executor.SeenStates));
            Assert.Null(await StateAsync());
            run.Window.Received().Invalidate();
            // Кеш маркерів знімка (P6) скинуто після перенесення року — зріз API одразу бачить рік архівним.
            run.Snapshots.Received().InvalidatePeriodMarkers();

            Assert.Equal(
                [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("transferred", "Succeeded"), ("cleared", "Succeeded")],
                await StepsAsync(fromId));
            Assert.Equal([ArchiveTransferMail.Announced, ArchiveTransferMail.Done], run.Mails.Select(m => m.Kind));
            Assert.Contains(target.ProjectId, run.Mails[1].Projects);
        }
        finally
        {
            await RestoreAsync(target.ProjectId, TargetYear);
            await RestoreAsync(other.ProjectId, OtherYear);
        }
    }

    [Fact]
    public async Task Збій_процедури_пауза_знята_крок_Failed_архів_не_змінено_задача_не_падає()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(IdleYear), Key(IdleYear));
        _ = await ReadyProjectAsync(IdleYear, 1m);
        var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
        var fromId = await LastStepIdAsync();
        var run = Arrange(IdleYear, behavior: (_, _, _) => throw new InvalidOperationException("boom"));

        await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

        Assert.Equal((MaintenanceWindowState.Paused, IdleYear), Assert.Single(run.Executor.SeenStates));
        Assert.Null(await StateAsync());
        Assert.Equal(
            [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("failed", "Failed"), ("cleared", "Succeeded")],
            await StepsAsync(fromId));
        Assert.Equal(ArchiveTransferMail.Failed, run.Mails[^1].Kind);
        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
    }

    [Fact]
    public async Task Відмова_50017_меж_партицій_це_рядок_Refused_а_не_аварія()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(IdleYear), Key(IdleYear));
        _ = await ReadyProjectAsync(IdleYear, 2m);
        var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
        var fromId = await LastStepIdAsync();

        // Справжня процедура на діапазоні без меж (рік, якого планувальник не пропустив би): запобіжник 50017.
        var run = Arrange(IdleYear, behavior: (inner, anchor, ct) => inner(anchor, Key(NoBoundsYear), Key(NoBoundsYear), ct));

        await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

        Assert.Null(await StateAsync());
        var steps = await StepsAsync(fromId);
        Assert.Contains(("refused", ArchiveTransferJob.RefusedStatus), steps);
        Assert.Equal(("cleared", "Succeeded"), steps[^1]);
        Assert.Contains("\"errorNumber\":50017", await ScalarAsync<string>(
            $"SELECT TOP 1 DetailsJson FROM itg.MaintenanceRun WHERE Id > {fromId} AND Status = N'Refused' ORDER BY Id"), StringComparison.Ordinal);
        Assert.Equal(ArchiveTransferMail.Failed, run.Mails[^1].Kind);
        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
    }

    [Fact]
    public async Task Відкладення_коли_задача_не_завершилась_до_04_30_пауза_знята_нічого_не_змінено()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(IdleYear), Key(IdleYear));
        _ = await ReadyProjectAsync(IdleYear, 3m);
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
            var run = Arrange(IdleYear, heartbeatJobId: jobId);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Empty(run.Executor.SeenStates);
            Assert.Null(await StateAsync());
            Assert.Equal(
                [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("deferred", ArchiveTransferJob.DeferredStatus), ("cleared", "Succeeded")],
                await StepsAsync(fromId));
            Assert.Equal(Now + TimeSpan.FromMinutes(45), run.Clock.UtcNow);
            Assert.Equal(ArchiveTransferMail.Deferred, run.Mails[^1].Kind);
            Assert.Contains(code, run.Mails[^1].Args["reason"], StringComparison.Ordinal);
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.JobProgress WHERE JobId = N'{jobId}';");
        }
    }

    [Fact]
    public async Task Неготовий_сусід_і_вимкнений_перемикач_лише_рядок_плану_без_паузи()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(IdleYear), Key(IdleYear));
        _ = await ReadyProjectAsync(IdleYear, 4m);
        _ = await ReadyProjectAsync(BlockedYear, 5m);
        var active = await ReadyProjectAsync(BlockedYear, 6m);
        await ExecuteAsync($"UPDATE doc.Project SET Status = {(int)ProjectStatus.Active} WHERE Id = {active.ProjectId};");
        var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);

        var fromId = await LastStepIdAsync();
        var blocked = Arrange(BlockedYear);
        await blocked.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        Assert.Equal([("plan", "Succeeded")], await StepsAsync(fromId));
        var details = await ScalarAsync<string>($"SELECT TOP 1 DetailsJson FROM itg.MaintenanceRun WHERE Id > {fromId} ORDER BY Id");
        Assert.Contains("\"kind\":\"NotArchived\"", details, StringComparison.Ordinal);
        Assert.Contains("window closed", details, StringComparison.Ordinal);

        fromId = await LastStepIdAsync();
        var disabled = Arrange(IdleYear, transferSetting: "0");
        await disabled.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        Assert.Equal([("plan", "Succeeded")], await StepsAsync(fromId));
        Assert.Contains("\"enabled\":false", await ScalarAsync<string>(
            $"SELECT TOP 1 DetailsJson FROM itg.MaintenanceRun WHERE Id > {fromId} ORDER BY Id"), StringComparison.Ordinal);

        foreach (var run in new[] { blocked, disabled })
        {
            Assert.Empty(run.Executor.SeenStates);
            Assert.Empty(run.Mails);
            run.Window.DidNotReceive().Invalidate();
        }

        Assert.Null(await StateAsync());
        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
    }

    /// <summary>
    /// ✎ integ-archive-test-trigger: ручний запуск (лише тестові стенди) — той самий шлях зі стиснутим розкладом: оголошення →
    /// пауза через 30 с, очікування задач 2 хв (а не 15 і 30 хв), кожен крок журналу з <c>manual: true</c>, пауза знята.
    /// Сам диригент, поставлений маркером (<see cref="IArchiveTransferJob"/>), себе не чекає.
    /// Мутації (локально, 16.12): маркер не в білому списку очікування — червоний цей тест; кроки без <c>manual</c> — червоні
    /// обидва «Ручний_запуск_…»; обробник без перевірки вікна обслуговування — червоні 409 в <c>ArchiveTransferManualRunTests</c>.
    /// </summary>
    [Fact]
    public async Task Ручний_запуск_стиснутий_розклад_кроки_manual_сам_себе_не_чекає_пауза_знята()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(IdleYear), Key(IdleYear));
        _ = await ReadyProjectAsync(IdleYear, 7m);
        var busyId = $"RecalculationJob-{Guid.NewGuid():N}";
        const string busyCode = "Ecr.Infrastructure.Jobs.RecalculationJob";
        var selfId = $"IArchiveTransferJob-{Guid.NewGuid():N}";
        var selfCode = typeof(IArchiveTransferJob).FullName!;
        await using (var db = sql.CreateContext())
        {
            db.JobProgresses.Add(new JobProgress(busyId, busyCode, Now));
            db.JobProgresses.Add(new JobProgress(selfId, selfCode, Now));
            await db.SaveChangesAsync();
        }

        try
        {
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            var fromId = await LastStepIdAsync();
            var run = Arrange(IdleYear, heartbeatJobIds: [busyId, selfId], manual: Manual);

            await run.Job.ExecuteAsync(
                new ArchiveTransferRunRequest(Manual: true, RequestedBy: 7), Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Null(await StateAsync());
            Assert.Equal(
                [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("deferred", ArchiveTransferJob.DeferredStatus), ("cleared", "Succeeded")],
                await StepsAsync(fromId));

            // Стиснуто: 30 с до паузи + 2 хв очікування (нічний — 15 + 30 хв).
            Assert.Equal(Now + TimeSpan.FromSeconds(30) + TimeSpan.FromMinutes(2), run.Clock.UtcNow);
            foreach (var details in await DetailsAsync(fromId))
            {
                Assert.Contains("\"manual\":true", details, StringComparison.Ordinal);
                Assert.Contains("\"requestedBy\":7", details, StringComparison.Ordinal);
            }

            // Чекав лише чужу задачу; власний маркер у переліку «не завершились» — ні.
            var reason = run.Mails[^1].Args["reason"];
            Assert.Equal(ArchiveTransferMail.Deferred, run.Mails[^1].Kind);
            Assert.Contains(busyCode, reason, StringComparison.Ordinal);
            Assert.DoesNotContain(selfCode, reason, StringComparison.Ordinal);
            Assert.Equal(ArchiveTransferMail.Announced, run.Mails[0].Kind);
            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.JobProgress WHERE JobId IN (N'{busyId}', N'{selfId}');");
        }
    }

    [Fact]
    public async Task Ручний_запуск_далі_переносить_і_знімає_паузу_у_finally()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(IdleYear), Key(IdleYear));
        _ = await ReadyProjectAsync(IdleYear, 8m);
        var fromId = await LastStepIdAsync();
        var run = Arrange(IdleYear, behavior: (_, _, _) => throw new InvalidOperationException("boom"), manual: Manual);

        await run.Job.ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { manual = true, requestedBy = 7 }), Substitute.For<IJobProgress>(), CancellationToken.None);

        Assert.Equal((MaintenanceWindowState.Paused, IdleYear), Assert.Single(run.Executor.SeenStates));
        Assert.Null(await StateAsync());
        Assert.Equal(
            [("plan", "Succeeded"), ("announced", "Succeeded"), ("paused", "Succeeded"), ("failed", "Failed"), ("cleared", "Succeeded")],
            await StepsAsync(fromId));
        Assert.All(await DetailsAsync(fromId), d => Assert.Contains("\"manual\":true", d, StringComparison.Ordinal));
        Assert.Equal(Now + TimeSpan.FromSeconds(30), run.Clock.UtcNow);
    }

    [Fact]
    public async Task Ручний_запуск_коли_вимкнено_нічого_не_робить()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(IdleYear), Key(IdleYear));
        _ = await ReadyProjectAsync(IdleYear, 9m);
        var fromId = await LastStepIdAsync();
        var run = Arrange(IdleYear, manual: ArchiveTransferManualRunOptions.Disabled);

        await run.Job.ExecuteAsync(
            new ArchiveTransferRunRequest(Manual: true, RequestedBy: 7), Substitute.For<IJobProgress>(), CancellationToken.None);

        Assert.Empty(await StepsAsync(fromId));
        Assert.Empty(run.Mails);
        Assert.Empty(run.Executor.SeenStates);
        Assert.Null(await StateAsync());
        Assert.Equal(Now, run.Clock.UtcNow);
    }

    /// <summary>H04: a stop left live results of an archived month; a night with nothing to transfer removes them, the next one finds none.</summary>
    [Fact]
    [Trait("Finding", "H04")]
    public async Task A_night_without_a_transfer_goes_on_with_the_removal_that_was_stopped()
    {
        const int leftYear = 2040;
        const int emptyYear = 2059;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Key(leftYear), Key(leftYear));
        var doc = await ReadyProjectAsync(leftYear, 3m);
        var seed = await CalcSnapshotSeed.CreateAsync(sql, doc);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear {doc.ProjectId}, {Key(leftYear)}, {Key(leftYear)}, @RemoveResults = 0, @PartOfYear = 1;");
        try
        {
            var live = $"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {seed.CurrentRunId}";
            Assert.Equal(2, await ScalarAsync<int>(live));
            var fromId = await LastStepIdAsync();
            var run = Arrange(emptyYear);

            await run.Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

            Assert.Equal(0, await ScalarAsync<int>(live));
            Assert.Equal([("resultsRemoved", "Succeeded")], await StepsAsync(fromId));
            // Not before the other processes know that the month is the archive's.
            Assert.InRange(run.Clock.UtcNow - Now, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(61));
            Assert.Empty(run.Mails);

            await Arrange(emptyYear).Job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
            Assert.Single(await StepsAsync(fromId));
        }
        finally
        {
            await RestoreAsync(doc.ProjectId, leftYear);
        }
    }

    // ── Збирання ─────────────────────────────────────────────────────────────

    private static readonly ArchiveTransferManualRunOptions Manual = ArchiveTransferManualRunOptions.Disabled with { Enabled = true };

    private static int Key(int year) => (year * 100) + 1;

    private Arranged Arrange(
        int year,
        Func<Func<int, int, int, CancellationToken, Task<ArchiveYearRun?>>, int, CancellationToken, Task<ArchiveYearRun?>>? behavior = null,
        string? transferSetting = null,
        string? heartbeatJobId = null,
        string[]? heartbeatJobIds = null,
        ArchiveTransferManualRunOptions? manual = null)
    {
        var beating = heartbeatJobIds ?? (heartbeatJobId is null ? [] : [heartbeatJobId]);
        var clock = new TestClock(Now);
        var db = sql.CreateContext();
        var capabilities = Substitute.For<ISqlCapabilities>();
        capabilities.ArchiveBatchSize.Returns(100_000);
        var settings = Substitute.For<IProjectWindowStore>();
        settings.ReadSettingAsync(ProjectArchiveSettings.TransferEnabledKey, Arg.Any<CancellationToken>()).Returns(transferSetting);
        var readiness = new ArchiveReadinessStore(db);
        var planning = new ArchiveTransferPlanning(new OnlyYears(new ArchiveTransferStore(db), year), readiness, readiness, settings);
        var window = Substitute.For<IMaintenanceWindow>();
        var mails = new List<Mail>();
        var notifier = Substitute.For<IArchiveTransferNotifier>();
        notifier.TransferAsync(Arg.Any<ArchiveTransferMail>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                mails.Add(new Mail(call.ArgAt<ArchiveTransferMail>(0), call.ArgAt<IReadOnlyList<int>>(1), call.ArgAt<IReadOnlyDictionary<string, string>>(2)));
                return Task.CompletedTask;
            });
        var executor = new ProbeExecutor(db, capabilities, sql.ConnectionString, behavior);
        var timing = new ArchiveTransferTiming(
            TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(15),
            async (delay, _) =>
            {
                clock.Advance(delay);
                foreach (var id in beating)
                {
                    // Задача жива: її процес підтверджує це, поки диригент чекає.
                    await ExecuteAsync(string.Create(
                        CultureInfo.InvariantCulture,
                        $"UPDATE itg.JobProgress SET HeartbeatAt = '{clock.UtcNow:yyyy-MM-ddTHH:mm:ss}' WHERE JobId = N'{id}';"));
                }
            });
        var snapshots = Substitute.For<IArchivedCalculationSnapshot>();
        var job = new ArchiveTransferJob(
            db, capabilities, planning, window, notifier, clock, timing: timing, executor: executor, snapshots: snapshots, manualRun: manual);
        return new Arranged(job, executor, window, mails, clock, snapshots);
    }

    /// <summary>Заархівований річний проєкт з однією клітинкою, закриті періоди.</summary>
    private async Task<TestDocument> ReadyProjectAsync(int year, decimal value)
    {
        var period = Key(year);
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(periodKey: period, rowCount: 1, ct: CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId},
                    {value.ToString(CultureInfo.InvariantCulture)}, 0, 0);
            UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived}, PeriodKind = {(int)PeriodKind.Yearly} WHERE Id = {doc.ProjectId};
            UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {doc.ProjectId};
            """);
        return doc;
    }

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

    private async Task<List<string>> DetailsAsync(long fromId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT DetailsJson FROM itg.MaintenanceRun WHERE Id > {fromId} AND JobCode = N'{ArchiveTransferJob.Code}' ORDER BY Id;";
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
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

    private sealed record Mail(ArchiveTransferMail Kind, IReadOnlyList<int> Projects, IReadOnlyDictionary<string, string> Args);

    private sealed record Arranged(
        ArchiveTransferJob Job, ProbeExecutor Executor, IMaintenanceWindow Window, List<Mail> Mails, TestClock Clock,
        IArchivedCalculationSnapshot Snapshots);

    /// <summary>Справжнє сховище, але бачить лише проєкти свого року.</summary>
    private sealed class OnlyYears(IArchiveTransferStore inner, int year) : IArchiveTransferStore
    {
        public async Task<IReadOnlyList<Project>> ListProjectsWithPeriodsAsync(CancellationToken ct)
            => [.. (await inner.ListProjectsWithPeriodsAsync(ct)).Where(p => p.Periods.All(x => x.PeriodKeyValue / 100 == year))];

        public Task<IReadOnlyList<int>> PartitionBoundsAsync(int fromKey, int toKey, CancellationToken ct)
            => inner.PartitionBoundsAsync(fromKey, toKey, ct);
    }

    /// <summary>Справжній виконавець; запам'ятовує стан вікна на момент виклику й дає підмінити поведінку.</summary>
    private sealed class ProbeExecutor(
        EcrDbContext db,
        ISqlCapabilities capabilities,
        string connectionString,
        Func<Func<int, int, int, CancellationToken, Task<ArchiveYearRun?>>, int, CancellationToken, Task<ArchiveYearRun?>>? behavior)
        : ArchiveYearExecutor(db, capabilities)
    {
        public List<(MaintenanceWindowState State, int Year)> SeenStates { get; } = [];

        public override async Task<ArchiveYearRun?> ExecuteAsync(int projectId, int fromPeriodKey, int toPeriodKey, CancellationToken ct)
        {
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
