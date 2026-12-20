// src/Ecr.Application/Ports/IColumnDefSearchStore.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// One result of a column search (the directive "search a column by name
/// instead of a bare ColumnDefId").
/// </summary>
/// <param name="Id">Column identifier — the same value that goes into
/// <c>ColumnDefId</c> of mandatory input columns and methodology bindings.</param>
/// <param name="Code">Column code. Unique WITHIN A TABLE, not globally —
/// so in the result label it goes TOGETHER with the table and sheet code.</param>
/// <param name="HeaderL10n">Column header in the catalog languages.</param>
/// <param name="TableDefId">Column table.</param>
/// <param name="TableCode">Table code — for the result label.</param>
/// <param name="SheetDefId">Table sheet.</param>
/// <param name="SheetCode">Sheet code — for the result label.</param>
/// <param name="TemplateVersionId">Template version the sheet belongs to.</param>
public sealed record ColumnDefSearchResult(
    int Id,
    string Code,
    LocalizedText HeaderL10n,
    int TableDefId,
    string TableCode,
    int SheetDefId,
    string SheetCode,
    int TemplateVersionId);

/// <summary>
/// Search of columns by name or code — beyond a single table (the directive
/// "search a column by name instead of a bare ColumnDefId").
/// </summary>
/// <remarks>
/// ⛔ It appeared because <c>MethodologyRequiredInputsPanel</c> and
/// <c>MethodologyBindingsPanel</c> accepted <c>ColumnDefId</c> as a bare number
/// in a <c>NumberInput</c> — the administrator had to remember the internal identifier
/// by heart, unlike the other methodology fields (for example, choosing a
/// unit of measure in Constants — searchable). A methodology binding is not
/// tied to ONE table (<c>TableDefId</c> is derived from the column
/// itself — <c>SaveCalculationBindingHandler</c>), so the search is cross-cutting
/// across all template versions, not within one table.
/// </remarks>
public interface IColumnDefSearchStore
{
    /// <summary>Searches columns by a substring of the code or of any header translation.</summary>
    /// <param name="query"><c>null</c> or empty — no filter, the first ones by code.</param>
    /// <param name="limit">Ceiling on the number of results.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ColumnDefSearchResult>> SearchAsync(
        string? query, int limit, CancellationToken ct);
}
