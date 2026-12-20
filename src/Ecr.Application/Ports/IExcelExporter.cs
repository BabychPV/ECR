using Ecr.Application.Documents.Dto;

namespace Ecr.Application.Ports;

/// <summary>Export of a document to <c>.xlsx</c>.</summary>
public interface IExcelExporter
{
    /// <summary>
    /// Builds the workbook. A long operation — runs in the background with progress
    /// (budget 10 s p95, tz/08 §8.2).
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="options">Mode: values only or with formulas.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<Stream> ExportAsync(long documentId, ExcelExportOptions options, CancellationToken ct);
}

/// <summary>Export settings.</summary>
/// <param name="IncludeFormulas">Translate our expressions to Excel syntax (FR-4.2).</param>
/// <param name="IncludeStyles">Carry over template styles.</param>
/// <param name="Language">Header language.</param>
/// <param name="PeriodKey">Export period (R-A6).</param>
/// <remarks>
/// ⚠ <paramref name="PeriodKey"/> is mandatory, and this is not a convenience. Everything else in the
/// system — submission, approval, recalculation — works <b>per period</b>;
/// exporting "the whole document" would mean a workbook with twelve copies of each
/// table in which it is impossible to say which column belongs to which month.
/// The value "current period" does not fit here either: a report is exported in the first
/// days of the next one, and a silent choice would give an empty workbook.
///
/// ⛔ S6 (FR-6.6): <paramref name="HiddenTableDefIds"/> and
/// <paramref name="HiddenColumnDefIds"/> — tables and columns under prohibition
/// for whoever ordered the export. The job runs in the queue without a
/// user, so the read bounds are computed by <c>ExportDocumentHandler</c> from the profile
/// and put HERE; they do not come from the request body (<c>ExportRequest</c> has no such
/// fields, and the handler always overwrites them).
///
/// ⚠ <c>null</c> — a job queued BEFORE S6 (the stored JSON has no such
/// fields): such an export goes without a filter, as it used to. New jobs always carry
/// the lists, even if empty.
/// </remarks>
/// <param name="HiddenTableDefIds">Tables absent from the workbook.</param>
/// <param name="HiddenColumnDefIds">Columns absent from the workbook.</param>
/// <param name="DocumentBusinessKey">
/// Audit 2026-11 X-4: File Number (<c>BusinessKey</c>) of the document for the header sheet; <c>null</c> — no row
/// (a job from before X-4 in the queue). Filled by <c>ExportDocumentHandler</c>, not the request body.
/// </param>
/// <param name="TemplateVersionLabel">X-4: template version of the document for the period; <c>null</c> — no row.</param>
/// <param name="PeriodKind">
/// X-4: project periodicity (<c>PeriodKind.ToString()</c>) — for the period caption in the header sheet; <c>null</c> — as monthly.
/// </param>
public sealed record ExcelExportOptions(
    bool IncludeFormulas, bool IncludeStyles, string Language, int PeriodKey,
    IReadOnlyList<int>? HiddenTableDefIds = null, IReadOnlyList<int>? HiddenColumnDefIds = null,
    string? DocumentBusinessKey = null, string? TemplateVersionLabel = null, string? PeriodKind = null);
