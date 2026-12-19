// tests/Ecr.Infrastructure.Tests/Jobs/CellBindingScalePerfTests.cs
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ D-603 (вимога людини 18.12: «максимально продуктивне на тисячі документів»): синк прив'язок комірок до PI на
/// 500 / 2 000 / 5 000 документах одного проєкту — 60 прив'язок (5 рядків × M1..M12), два теги, щогодинні точки
/// 400 діб. Три прогони на кожне N: перший (усе нове), повтор без змін, зміна ОДНІЄЇ точки.
/// </summary>
/// <remarks>
/// <para>
/// Справжні SQL, контейнер як у проді (справжній <c>IntegrationCellPatcher</c>, журнал покриття, тригер перерахунку з
/// підробленою чергою), лічильник УСІХ команд SqlClient (<see cref="SqlClientCommandCounter"/>, разом із сирими
/// командами сховища комірок) лише в потоці заміру. Власна база (<c>_d603perf</c>): 450 000 комірок і журнал перетнули б
/// стелю файлів спільної бази колекції; база видаляється наприкінці.
/// </para>
/// <para>
/// ⛔ Що доводить: (1) синк без записів (повтор) — СТАЛИЙ набір звернень на будь-якому N (значення PI в усі екземпляри й
/// відбір комірок до запису — одна команда <c>MaterializeCollectedDataJob.SyncCellsSql</c>); (2) повтор не кличе патчер і не переписує жодного рядка значень PI; (3) зміна однієї точки
/// переписує лише зачеплені комірки (3 прив'язки × N) і кличе патчер лише для них; (4) ціна запису на документ стала —
/// звернення ростуть лінійно з кількістю записаних документів, не надлінійно. Час — у вивід (без порогів: спільна машина).
/// </para>
/// <para>
/// Опційний: без <c>ECR_PERF_D603=1</c> тест нічого не робить (у CI не їде; малий храповик «звернення не залежать від
/// кількості документів» — <see cref="MaterializeCellBindingTests"/>). Свої розміри — <c>ECR_PERF_D603=100,300</c>.
/// Числа — <c>docs/build/perf/D603-cell-binding-perf.md</c>.
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Decision", "D-603")]
[Trait("Perf", "D603-Sync")]
public sealed class CellBindingScalePerfTests(ITestOutputHelper output)
{
    private const int Rows = 5;
    private const int RowsOnTagA = 3;
    private const int Months = 12;
    private const int Bindings = Rows * Months;
    private const int PointHours = 24 * 400;

