// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Same.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The answer about a changed source for every way a month can stand: approved, approved in part, calculated apart, unknown.</summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    /// <summary>
    /// Documents asked together (the list) and each alone (the panel) are told the same, and what they are told is written here: a cheaper
    /// way to read it may not change it.
    /// </summary>
    /// <remarks>Not red before the repair of the price: it holds the old answer.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task Every_kind_of_month_gets_the_same_answer_in_the_list_and_alone()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        var sheet = w.World.Land.SheetDefId;
        var other = await SourceIssueWorld.AddSheetAsync(sql, w.World.Land);
        var changed = Approved.AddHours(2);
        var names = new Dictionary<long, string> { [w.World.Land.DocumentId] = "whole" };
        var expected = new List<string> { "whole: month 3, approved +0, changed +2, state" };

        await ConsumerAsync("in part", "month 3, approved +0, changed +2, state", (sheet, Approved), (other, null));
        var apart = await ConsumerAsync("calculated apart", null, (sheet, Approved), (other, null));
        var oneApart = await ConsumerAsync("one of two apart", "month 3, approved +1, changed +2, state", (sheet, Approved), (other, Approved.AddHours(1)));
        var noRun = await ConsumerAsync("no run", "month 3, approved +0, changed +2, state", (sheet, Approved), (other, null));
        var elsewhere = await ConsumerAsync("results on the open sheet only", null, (sheet, Approved), (other, null));
        await ConsumerAsync("open", null, (sheet, null), (other, null));

        await ChangeAsync(w.World.Source.DocumentId, w.BoundColumnId, changed);
        await ChangeSourceRowAsync(w);
        await using (var db = sql.CreateContext())
        {
            var before = await db.CalculationRuns.Where(r => r.DocumentId == w.World.Land.DocumentId).Select(r => r.SourceStateJson).SingleAsync();
            var states = DocumentSourceIssues.WithSheets(before, await StatesAsync(db, w), [(sheet, null)]);
            await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET SourceStateJson = {states} WHERE DocumentId IN ({apart}, {oneApart})");
            await db.Database.ExecuteSqlAsync($"DELETE calc.CalculationRun WHERE DocumentId = {noRun}");

            var table = new TableDef(
                other, EcrCode.Create("OTHER_TABLE"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Other table" }), 1,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new Ecr.Domain.Entities.Documents.TableInstance(new PeriodKey(March), instance, elsewhere, table.Id, Approved));
            await db.SaveChangesAsync();
            await AddResultsAsync([elsewhere], from: 0, count: 2, table.Id);
        }

        Assert.Equal(expected, await AnswersAsync(together: false));
        Assert.Equal(expected, await AnswersAsync(together: true));
        Assert.Equal(expected.Select(e => e.Split(':')[0]).Order(), (await ListedAsync([.. names.Keys])).Keys.Select(d => names[d]).Order());

        async Task<long> ConsumerAsync(string name, string? answer, params (int SheetDefId, DateTime? ApprovedAt)[] sheets)
        {
            await using var db = sql.CreateContext();
            var document = await AddConsumerAsync(db, w);
            foreach (var (sheetDefId, approvedAt) in sheets)
            {
                await SourceIssueWorld.AddStateAsync(sql, document, sheetDefId, March, Approved.AddHours(-1), approvedAt);
            }

            names[document] = name;
            if (answer is not null)
            {
                expected.Add($"{name}: {answer}");
            }

            return document;
        }

        async Task<List<string>> AnswersAsync(bool together)
        {
            await using var db = sql.CreateContext();
            var graph = DependencyGraphTestKit.Provider(db);
            var shared = new DocumentSourceIssues(db, graph);
            if (together)
            {
                await shared.PrepareAsync(Asked(names.Keys), CancellationToken.None);
            }

            var answers = new List<string>();
            foreach (var (document, name) in names.OrderBy(n => n.Key))
            {
                var found = await (together ? shared : new DocumentSourceIssues(db, graph)).ListAsync(document, [March], CancellationToken.None);
                answers.AddRange(found.Select(f =>
                    $"{name}: month {f.Row.MonthNumber}, approved {Hours(f.Row.ApprovedAt)}, changed {Hours(f.Row.SourceChangedAt)}, "
                    + (f.StateId is null ? "no state" : "state")));
            }

            return answers;
        }

        // Which sheets a row is about; null: the month as a whole.
        await using (var db = sql.CreateContext())
        {
            var issues = new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db));
            var sheets = new Dictionary<string, IReadOnlyList<int>?>();
            foreach (var (document, name) in names)
            {
                foreach (var finding in await issues.ListAsync(document, [March], CancellationToken.None))
                {
                    sheets.Add(name, finding.Sheets?.Select(s => s.SheetDefId).ToList());
                }
            }

            Assert.Null(sheets["whole"]);
            Assert.Equal([sheet], sheets["in part"]);
            Assert.Equal([other], sheets["one of two apart"]);
            Assert.Equal([sheet], sheets["no run"]);
        }

        static string Hours(DateTime? at) => at is { } moment ? $"+{(moment - Approved).TotalHours:0}" : "unknown";
    }
}
