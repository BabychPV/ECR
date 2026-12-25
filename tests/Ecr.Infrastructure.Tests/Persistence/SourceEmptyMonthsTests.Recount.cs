// tests/Ecr.Infrastructure.Tests/Persistence/SourceEmptyMonthsTests.Recount.cs
using Ecr.Application.Common;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The source changes after the check of the document: the list counts what the Issues panel shows now, and does not say «at least»
/// until somebody checks the document again.
/// </summary>
public sealed partial class SourceEmptyMonthsTests
{
    [Theory]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    [InlineData(Gas, ISourceIssueReader.SourceMonthEmpty)]
    [InlineData("Diesel - Дизель", ISourceIssueReader.SourceStreamAmbiguous)]
    public async Task List_counts_the_empty_month_anew_when_the_source_has_changed_since_the_check(string fuel, string kind)
    {
        var w = await ArrangeAsync(new Options
        {
            Fuel = fuel, AmbiguousMapping = kind == ISourceIssueReader.SourceStreamAmbiguous, H2S = 1m,
        });
        var land = w.World.Land.DocumentId;
        await SaveOwnCheckAsync(w);
        Assert.Empty(await ListAsync(w));
        Assert.Equal(new DocumentIssueCount(0, 0), (await CountsAsync(w, [land]))[land]);

        await SetSourceAsync(w, 0m);
        Assert.Equal(kind, Assert.Single(await ListAsync(w)).Kind);
        Assert.Equal(new DocumentIssueCount(0, 1), (await CountsAsync(w, [land]))[land]);

        // The check that has it, and the source is filled again: nothing is left of what the check counted.
        await SaveOwnCheckAsync(w);
        await SetSourceAsync(w, 2m);
        Assert.Empty(await ListAsync(w));
        Assert.Equal(new DocumentIssueCount(0, 0), (await CountsAsync(w, [land]))[land]);
    }

    /// <summary>Nothing is known about the source in a check of an earlier version: the list says «at least», as it did.</summary>
    [Fact]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    public async Task List_still_says_at_least_for_a_check_that_does_not_tell_what_it_counted()
    {
        var w = await ArrangeAsync(new Options { H2S = 1m });
        await SaveCheckAsync(w, minute: 1, withNote: true);
        await SetSourceAsync(w, 0m);

        var land = w.World.Land.DocumentId;
        Assert.Equal(new DocumentIssueCount(0, 0, AtLeast: true), (await CountsAsync(w, [land]))[land]);
    }

    /// <summary>
    /// A page of the screen is counted anew with the commands of one document; what is over a page keeps «at least», and its number is
    /// that of its check.
    /// </summary>
    /// <remarks>MUTATION: MaxDocuments 51, or a command per document - red.</remarks>
    [Fact]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    public async Task Fifty_documents_are_counted_anew_with_the_commands_of_one()
    {
        var w = await ArrangeAsync(new Options { H2S = 1m });
        await SaveOwnCheckAsync(w);
        var documents = new List<long> { w.World.Land.DocumentId };
        documents.AddRange(await CopyLandAsync(w, 50));
        await SetSourceAsync(w, 0m);

        await CommandsAsync(w, documents[..2]); // compiles the queries
        var one = await CommandsAsync(w, documents[..1]);
        var page = await CommandsAsync(w, documents[..50]);
        var over = await CommandsAsync(w, documents);

        Assert.All(page.Counts.Values, c => Assert.Equal(new DocumentIssueCount(0, 1), c));
        Assert.Equal(50, page.Counts.Count);
        Assert.Equal((one.Commands, one.Commands), (page.Commands, over.Commands));
        Assert.Equal(50, over.Counts.Values.Count(c => c == new DocumentIssueCount(0, 1)));
        Assert.Equal(new DocumentIssueCount(0, 0, AtLeast: true), Assert.Single(over.Counts.Values, c => c.AtLeast));
    }

    /// <summary>The page itself, from the consumer on: 1 and 10 documents, every one counted anew, cost the same commands.</summary>
    [Fact]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    public async Task Page_of_ten_documents_counted_anew_costs_the_commands_of_a_page_of_one()
    {
        var w = await ArrangeAsync(new Options { H2S = 1m });
        await SaveOwnCheckAsync(w);
        await CopyLandAsync(w, 12);
        await SetSourceAsync(w, 0m);

        await PageAsync(2); // compiles the queries
        var one = await PageAsync(1);
        var ten = await PageAsync(10);

        Assert.Equal(one.Commands, ten.Commands);
        Assert.Equal((1, 10), (one.Exact, ten.Exact));

        async Task<(int Exact, int Commands)> PageAsync(int size)
        {
            var counter = new DbCommandCounter();
            await using var db = sql.CreateContext(counter);
            var project = w.World.Land.ProjectId;
            var store = new DocumentStore(db, graph: w.Graph(db), recount: Notes(db, w).Recount);
            await w.Graph(db).GetAsync(CancellationToken.None);
            counter.Tally.Reset();
            var page = await store.ListAsync(
                project, new PeriodKeyFilter(March), new DocumentListFilter(null, null), new CursorRequest(size, Cursor.Encode(w.World.Land.DocumentId - 1)), [project], CancellationToken.None);
            return (page.Items.Count(i => i.WarningCount == 1 && i.IssuesAtLeast != true), counter.Tally.Snapshot().Total);
        }
    }

