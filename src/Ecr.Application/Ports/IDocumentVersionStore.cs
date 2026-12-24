using Ecr.Application.Workflow;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Читання версій документа для порівняння (ФВ-5.22). Версія — зріз подання
/// <c>calc.SubmissionSnapshot</c>; «поточна» — живі комірки документа.
/// </summary>
public interface IDocumentVersionStore
{
    /// <summary>Document submission snapshots for a period, newest first, at most <paramref name="max"/>.</summary>
    public Task<IReadOnlyList<DocumentVersionRecord>> ListAsync(
        long documentId, PeriodKey periodKey, int max, CancellationToken ct);

    /// <summary>Зріз цього документа; <c>null</c> — немає або належить іншому документу.</summary>
    public Task<DocumentVersionPayload?> FindAsync(long documentId, long versionId, CancellationToken ct);

    /// <summary>
    /// Current document cells for a period, written with the same <see cref="SubmissionPayload"/>
    /// as the submission snapshot (with the date, Boolean, reference, unit type): deleted rows are not included.
    /// </summary>
    public Task<IReadOnlyList<SubmissionPayloadCell>> ReadCurrentAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>Таблиця й ключ рядків — зокрема вже видалених.</summary>
    public Task<IReadOnlyDictionary<long, RowLabel>> DescribeRowsAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct);

    /// <summary>Column codes by identifiers.</summary>
    public Task<IReadOnlyDictionary<int, string>> ColumnCodesAsync(
        IReadOnlyCollection<int> columnDefIds, CancellationToken ct);
}

/// <summary>Submission snapshot without content.</summary>
/// <remarks>
/// V-2: <c>TemplateVersionId</c> — версія, на якій знято зріз (перенос проєкту зріз не переписує);
/// <c>0</c> — невідома (двійники в тестах), читається як версія документа.
/// </remarks>
public sealed record DocumentVersionRecord(
    long Id, int SheetDefId, int PeriodKey, DateTime SubmittedAt, int SubmittedByUserId, string? SubmittedByDisplayName,
    int TemplateVersionId = 0);

/// <summary>Submission snapshot with content.</summary>
/// <remarks>V-2: <c>TemplateVersionId</c> — as in <see cref="DocumentVersionRecord"/>.</remarks>
public sealed record DocumentVersionPayload(long Id, int PeriodKey, string PayloadJson, int SheetDefId, int TemplateVersionId = 0);

/// <summary>Human-readable row label.</summary>
public sealed record RowLabel(string TableCode, string RowKey);
