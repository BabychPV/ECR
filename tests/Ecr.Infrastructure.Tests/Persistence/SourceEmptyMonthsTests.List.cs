// tests/Ecr.Infrastructure.Tests/Persistence/SourceEmptyMonthsTests.List.cs
using Ecr.Application.Common;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// doc-list-source-issue-kinds: a month of the source without data is counted in the document list as in the Issues panel, from the
/// check of the document. When the source or the results are newer than that check, the number is «at least», never a wrong exact one.
/// </summary>
public sealed partial class SourceEmptyMonthsTests
{
    [Theory]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    [InlineData(Gas, ISourceIssueReader.SourceMonthEmpty)]
    [InlineData("Diesel - Дизель", ISourceIssueReader.SourceStreamAmbiguous)]
    public async Task List_counts_the_empty_month_of_the_source_until_something_changes(string fuel, string kind)
    {
        var w = await ArrangeAsync(new Options
        {
            Fuel = fuel, AmbiguousMapping = kind == ISourceIssueReader.SourceStreamAmbiguous,
        });
        Assert.Equal(kind, Assert.Single(await ListAsync(w)).Kind);
        Assert.Null(await RowAsync(w, year: false));

        // A check that knows nothing about the source, as all checks before this change.
        await SaveCheckAsync(w, minute: 1, withNote: false);
        Assert.Equal((0, true, 0), await RowAsync(w, year: false));

        // The first version of the saved counts: the gate about the source in it is not counted, it is read live.
        await using (var db = sql.CreateContext())
        {
            const string gate = "{\"Severity\":2,\"RuleCode\":\"ECR-SUB-4221\",\"TableDefId\":0,\"MessageKey\":\"err.ECR-SUB-4221.sourceMonthNotApproved\"}";
            const string head = "{\"IssueCounts\":{\"rows\":16,\"sheets\":[{\"s\":0,\"e\":1,\"w\":0,\"ie\":0,\"iw\":0}]}},{\"IssueRows\":[]}";
            db.ValidationResults.Add(new Ecr.Domain.Entities.Workflow.ValidationResult(
                w.World.Land.DocumentId, March, Stamp.AddSeconds(90), 1, 0, 0, $"[{head},{gate}]"));
            await db.SaveChangesAsync();
        }

        Assert.Equal((0, true, 0), await RowAsync(w, year: false));

        await SaveCheckAsync(w, minute: 2, withNote: true);
        Assert.Equal((1, false, 1), await RowAsync(w, year: false));
        Assert.Equal((1, false, 1), await RowAsync(w, year: true));

        // Somebody edits the month of the source; the check of the document has not run yet.
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE r SET IsDeleted = r.IsDeleted FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.TableDefId = {w.StreamTableId}");
        }

        Assert.Equal((1, true, 1), await RowAsync(w, year: false));

        await SaveCheckAsync(w, minute: 3, withNote: true);
        Assert.Equal((1, false, 1), await RowAsync(w, year: false));

        // The document is recalculated; the check that follows has not run yet.
        await using (var db = sql.CreateContext())
        {
            var run = new CalculationRun(w.World.Land.ProjectId, March, triggeredByUserId: 1, Stamp, w.World.Land.DocumentId);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            await db.CalculationRuns.Where(r => r.DocumentId == w.World.Land.DocumentId && r.Id != run.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Superseded"));
            run.Complete(CalculationRun.CurrentStatus, Stamp, null, null);
            await db.SaveChangesAsync();
        }

        Assert.Equal((1, true, 1), await RowAsync(w, year: true));
        await SaveCheckAsync(w, minute: 4, withNote: true);
        Assert.Equal((0, false, 0), await RowAsync(w, year: true));
    }

    private async Task SaveCheckAsync(EmptyWorld w, int minute, bool withNote)
    {
        await using var db = sql.CreateContext();
        var note = withNote ? await Gate(db, w).CheckNoteAsync(w.World.Land.DocumentId, March, CancellationToken.None) : null;
        Assert.Equal(withNote, note is not null);
        await new ValidationResultStore(db).SaveAsync(
            new ValidationSummary(w.World.Land.DocumentId, March, Stamp.AddMinutes(minute), 0, 0, 0, "[]")
            {
                IssueCounts = CheckIssueCounts.Of([], new Dictionary<int, int>()) with { Source = note },
            },
            CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private async Task<(int Issues, bool AtLeast, int WithIssues)?> RowAsync(EmptyWorld w, bool year)
    {
        await using var db = sql.CreateContext();
        var graph = w.Graph(db);
        var project = w.World.Land.ProjectId;
        var page = await new DocumentStore(db, graph: graph).ListAsync(
            project, new PeriodKeyFilter(year ? null : March), new DocumentListFilter(null, null, Year: year ? Year : null),
            new CursorRequest(200), [project], CancellationToken.None);
        var row = page.Items.Single(i => i.Id == w.World.Land.DocumentId);
        var summary = new DocumentListSummaryStore(db, graph: graph);
        var counts = year
            ? await summary.SummarizeYearAsync(project, Year, [project], restrictions: null, currentUserId: null, CancellationToken.None)
            : await summary.SummarizeAsync(project, March, [project], restrictions: null, currentUserId: null, CancellationToken.None);
        return row.ErrorCount is { } errors ? (errors + row.WarningCount!.Value, row.IssuesAtLeast == true, counts.WithIssues) : null;
    }
}
