// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Planned.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F268: the approved months of a reading document that a move of its source marks, told before it and found after it.</summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    /// <summary>
    /// The move gives the rows of the template other ids, so the state of the source is another one although no number changed. A page without such a row and
    /// without a formula is left alone, and so is a month before the move.
    /// </summary>
    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(false, 0, false)]
    [InlineData(true, March + 1, false)]
    [Trait("Finding", "F268")]
    public async Task The_forecast_names_the_approved_reader_that_the_move_of_its_source_marks(bool ofTemplate, int from, bool marked)
    {
        var w = await ArrangeAsync();
        await AddRowAsync(w, ofTemplate);
        await ApproveLandAsync(w);
        Assert.Empty(await ListAsync(w.World.Land.DocumentId));

        var planned = await PlannedAsync(w, from);
        await MoveRowsAsync(w, from);

        await using var db = sql.CreateContext();
        var sheet = await db.SheetDefs.Where(s => s.Id == w.World.Land.SheetDefId).Select(s => s.Code).SingleAsync();
        Assert.Equal(marked ? [new ApprovedMonthToMark(w.World.Land.DocumentId, sheet, March)] : [], planned);
        Assert.Equal(planned.Select(m => m.PeriodKey), (await ListAsync(w.World.Land.DocumentId)).Select(i => i.PeriodKey));
    }

    /// <summary>
    /// A copy of the sheet is approved on its own, beside an original that is approved or was returned: the list names what will be marked, a copy with its
    /// number, and never an open one.
    /// </summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [Trait("Finding", "F268")]
    [Trait("Requirement", "sweep-B-1")]
    public async Task The_forecast_names_an_approved_copy_beside_its_original(bool originalApproved, bool copyApproved, bool marked)
    {
        var w = await ArrangeAsync();
        var land = w.World.Land;
        await AddRowAsync(w, ofTemplate: true);
        var original = await ApproveLandAsync(w);
        await SourceIssueWorld.AddCopyStateAsync(
            sql, land.DocumentId, land.SheetDefId, March, Approved.AddHours(-1), copyApproved ? Approved : null);
        if (!originalApproved)
        {
            await SourceIssueWorld.ReopenAsync(sql, original, Approved.AddHours(1));
        }

        var planned = await PlannedAsync(w, from: 0);
        await MoveRowsAsync(w, from: 0);

        await using var db = sql.CreateContext();
        var sheet = await db.SheetDefs.Where(s => s.Id == land.SheetDefId).Select(s => s.Code).SingleAsync();
        List<string> expected = [.. originalApproved ? [sheet] : Array.Empty<string>(), .. copyApproved ? [$"{sheet} (2)"] : Array.Empty<string>()];
        Assert.Equal(expected.Select(s => new ApprovedMonthToMark(land.DocumentId, s, March)), planned.OrderBy(m => m.SheetCode, StringComparer.Ordinal));
        int[] months = marked ? [March] : [];
        Assert.Equal(months, (await ListAsync(land.DocumentId)).Select(i => i.PeriodKey).ToArray());
    }

    /// <summary>A reader that is not approved gets no mark: its month is calculated again.</summary>
    [Fact]
    [Trait("Finding", "F268")]
    public async Task The_forecast_leaves_out_a_reader_that_is_not_approved()
    {
        var w = await ArrangeAsync();
        await AddRowAsync(w, ofTemplate: true);

        Assert.Empty(await PlannedAsync(w, from: 0));
    }

    private async Task<IReadOnlyList<ApprovedMonthToMark>> PlannedAsync(AnyWorld w, int from)
    {
        await using var db = sql.CreateContext();
        var version = w.World.Source.TemplateVersionId;
        return await new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db)).PlannedAsync(
            new ApprovedMarkQuestion(
                w.World.Source.ProjectId, version, version, [March], from, [], [], new Dictionary<int, int>(), new Dictionary<int, int>())
            {
                TemplateId = w.World.Source.TemplateId,
            },
            await ApprovedReadsMark.ApprovedOfProjectAsync(db, w.World.Source.ProjectId, CancellationToken.None),
            CancellationToken.None);
    }

    /// <summary>What a move does to the rows of the template (<c>DocumentVersionMigrationStore</c>): their definition gets another id.</summary>
    private async Task MoveRowsAsync(AnyWorld w, int from)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE r SET RowDefId = r.RowDefId
               FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              WHERE i.DocumentId = {w.World.Source.DocumentId} AND r.RowDefId IS NOT NULL AND r.PeriodKey >= {from}
             """);
    }

    private async Task AddRowAsync(AnyWorld w, bool ofTemplate)
    {
        await using var db = sql.CreateContext();
        var stream = await db.TableDefs.SingleAsync(t => t.SheetDefId == w.World.Source.SheetDefId && t.Code == "FG_Internal");
        int? definition = null;
        if (ofTemplate)
        {
            var row = new RowDef(
                stream.Id, RowKey.Create("R1"), 1, new LocalizedText(new Dictionary<string, string> { ["en"] = "R1" }), RowKind.Item);
            db.RowDefs.Add(row);
            await db.SaveChangesAsync();
            definition = row.Id;
        }

        var instance = await db.TableInstances
            .Where(i => i.DocumentId == w.World.Source.DocumentId && i.TableDefId == stream.Id && i.PeriodKeyValue == March).Select(i => i.Id).SingleAsync();
        var id = (await db.Database.SqlQuery<long>($"SELECT NEXT VALUE FOR doc.TableRowSeq AS Value").ToListAsync())[0];
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
             VALUES ({March}, {id}, {instance}, N'R1', {definition}, 1, 0, 0, SYSUTCDATETIME())
             """);
    }
}
