// src/Ecr.Infrastructure/Persistence/DocumentIssueCounts.cs
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Issues of one document over the requested months.</summary>
/// <param name="Errors">Issues that block submission.</param>
/// <param name="Warnings">The other issues.</param>
/// <param name="AtLeast">There may be more: a month was not checked since its source document or its results changed.</param>
internal readonly record struct DocumentIssueCount(int Errors, int Warnings, bool AtLeast = false)
{
    /// <summary>What the Issues panel shows as «Whole document».</summary>
    public int Total => Errors + Warnings;
}

/// <summary>
/// fx-doc-list-year-issue-counts: the ONE number «issues of a document» for the document list (table and board) and for the
/// counter «With issues» above it, for a month and for a year. It counts what the Issues panel counts
/// (<c>documentIssuesModel.ts</c>); the number of a year is the sum of its months, with the numbers shared by the year counted once.
/// </summary>
/// <remarks>
/// <para>
/// Counted: findings of the latest saved check of each month, and the current calculation problems: formula errors, rows a
/// methodology did not calculate, failed calculation steps. The rules of the panel, repeated here:
/// </para>
/// <list type="bullet">
/// <item>a formula error is counted from <c>calc.FormulaError</c>, not again from the saved check; cells that only wait for
/// another cell are not counted while the cell with the error is there, else once per source cell;</item>
/// <item>a number of an approved month that would be another one today (<see cref="FormulaError.ApprovedCode"/>), or that it never had (<see cref="FormulaError.NotCalculatedCode"/>), or that all months share (<see cref="FormulaError.YearApprovedCode"/>), is a warning, one for each cell;</item>
/// <item>the short-lived gates of a check («recalculation is running») and the note «the check is out of date» are not issues;</item>
/// <item>rows skipped by the activity filter are not issues;</item>
/// <item>missing inputs of a submitted or approved sheet are not counted (P-1202-REQUIRED-SUBMITTED-NO-MARKS), and in the yearly
/// layout no finding of such a sheet;</item>
/// <item>a row with an empty required cell is counted once, as that cell; a failed step in a row with a formula error too;</item>
/// <item>a value of a source that waits for an approved month is one warning, unless a person has decided to leave the approved one;
/// one that did not come two days after the reopening too;</item>
/// <item>nothing of a sheet that is excluded from the document is counted.</item>
/// </list>
/// <para>
/// Issues of the source document come from <see cref="DocumentSourceNotes"/>, read once for the whole list: a month of the source that
/// is not approved, or no source at all, is counted as it is now; an empty or ambiguous month is counted by the check of the document
/// (<see cref="CheckSourceNote"/>). Where that check is older than the source or the results: <see cref="DocumentIssueCount.AtLeast"/>.
/// The list does not count these issues anew: that needs the results and cells of the documents and cost more commands than the rest of the page.
/// A source changed after the approval is not counted here: the list row marks it itself.
/// </para>
/// <para>
/// ⛔ No reader here: the number covers the whole document. A reader who does not see all of it gets no number
/// (<c>DocumentSheetVisibility.For</c>, and the same condition in <c>DocumentListSummaryStore</c>).
/// </para>
/// <para>
/// What each kind of issue adds here and in the panel stands in <c>issue-kinds.json</c>, which the tests of both read. Not counted here although the
/// panel shows them: notes about a number that was given all the same, calculations that read a retired field, and what has changed since the approval of a month.
/// </para>
/// <para>
/// One command for any number of documents, and the same number of commands for their sources. The findings themselves are not
/// read: a check is saved with its counts at the start of its text (<see cref="CheckIssueCounts"/>). Only a check saved before that, or with too many sheets for it, is counted from its findings.
/// </para>
/// </remarks>
internal static class DocumentIssueCounts
{
    /// <summary>
    /// The question itself is <c>doc.usp_DocumentIssueCounts</c> (<c>Sql/18-document-issue-counts.sql</c>), its only text. As a command it had 19 table
    /// variables, which the server made and dropped on every call: 5,700 pages read and 100 ms of processor time, also for no document at all.
    /// The program does not start without the procedure (<c>SchemaValidator</c>); an older program does not call it.
    /// </summary>
    internal const string Procedure = "doc.usp_DocumentIssueCounts";

    private const string Sql =
        $"EXEC {Procedure} @issueDocuments = @issueDocuments, @issueProjects = @issueProjects, @issueFrom = @issueFrom, @issueTo = @issueTo, "
        + "@issueCountsMarker = @issueCountsMarker, @issueSavedStart = @issueSavedStart, @issueApproved = @issueApproved, @issueNoteEnd = @issueNoteEnd, "
        + "@issueRowsMarker = @issueRowsMarker, @issueExact = @issueExact, @issueWriteWithin = @issueWriteWithin, "
        + "@issueShortLivedGates = @issueShortLivedGates, @issueSources = @issueSources";

