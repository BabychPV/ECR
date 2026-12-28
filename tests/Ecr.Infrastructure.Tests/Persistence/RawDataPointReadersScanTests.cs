// tests/Ecr.Infrastructure.Tests/Persistence/RawDataPointReadersScanTests.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using NSubstitute;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Units;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// R2a: читачі <c>ext.RawDataPoint</c> не сканують таблицю — кількість логічних читань не росте
/// з кількістю ЧУЖИХ рядків.
/// </summary>
/// <remarks>
/// ⛔ Доказ — замір на реальній базі, а не читання коду: на порожній таблиці скан і seek однакові, тому кожен тест спершу міряє
/// читання, потім додає 40 000 чужих рядків і міряє знову. The search of the uses of a unit is judged by the rows its actual plans read, the filter
/// of closed periods by the pages of its session. Мутаційний доказ: повернути в <c>UnitStore</c> <c>RawDataPoints.AnyAsync(UnitId ==)</c>
/// або прибрати з EXISTS у <c>KeepClosedWithRawPointsAsync</c> зв'язок із <c>ext.EntityFieldMap</c> —
/// читання ростуть, обидва тести червоні.
/// </remarks>
[Collection("SqlServer")]
public sealed class RawDataPointReadersScanTests(SqlServerFixture sql, ITestOutputHelper output) : IAsyncLifetime
{
    /// <summary>Сутності тесту: їхні 40 тис. чужих точок прибираються в <see cref="DisposeAsync"/> (піку файла спільної бази не лишаємо).</summary>
    private readonly List<int> _sourceEntityIds = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => SharedDataCleanup.DeleteRawPointsAndCoverageAsync(sql.ConnectionString, _sourceEntityIds);

