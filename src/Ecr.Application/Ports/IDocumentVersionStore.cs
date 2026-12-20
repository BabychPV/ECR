using Ecr.Application.Workflow;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Reading document versions for comparison (FR-5.22). A version is a submission snapshot
/// <c>calc.SubmissionSnapshot</c>; the "current" one — the document's live cells.
/// </summary>
public interface IDocumentVersionStore
{
    /// <summary>Document submission snapshots for a period, newest first, at most <paramref name="max"/>.</summary>
    public Task<IReadOnlyList<DocumentVersionRecord>> ListAsync(
        long documentId, PeriodKey periodKey, int max, CancellationToken ct);

    /// <summary>Snapshot of this document; <c>null</c> — none or it belongs to another document.</summary>
    public Task<DocumentVersionPayload?> FindAsync(long documentId, long versionId, CancellationToken ct);

    /// <summary>
    /// Current document cells for a period, written with the same <see cref="SubmissionPayload"/>
    /// as the submission snapshot (with the date, Boolean, reference, unit type): deleted rows are not included.
    /// </summary>
    public Task<IReadOnlyList<SubmissionPayloadCell>> ReadCurrentAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>Table and row key — including already deleted ones.</summary>
    public Task<IReadOnlyDictionary<long, RowLabel>> DescribeRowsAsync(
        PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct);

    /// <summary>Column codes by identifiers.</summary>
    public Task<IReadOnlyDictionary<int, string>> ColumnCodesAsync(
        IReadOnlyCollection<int> columnDefIds, CancellationToken ct);
}

/// <summary>Submission snapshot without content.</summary>
/// <remarks>
/// V-2: <c>TemplateVersionId</c> — the version on which the snapshot was taken (a project migration does not rewrite the snapshot);
/// <c>0</c> — unknown (test doubles), read as the document's version.
/// </remarks>
public sealed record DocumentVersionRecord(
    long Id, int SheetDefId, int PeriodKey, DateTime SubmittedAt, int SubmittedByUserId, string? SubmittedByDisplayName,
    int TemplateVersionId = 0);

/// <summary>Submission snapshot with content.</summary>
/// <remarks>V-2: <c>TemplateVersionId</c> — as in <see cref="DocumentVersionRecord"/>.</remarks>
public sealed record DocumentVersionPayload(long Id, int PeriodKey, string PayloadJson, int SheetDefId, int TemplateVersionId = 0);

/// <summary>Human-readable row label.</summary>
public sealed record RowLabel(string TableCode, string RowKey);