    /// <summary>
    /// Issues of the given documents. A document that is not in the answer was never checked in these months and has no
    /// calculation problem: «not known», which is not zero.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="exclusion">Which rows a methodology leaves out; <c>null</c> - worked out over the same context.</param>
    /// <param name="sources">Notes about source documents; <c>null</c> (tests) — none.</param>
    /// <param name="documentIds">Documents of the page.</param>
    /// <param name="months">Month or year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyDictionary<long, DocumentIssueCount>> OfDocumentsAsync(
        EcrDbContext db, IRowExclusion? exclusion, DocumentSourceNotes? sources, IReadOnlyCollection<long> documentIds, IssueMonths months, CancellationToken ct)
        => documentIds.Count == 0
            ? new Dictionary<long, DocumentIssueCount>()
            : await ReadAsync(db, exclusion, sources, documentIds, projectIds: [], months, exact: true, ct).ConfigureAwait(false);

    /// <summary>
    /// Documents with at least one issue, as JSON for the summary query. Only documents of the reader's projects are counted; the finer
    /// limits (hidden sheets, a limited role) are applied by the summary query.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="exclusion">Which rows a methodology leaves out; <c>null</c> - worked out over the same context.</param>
    /// <param name="sources">Notes about source documents; <c>null</c> (tests) — none.</param>
    /// <param name="projectIds">Projects of the reader; <c>null</c> — all.</param>
    /// <param name="documentIds">Documents opened to the reader outside those projects.</param>
    /// <param name="months">Month or year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<string> WithIssuesJsonAsync(
        EcrDbContext db, IRowExclusion? exclusion, DocumentSourceNotes? sources, IReadOnlyCollection<int>? projectIds, IReadOnlyCollection<long> documentIds, IssueMonths months,
        CancellationToken ct)
        => JsonSerializer.Serialize(
            (await ReadAsync(db, exclusion, sources, documentIds, projectIds, months, exact: false, ct).ConfigureAwait(false))
                .Where(d => d.Value.Total > 0)
                .Select(d => d.Key)
                .Order());

    private static async Task<IReadOnlyDictionary<long, DocumentIssueCount>> ReadAsync(
        EcrDbContext db, IRowExclusion? exclusion, DocumentSourceNotes? sources, IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int>? projectIds, IssueMonths months,
        bool exact, CancellationToken ct)
    {
        IReadOnlyList<SourceNote> notes = sources is null
            ? []
            : await sources.OfListAsync(documentIds, projectIds, months, withState: exact, ct).ConfigureAwait(false);

        // Not composed (ToListAsync): a procedure cannot be a subquery.
        var rows = await db.Database
            .SqlQueryRaw<Row>(
                Sql,
                Text("@issueDocuments", JsonSerializer.Serialize(documentIds)),
                Text("@issueProjects", projectIds is null ? null : JsonSerializer.Serialize(projectIds)),
                new SqlParameter("@issueFrom", months.From),
                new SqlParameter("@issueTo", months.To),
                Text("@issueCountsMarker", CheckIssueCounts.CountsMarker),
                Text("@issueSavedStart", CheckIssueCounts.SavedStart),
                new SqlParameter("@issueApproved", (int)DocumentStatus.Approved),
                Text("@issueNoteEnd", "}"),
                Text("@issueRowsMarker", CheckIssueCounts.RowsMarker),
                new SqlParameter("@issueExact", exact),
                new SqlParameter("@issueWriteWithin", (int)Ecr.Application.Documents.Waiting.WaitingBlockers.WriteWithin.TotalSeconds),
                Text("@issueShortLivedGates", JsonSerializer.Serialize(CheckIssueCounts.LiveGateKeys)),
                Text("@issueSources", SourceNote.Json(notes)))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var counts = rows.Where(r => !r.HasLateRows).ToDictionary(r => r.DocumentId, r => new DocumentIssueCount(r.Errors, r.Warnings, r.AtLeast));
        var late = rows.Where(r => r.HasLateRows).Select(r => r.DocumentId).ToList();
        if (late.Count > 0)
        {
            foreach (var (document, columns) in await LateRowYearResults.CountAsync(db, exclusion, late, months.From, months.To, ct).ConfigureAwait(false))
            {
                var other = counts.GetValueOrDefault(document);
                counts[document] = new DocumentIssueCount(other.Errors, other.Warnings + columns, other.AtLeast);
            }
        }

        return counts;
    }

    private static SqlParameter Text(string name, string? value)
        => new(name, System.Data.SqlDbType.NVarChar, -1) { Value = (object?)value ?? DBNull.Value };

    /// <summary>Row of the query; the column names are the property names.</summary>
    public sealed record Row(long DocumentId, int Errors, int Warnings, bool AtLeast, bool HasLateRows);
}

/// <summary>Months whose issues are counted, both ends included.</summary>
/// <param name="From">First period key.</param>
/// <param name="To">Last period key.</param>
internal readonly record struct IssueMonths(int From, int To)
{
    /// <summary>One month.</summary>
    public static IssueMonths Month(int periodKey) => new(periodKey, periodKey);

    /// <summary>All months of a year.</summary>
    public static IssueMonths Year(int year) => new((year * 100) + 1, (year * 100) + 99);
}
