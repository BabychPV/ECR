// tests/Ecr.Infrastructure.Tests/Persistence/ReturnedSheetsCandidatesFirstTests.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-doc-open-slow-panel-reads F3: every page asks "what was returned to me". The version of each document and the sheets of that
/// version were worked out for every approval state before the person was looked at (463 ms and 20 000 reads on live for an empty
/// answer). Now the person's returned sheets are found first, and only they are checked.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-doc-open-slow-panel-reads")]
public sealed class ReturnedSheetsCandidatesFirstTests(SqlServerFixture sql)
{
    private const int Author = 5;
    private const int Approver = 6;
    private const int Stranger = 7;
    private static readonly DateTime Start = new(2099, 4, 1, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>A person without returned sheets: the composition of documents is not read at all.</summary>
    [Fact]
    public async Task Nothing_returned_to_the_person_reads_no_document_composition()
    {
        var s = await ArrangeAsync(1);
        await ReturnAsync(s, 1);
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);

        var found = await new ApprovalQueueStore(db).ListReturnedAsync(
            Stranger, [s.ProjectId], requireIncludedSheet: true, after: null, take: 50, participatedDocumentIds: [], CancellationToken.None);

        Assert.Empty(found);
        Assert.NotEmpty(recorder.Texts);
        Assert.DoesNotContain(recorder.Texts, t => t.Contains("[DocumentSheet]", StringComparison.Ordinal));
        Assert.DoesNotContain(recorder.Texts, t => t.Contains("fn_VersionOf", StringComparison.Ordinal));
    }

    /// <summary>
    /// The rows are the same as before for a person with restricted rights (only sheets that are in the document) and without
    /// restrictions: a returned original, a returned copy of a sheet, a sheet that was taken out of the document.
    /// </summary>
    /// <param name="restricted">Whether the sheet must be in the document.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Original_copy_and_a_sheet_taken_out(bool restricted)
    {
        var s = await ArrangeAsync(3);
        var copyId = await AddCopyAsync(s);
        var original = await ReturnAsync(s, 1);
        var copy = await ReturnAsync(s, 2, copyId);
        var takenOut = await ReturnAsync(s, 3, await AddCopyAsync(s, ordinal: 3, included: false));
        long[] all = [original, copy, takenOut];

        Assert.Equal(restricted ? [original, copy] : all, await FoundAsync(s, restricted));
        Assert.Equal(copyId, (await ListAsync(s, restricted, null, 50)).Single(r => r.StateId == copy).SheetCopyId);

        await using (var db = sql.CreateContext())
        {
            await db.DocumentSheets.Where(x => x.DocumentId == s.DocumentId && x.CopyOfId == null)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.IsIncluded, false));
        }

        Assert.Equal(restricted ? [copy] : all, await FoundAsync(s, restricted));
    }

    /// <summary>
    /// A page is full although sheets that are not in the document lie between the ones that are: no gap, no double, and the
    /// last page is short. Mutation: return the first portion as it is - red.
    /// </summary>
    [Fact]
    public async Task Pages_have_no_gap_and_no_double_when_checked_sheets_drop_out()
    {
        var s = await ArrangeAsync(9);
        var takenOut = await AddCopyAsync(s, included: false);
        var shown = new List<long>();
        for (var month = 1; month <= 9; month++)
        {
            // Months 1, 2, 3, 5 and 6 have a copy that was taken out of the document.
            if (month is 4 or >= 7)
            {
                shown.Add(await ReturnAsync(s, month));
            }
            else
            {
                await ReturnAsync(s, month, takenOut);
            }
        }

        var pages = new List<IReadOnlyList<long>>();
        ReturnedSheetsCursor? after = null;
        IReadOnlyList<ReturnedSheetCandidate> page;
        do
        {
            page = await ListAsync(s, restricted: true, after, take: 3);
            pages.Add([.. page.Select(r => r.StateId)]);
            after = page.Count == 0 ? after : new ReturnedSheetsCursor(page[^1].ReturnedAt.Ticks, page[^1].StateId);
        }
        while (page.Count == 3);

        Assert.Equal(shown, pages.SelectMany(p => p));
        Assert.Equal([3, 1], pages.Select(p => p.Count));
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>A document with its sheet in the composition and periods from January 2099.</summary>
    private async Task<TestDocument> ArrangeAsync(int months)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: Period(1));
        for (var month = 2; month <= months; month++)
        {
            await builder.AddPeriodInstanceAsync(document, new PeriodKey(Period(month)));
        }

        await using var db = sql.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
        await db.SaveChangesAsync();
        return document;
    }

    private async Task<long> AddCopyAsync(TestDocument s, short ordinal = 2, bool included = true)
    {
        await using var db = sql.CreateContext();
        var original = await db.DocumentSheets.SingleAsync(x => x.DocumentId == s.DocumentId && x.CopyOfId == null);
        var copy = original.CreateCopy(ordinal);
        db.DocumentSheets.Add(copy);
        db.Entry(copy).Property(x => x.IsIncluded).CurrentValue = included;
        await db.SaveChangesAsync();
        return copy.Id;
    }

    /// <summary>The sheet of the month, submitted by the author and returned by the approver; later months were returned later.</summary>
    private async Task<long> ReturnAsync(TestDocument s, int month, long? sheetCopyId = null)
    {
        await using var db = sql.CreateContext();
        db.ApprovalStates.Add(Rejected(s, month, sheetCopyId, Start.AddHours(month)));
        await db.SaveChangesAsync();
        return await StateIdAsync(s, month);
    }

    private static ApprovalState Rejected(TestDocument s, int month, long? sheetCopyId, DateTime at)
    {
        var state = new ApprovalState(s.DocumentId, s.SheetDefId, Period(month), sheetCopyId);
        state.Submit(Author, at.AddMinutes(-10));
        state.Reject(Approver, "Synthetic reason", at);
        return state;
    }

    private async Task<long> StateIdAsync(TestDocument s, int month)
    {
        await using var db = sql.CreateContext();
        return await db.ApprovalStates.Where(a => a.DocumentId == s.DocumentId && a.PeriodKey == Period(month)).Select(a => a.Id).SingleAsync();
    }

    private async Task<IReadOnlyList<ReturnedSheetCandidate>> ListAsync(TestDocument s, bool restricted, ReturnedSheetsCursor? after, int take)
    {
        await using var db = sql.CreateContext();
        return await new ApprovalQueueStore(db).ListReturnedAsync(
            Author, [s.ProjectId], restricted, after, take, participatedDocumentIds: [], CancellationToken.None);
    }

    private async Task<IEnumerable<long>> FoundAsync(TestDocument s, bool restricted)
        => (await ListAsync(s, restricted, null, 50)).Select(r => r.StateId);

    private static int Period(int month) => 209900 + month;

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            Texts.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
