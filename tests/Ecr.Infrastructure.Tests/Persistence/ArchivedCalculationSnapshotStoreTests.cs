using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ project-window етап 7, §10.4 (P6): читання знімка обчислених значень заархівованого періоду
/// (<see cref="ArchivedCalculationSnapshotStore"/>) і архівний фолбек огляду року (<see cref="ICalculationYearReader"/>:
/// рядки, підписи, комірки формул з <c>arc.*</c>, числа й прогони — зі знімка) — після справжньої
/// <c>arc.usp_ArchiveYear</c>, до й після зміни прив'язки та перерахунку наживо.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Кожен тест бере СВІЙ далекий період (2045/2046 — не зайняті іншими тестами збірки) і повертає його в гарячу схему в
/// <c>finally</c> (<c>arc.usp_RestoreYear</c>): процедури працюють з партицією цілком. Читання не змінює <c>arc.*</c> —
/// доводить <see cref="ArchiveFingerprint"/> до й після всіх читань.
/// </para>
/// <para>
/// Мутації (локально): читати в сховищі живі <c>calc.*</c>/<c>cfg.*</c> замість знімка — червоний «сховище»; прибрати
/// архівну гілку підписів (або рядків/формул) огляду року — червоний «огляд_року»; читати числа огляду наживо для періоду
/// зі знімком — червоний «огляд_року» (999 замість 7.5).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class ArchivedCalculationSnapshotStoreTests(SqlServerFixture sql)
{
    private const int StorePeriod = 204501;
    private const int YearPeriod = 204601;
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.4 (P6)")]
    public async Task Сховище_віддає_прив_язки_й_числа_знімка_незалежно_від_живих_змін()
    {
        var s = await ArrangeAsync(StorePeriod);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        await using (var db = sql.CreateContext())
        {
            // До перенесення маркера немає — викликач читає наживо (і набір маркерів тепер у кеші).
            Assert.False(await new ArchivedCalculationSnapshotStore(db, cache).IsSnapshotPeriodAsync(StorePeriod, default));
        }

        await ArchiveAsync(s.Doc.ProjectId, StorePeriod);
        try
        {
            // ✎ P6b: кеш маркерів після перенесення застарілий, доки диригент його не скине.
            await using (var db = sql.CreateContext())
            {
                var cached = new ArchivedCalculationSnapshotStore(db, cache);
                Assert.False(await cached.IsSnapshotPeriodAsync(StorePeriod, default));
                cached.InvalidatePeriodMarkers();
                Assert.True(await cached.IsSnapshotPeriodAsync(StorePeriod, default));
            }

            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            await AssertSnapshotAsync(s);

            await DriftLiveAsync(s);
            await AssertSnapshotAsync(s);

            ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await RestoreAsync(s.Doc.ProjectId, StorePeriod);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.4 (P6)")]
    public async Task Огляд_року_заархівованого_періоду_той_самий_з_підписами_рядками_формулами_й_числами()
    {
        var s = await ArrangeAsync(YearPeriod);
        var live = await ReadYearAsync(s, aggregate: false);
        var liveSummary = await ReadYearAsync(s, aggregate: true);

        // Контроль: факти справді непорожні — інакше рівність «до/після» нічого не доводила б.
        Assert.Equal(2, live.Rows.Count);
        Assert.Equal("Pump A", Assert.Single(live.LabelCells).Text);
        Assert.Equal(4.25m, Assert.Single(live.FormulaCells).Value);
        Assert.Equal(7.5m, Assert.Single(live.Results).Value);
        Assert.Equal(s.CurrentRunId, Assert.Single(live.Runs).RunId);

        await ArchiveAsync(s.Doc.ProjectId, YearPeriod);
        try
        {
            var fingerprint = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);

            // Гаряча схема порожня — усе нижче приходить з arc.*.
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.TableRow WHERE PeriodKey = {YearPeriod}"));

            await DriftLiveAsync(s);

            var archived = await ReadYearAsync(s, aggregate: false);
            Assert.Equal(live.Rows.OrderBy(r => r.RowKey), archived.Rows.OrderBy(r => r.RowKey));
            Assert.Equal(live.LabelCells, archived.LabelCells);
            Assert.Equal(live.FormulaCells, archived.FormulaCells);
            Assert.Equal(live.Results, archived.Results);
            Assert.Equal(live.Runs, archived.Runs);
            Assert.Equal(live.ResultKeys, archived.ResultKeys);

            var summary = await ReadYearAsync(s, aggregate: true);
            Assert.Equal(liveSummary.FormulaCellMonths, summary.FormulaCellMonths);
            Assert.Equal(liveSummary.ResultMonths, summary.ResultMonths);
            Assert.NotEmpty(summary.ResultMonths);

            // Публічне читання рядків (господарі чисел до D-401) — теж з архіву.
            await using (var db = sql.CreateContext())
            {
                var rows = await new CalculationResultStore(db, new TestClock(Now))
                    .ReadRowsAsync([YearPeriod], [s.Doc.TableInstanceId], default);
                Assert.Equal(2, rows.Count);
            }

            ArchiveFingerprint.AssertUnchanged(fingerprint, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await RestoreAsync(s.Doc.ProjectId, YearPeriod);
        }
    }

    private async Task AssertSnapshotAsync(Scenario s)
    {
        await using var db = sql.CreateContext();
        var store = new ArchivedCalculationSnapshotStore(db);
        var period = s.Doc.PeriodKey.Value;

        Assert.True(await store.IsSnapshotPeriodAsync(period, default));
        Assert.False(await store.IsSnapshotPeriodAsync(period + 1, default));

        var binding = Assert.Single(await store.GetColumnResultBindingsAsync(period, [s.Doc.TableDefId], default));
        Assert.Equal(("OUT_A", s.Doc.ColumnDefIds[2], s.MethodologyId), (binding.OutputCode, binding.ColumnDefId, binding.MethodologyId));
        Assert.Equal([s.VersionId], binding.VersionIds);

        var all = await store.ReadCurrentAsync(s.Doc.DocumentId, period, filter: null, default);
        Assert.Equal(
            [new CalculationResultRow(s.VersionId, s.RowKey, "OUT_A", 7.5m, s.UnitId, null, s.Doc.TableInstanceId)],
            all);

        var narrowed = await store.ReadCurrentAsync(
            s.Doc.DocumentId, period, new CurrentResultFilter([s.Doc.TableInstanceId], ["out_a"], [s.VersionId]), default);
        Assert.Single(narrowed);
        Assert.Empty(await store.ReadCurrentAsync(
            s.Doc.DocumentId, period, new CurrentResultFilter([s.Doc.TableInstanceId], ["OUT_X"], [s.VersionId]), default));
    }

    private async Task<CalculationYearFacts> ReadYearAsync(Scenario s, bool aggregate)
    {
        await using var db = sql.CreateContext();
        var year = s.Doc.PeriodKey.Value / 100;
        return await new CalculationResultStore(db, new TestClock(Now)).ReadYearAsync(
            new CalculationYearReadRequest(
                s.Doc.DocumentId,
                [.. Enumerable.Range(1, 12).Select(m => (year * 100) + m)],
                [s.Doc.TableInstanceId],
                [s.Doc.ColumnDefIds[0]],
                IncludeRows: !aggregate,
                SliceResults: !aggregate,
                Aggregate: aggregate),
            default);
    }

    /// <summary>Після перенесення наживо: прив'язку змінено й вимкнено, число перераховано, прогін замінено.</summary>
    private Task DriftLiveAsync(Scenario s)
        => ExecuteAsync($"""
            UPDATE cfg.CalculationBinding SET IsActive = 0, OutputCode = N'OUT_X' WHERE Id = {s.BindingId};
            UPDATE calc.CalculationResult SET Value = 999 WHERE CalculationRunId = {s.CurrentRunId};
            UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {s.CurrentRunId};
            """);

    private sealed record Scenario(
        TestDocument Doc, string RowKey, int MethodologyId, int VersionId, int BindingId, long CurrentRunId, int UnitId);

    /// <summary>
    /// Документ періоду: рядок 1 — підпис «Pump A» (C1) і вхід 10.5 (C2); рядок 2 — розрахована комірка формули 4.25 (C3);
    /// методика з прив'язкою <c>OUT_A</c> → C3; прогін <c>Current</c> документа з числом 7.5 рядка 1 і замінений прогін
    /// з 100 (у знімок не йде).
    /// </summary>
    private async Task<Scenario> ArrangeAsync(int period)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(periodKey: period, rowCount: 2, ct: CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[0]}, {doc.TableDefId}, N'Pump A', NULL, 0, 0),
                   ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, NULL, 10.5, 0, 0),
                   ({period}, {doc.RowIds[1]}, {doc.ColumnDefIds[2]}, {doc.TableDefId}, NULL, 4.25, 1, 0);
            """);

        await using var db = sql.CreateContext();
        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0])
            .Select(r => r.RowKeyValue).SingleAsync();
        var methodology = new Methodology(
            EcrCode.Create($"P6S{Guid.NewGuid():N}"[..16].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "P6 snapshot" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        var binding = new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[2], methodology.Id, "OUT_A", "{}");
        db.CalculationBindings.Add(binding);

        var old = new CalculationRun(doc.ProjectId, period, triggeredByUserId: null, Now, doc.DocumentId);
        old.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
        old.Supersede();
        db.CalculationRuns.Add(old);
        await db.SaveChangesAsync();
        var current = new CalculationRun(doc.ProjectId, period, triggeredByUserId: null, Now.AddMinutes(2), doc.DocumentId);
        current.Complete("Succeeded", Now.AddMinutes(3), "{}", errorMessage: null);
        current.MakeCurrent();
        db.CalculationRuns.Add(current);
        await db.SaveChangesAsync();

        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        foreach (var (run, value) in new[] { (current.Id, 7.5m), (old.Id, 100m) })
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO calc.CalculationResult
                    (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run}, {version.Id}, {period}, {doc.DocumentId},
                        {rowKey}, {"OUT_A"}, CAST({value} AS decimal(34,16)), {unit}, {doc.TableInstanceId})
                """);
        }

        return new Scenario(doc, rowKey, methodology.Id, version.Id, binding.Id, current.Id, unit);
    }

    /// <summary>Архівація так, як її виконує система (див. <c>ArchiveCalcSnapshotTests.ArchiveAsync</c>).</summary>
    private async Task ArchiveAsync(int projectId, int period)
    {
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {period});
            """);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
    }

    private Task RestoreAsync(int projectId, int period)
        => ExecuteAsync($"EXEC arc.usp_RestoreYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");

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
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }
}