    /// <summary>What a check of the document saves, all of it: the note about the source and what the check found about it.</summary>
    private async Task SaveOwnCheckAsync(EmptyWorld w)
    {
        await using var db = sql.CreateContext();
        var note = await Gate(db, w).CheckNoteAsync(w.World.Land.DocumentId, March, CancellationToken.None);
        Assert.NotNull(note);
        await new ValidationResultStore(db).SaveAsync(
            new ValidationSummary(w.World.Land.DocumentId, March, DateTime.UtcNow, 0, 0, 0, "[]")
            {
                IssueCounts = CheckIssueCounts.Of([], new Dictionary<int, int>(), note),
            },
            CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private static DocumentSourceNotes Notes(EcrDbContext db, EmptyWorld w)
    {
        var graph = w.Graph(db);
        return new(db, graph, mentions: null)
        {
            Recount = new SourceNotesRecount(db, graph, new SourceEmptyMonths(db, graph, Results(), cache: null)),
        };
    }

    private async Task<IReadOnlyDictionary<long, DocumentIssueCount>> CountsAsync(EmptyWorld w, IReadOnlyCollection<long> documents)
    {
        await using var db = sql.CreateContext();
        return await DocumentIssueCounts.OfDocumentsAsync(
            db, exclusion: null, Notes(db, w), documents, IssueMonths.Month(March), CancellationToken.None);
    }

    private async Task<(IReadOnlyDictionary<long, DocumentIssueCount> Counts, int Commands)> CommandsAsync(
        EmptyWorld w, IReadOnlyCollection<long> documents)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        var notes = Notes(db, w);
        await w.Graph(db).GetAsync(CancellationToken.None);
        counter.Tally.Reset();
        var counts = await DocumentIssueCounts.OfDocumentsAsync(
            db, exclusion: null, notes, documents, IssueMonths.Month(March), CancellationToken.None);
        return (counts, counter.Tally.Snapshot().Total);
    }

    /// <summary>Somebody enters another number into the first row of the month of the source.</summary>
    private async Task SetSourceAsync(EmptyWorld w, decimal value)
    {
        await using var db = sql.CreateContext();
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE c SET ValueNumeric = {value}
              FROM doc.CellValue c
              JOIN doc.TableRow r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.TableDefId = {w.StreamTableId} AND r.RowKey = N'H2S';
            UPDATE r SET IsDeleted = r.IsDeleted
              FROM doc.TableRow r
              JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.TableDefId = {w.StreamTableId};
            """);
        Assert.True(changed > 1);
    }

    /// <summary>Documents like the first one: its row, cells, run, result and the check of its month.</summary>
    private async Task<List<long>> CopyLandAsync(EmptyWorld w, int count)
    {
        var land = w.World.Land;
        var key = new PeriodKey(March);
        await using var db = sql.CreateContext();
        var template = await db.Documents.Where(d => d.Id == land.DocumentId).Select(d => d.TemplateId).SingleAsync();
        var cells = await db.CellValues.AsNoTracking().Where(c => c.PeriodKeyValue == March && c.TableRowId == land.RowIds[0]).ToListAsync();
        var result = await db.CalculationResults.AsNoTracking().SingleAsync(r => r.PeriodKey == March && r.DocumentId == land.DocumentId);
        var check = await db.ValidationResults.AsNoTracking().Where(v => v.DocumentId == land.DocumentId).OrderByDescending(v => v.RunAt).FirstAsync();

        var documents = Enumerable.Range(0, count).Select(_ => new Document(land.ProjectId, $"D{Guid.NewGuid():N}"[..20], 1, Stamp)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync();
        var ids = documents.ConvertAll(d => d.Id);
        await db.Documents.Where(d => ids.Contains(d.Id)).ExecuteUpdateAsync(s => s.SetProperty(d => d.TemplateId, template));

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", count, CancellationToken.None);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", count, CancellationToken.None);
        var number = await loader.ReserveIdsAsync("calc.CalculationResultSeq", count, CancellationToken.None);
        var runs = ids.ConvertAll(d => new CalculationRun(land.ProjectId, March, triggeredByUserId: 1, Stamp, d));
        db.TableInstances.AddRange(ids.Select((d, i) => new TableInstance(key, instance + i, d, land.TableDefId, Stamp)));
        db.TableRows.AddRange(ids.Select((_, i) => new TableRow(key, row + i, instance + i, RowKey.Create(w.RowKey), 1, Stamp)));
        db.CalculationRuns.AddRange(runs);
        await db.SaveChangesAsync();
        runs.ForEach(r => r.Complete(CalculationRun.CurrentStatus, Stamp, null, null));
        for (var i = 0; i < count; i++)
        {
            db.CellValues.AddRange(cells.Select(c => new CellValue(
                new CellAddress(key, row + i, c.ColumnDefId), land.TableDefId,
                new CellValueData { ValueString = c.ValueString, ValueNumeric = c.ValueNumeric, ValueRegistryEntryId = c.ValueRegistryEntryId })));
            var copy = new CalculationResult(runs[i].Id, result.MethodologyVersionId, March, ids[i], w.RowKey, result.OutputCode, 0m, result.UnitId);
            typeof(Ecr.Domain.Abstractions.Entity<long>).GetProperty("Id")!.SetValue(copy, number + i);
            copy.SetTable(instance + i);
            db.CalculationResults.Add(copy);
            var text = check.MessagesJson.Replace($"\"run\":{result.CalculationRunId}}}", $"\"run\":{runs[i].Id}}}", StringComparison.Ordinal);
            Assert.NotEqual(check.MessagesJson, text);
            db.ValidationResults.Add(new Ecr.Domain.Entities.Workflow.ValidationResult(ids[i], March, check.RunAt, 0, 0, 0, text));
        }

        await db.SaveChangesAsync();
        return ids;
    }
}
