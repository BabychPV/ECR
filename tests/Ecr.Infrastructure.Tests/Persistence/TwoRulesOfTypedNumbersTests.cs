// tests/Ecr.Infrastructure.Tests/Persistence/TwoRulesOfTypedNumbersTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The rule "a person typed this number" is written twice: for the connection of cells (<c>HumanCellsSql</c>, D-603) and for the move of a project
/// (<c>KeepHumanCellsOfProjectSql</c>, F190). Both get the same document here and must mark the same cells. Four more places ask the same of the journal
/// without setting a mark; they get that document too.
/// </summary>
/// <remarks>Mutation: in one of the two order the entries by <c>ChangedAt</c>, leave out <c>DATALENGTH</c>, or read only the month of the cell.</remarks>
[Collection("SqlServer")]
public sealed partial class TwoRulesOfTypedNumbersTests(SqlServerFixture sql)
{
    private const string Person = "UserEdit";
    private const string Source = "Integration";

    private static readonly string[] Cases =
    [
        "typed", "typed, then the source", "the source, then typed", "typed, then cleared", "no entry", "typed on the former version",
        "typed on the former version, then the source", "typed later by number, earlier by the clock", "has a mark", "calculated", "imported", "deleted row",
        "typed in another column", "typed over a formula", "typed over a formula, then given back", "typed over the source", "given back to the source",
        "typed, then calculated",
    ];

