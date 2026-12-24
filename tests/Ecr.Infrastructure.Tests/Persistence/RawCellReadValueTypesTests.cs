// tests/Ecr.Infrastructure.Tests/Persistence/RawCellReadValueTypesTests.cs
using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Reads of <c>doc.CellValue</c> by SQL text do not go through the EF model, so its conversions do not apply: a dictionary entry is
/// <c>int</c> in the table and <c>long</c> in the code. Every kind of value goes through each of the three reads here, and all
/// its fields are compared.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-owner-prefetch-plan")]
public sealed class RawCellReadValueTypesTests(SqlServerFixture sql)
{
    private const int January = 202601;

    [Fact]
    public async Task Owner_read_returns_every_kind_of_value()
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();
        int[] periods = [January];
        int[] tables = [s.Document.TableDefId];

        var expected = await MonthRoutedCellStore.OwnerCellsQuery(db, s.Document.DocumentId, periods, tables, periods)
            .OrderBy(c => c.OwnerPeriodKey).ThenBy(c => c.RowId).ThenBy(c => c.ColumnDefId)
            .ToListAsync();
        var actual = await MonthRoutedCellStore.OwnerCellsOfDocumentAsync(
            db, s.Document.DocumentId, periods, tables, periods, CancellationToken.None);

        Assert.Equal(s.Values.Count, actual.Count);
        Assert.Contains(actual, c => c.ValueRegistryEntryId == s.EntryId);
        Assert.Contains(actual, c => c.ValueUnitId is not null);
        Assert.Equal(expected.Select(c => JsonSerializer.Serialize(c)), actual.Select(c => JsonSerializer.Serialize(c)));