    private static readonly DateTime AfterAll = new(2027, 3, 15, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Місцева північ 1 січня 2026 (Asia/Atyrau, +05:00) в UTC.</summary>
    private static readonly DateTime Local2026 = new(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc);

    /// <summary>Перша точка: 26.11.2025 місцевого — з запасом під зсунуте вікно M1 (26.12–26.01).</summary>
    private static readonly DateTime FirstPoint = new(2025, 11, 30, 19, 0, 0, DateTimeKind.Utc);

    /// <summary>Змінена точка: 10 березня 2026 — лише M3 тега A (Sum, календарний місяць) рядків 1..3.</summary>
    private static readonly DateTime ChangedPoint = new(2026, 3, 10, 5, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Sentinel = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Fact]
    public async Task Синк_прив_язок_на_тисячах_документів_сталі_звернення_і_запис_лише_змін()
    {
        if (Sizes() is not { } sizes)
        {
            return;
        }

        var database = SqlServerFixture.WithOwnDatabase("_d603perf");
        await database.InitializeAsync();
        try
        {
            var results = new List<ScaleResult>();
            foreach (var documents in sizes)
            {
                results.Add(await MeasureAsync(database, documents));
            }

            output.WriteLine("N | run | ms | SQL commands | MERGE CellSourceValue | CSV rows written | patcher calls | cells written");
            foreach (var r in results)
            {
                foreach (var run in new[] { r.First, r.Repeat, r.OnePoint })
                {
                    output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{r.Documents} | {run.Name} | {run.Ms} | {run.Seen.Total} | {run.Seen["MERGE ext.CellSourceValue"]} | "
                        + $"{run.SourceRowsWritten} | {run.PatcherCalls} | {run.CellsWritten}"));
                }

                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{r.Documents}: seed {r.SeedMs} ms; first run breakdown:\n{r.First.Seen.Format()}"));
            }

            foreach (var r in results)
            {
                var n = r.Documents;

                // Перший прогін: кожна комірка кожного документа, значення PI — пачками.
                Assert.Equal(n, r.First.PatcherCalls);
                Assert.Equal(Bindings * n, r.First.CellsWritten);
                Assert.Equal(Bindings * n, r.First.SourceRowsWritten);
                Assert.Equal(1, r.First.Seen["MERGE ext.CellSourceValue"]);

                // Повтор без нових точок: нічого не пише.
                Assert.Equal(0, r.Repeat.PatcherCalls);
                Assert.Equal(0, r.Repeat.SourceRowsWritten);
                Assert.Equal(1, r.Repeat.Seen["MERGE ext.CellSourceValue"]);

                // Одна точка: лише M3 рядків тега A (Sum) — у кожному документі.
                Assert.Equal(n, r.OnePoint.PatcherCalls);
                Assert.Equal(RowsOnTagA * n, r.OnePoint.CellsWritten);
                Assert.Equal(RowsOnTagA * n, r.OnePoint.SourceRowsWritten);
            }

            // ⛔ Сталість: повтор без записів — те саме число звернень на будь-якому N.
            var fixedCost = results.Select(r => r.Repeat.Seen.Total).Distinct().ToList();
            Assert.True(fixedCost.Count == 1, $"Повтор без змін: {string.Join(", ", fixedCost)} на N = {string.Join(", ", sizes)}");

            // ⛔ Лінійність запису: звернень на записаний документ — сталe (±1 на округлення) на будь-якому N.
            var perDocument = results
                .Select(r => (r.First.Seen.Total - r.Repeat.Seen.Total) / (double)r.Documents)
                .ToList();
            Assert.True(perDocument.Max() - perDocument.Min() <= 1.0, $"Звернень на документ: {string.Join(", ", perDocument)}");
        }
        finally
        {
            await database.DisposeAsync();
            await DropAsync(database);
        }
    }

    /// <summary>Власна база — геть (фікстура власні бази не видаляє; ~1 ГБ після 5 000 документів).</summary>
    private static async Task DropAsync(SqlServerFixture database)
    {
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(database.ConnectionString) { InitialCatalog = "master", Pooling = false };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"IF DB_ID(N'{database.DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{database.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database.DatabaseName}]; END";
        await command.ExecuteNonQueryAsync();
    }

    private static int[]? Sizes()
    {
        var value = Environment.GetEnvironmentVariable("ECR_PERF_D603");
        if (string.IsNullOrWhiteSpace(value) || value == "0")
        {
            return null;
        }

        return value == "1"
            ? [500, 2000, 5000]
            : [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => int.Parse(v.Trim(), CultureInfo.InvariantCulture))];
    }

    private static async Task<ScaleResult> MeasureAsync(SqlServerFixture database, int documents)
    {
        var seedClock = Stopwatch.StartNew();
        var stand = await ArrangeAsync(database.ConnectionString, documents);
        seedClock.Stop();

        var patcherCalls = new PatcherTally();
        await using var provider = BuildProvider(database.ConnectionString, patcherCalls);
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });

        // Розігрів моделі EF і пулу з'єднань — на іншій таблиці (нічого не прив'язано: гілка виходить одразу).
        await RunAsync(provider, stand, cellBindings: false);

        var first = await RunMeasuredAsync("first", provider, stand, counter, patcherCalls);
        await stand.ResetFoldedAtAsync();
        var repeat = await RunMeasuredAsync("repeat", provider, stand, counter, patcherCalls);
        await stand.ResetFoldedAtAsync();
        await stand.PointsAsync(stand.FieldA, ChangedPoint, 1, 5m);
        var onePoint = await RunMeasuredAsync("one point", provider, stand, counter, patcherCalls);

        return new ScaleResult(documents, seedClock.ElapsedMilliseconds, first, repeat, onePoint);
    }

    private static async Task<RunResult> RunMeasuredAsync(
        string name, ServiceProvider provider, Stand stand, SqlClientCommandCounter counter, PatcherTally patcher)
    {
        patcher.Reset();
        counter.Tally.Reset();
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        var clock = Stopwatch.StartNew();
        try
        {
            await RunAsync(provider, stand, cellBindings: true);
        }
        finally
        {
            clock.Stop();
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        var seen = counter.Tally.Snapshot();
        return new RunResult(name, clock.ElapsedMilliseconds, seen, await stand.SourceRowsWrittenAsync(), patcher.Calls, patcher.Applied);
    }

    private static async Task RunAsync(ServiceProvider provider, Stand stand, bool cellBindings)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, stand.ProjectId, stand.DocumentId, stand.TableInstanceId,
                stand.PeriodKey, Local2026, Local2026.AddYears(1), cellBindings),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }

    /// <summary>Контейнер як у проді (див. <c>MaterializeCellBindingTests.BuildProvider</c>) + лічильник викликів патчера.</summary>
    private static ServiceProvider BuildProvider(string connectionString, PatcherTally tally)
    {
        var configuration = Substitute.For<IConfiguration>();
        configuration[Arg.Any<string>()].Returns((string?)null);
        var connectionStrings = Substitute.For<IConfigurationSection>();
        connectionStrings["Ecr"].Returns(connectionString);
        configuration.GetSection("ConnectionStrings").Returns(connectionStrings);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrApplication();
        services.AddEcrInfrastructure(configuration);
        services.AddScoped<JobActorScope>();
        services.AddScoped<ICurrentUser>(sp => new JobAwareCurrentUser(new NoHttpRequestUser(), sp.GetRequiredService<JobActorScope>()));
        // ✎ integ-calc-trigger-batch: ECR_PERF_D603_QUEUE=Database — постановка перерахунку в справжню чергу в БД (рядки й SQL
        // постановки входять у замір); без змінної — підробка, як доти.
        if (string.Equals(Environment.GetEnvironmentVariable("ECR_PERF_D603_QUEUE"), "Database", StringComparison.OrdinalIgnoreCase))
        {
            services.AddScoped<IBackgroundJobScheduler>(sp =>
            {
                var db = sp.GetRequiredService<EcrDbContext>();
                return new DbBackgroundJobScheduler(
                    new DbJobQueue(db, new SystemClock()),
                    new QuartzJobScheduler(null, new JobProgressStore(db), new SystemClock()),
                    new JobQueueSignal());
            });
        }
        else
        {
            services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        }
        services.AddScoped<IntegrationCellPatcher>();
        services.AddScoped<ICellPatcher>(sp => new CountingPatcher(sp.GetRequiredService<IntegrationCellPatcher>(), tally));
        return services.BuildServiceProvider();
    }

    // ---------------------------------------------------------------- стенд

    /// <summary>
    /// Річний проєкт 2026: таблиця з 5 рядками й M1..M12, 60 прив'язок (рядки 1..3 — тег A, Sum, календарний місяць;
    /// рядки 4..5 — тег B, TimeWeightedAvg, вікно 26-те–25-те), <paramref name="documents"/> документів (решта — одним
    /// <c>INSERT … SELECT</c>), щогодинні точки обох тегів за 400 діб.
    /// </summary>
    private static async Task<Stand> ArrangeAsync(string connectionString, int documents)
    {
        var builder = new TestDocumentBuilder(connectionString);
        var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: Rows, monthColumns: Months);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Period SET PeriodEnd = {new DateOnly(2026, 12, 31)} WHERE ProjectId = {chain.ProjectId} AND PeriodKey = {chain.PeriodKey.Value}");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET PeriodKind = {(byte)PeriodKind.Yearly} WHERE Id = {chain.ProjectId}");
        var period = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == chain.PeriodKey.Value);
        period.TransitionTo(PeriodState.Open, AfterAll);
        await db.SaveChangesAsync();

        // Два теги ОДНІЄЇ сутності: «сирий» мапінг A (з джерелом і сутністю) і поруч мапінг B.
        var mapAId = await CellSourceBindingTestKit.RawFieldMapAsync(db, chain.MonthColumnDefIds[0]);
        var anchor = await db.EntityFieldMaps.AsNoTracking().SingleAsync(m => m.Id == mapAId);
        var fieldB = $"FlareB_{Guid.NewGuid():N}"[..20];
        var mapB = EntityFieldMap.ToColumn(anchor.SourceEntityId, fieldB, chain.MonthColumnDefIds[0]);
        db.EntityFieldMaps.Add(mapB);
        await db.SaveChangesAsync();

        var author = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var rowKeys = new List<string>();
        for (var r = 0; r < Rows; r++)
        {
            rowKeys.Add(await CellSourceBindingTestKit.RowKeyAsync(db, chain, r));
        }

        var shifted = CellWindowSpec.Custom(-1, 26, 0, 0, 26, 0);
        for (var r = 0; r < Rows; r++)
        {
            var onA = r < RowsOnTagA;
            for (var m = 1; m <= Months; m++)
            {
                db.CellSourceBindings.Add(CellSourceBinding.Create(
                    onA ? mapAId : mapB.Id, chain.TableDefId, chain.MonthColumnDefIds[m - 1], rowKeys[r],
                    onA ? AggregationKind.Sum : AggregationKind.TimeWeightedAvg, isStep: false,
                    onA ? CellWindowSpec.CalendarMonth : shifted, allowManualOverride: true, author, AfterAll));
            }
        }

        await db.SaveChangesAsync();

        var stand = new Stand(
            connectionString, anchor.SourceEntityId, chain.ProjectId, chain.DocumentId, chain.TableInstanceId,
            chain.PeriodKey.Value, anchor.SourceField, fieldB);

        await stand.CloneDocumentsAsync(db, chain, documents - 1, Rows);
        await stand.PointsAsync(stand.FieldA, FirstPoint, PointHours, 1m);
        await stand.PointsAsync(stand.FieldB, FirstPoint, PointHours, 2m);
        return stand;
    }

    private sealed record RunResult(
        string Name, long Ms, CommandTallySnapshot Seen, int SourceRowsWritten, int PatcherCalls, int CellsWritten);

    private sealed record ScaleResult(int Documents, long SeedMs, RunResult First, RunResult Repeat, RunResult OnePoint);

    private sealed class Stand(
        string connectionString, int entityId, int projectId, long documentId, long tableInstanceId, int periodKey,
        string fieldA, string fieldB)
    {
        public int EntityId => entityId;

        public int ProjectId => projectId;

        public long DocumentId => documentId;

        public long TableInstanceId => tableInstanceId;

        public int PeriodKey => periodKey;

        public string FieldA => fieldA;

        public string FieldB => fieldB;

        /// <summary>
        /// Ще <paramref name="count"/> документів проєкту — кожен з екземпляром тієї самої таблиці й тими самими рядками
        /// — трьома <c>INSERT … SELECT</c> (Id екземплярів і рядків — діапазоном послідовностей, як <c>BulkCellLoader</c>).
        /// </summary>
        public async Task CloneDocumentsAsync(EcrDbContext db, TestDocument chain, int count, int rows)
        {
            if (count <= 0)
            {
                return;
            }

            var loader = new BulkCellLoader(connectionString, 1000);
            var firstInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", count, CancellationToken.None);
            var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", count * rows, CancellationToken.None);
            var prefix = $"P{Guid.NewGuid():N}"[..9];

            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                SELECT d.ProjectId, CONCAT(@prefix, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
                  FROM doc.Document AS d
                 CROSS JOIN (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                               FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
                 WHERE d.Id = @doc;

                WITH docs AS (
                    SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) - 1 AS k
                      FROM doc.Document
                     WHERE ProjectId = @project AND BusinessKey LIKE @prefix + N'[_]%')
                INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                SELECT @pk, @firstInstance + k, Id, @tableDef, SYSUTCDATETIME(), SYSUTCDATETIME() FROM docs;

                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
                SELECT @pk, @firstRow + ((t.Id - @firstInstance) * @rows) + r.Ordinal - 1, t.Id, r.RowKey, r.RowDefId, r.Ordinal, SYSUTCDATETIME()
                  FROM doc.TableInstance AS t
                 CROSS JOIN doc.TableRow AS r
                 WHERE t.PeriodKey = @pk AND t.Id BETWEEN @firstInstance AND @firstInstance + @count - 1
                   AND r.PeriodKey = @pk AND r.TableInstanceId = @chainInstance;
                """,
                new SqlParameter("@prefix", prefix),
                new SqlParameter("@count", count),
                new SqlParameter("@doc", chain.DocumentId),
                new SqlParameter("@project", chain.ProjectId),
                new SqlParameter("@pk", chain.PeriodKey.Value),
                new SqlParameter("@firstInstance", firstInstance),
                new SqlParameter("@firstRow", firstRow),
                new SqlParameter("@rows", rows),
                new SqlParameter("@tableDef", chain.TableDefId),
                new SqlParameter("@chainInstance", chain.TableInstanceId));
        }

        /// <summary>Щогодинні точки тега тим самим шляхом, що й збір (<c>CollectionStore.UpsertRawPointsAsync</c>).</summary>
        public async Task PointsAsync(string field, DateTime firstUtc, int hours, decimal value)
        {
            await using var db = Context();
            var points = Enumerable.Range(0, hours)
                .Select(h => new SourceDataPoint(field, firstUtc.AddHours(h), value, null, null, "Good"))
                .ToList();
            var store = new CollectionStore(db, new TestClock(AfterAll));
            var run = await store.StartRunAsync(entityId, firstUtc, firstUtc.AddHours(hours), false, null, CancellationToken.None);
            await store.UpsertRawPointsAsync(run, entityId, points, CancellationToken.None);
        }

        /// <summary>Мітка «не писано» на всі значення PI проєкту: після прогону <c>FoldedAt ≠ мітка</c> — переписаний рядок.</summary>
        public async Task ResetFoldedAtAsync()
        {
            await using var db = Context();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE v SET FoldedAt = {Sentinel}
                  FROM ext.CellSourceValue AS v
                  JOIN doc.TableInstance AS t ON t.Id = v.TableInstanceId AND t.PeriodKey = v.PeriodKey
                  JOIN doc.Document AS d ON d.Id = t.DocumentId
                 WHERE d.ProjectId = {projectId}
                """);
        }

        /// <summary>Рядки значень PI проєкту, які прогін вставив або переписав.</summary>
        public async Task<int> SourceRowsWrittenAsync()
        {
            await using var db = Context();
            return await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS Value
                  FROM ext.CellSourceValue AS v
                  JOIN doc.TableInstance AS t ON t.Id = v.TableInstanceId AND t.PeriodKey = v.PeriodKey
                  JOIN doc.Document AS d ON d.Id = t.DocumentId
                 WHERE d.ProjectId = {projectId} AND v.FoldedAt <> {Sentinel}
                """).SingleAsync();
        }

        private EcrDbContext Context()
        {
            var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).Options);
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
            return db;
        }
    }

    /// <summary>Скільки разів синк покликав патчер і скільки комірок той записав.</summary>
    private sealed class PatcherTally
    {
        private int _calls;
        private int _applied;

        public int Calls => Volatile.Read(ref _calls);

        public int Applied => Volatile.Read(ref _applied);

        public void Add(int applied)
        {
            Interlocked.Increment(ref _calls);
            Interlocked.Add(ref _applied, applied);
        }

        public void Reset()
        {
            Interlocked.Exchange(ref _calls, 0);
            Interlocked.Exchange(ref _applied, 0);
        }
    }

    private sealed class CountingPatcher(ICellPatcher inner, PatcherTally tally) : ICellPatcher
    {
        public async Task<IntegrationWriteResult> ApplyIntegrationAsync(
            long documentId, long tableInstanceId, PeriodKey periodKey, IReadOnlyList<IntegrationCellValue> cells, CancellationToken ct)
        {
            var result = await inner.ApplyIntegrationAsync(documentId, tableInstanceId, periodKey, cells, ct);
            tally.Add(result.Applied);
            return result;
        }

        public Task<IntegrationWriteResult> ApplyIntegrationRowsAsync(
            long documentId, long tableInstanceId, PeriodKey periodKey, IReadOnlyList<IntegrationRowUpsert> rows, CancellationToken ct)
            => inner.ApplyIntegrationRowsAsync(documentId, tableInstanceId, periodKey, rows, ct);

        // ✎ D-603: пакетний режим — до справжнього пакета (інакше тіло за замовчуванням писало б поштучно); лічильник — на екземпляр.
        public async Task<IReadOnlyList<IntegrationBatchOutcome>> ApplyIntegrationBatchAsync(
            IReadOnlyList<IntegrationInstanceWrite> writes, CancellationToken ct)
        {
            var outcomes = await inner.ApplyIntegrationBatchAsync(writes, ct);
            foreach (var outcome in outcomes)
            {
                tally.Add(outcome.Written?.Applied ?? 0);
            }

            return outcomes;
        }
    }

    /// <summary><c>Ecr.Api.Auth.CurrentUser</c> поза HTTP-запитом.</summary>
    private sealed class NoHttpRequestUser : ICurrentUser
    {
        public int? UserId => null;

        public string? UserName => null;

        public string CorrelationId => throw new InvalidOperationException("ICurrentUser поза запитом.");

        public string Language => "en";

        public IReadOnlyList<string> GroupSids => [];
    }
}
