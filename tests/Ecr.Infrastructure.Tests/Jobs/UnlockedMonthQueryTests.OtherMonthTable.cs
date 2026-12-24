// tests/Ecr.Infrastructure.Tests/Jobs/UnlockedMonthQueryTests.OtherMonthTable.cs
using Ecr.Application.Documents;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-out-of-date-marks: a mark that is not written is the error the marks are there to close.</summary>
public sealed partial class UnlockedMonthQueryTests
{
    /// <summary>
    /// A year template may have no table of the sheet in a month that was calculated. The sheet is marked all the same, by its table of
    /// another month of the year; a month that has its own table keeps it. Mutation: the entry of the leftovers is dropped - the first
    /// month has no entry.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-out-of-date-marks")]
    public async Task A_calculated_month_without_a_table_of_the_sheet_is_marked_by_a_table_of_another_month()
    {
        var chain = await BuildAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await AddMonthsAsync(db, chain);
        var ids = await AddDocumentsAsync(db, chain, 2);
        var first = ids[0];
        var second = ids[1];

        // The first document has a table only in January, the second in all four months.
        var seq = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(Months[0]), seq, first, chain.TableDefId, Created));
        await db.SaveChangesAsync();
        await AddInstancesAsync(db, [(second, chain.TableDefId, false)]);
        foreach (var id in new[] { first, second })
        {
            AddRun(db, chain.ProjectId, Months[1], id, Older, "doc", current: true);
        }

        await db.SaveChangesAsync();

        var clock = Substitute.For<IClock>();
        _ = clock.UtcNow.Returns(Newer);
        var marked = await OutOfDateMarks.MarkAsync(
            db, clock, chain.ProjectId,
            [new OutOfDateMarks.SheetMonth(first, Months[1], chain.SheetDefId), new OutOfDateMarks.SheetMonth(second, Months[1], chain.SheetDefId)],
            CellChangeOrigins.SheetReturned, CancellationToken.None);

        var rows = await db.Database.SqlQuery<MarkRow>($"""
            SELECT DocumentId, PeriodKey, TableDefId FROM aud.RowChange
             WHERE Origin = {CellChangeOrigins.SheetReturned} AND DocumentId IN ({first}, {second})
            """).ToListAsync();
        Assert.True(marked == 2, $"expected one entry for each of the two documents, written {marked}");
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(Months[1], r.PeriodKey));
        Assert.All(rows, r => Assert.Equal(chain.TableDefId, r.TableDefId));
        Assert.Equal([first, second], rows.Select(r => r.DocumentId).Order());
    }

    private sealed record MarkRow(long DocumentId, int PeriodKey, int TableDefId);
}
