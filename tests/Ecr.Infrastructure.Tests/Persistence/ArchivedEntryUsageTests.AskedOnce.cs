// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedEntryUsageTests.AskedOnce.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class ArchivedEntryUsageTests
{
    /// <summary>
    /// The archive has no index by entry: each question scans the compressed column of all its cells. So the page of a permit takes the number of
    /// the places and the places from one question, and the fill of a table asks once whose the month is.
    /// </summary>
    /// <remarks>Mutation: list the places with a second statement, or ask <c>ArchivedDocumentMonth.Question</c> in both statements, or say of every month of
    /// the archive that it has late columns, or of none - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F40")]
    public async Task The_archive_is_asked_once_for_one_answer()
    {
        var used = await ArrangeAsync();
        var project = used.Document.ProjectId;
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {Period});
            EXEC arc.usp_ArchiveYear @ProjectId = {project}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};
            """);
        try
        {
            var found = new List<string>();
            foreach (var (name, permit) in new[] { ("cell", used.InCell), ("part", used.InPart) })
            {
                var asked = await CommandsAsync(async context =>
                {
                    var page = await new PermitStore(context).FindUsagesAsync(permit, [project], null, 10, CancellationToken.None);
                    Assert.Equal(1, page.Usage.DocumentCount);
                });
                found.Add($"permit in a {name}: {asked.Count(c => c.Contains("arc.CellValue", StringComparison.Ordinal))}");
            }

            // A reader who sees a part of a document asks twice: for all places, then for the chosen ones. The archive is scanned again only for its own.
            IReadOnlyList<PermitPlace> places = [];
            await CommandsAsync(async context => places =
                (await new PermitStore(context).FindUsagesAsync(used.InCell, [project], null, 0, CancellationToken.None, withPlaces: true)).AllPlaces!.Places);
            Assert.True(Assert.Single(places).InArchive);
            foreach (var (name, chosen, lines) in new[] { ("archived", places[0], 1), ("live", places[0] with { InArchive = false }, 0) })
            {
                var asked = await CommandsAsync(async context => Assert.Equal(
                    lines, (await new PermitStore(context).FindUsagesAsync(used.InCell, [project], null, 10, CancellationToken.None, only: [chosen])).Usage.Items.Count));
                found.Add($"chosen {name} place: {asked.Count(c => c.Contains("arc.CellValue", StringComparison.Ordinal))}");
            }

            var fill = await CommandsAsync(async context => Assert.Single(
                await new TableFillStore(context).GetFillCountsAsync(used.Document.DocumentId, new PeriodKey(Period), [], CancellationToken.None)));
            found.Add($"fill of a table: {fill.Count(c => c.Contains("itg.ArchiveRun", StringComparison.Ordinal))}");

            Assert.Equal(["permit in a cell: 1", "permit in a part: 1", "chosen archived place: 1", "chosen live place: 0", "fill of a table: 1"], found);

            // The columns added after an approval are asked for only when there are some, and then they are found in the archive too.
            var approvedAt = new DateTime(2027, 7, 1, 9, 0, 0, DateTimeKind.Utc);
            var approval = new ApprovalState(used.Document.DocumentId, used.Document.SheetDefId, Period);
            approval.Submit(1, approvedAt);
            approval.Approve(1, approvedAt);
            db.ApprovalStates.Add(approval);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId) VALUES ({approval.Id}, {used.Document.ColumnDefIds[1]})");
            var table = Assert.Single(await new TableFillStore(db).GetFillCountsAsync(
                used.Document.DocumentId, new PeriodKey(Period), [], CancellationToken.None));
            Assert.Equal([used.Document.ColumnDefIds[1]], table.LeftOutColumns);
        }
        finally
        {
            await db.Database.ExecuteSqlAsync(
                $"EXEC arc.usp_RestoreYear @ProjectId = {project}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};");
        }
    }

    private async Task<List<string>> CommandsAsync(Func<EcrDbContext, Task> ask)
    {
        var recorder = new TextRecorder();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options);
        await ask(db);
        return recorder.Texts;
    }

    private sealed class TextRecorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
