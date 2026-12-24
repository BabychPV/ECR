// tests/Ecr.Infrastructure.Tests/Persistence/MonthOwnerCalculatedCellsTests.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-doc-open-slow-panel-reads F2: in a yearly layout the calculated columns of a month belong to that month, and the slice of
/// another month reads them from there. On live this read took 553-1 140 ms for about 400 cells: three lists of periods and
/// a list of tables, the join order left to the optimizer. Now it starts from the instances of the document, as the read of the
/// input cells does.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-doc-open-slow-panel-reads")]
public sealed class MonthOwnerCalculatedCellsTests(SqlServerFixture sql) : IDisposable
{
    private const int Year = 2026;
    private const int View = (Year * 100) + 6;

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    public void Dispose() => _memory.Dispose();

    /// <summary>The whole-table read is one command that fixes its own order and is serial, also outside a recalculation.</summary>
    [Fact]
    public async Task Whole_table_reads_calculated_owner_cells_from_its_own_instances()
    {
        var s = await ArrangeAsync();
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var store = await StoreAsync(db);

        _ = await store.ReadSlicesAsync([s.Document.TableInstanceId], new PeriodKey(View), CancellationToken.None);

        var text = Assert.Single(recorder.Texts);
        Assert.Contains("INNER LOOP JOIN doc.TableInstance", text, StringComparison.Ordinal);
        Assert.EndsWith("OPTION (MAXDOP 1)", text.TrimEnd(';', '\n', '\r', ' '), StringComparison.Ordinal);
    }

    /// <summary>
    /// fx-one-cell-two-numbers: a page has at most 2,000 rows (<c>GetTableSliceHandler.MaxHeadRows</c>), and its columns are asked for by id. With
    /// 150 of them the statement must stay below the 2,100 parameters of SQL Server and find the same cells.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task A_full_page_with_many_columns_fits_into_one_statement()
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var key = await db.TableRows.AsNoTracking().Where(r => s.Document.RowIds.Contains(r.Id)).OrderBy(r => r.Id)
            .Select(r => r.RowKeyValue).FirstAsync();
        int[] periods = [.. Enumerable.Range(1, 12).Select(m => (Year * 100) + m)];
        int[] wanted = [.. s.Expected.Keys];
        int[] columns = [.. wanted, .. Enumerable.Range(1, 150 - wanted.Length).Select(i => int.MaxValue - i)];

        var few = await MonthRoutedCellStore.OwnerComputedCellsQuery(
            db, s.Document.DocumentId, periods, [s.Document.TableDefId], [periods[0]], [key], wanted).ToListAsync();
        var full = await MonthRoutedCellStore.OwnerComputedCellsQuery(
            db, s.Document.DocumentId, periods, [s.Document.TableDefId], [periods[0]],
            [key, .. Enumerable.Range(1, 1999).Select(i => $"NOROW{i}")], columns).ToListAsync();

