// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentCompositionCrossDocScanTests.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-cellvalue-cross-doc-scan (P1): the source composition read (<see cref="SourceDocumentCompositionReader"/>) reads from
/// <c>doc.CellValue</c> only the cells of the rows of the CHOSEN documents, so its cost does not grow with other documents that
/// use the same tables (other projects, older documents). Before the fix the statement filtered only by period, table and month
/// column: every document of the template was read and thrown away in memory (a scan of 16.8 M rows on the live copy).
/// </summary>
/// <remarks>
/// Measured by an EF interceptor on the reader's own context: the number of commands and the rows each command returned
/// (<c>DataReaderDisposingEventData.ReadCount</c>). Values are checked separately (parity): the composition is the same
/// with and without unrelated documents and equals the arranged numbers. AC-U: a second source template, created in the test,
/// is read with the same bound — nothing is keyed to a template code.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "perf-cellvalue-cross-doc-scan")]
public sealed class SourceDocumentCompositionCrossDocScanTests(SqlServerFixture sql)
{
    private const int Year = 2097;
    private const int Period = (Year * 100) + 1;
    private const int Rows = 2;
    private const int Months = 3;

    /// <summary>Cells of the chosen document: every row × every month column.</summary>
    private const int ChosenCells = Rows * Months;

    private static int _foreignTag;

    [Fact]
    public async Task Читання_комірок_не_торкається_комірок_інших_документів_тих_самих_таблиць()
    {
        var s = await ArrangeAsync();
        await AddForeignDocumentsAsync(s, 3);

        var probe = await ProbeAsync(s);

        Assert.Equal(ChosenCells, probe.CellRows);
    }

    [Fact]
    public async Task Стеля_команди_і_рядки_не_ростуть_з_кількістю_сторонніх_документів()
    {
        var one = await ArrangeAsync();
        await AddForeignDocumentsAsync(one, 1);
        var ten = await ArrangeAsync();
        await AddForeignDocumentsAsync(ten, 10);

        var withOne = await ProbeAsync(one);
        var withTen = await ProbeAsync(ten);

        Assert.Equal(withOne.Commands, withTen.Commands);
        Assert.Equal(withOne.TotalRows, withTen.TotalRows);
        Assert.Equal(ChosenCells, withTen.CellRows);
    }

    [Fact]
    public async Task Другий_шаблон_джерела_читається_з_тією_самою_межею()
    {
        // AC-U: two source templates, each with its own chosen document and unrelated documents; each read touches only its own cells.
        var first = await ArrangeAsync();
        await AddForeignDocumentsAsync(first, 4);
        var second = await ArrangeAsync();
        await AddForeignDocumentsAsync(second, 7);

        var a = await ProbeAsync(first);
        var b = await ProbeAsync(second);

        Assert.NotEqual(first.TemplateCode, second.TemplateCode);
        Assert.Equal(ChosenCells, a.CellRows);
        Assert.Equal(ChosenCells, b.CellRows);
        Assert.Equal(Expected(first), a.Rows);
        Assert.Equal(Expected(second), b.Rows);
    }