    private const int ForeignRows = 40_000;

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "R2a")]
    public async Task Використання_одиниці_сирими_точками_не_читає_чужих_рядків()
    {
        var (entityId, runId, used, unused) = await ArrangeUnitsAsync();
        _sourceEntityIds.Add(entityId);

        // Точка в одиниці `used` по змапленому шляху; мапінг називає `used` джерелом.
        Assert.True(await UsesRawAsync(used));
        Assert.False(await UsesRawAsync(unused));

        var usedBefore = await StepsAsync(used);
        var unusedBefore = await StepsAsync(unused);

        await InsertForeignRowsAsync(entityId, runId, "Foreign_" + _tag);

        var usedAfter = await StepsAsync(used);
        var unusedAfter = await StepsAsync(unused);

        // Rows, not pages, and not "as many as before": a table of a few rows is scanned in two pages, a large one is sought by the path and the row
        // looked up by its key, seven pages for the same point. Beside the foreign rows no step may read more than the one point of the unit.
        var report = $"The used unit, before\n{Text(usedBefore)}\nand after {ForeignRows} foreign rows\n{Text(usedAfter)}\n"
            + $"The unused one, before\n{Text(unusedBefore)}\nand after\n{Text(unusedAfter)}";
        output.WriteLine(report);

        // ⛔ Невикористана одиниця — саме той випадок, де AnyAsync(UnitId) читав ВСЮ таблицю.
        Assert.True(unusedAfter.Sum(s => s.Rows) == 0, "The unused unit reads foreign rows.\n" + report);
        Assert.True(usedAfter.Sum(s => s.Rows) > 0 && usedAfter.TrueForAll(s => s.Rows <= 1), "The used unit reads foreign rows.\n" + report);
        Assert.True(await UsesRawAsync(used));
        Assert.False(await UsesRawAsync(unused));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "R2a")]
    public async Task Фільтр_закритих_періодів_читає_лише_змаплені_шляхи_сутності()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);

        int entityId;
        long runId;
        var field = $"Mapped_{_tag}";
        var at = new DateTime(chain.PeriodKey.Year, chain.PeriodKey.Sequence, 15, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = builder.CreateContext())
        {
            var dataSource = new DataSource(
                EcrCode.Create($"Src{_tag}"), Name("scan"), ExternalTransport.PiWebApi, "https://example.test", "secret");
            db.DataSources.Add(dataSource);
            await db.SaveChangesAsync(CancellationToken.None);

            var entity = new SourceEntity(dataSource.Id, $"Ent{_tag}", RegistrySourceKind.External);
            entity.Deactivate();
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync(CancellationToken.None);
            entityId = entity.Id;
            _sourceEntityIds.Add(entityId);

            var rowKey = await db.TableRows
                .Where(r => r.PeriodKeyValue == chain.PeriodKey.Value && r.Id == chain.RowIds[0])
                .Select(r => r.RowKey)
                .SingleAsync();
            var map = EntityFieldMap.ToColumn(entityId, field, chain.ColumnDefIds[1]);
            map.SetMaterialization(rowKey.Value, AggregationKind.Sum);
            db.EntityFieldMaps.Add(map);
            await db.SaveChangesAsync(CancellationToken.None);

            var store = new CollectionStore(db, new TestClock(at));
            runId = await store.StartRunAsync(entityId, at, at.AddDays(1), false, null, CancellationToken.None);

            // Точка НЕзмапленого шляху в періоді: матеріалізувати нею нічого.
            await store.UpsertRawPointsAsync(
                runId, entityId, [new SourceDataPoint($"Unmapped_{_tag}", at, 1m, null, null, "Good")], CancellationToken.None);
        }

        await using (var db = builder.CreateContext())
        {
            var period = await db.Periods.SingleAsync(
                p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == chain.PeriodKey.Value);
            period.AdvanceTo(PeriodState.Grace, at);
            period.TransitionTo(PeriodState.Closed, at);
            await db.SaveChangesAsync(CancellationToken.None);
        }

        // Фільтр закритих періодів — через публічний планувальник (тип цілей internal):
        // «залишився» = задача поставлена для сутності.
        async Task<(int Kept, long Reads)> RunAsync()
        {
            var jobs = Substitute.For<IBackgroundJobScheduler>();
            var reads = await ReadsAsync(db => new MaterializationScheduler(db, jobs)
                .EnqueueAfterTransitionAsync(chain.ProjectId, [chain.PeriodKey.Value], CancellationToken.None));
            var kept = jobs.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
                .Select(c => (MaterializeTask)c.GetArguments()[1]!)
                .Count(t => t.SourceEntityId == entityId);
            return (kept, reads);
        }

        // Лише точка незмапленого шляху — закритий період задачі не отримує.
        // The old EXISTS without the path is red here already: it found this point.
        Assert.Equal(0, (await RunAsync()).Kept);

        await using (var db = builder.CreateContext())
        {
            await new CollectionStore(db, new TestClock(at)).UpsertRawPointsAsync(
                runId, entityId, [new SourceDataPoint(field, at, 1m, null, null, "Good")], CancellationToken.None);
        }

        var before = await RunAsync();
        Assert.Equal(1, before.Kept);
        await ReadsAsync(OldFormAsync); // The first call also pays for its plan.
        var oldFormBefore = await ReadsAsync(OldFormAsync);

        // Чужі рядки ТІЄЇ Ж сутності: старий EXISTS без шляху читав їх усі.
        await InsertForeignRowsAsync(entityId, runId, "Foreign_" + _tag);

        await RunAsync(); // розігрів: оновлення статистики після масової вставки
        await ReadsAsync(OldFormAsync);
        var since = await ServerTimeAsync();
        var after = await RunAsync();
        Assert.Equal(1, after.Kept);

        // A read of the foreign rows comes back in every run. What the server does once and bills to whoever comes by (new statistics, a new
        // plan) does not: the smaller of two runs is what the filter costs.
        var again = await RunAsync();
        Assert.Equal(1, again.Kept);
        var statements = await StatementsSinceAsync(since);
        var afterReads = Math.Min(after.Reads, again.Reads);

        // What reading the foreign rows costs is measured here, on the same rows: hundreds of pages. The limit is a tenth of it. The session
        // also counts the other questions of the scheduler, over tables all classes share, and an index that has grown a level: a few
        // pages more are no read of the foreign rows.
        var foreignPages = await ReadsAsync(OldFormAsync) - oldFormBefore;
        output.WriteLine($"Filter: {before.Reads} -> {after.Reads}, {again.Reads} pages; the old form without the path: {foreignPages} pages more.");
        Assert.True(foreignPages >= 100, $"The old form reads only {foreignPages} pages more after {ForeignRows} foreign rows: the check proves nothing.");
        Assert.True(
            afterReads - before.Reads <= foreignPages / 10,
            $"Filter: {before.Reads} -> {after.Reads}, {again.Reads} pages after {ForeignRows} rows of a foreign path; reading these rows costs "
            + $"{foreignPages}. The statements that read most in their last run (what is missing went into plans and statistics):\n{statements}");

        // The filter as it was before R2a: the entity and the time without the path, for a time without points. With a point it may stop at the
        // first one, wherever that stands; to say "none" it has to read every row of the entity. The hint names the only index that knows it.
        Task OldFormAsync(EcrDbContext db)
            => db.Database.SqlQuery<int>(
                $"""
                 SELECT CASE WHEN EXISTS (SELECT 1
                                            FROM ext.RawDataPoint AS r WITH (INDEX (UQ_RawDataPoint), FORCESEEK)
                                           WHERE r.SourceEntityId = {entityId} AND r.[Timestamp] >= {at.AddDays(2)} AND r.[Timestamp] < {at.AddDays(3)})
                             THEN 1 ELSE 0 END AS Value
                 """).ToListAsync();
    }

    private async Task<(int EntityId, long RunId, int Used, int Unused)> ArrangeUnitsAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();

        var dataSource = new DataSource(
            EcrCode.Create($"Src{_tag}"), Name("scan"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync(CancellationToken.None);

        var entity = new SourceEntity(dataSource.Id, $"Ent{_tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);

        var dimension = await db.Dimensions.OrderBy(d => d.Id).FirstAsync();
        var used = new Unit(EcrCode.Create($"UU{_tag}"), Name("uu"), Name("used"), dimension.Id, false, 1m, 0m);
        var unused = new Unit(EcrCode.Create($"UN{_tag}"), Name("un"), Name("unused"), dimension.Id, false, 1m, 0m);
        db.Units.AddRange(used, unused);
        await db.SaveChangesAsync(CancellationToken.None);

        var field = $"Mapped_{_tag}";
        var map = EntityFieldMap.ToColumn(entity.Id, field, chain.ColumnDefIds[1]);
        map.SetUnits(used.Id, null);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync(CancellationToken.None);

        var at = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        var store = new CollectionStore(db, new TestClock(at));
        var runId = await store.StartRunAsync(entity.Id, at, at.AddDays(1), false, null, CancellationToken.None);
        await store.UpsertRawPointsAsync(
            runId, entity.Id, [new SourceDataPoint(field, at, 1m, null, $"UU{_tag}", "Good")], CancellationToken.None);

        return (entity.Id, runId, used.Id, unused.Id);
    }

    /// <summary>What the search of the uses of a unit reads in <c>ext.RawDataPoint</c>, from its actual plans.</summary>
    private async Task<List<PlanStep>> StepsAsync(int unitId)
    {
        var recorder = new PlanRecorder { IsOn = true };
        await using var db = sql.CreateContext(recorder);
        _ = await new UnitStore(db).FindUnitUsageAsync(unitId, 10, CancellationToken.None);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        return [.. (await PlanStep.ReplayAsync(connection, null, recorder)).Where(s => s.Table == "RawDataPoint")];
    }

    private static string Text(List<PlanStep> steps) => steps.Count == 0 ? "  nothing" : string.Join('\n', steps);

    private async Task<bool> UsesRawAsync(int unitId)
    {
        await using var db = sql.CreateContext();
        var usage = await new UnitStore(db).FindUnitUsageAsync(unitId, 50, CancellationToken.None);
        return usage.Items.Any(i => i.Kind == UsageKinds.Data && i.Label == "ext.RawData");
    }

    /// <summary>Логічні читання сесії за дію (<c>sys.dm_exec_sessions.logical_reads</c>).</summary>
    /// <remarks>
    /// Міряється сесія, а не одна таблиця: решта читань у дії стала (довідники), а зростання
    /// дає лише скан <c>ext.RawDataPoint</c>. DMV, а не <c>STATISTICS IO</c>: повідомлення
    /// InfoMessage від EF-запитів на цьому з'єднанні не приходять.
    /// </remarks>
    private async Task<long> ReadsAsync(Func<EcrDbContext, Task> action)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();

        async Task<long> SessionReadsAsync()
        {
            await using var q = connection.CreateCommand();
            q.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
            return Convert.ToInt64(await q.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connection).Options);
        var before = await SessionReadsAsync();
        await action(db);
        return await SessionReadsAsync() - before;
    }

    private async Task<DateTime> ServerTimeAsync()
    {
        await using var db = sql.CreateContext();
        return await db.Database.SqlQuery<DateTime>($"SELECT CAST(SYSDATETIME() AS datetime2(3)) AS Value").SingleAsync();
    }

    /// <summary>Pages and text of the statements of this database that ran since then, those that read most first.</summary>
    /// <remarks>
    /// The plans of this database are picked first (<see cref="PlanCache"/> says why): the text of a foreign plan opens the foreign database.
    /// </remarks>
    private async Task<string> StatementsSinceAsync(DateTime since)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @own TABLE (plan_handle varbinary(64) PRIMARY KEY);
            INSERT @own
            SELECT cp.plan_handle
            FROM sys.dm_exec_cached_plans AS cp
            CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) AS a
            WHERE a.attribute = N'dbid' AND TRY_CONVERT(int, a.value) = DB_ID();

            DECLARE @stats TABLE (sql_handle varbinary(64), statement_start_offset int, last_logical_reads bigint);
            INSERT @stats
            SELECT qs.sql_handle, qs.statement_start_offset, qs.last_logical_reads
            FROM sys.dm_exec_query_stats AS qs
            JOIN @own AS o ON o.plan_handle = qs.plan_handle
            WHERE qs.last_execution_time >= @since;

            SELECT TOP (10) CONCAT(s.last_logical_reads, N' pages: ',
                   REPLACE(REPLACE(SUBSTRING(st.text, s.statement_start_offset / 2 + 1, 300), CHAR(13), N' '), CHAR(10), N' '))
            FROM @stats AS s
            CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS st
            WHERE st.text NOT LIKE N'%dm_exec_query_stats%'
            ORDER BY s.last_logical_reads DESC;
            """;
        command.Parameters.Add("@since", System.Data.SqlDbType.DateTime2).Value = since;

        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        return string.Join('\n', lines);
    }

    private async Task InsertForeignRowsAsync(int entityId, long runId, string path)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = """
            INSERT ext.RawDataPoint (SourceEntityId, SourcePath, [Timestamp], ValueNumeric, UnitId, Quality, RetrievedAt, CollectionRunId)
            SELECT TOP (@n) @e, @p, DATEADD(MINUTE, ROW_NUMBER() OVER (ORDER BY (SELECT 1)), '2020-01-01'),
                   1, NULL, N'Good', SYSUTCDATETIME(), @r
            FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
            """;
        command.Parameters.AddWithValue("@n", ForeignRows);
        command.Parameters.AddWithValue("@e", entityId);
        command.Parameters.AddWithValue("@p", path);
        command.Parameters.AddWithValue("@r", runId);
        await command.ExecuteNonQueryAsync();
    }

    private static LocalizedText Name(string value)
        => new(new Dictionary<string, string> { ["en"] = value });
}