    private static readonly string[] Kept =
    [
        "typed", "the source, then typed", "typed on the former version", "typed later by number, earlier by the clock", "has a mark", "imported",
        "typed over a formula", "typed over the source",
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task Both_rules_mark_the_same_cells(bool onceAYear)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            202601, columnCount: 3, rowCount: Cases.Length, layoutKind: onceAYear ? TableLayoutKind.MonthsInColumns : TableLayoutKind.PerPeriodInstance,
            monthColumns: onceAYear ? 5 : 0);
        var months = new List<(int Period, long Instance, IReadOnlyList<long> Rows)> { (202601, doc.TableInstanceId, doc.RowIds) };
        foreach (var month in new[] { 202603, 202605 })
        {
            var added = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(month));
            months.Add((month, added.TableInstanceId, added.RowIds));
        }

        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        int[] bound = onceAYear ? [doc.ColumnDefIds[1], doc.MonthColumnDefIds[2]] : [doc.ColumnDefIds[1]];
        var codes = await db.ColumnDefs.AsNoTracking().Where(c => bound.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code);
        var former = (await EntriesUnderCodesOfTodayTests.VersionAsync(db, doc, "0", layout: 0, [.. bound.Select(c => (codes[c], (int?)null))])).Columns;

        var cells = new List<ConvertedCellTarget>();
        foreach (var column in bound)
        {
            for (var i = 0; i < Cases.Length; i++)
            {
                var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, i);
                var binding = await CellSourceBindingTestKit.BindAsync(db, doc, column, rowKey);
                cells.Add(new ConvertedCellTarget(binding.Id, doc.TableDefId, column, rowKey));
                foreach (var (period, instance, rows) in months)
                {
                    db.CellValues.Add(new CellValue(
                        new CellAddress(new PeriodKey(period), rows[i], column), doc.TableDefId,
                        new CellValueData { ValueNumeric = 9m, IsCalculated = Cases[i] == "calculated" }));
                    if (Cases[i] == "has a mark")
                    {
                        db.CellFormulaOverrides.Add(new CellFormulaOverride(
                            new CellAddress(new PeriodKey(period), rows[i], column), instance, "manual", user, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)));
                    }
                }
            }
        }

        await db.SaveChangesAsync();
        foreach (var column in bound)
        {
            var before = former[Array.IndexOf(bound, column)];
            for (var i = 0; i < Cases.Length; i++)
            {
                // Once a year: typed in January, in March or in May, the number is that of the whole year.
                foreach (var (period, _, rows) in onceAYear ? [months[i % months.Count]] : months)
                {
                    (int Column, int Hour, string Value, string Origin)[] entries = Cases[i] switch
                    {
                        "typed" or "has a mark" or "calculated" or "deleted row" => [(column, 1, "9", Person)],
                        "typed, then the source" => [(column, 1, "8", Person), (column, 2, "9", Source)],
                        "the source, then typed" => [(column, 1, "8", Source), (column, 2, "9", Person)],
                        "typed, then cleared" => [(column, 1, "8", Person), (column, 2, "", Person)],
                        "typed on the former version" => [(before, 1, "9", Person)],
                        "typed on the former version, then the source" => [(before, 1, "8", Person), (column, 2, "9", Source)],
                        "typed later by number, earlier by the clock" => [(column, 5, "8", Source), (column, 2, "9", Person)],
                        "imported" => [(column, 1, "9", "Import")],
                        "typed in another column" => [(doc.ColumnDefIds[2], 1, "9", Person)],
                        "typed over a formula" => [(column, 1, "8", CellChangeOrigins.Recalculation), (column, 2, "9", CellChangeOrigins.FormulaOverride)],
                        "typed over a formula, then given back" =>
                            [(column, 1, "8", CellChangeOrigins.FormulaOverride), (column, 2, "", CellChangeOrigins.FormulaRestored)],
                        "typed over the source" => [(column, 1, "8", Source), (column, 2, "9", CellChangeOrigins.SourceOverride)],
                        "given back to the source" => [(column, 1, "8", CellChangeOrigins.SourceOverride), (column, 2, "9", CellChangeOrigins.SourceRestored)],
                        "typed, then calculated" => [(column, 1, "8", Person), (column, 2, "9", CellChangeOrigins.Recalculation)],
                        _ => [],
                    };
                    foreach (var (entryColumn, hour, value, origin) in entries)
                    {
                        await db.Database.ExecuteSqlAsync($"""
                            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                            SELECT {new DateTime(2026, 11, 2, hour, 0, 0, DateTimeKind.Utc)}, r.PeriodKey, {doc.DocumentId}, r.Id, r.RowKey, {entryColumn}, NULL, {value},
                                   {user}, {origin}, 0, 0
                              FROM doc.TableRow AS r WHERE r.PeriodKey = {period} AND r.Id = {rows[i]}
                            """);
                    }
                }
            }
        }

        var deleted = Array.IndexOf(Cases, "deleted row");
        foreach (var (period, _, rows) in months)
        {
            var row = rows[deleted];
            await db.Database.ExecuteSqlAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {period} AND Id = {row}");
        }

        var router = Substitute.For<IMonthColumnRouter>();
        router.AllVersions.Returns(onceAYear);
        var at = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
        var byConnection = await MarkedByAsync(s => s.KeepHumanCellsAsManualAsync(cells, "test", user, at, CancellationToken.None));
        var byMove = await MarkedByAsync(s => s.KeepHumanCellsOfProjectAsync(doc.ProjectId, cells, null, "test", user, at, CancellationToken.None));

        Assert.Equal(byConnection, byMove);
        Assert.Equal(Kept.Order(StringComparer.Ordinal), byMove.Select(m => m.Case).Distinct().Order(StringComparer.Ordinal));
        if (onceAYear)
        {
            // The number of the year stands in its first month, that of March in March.
            Assert.All(byMove.Where(m => m.Case != "has a mark"), m => Assert.Equal(m.Column == bound[0] ? 202601 : 202603, m.Period));
        }

        await AssertOtherReadersAsync(
            new Asked(db, doc, months, bound, former, [.. cells.Select(c => (c.BindingId, c.ColumnDefId, c.RowKey))]), onceAYear,
            [.. byMove.Select(m => (m.Case, m.Column, m.Period))]);

        async Task<List<(string Case, int Column, int Period, int? Binding, CellOverrideSourceKind? Kind)>> MarkedByAsync(Func<FieldMapConversionStore, Task> rule)
        {
            await using var own = builder.CreateContext();
            await using var transaction = await own.Database.BeginTransactionAsync();
            await rule(new FieldMapConversionStore(own, router));
            var instances = months.Select(m => m.Instance).ToList();
            var marks = await own.CellFormulaOverrides.AsNoTracking().Where(o => instances.Contains(o.TableInstanceId)).ToListAsync();
            await transaction.RollbackAsync();
            return
            [
                .. marks.Select(o => (Cases[months.Single(m => m.Period == o.PeriodKeyValue).Rows.ToList().IndexOf(o.TableRowId)], o.ColumnDefId, o.PeriodKeyValue,
                        o.BindingId, (CellOverrideSourceKind?)o.SourceKind))
                    .OrderBy(m => m.Item1, StringComparer.Ordinal).ThenBy(m => m.ColumnDefId).ThenBy(m => m.PeriodKeyValue),
            ];
        }
    }
}