    [Fact]
    public async Task Паритет_склад_той_самий_і_дорівнює_введеним_числам()
    {
        // Green before and after the fix: the composition does not depend on how the cells are read.
        var s = await ArrangeAsync();
        var alone = (await ProbeAsync(s)).Rows;
        await AddForeignDocumentsAsync(s, 5);
        var withForeign = (await ProbeAsync(s)).Rows;

        Assert.Equal(Expected(s), alone);
        Assert.Equal(alone, withForeign);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private sealed record Scene(TestDocumentBuilder Builder, TestDocument Source, string TemplateCode, IReadOnlyList<string> RowKeys);

    private sealed record Probe(int Commands, int TotalRows, int CellRows, IReadOnlyList<SourceDocumentCompositionRow> Rows);

    /// <summary>Value of the chosen document: row r (0-based), month m (1-based); month 2 of row 0 is a zero.</summary>
    private static decimal Value(int row, int month) => row == 0 && month == 2 ? 0m : ((row + 1) * 10) + month + 0.25m;

    private async Task<Scene> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(
            Period, columnCount: 1, rowCount: Rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: Months);

        await using var db = builder.CreateContext();
        for (var r = 0; r < Rows; r++)
        {
            for (var m = 1; m <= Months; m++)
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(Period), source.RowIds[r], source.MonthColumnDefIds[m - 1]), source.TableDefId,
                    new CellValueData { ValueNumeric = Value(r, m) }));
            }
        }

        await db.SaveChangesAsync();
        var code = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        var keys = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == Period && r.TableInstanceId == source.TableInstanceId)
            .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync();
        return new Scene(builder, source, code, keys);
    }

    /// <summary>
    /// <paramref name="count"/> documents of the same template version in OTHER projects, each with the same table, period, rows and
    /// a value in every month column — the cells the reader must not touch when it reads the source project.
    /// </summary>
    private async Task AddForeignDocumentsAsync(Scene s, int count)
    {
        var now = DateTime.UtcNow;
        var ids = new BulkCellLoader(sql.ConnectionString, 1000);
        await using var db = s.Builder.CreateContext();
        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        for (var i = 0; i < count; i++)
        {
            var tag = Interlocked.Increment(ref _foreignTag);
            var project = new Project(
                EcrCode.Create($"XDOC{tag}_{Guid.NewGuid():N}"[..30]), Name($"Foreign {tag}"),
                new DateOnly(Year, 1, 1), new DateOnly(Year, 12, 31),
                s.Source.TemplateVersionId, PeriodKind.Monthly, policyId, "Asia/Atyrau");
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            var document = new Document(project.Id, $"XDOC{tag}", 1, now);
            db.Documents.Add(document);
            await db.SaveChangesAsync();

            var key = new PeriodKey(Period);
            var instance = await ids.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            var firstRow = await ids.ReserveIdsAsync("doc.TableRowSeq", Rows, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(key, instance, document.Id, s.Source.TableDefId, now));
            for (var r = 0; r < Rows; r++)
            {
                db.TableRows.Add(new TableRow(key, firstRow + r, instance, RowKey.Create(s.RowKeys[r]), r + 1, now));
            }

            await db.SaveChangesAsync();
            for (var r = 0; r < Rows; r++)
            {
                for (var m = 1; m <= Months; m++)
                {
                    db.CellValues.Add(new CellValue(
                        new CellAddress(key, firstRow + r, s.Source.MonthColumnDefIds[m - 1]), s.Source.TableDefId,
                        new CellValueData { ValueNumeric = 900m + tag }));
                }
            }

            await db.SaveChangesAsync();
        }
    }

    private async Task<Probe> ProbeAsync(Scene s)
    {
        var counter = new ReadCounter();
        await using var db = sql.CreateContext(counter);
        var reader = new SourceDocumentCompositionReader(db, EmptyResults(), s.TemplateCode, cache: null);
        var (rows, _) = await reader.ReadDocumentsAsync(approvedOnly: false, CancellationToken.None, s.Source.ProjectId);
        return new Probe(counter.Commands, counter.TotalRows, counter.CellRows, rows);
    }

    /// <summary>The composition the arranged numbers must give: one row per (month, row key), in reader order.</summary>
    private static List<SourceDocumentCompositionRow> Expected(Scene s)
    {
        var stream = StreamOf(s);
        var expected = new List<SourceDocumentCompositionRow>();
        for (var m = 1; m <= Months; m++)
        {
            for (var r = 0; r < Rows; r++)
            {
                expected.Add(new SourceDocumentCompositionRow(Year, m, stream, s.RowKeys[r], Value(r, m)));
            }
        }

        return expected;
    }

    private static string StreamOf(Scene s)
    {
        using var db = s.Builder.CreateContext();
        return db.TableDefs.AsNoTracking().Where(t => t.Id == s.Source.TableDefId).Select(t => t.Code).Single();
    }

    private static ICalculationResultStore EmptyResults()
    {
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CalculationResultRow>>([]));
        return results;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Counts the context's reading commands and the rows each returned; the cell read is the one over doc.CellValue.</summary>
    private sealed class ReadCounter : DbCommandInterceptor
    {
        public int Commands { get; private set; }

        public int TotalRows { get; private set; }

        public int CellRows { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult DataReaderDisposing(
            DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            ArgumentNullException.ThrowIfNull(command);
            ArgumentNullException.ThrowIfNull(eventData);
            // ReadCount counts every Read() call, including the last one that returns false (measured: 6 cells → 7).
            var rows = Math.Max(eventData.ReadCount - 1, 0);
            TotalRows += rows;
            if (command.CommandText.Contains("[doc].[CellValue]", StringComparison.Ordinal))
            {
                CellRows += rows;
            }

            return base.DataReaderDisposing(command, eventData, result);
        }
    }
}
