// tests/Ecr.Infrastructure.Tests/Persistence/TypedNumbersInDoubtSqlTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F183: which entry of the journal decides whether a cell holds a typed number the next load may replace. Column 1 is the one the number stands in and
/// its entries are certain; the entries of column 2 may belong to it.
/// </summary>
/// <remarks>Mutation: let every certain entry outvote the typed one - the emptied cell is not counted, though the number is still there.</remarks>
[Collection("SqlServer")]
public sealed class TypedNumbersInDoubtSqlTests(SqlServerFixture sql)
{
    private const string Integration = "Integration";

    /// <param name="certain">The later certain entry: null - there is none, empty - it emptied its cell.</param>
    /// <param name="origin">Who wrote the later one.</param>
    /// <param name="named">The cell is counted.</param>
    [Theory]
    [InlineData(null, CellChangeOrigins.UserEdit, true)]

    // The cell holds a number, so the cell that was emptied was another one: it does not say that the typed number is gone.
    [InlineData("", CellChangeOrigins.UserEdit, true)]
    [InlineData("", Integration, true)]

    // The number the cell holds is the later one.
    [InlineData("7", Integration, false)]
    [InlineData("7", CellChangeOrigins.UserEdit, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task A_typed_number_is_outvoted_only_by_a_later_number(string? certain, string origin, bool named)
    {
        var (db, doc) = await ArrangeAsync();
        await using var context = db;
        await JournalAsync(db, doc, doc.ColumnDefIds[2], CellChangeOrigins.UserEdit, "42", hoursAgo: 3);
        if (certain is not null)
        {
            await JournalAsync(db, doc, doc.ColumnDefIds[1], origin, certain.Length == 0 ? null : certain, hoursAgo: 2);
        }

        Assert.Equal(named ? 1L : 0L, await CountAsync(db, doc));
    }

    /// <summary>
    /// The number is certainly typed, and a later entry says that the cell was emptied: it was another cell, but the load takes the emptying for the last
    /// word and writes over the number. A later number of the source in doubt says nothing about this cell.
    /// </summary>
    [Theory]
    [InlineData(2, null, CellChangeOrigins.UserEdit, 1L)]
    [InlineData(2, "7", Integration, 0L)]
    [InlineData(4, null, CellChangeOrigins.UserEdit, 0L)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task A_typed_number_a_later_emptying_seems_to_remove_is_counted(int hoursAgo, string? value, string origin, long expected)
    {
        var (db, doc) = await ArrangeAsync();
        await using var context = db;
        if (hoursAgo > 3)
        {
            await JournalAsync(db, doc, doc.ColumnDefIds[2], origin, value, hoursAgo);
        }

        await JournalAsync(db, doc, doc.ColumnDefIds[1], CellChangeOrigins.UserEdit, "42", hoursAgo: 3);
        if (hoursAgo < 3)
        {
            await JournalAsync(db, doc, doc.ColumnDefIds[2], origin, value, hoursAgo);
        }

        Assert.Equal(expected, await CountAsync(db, doc));
    }

    /// <summary>The entry in doubt says that a person emptied the cell, or that the source wrote: no typed number is at risk.</summary>
    [Theory]
    [InlineData(CellChangeOrigins.UserEdit, null)]
    [InlineData(Integration, "42")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task Only_a_typed_number_is_counted(string origin, string? value)
    {
        var (db, doc) = await ArrangeAsync();
        await using var context = db;
        await JournalAsync(db, doc, doc.ColumnDefIds[2], origin, value, hoursAgo: 3);

        Assert.Equal(0L, await CountAsync(db, doc));
    }

    /// <summary>The months go to a column each, and an interrupted move has put this number into one of them.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task A_number_that_already_stands_in_the_column_of_its_month_is_counted()
    {
        var (db, doc) = await ArrangeAsync();
        await using var context = db;
        var source = doc.ColumnDefIds[2];
        await JournalAsync(db, doc, source, CellChangeOrigins.UserEdit, "42", hoursAgo: 3);

        var numbers = await new DocumentVersionMigrationStore(db).CountTypedNumbersInDoubtAsync(
            doc.ProjectId, 0,
            [new TypedNumberEntry(source, source, doc.ColumnDefIds[0], InDoubt: true), new TypedNumberEntry(source, source, doc.ColumnDefIds[1], InDoubt: true)],
            [], yearTarget: false, CancellationToken.None);

        Assert.Equal(1L, numbers.GetValueOrDefault(source));
    }

    /// <summary>
    /// A server that keeps every table with months in columns once a year (<c>Collection:MonthColumnRouting</c>), and a version without the year layout. The
    /// cell is newly connected, a person typed its number in January, and February is submitted. The mark leaves the number of a column all months share
    /// as it is then, so the preview has to name it. A column of January is held by January alone, and the mark is set.
    /// </summary>
    /// <remarks>Mutation: look at the other months of the year only for a version with the year layout.</remarks>
    [Theory]
    [InlineData(true, false, 1L)]
    [InlineData(true, true, 0L)]
    [InlineData(false, false, 0L)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task A_number_is_named_when_another_month_of_its_year_is_submitted(bool allVersions, bool ofMonth, long expected)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 1);
        await builder.AddPeriodAsync(doc, new PeriodKey(202602));
        await using var db = builder.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == doc.TableDefId && c.IsMonthColumn == ofMonth).OrderByDescending(c => c.Id)
            .Select(c => c.Id).FirstAsync();
        db.CellValues.Add(new CellValue(new CellAddress(doc.PeriodKey, doc.RowIds[0], column), doc.TableDefId, new CellValueData { ValueNumeric = 42m }));
        await db.SaveChangesAsync();
        await JournalAsync(db, doc, column, CellChangeOrigins.UserEdit, "42", hoursAgo: 3);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status) VALUES ({doc.DocumentId}, {doc.SheetDefId}, 202602, 1)
            """);
        var router = Substitute.For<IMonthColumnRouter>();
        router.AllVersions.Returns(allVersions);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(router).BuildServiceProvider();

        // By the container, as in the application: what the store needs, it asks for itself.
        var numbers = await ActivatorUtilities.CreateInstance<DocumentVersionMigrationStore>(services).CountTypedNumbersInDoubtAsync(
            doc.ProjectId, 0, [new TypedNumberEntry(column, column, column, InDoubt: false)],
            [new NewlyBoundCell(column, await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0), Month: null)], yearTarget: false, CancellationToken.None);

        Assert.Equal(expected, numbers.GetValueOrDefault(column));
    }

    /// <summary>
    /// The journal is divided by <c>ChangedAt datetime2(3)</c>. A variable of another precision is no key of the partition, and each look-up opens all of
    /// them: 98,400 pages instead of 5,135 for 100 documents.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task The_time_of_an_entry_has_the_type_of_the_journal()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var scale = await db.Database
            .SqlQuery<int>($"SELECT CAST(scale AS int) AS Value FROM sys.columns WHERE object_id = OBJECT_ID(N'aud.CellChange') AND name = N'ChangedAt'")
            .SingleAsync();

        var types = System.Text.RegularExpressions.Regex.Matches(DocumentVersionMigrationStore.TypedNumbersInDoubtSql, @"datetime2\(\d\)").Select(m => m.Value);
        Assert.Equal([$"datetime2({scale})"], types.Distinct());
    }

    private async Task<(EcrDbContext Db, TestDocument Doc)> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 3, rowCount: 1);
        var db = builder.CreateContext();
        db.CellValues.Add(new CellValue(
            new CellAddress(doc.PeriodKey, doc.RowIds[0], doc.ColumnDefIds[1]), doc.TableDefId, new CellValueData { ValueNumeric = 42m }));
        await db.SaveChangesAsync();
        return (db, doc);
    }

    private static async Task<long> CountAsync(EcrDbContext db, TestDocument doc)
    {
        var (cell, other) = (doc.ColumnDefIds[1], doc.ColumnDefIds[2]);
        var numbers = await new DocumentVersionMigrationStore(db).CountTypedNumbersInDoubtAsync(
            doc.ProjectId, 0, [new TypedNumberEntry(cell, cell, cell, InDoubt: false), new TypedNumberEntry(other, cell, cell, InDoubt: true)],
            [], yearTarget: false, CancellationToken.None);
        return numbers.GetValueOrDefault(cell);
    }

    private static async Task JournalAsync(EcrDbContext db, TestDocument doc, int column, string origin, string? value, int hoursAgo)
    {
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({DateTime.UtcNow.AddHours(-hoursAgo)}, {doc.PeriodKey.Value}, {doc.DocumentId}, {doc.RowIds[0]}, {rowKey}, {column}, N'1', {value},
                    {user}, {origin}, 0, 0)
            """);
    }
}