        var large = await MonthRoutedCellStore.OwnerCellsOfDocumentAsync(
            db, s.Document.DocumentId, periods, tables, periods, CancellationToken.None, largeTable: true);
        Assert.Equal(expected.Select(c => JsonSerializer.Serialize(c)), large.Select(c => JsonSerializer.Serialize(c)));
    }

    /// <summary>perf-doc-open-slow-panel-reads F2: the same for the columns the server fills; a value typed by hand keeps its mark.</summary>
    [Fact]
    public async Task Owner_read_of_calculated_columns_returns_every_kind_of_value()
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();
        await db.ColumnDefs.Where(c => c.TableDefId == s.Document.TableDefId)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DataType, CellDataType.Calculated));
        var typed = s.Document.ColumnDefIds[1];
        await db.CellValues.Where(c => c.PeriodKeyValue == January && c.TableDefId == s.Document.TableDefId && c.ColumnDefId != typed)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.IsCalculated, true));
        int[] periods = [January];
        int[] tables = [s.Document.TableDefId];

        var expected = await MonthRoutedCellStore
            .OwnerComputedCellsQuery(db, s.Document.DocumentId, periods, tables, periods)
            .ToListAsync();
        var actual = await MonthRoutedCellStore.OwnedCellsOfDocumentAsync(
            db, s.Document.DocumentId, await OwnedByJanuaryAsync(db, s), CancellationToken.None);

        Assert.Equal(s.Values.Count, actual.Count);
        Assert.Contains(actual, c => c.ValueRegistryEntryId == s.EntryId);
        Assert.False(Assert.Single(actual, c => c.ColumnDefId == typed).IsCalculated);
        Assert.Equal(
            expected.OrderBy(c => c.ColumnDefId).Select(c => JsonSerializer.Serialize(c)),
            actual.OrderBy(c => c.ColumnDefId).Select(c => JsonSerializer.Serialize(c)));
    }

    [Fact]
    public async Task Read_by_address_returns_every_kind_of_value()
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();

        var read = await new NormalizedCellStore(db).ReadCellsAsync([.. s.Values.Keys], CancellationToken.None);

        Assert.Equal(s.Values.Count, read.Count);
        Assert.All(s.Values, v => Assert.Equal(v.Value, read[v.Key]));
    }

    /// <summary>The columns a filter, a sort or a totals row asks for.</summary>
    [Fact]
    public async Task Read_of_chosen_columns_returns_every_kind_of_value()
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var reader = new TableQueryCellReader(db, archive: null, routing: null!); // the owner overlay is another method

        var read = await reader.ReadColumnsAsync(
            s.Document.TableInstanceId, s.Document.PeriodKey, [.. s.Values.Keys.Select(k => k.ColumnDefId)], CancellationToken.None);

        Assert.NotNull(read);
        Assert.Equal(s.Values.Count, read.Count);
        Assert.All(read, c => Assert.Equal(s.Values[c.Address], c.Value));
        Assert.All(read, c => Assert.Equal(s.Document.TableDefId, c.TableDefId));
    }

    /// <summary>The check of the value a user saw: the same value is accepted, any other is a conflict that names the stored one.</summary>
    [Fact]
    public async Task Check_of_the_expected_value_reads_every_kind_of_value()
    {
        var s = await ArrangeAsync();
        foreach (var (address, stored) in s.Values.Where(v => !v.Value.IsEmpty))
        {
            var written = new CellValueData { ValueNumeric = 777m };
            CellChangeSet Change(CellValueData? expected) => new(
                s.Document.TableInstanceId, [new CellRecord(address, s.Document.TableDefId, written)], [], [address.TableRowId],
                ChangedByUserId: 1, IsLateEdit: false,
                ExpectedCells: new Dictionary<CellAddress, CellValueData?> { [address] = expected });

            await using (var db = sql.CreateContext())
            {
                var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(
                    () => new NormalizedCellStore(db).ApplyBatchAsync([Change(null)], CancellationToken.None));
                var stale = Assert.IsAssignableFrom<IReadOnlyDictionary<CellAddress, CellValueData?>>(
                    conflict.Details![CellChangeSet.StaleCellsDetail]);
                Assert.Equal(stored, stale[address]);
            }

            await using (var db = sql.CreateContext())
            {
                await new NormalizedCellStore(db).ApplyBatchAsync([Change(stored)], CancellationToken.None);
                Assert.Equal(777m, (await new NormalizedCellStore(db).ReadCellsAsync([address], CancellationToken.None))[address].ValueNumeric);
            }
        }
    }

    /// <summary>In a recalculation these reads have a serial plan: the interceptor skips a batch, so the batch says it itself.</summary>
    [Fact]
    public async Task These_reads_are_serial_in_a_recalculation()
    {
        var s = await ArrangeAsync();
        var recorder = new Recorder();
        await using var db = sql.CreateContext(new RecalcQueryHintInterceptor(1), recorder);
        using (RecalcQueryScope.Enter())
        {
            _ = await MonthRoutedCellStore.OwnerCellsOfDocumentAsync(
                db, s.Document.DocumentId, [January], [s.Document.TableDefId], [January], CancellationToken.None);
            _ = await MonthRoutedCellStore.OwnedCellsOfDocumentAsync(
                db, s.Document.DocumentId, await OwnedByJanuaryAsync(db, s), CancellationToken.None);
            _ = await new NormalizedCellStore(db).ReadCellsAsync([.. s.Values.Keys], CancellationToken.None);
        }

        Assert.Equal(3, recorder.Texts.Count);
        Assert.All(recorder.Texts, t => Assert.EndsWith("OPTION (MAXDOP 1)", t.TrimEnd(';', '\n', '\r', ' '), StringComparison.Ordinal));
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static async Task<List<ForeignColumn>> OwnedByJanuaryAsync(EcrDbContext db, Scene s)
        => [.. (await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == s.Document.TableDefId).ToListAsync())
            .Select(c => new ForeignColumn(c, new PeriodKey(January)))];

    private sealed record Scene(TestDocument Document, long EntryId, IReadOnlyDictionary<CellAddress, CellValueData> Values);

    /// <summary>A January table with one cell of each kind; January is also the anchor of the year.</summary>
    private async Task<Scene> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(
            January, columnCount: 7, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 1);

        await using var db = builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"RAWCELL_{Guid.NewGuid():N}"[..20]), Name("Synthetic registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var entry = new RegistryEntry(registry.Id, EcrCode.Create("E1"), Name("E1"));
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        var unitId = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

        CellValueData[] kinds =
        [
            new() { ValueString = "text" },
            new() { ValueNumeric = 12.3456789m },
            new() { ValueDate = new DateTime(2026, 1, 15, 10, 20, 30) },
            new() { ValueBool = false },
            new() { ValueRegistryEntryId = entry.Id },
            new() { ValueUnitId = unitId },
            new() { IsEmpty = true },
        ];
        var values = new Dictionary<CellAddress, CellValueData>();
        for (var i = 0; i < kinds.Length; i++)
        {
            var address = new CellAddress(document.PeriodKey, document.RowIds[0], document.ColumnDefIds[i]);
            values[address] = kinds[i];
            db.CellValues.Add(new CellValue(address, document.TableDefId, kinds[i]));
        }

        await db.SaveChangesAsync();
        return new Scene(document, entry.Id, values);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains("CellValue", StringComparison.Ordinal))
            {
                Texts.Add(command.CommandText);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