        Assert.NotEmpty(few);
        Assert.Equal(
            few.Select(c => (c.OwnerPeriodKey, c.ColumnDefId)).Order(), full.Select(c => (c.OwnerPeriodKey, c.ColumnDefId)).Order());
    }

    /// <summary>
    /// AC-D: June shows, for each calculated column, the cell of the month that owns it: every kind of value, a value typed by hand
    /// (not calculated) as such, an own stale copy of June hidden.
    /// </summary>
    [Fact]
    public async Task Every_kind_of_calculated_value_comes_from_the_month_that_owns_it()
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var store = await StoreAsync(db);

        var slices = await store.ReadSlicesAsync([s.Document.TableInstanceId], new PeriodKey(View), CancellationToken.None);

        var cells = slices[s.Document.TableInstanceId]
            .Where(c => c.Address.TableRowId == s.Document.RowIds[0])
            .ToDictionary(c => c.Address.ColumnDefId, c => c.Value);
        Assert.Equal(s.Expected.Count, cells.Count);
        Assert.All(s.Expected, e => Assert.Equal(e.Value, cells[e.Key]));
        Assert.Contains(cells.Values, c => c.ValueRegistryEntryId is not null);
        Assert.Contains(cells.Values, c => c.ValueUnitId is not null);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private sealed record Scene(TestDocument Document, IReadOnlyDictionary<int, CellValueData> Expected);

    /// <summary>
    /// June is on the screen. Every month column and one plain column are calculated; month m holds its own column, June also holds
    /// a stale copy of each of the others.
    /// </summary>
    private async Task<Scene> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(
            View, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        var rows = new Dictionary<int, long> { [6] = document.RowIds[0] };
        for (var m = 1; m <= 12; m++)
        {
            if (m != 6)
            {
                rows[m] = (await builder.AddPeriodInstanceAsync(document, new PeriodKey((Year * 100) + m))).RowIds[0];
            }
        }

        await using var db = builder.CreateContext();
        await db.TemplateVersions.Where(v => v.Id == document.TemplateVersionId)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));
        await db.ColumnDefs.Where(c => c.TableDefId == document.TableDefId && (c.IsMonthColumn || c.Id == document.ColumnDefIds[1]))
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DataType, CellDataType.Calculated));

        var registry = new RegistryDef(EcrCode.Create($"OWNCALC_{Guid.NewGuid():N}"[..20]), Name("Synthetic registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var entry = new RegistryEntry(registry.Id, EcrCode.Create("E1"), Name("E1"));
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        var unitId = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

        CellValueData[] kinds =
        [
            new() { ValueNumeric = 1.23456789m, IsCalculated = true },
            new() { ValueString = "text", IsCalculated = true },
            new() { ValueDate = new DateTime(2026, 1, 15, 10, 20, 30), IsCalculated = true },
            new() { ValueBool = false, IsCalculated = true },
            new() { ValueRegistryEntryId = entry.Id, IsCalculated = true },
            new() { ValueUnitId = unitId, IsCalculated = true },
            new() { ValueNumeric = 77m, IsCalculated = false },
            new() { IsEmpty = true, IsCalculated = true },
        ];
        var expected = new Dictionary<int, CellValueData>();
        for (var m = 1; m <= 12; m++)
        {
            var column = document.MonthColumnDefIds[m - 1];
            expected[column] = kinds[(m - 1) % kinds.Length];
            Add(m, column, expected[column]);
            if (m != 6)
            {
                Add(6, column, new CellValueData { ValueNumeric = 999m, IsCalculated = true });
            }
        }

        // The plain calculated column belongs to January, the anchor of the year.
        expected[document.ColumnDefIds[1]] = new CellValueData { ValueNumeric = 5m, IsCalculated = true };
        Add(1, document.ColumnDefIds[1], expected[document.ColumnDefIds[1]]);
        Add(6, document.ColumnDefIds[1], new CellValueData { ValueNumeric = 999m, IsCalculated = true });
        await db.SaveChangesAsync();
        return new Scene(document, expected);

        void Add(int month, int column, CellValueData value) => db.CellValues.Add(
            new CellValue(new CellAddress(new PeriodKey((Year * 100) + month), rows[month], column), document.TableDefId, value));
    }

    private async Task<MonthRoutedCellStore> StoreAsync(EcrDbContext db)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => sql.CreateContext());
        await using var provider = services.BuildServiceProvider();
        var registry = new TemplateLayoutRegistry(provider.GetRequiredService<IServiceScopeFactory>());
        await registry.RefreshAsync(CancellationToken.None);
        var flagOff = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "false" })
            .Build();
        return new MonthRoutedCellStore(
            new NormalizedCellStore(db), new MonthColumnRouter(db, flagOff, registry), new MetadataCache(_memory, db), db);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Records the reads of calculated owner cells: only they return the period of the owner and take the columns as <c>@owners</c>.</summary>
    private sealed class Recorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains("[OwnerPeriodKey]", StringComparison.Ordinal)
                && command.CommandText.Contains("OPENJSON(@owners)", StringComparison.Ordinal))
            {
                Texts.Add(command.CommandText);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
