// tests/Ecr.Infrastructure.Tests/Persistence/LastWriteOfTheYearNumberTests.cs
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
/// "Where does the number come from" for a column all months share, in a table kept once a year: the number is that of the first month, and the months
/// after it had copies before the table was kept so. The panel opened in February has to name who wrote the number that is shown, by the same rule as
/// the load and the mark (<see cref="EntryOfTheYearNumberTests"/>): January wrote it, however late February wrote its copy.
/// </summary>
/// <remarks>Mutation: take the last entry of both months in <see cref="CellSourceStore.LastWriteSql"/>.</remarks>
[Collection("SqlServer")]
public sealed class LastWriteOfTheYearNumberTests(SqlServerFixture sql)
{
    private const int January = 202601;
    private const int February = 202602;

    /// <param name="entries">Month, who (P - a person, S - the source), number; in the order they were written.</param>
    /// <param name="asked">The month the panel is opened in.</param>
    /// <param name="origin">Who wrote the number of January, which is the one shown.</param>
    [Theory]
    [InlineData("1P9 2S7", February, "UserEdit")]
    [InlineData("1S9 2P7", February, "Integration")]

    // Right before the repair too: January wrote last, or it is January that is asked.
    [InlineData("2S7 1P9", February, "UserEdit")]
    [InlineData("1P9 2S7", January, "UserEdit")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task The_panel_names_the_entry_of_the_month_the_number_came_from(string entries, int asked, string origin)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(January, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 1);
        var copy = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(February));
        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var column = doc.ColumnDefIds[1];
        Assert.False(await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.IsMonthColumn).SingleAsync());

        var hour = 0;
        foreach (var entry in entries.Split(' '))
        {
            var (month, row) = entry[0] == '1' ? (January, doc.RowIds[0]) : (February, copy.RowIds[0]);
            hour++;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({new DateTime(2026, 11, 2, hour, 0, 0, DateTimeKind.Utc)}, {month}, {doc.DocumentId}, {row}, {rowKey}, {column},
                        N'1', {entry[2..]}, {user}, {(entry[1] == 'P' ? "UserEdit" : "Integration")}, 0, 0)
                """);
        }

        // As the handler asks: the month of the panel, then the month that keeps the number.
        var write = await new CellSourceStore(db, Substitute.For<IUnitCatalog>())
            .LastWriteAsync(doc.DocumentId, doc.TableDefId, rowKey, column, [asked, January], CancellationToken.None);

        Assert.Equal((origin, "9"), (write?.Origin, write?.NewValue));
    }

    /// <summary>
    /// The number of the year came from a later month, which kept copies before. The entry of that month says who wrote it, also when the panel is opened
    /// in January, which has none, or has only the clearing from before. A cell that is empty now has no author but the one who emptied it.
    /// </summary>
    /// <param name="entries">Month, who (P - a person, S - the source), number (- emptied); in the order they were written.</param>
    /// <param name="holds">January holds a number now.</param>
    /// <param name="origin">Who wrote what the cell shows; <c>null</c> - the journal does not know.</param>
    /// <param name="value">What was written.</param>
    /// <remarks>Mutations: read only the month of the panel and that of the number; do not look whether the cell holds a number.</remarks>
    [Theory]
    [InlineData("5S7", true, "Integration", "7")]
    [InlineData("3P8 5S7", true, "Integration", "7")]
    [InlineData("5S7 1P-", true, "Integration", "7")]
    [InlineData("5P7 1P-", true, "UserEdit", "7")]
    [InlineData("5P7 1P-", false, "UserEdit", null)]
    [InlineData("5P7", false, null, null)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F232")]
    public async Task The_panel_names_the_entry_of_a_later_month_when_the_first_one_has_no_number_of_its_own(
        string entries, bool holds, string? origin, string? value)
    {
        ArgumentNullException.ThrowIfNull(entries);
        const int march = 202603;
        const int may = 202605;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(January, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 1);
        var rows = new Dictionary<int, long>
        {
            [January] = doc.RowIds[0],
            [march] = (await builder.AddPeriodInstanceAsync(doc, new PeriodKey(march))).RowIds[0],
            [may] = (await builder.AddPeriodInstanceAsync(doc, new PeriodKey(may))).RowIds[0],
        };
        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var column = doc.ColumnDefIds[1];
        db.CellValues.Add(new CellValue(
            new CellAddress(doc.PeriodKey, doc.RowIds[0], column), doc.TableDefId, holds ? new CellValueData { ValueNumeric = 7m } : CellValueData.Empty));
        await db.SaveChangesAsync();
        var hour = 0;
        foreach (var entry in entries.Split(' '))
        {
            var month = January - 1 + (entry[0] - '0');
            var written = entry[2] == '-' ? null : entry[2..];
            hour++;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({new DateTime(2026, 11, 2, hour, 0, 0, DateTimeKind.Utc)}, {month}, {doc.DocumentId}, {rows[month]}, {rowKey}, {column},
                        N'1', {written}, {user}, {(entry[1] == 'P' ? "UserEdit" : "Integration")}, 0, 0)
                """);
        }

        // The months of the year, the one that keeps the number last.
        var write = await new CellSourceStore(db, Substitute.For<IUnitCatalog>())
            .LastWriteAsync(doc.DocumentId, doc.TableDefId, rowKey, column, [march, may, January], CancellationToken.None);

        Assert.Equal((origin, value), (write?.Origin, write?.NewValue));
    }
}
