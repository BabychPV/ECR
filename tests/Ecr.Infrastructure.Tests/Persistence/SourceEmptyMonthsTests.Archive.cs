using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F313: the note "the source of this month is empty" is about numbers that were calculated and approved; moving the month to the archive does not
/// change them, so it does not take the note away either.
/// </summary>
public sealed partial class SourceEmptyMonthsTests
{
    private static readonly int[] Borders = [March, March + 1];

    [Theory]
    [Trait("Requirement", "F313")]
    [InlineData(TemplateLayout.PerMonthCopies, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, false)]
    [InlineData(TemplateLayout.PerMonthCopies, true)]
    public async Task An_archived_month_keeps_the_note(TemplateLayout layout, bool fuelAsLookup)
    {
        var w = await ArrangeAsync(new Options { Layout = layout, FuelAsLookup = fuelAsLookup });
        var before = Assert.Single(await ListAsync(w));

        await WhileArchivedAsync(w, async () =>
        {
            var after = Assert.Single(await ListAsync(w));

            Assert.Equal((before.PeriodKey, before.MonthNumber, before.SourceDocumentId), (after.PeriodKey, after.MonthNumber, after.SourceDocumentId));
            var (was, now) = (Assert.Single(before.Rows), Assert.Single(after.Rows));
            Assert.Equal((was.TableDefId, was.RowKey, was.SheetCopyId), (now.TableDefId, now.RowKey, now.SheetCopyId));
            Assert.Equal(was.Streams, now.Streams);
        });
    }

    /// <summary>Moves March to the archive, does the work and brings the month back.</summary>
    private async Task WhileArchivedAsync(EmptyWorld w, Func<Task> work)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        var project = await db.Documents.Where(d => d.Id == w.World.Land.DocumentId).Select(d => d.ProjectId).SingleAsync();
        var closed = await db.Database.SqlQuery<int>($"""
            SELECT p.Id AS Value FROM doc.Project AS p WHERE p.Status <> 4 AND p.Id IN (SELECT x.ProjectId FROM doc.Period AS x WHERE x.PeriodKey = {March})
            """).ToListAsync();
        var ids = string.Join(',', closed);
        try
        {
            // The year of these tests has no partitions, and only whole ones are moved.
            await db.Database.ExecuteSqlRawAsync(string.Concat(Borders.Select(b =>
                $"ALTER PARTITION SCHEME ps_ByPeriodKey NEXT USED [DATA_HOT]; ALTER PARTITION FUNCTION pf_ByPeriodKey() SPLIT RANGE ({b}); ")));
            await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id IN (SELECT CAST(value AS int) FROM STRING_SPLIT({ids}, ','))");
            await db.Database.ExecuteSqlAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {project}, @PartOfYear = 1, @FromPeriodKey = {March}, @ToPeriodKey = {March}");
            Assert.False(await db.TableInstances.AnyAsync(i => i.DocumentId == w.World.Land.DocumentId && i.PeriodKeyValue == March));

            await work();
        }
        finally
        {
            if (!await db.TableInstances.AnyAsync(i => i.DocumentId == w.World.Land.DocumentId && i.PeriodKeyValue == March))
            {
                await db.Database.ExecuteSqlAsync($"EXEC arc.usp_RestoreYear @ProjectId = {project}, @PartOfYear = 1, @FromPeriodKey = {March}, @ToPeriodKey = {March}");
            }

            await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.Project SET Status = 1, ClosedAt = NULL WHERE Id IN (SELECT CAST(value AS int) FROM STRING_SPLIT({ids}, ','))");

            // Others count the partitions and add new ones after the last.
            await db.Database.ExecuteSqlRawAsync(string.Concat(Borders.Select(b => $"""
                IF EXISTS (SELECT 1 FROM sys.partition_range_values AS v JOIN sys.partition_functions AS f ON f.function_id = v.function_id
                            WHERE f.name = N'pf_ByPeriodKey' AND CAST(v.value AS int) = {b})
                    ALTER PARTITION FUNCTION pf_ByPeriodKey() MERGE RANGE ({b});

                """)));
        }
    }
}
