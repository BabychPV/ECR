// src/Ecr.Application/Ports/IColumnDefSearchStore.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// One result of a column search (the directive "search a column by name
/// instead of a bare ColumnDefId").
/// </summary>
/// <param name="Id">Ідентифікатор колонки — те саме значення, що йде у
/// <c>ColumnDefId</c> обов'язкових вхідних колонок і прив'язок методології.</param>
/// <param name="Code">Код колонки. Унікальний У МЕЖАХ ТАБЛИЦІ, не глобально —
/// тому в підписі результату йде РАЗОМ із кодом таблиці й аркуша.</param>
/// <param name="HeaderL10n">Заголовок колонки мовами каталогу.</param>
/// <param name="TableDefId">Таблиця колонки.</param>
/// <param name="TableCode">Код таблиці — для підпису результату.</param>
/// <param name="SheetDefId">Аркуш таблиці.</param>
/// <param name="SheetCode">Код аркуша — для підпису результату.</param>
/// <param name="TemplateVersionId">Версія шаблону, якій належить аркуш.</param>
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
    /// <summary>Шукає колонки за підрядком коду чи будь-якого перекладу заголовка.</summary>
    /// <param name="query"><c>null</c> або порожній — без фільтра, перші за кодом.</param>
    /// <param name="limit">Стеля кількості результатів.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ColumnDefSearchPage> SearchAsync(
        string? query, int limit, CancellationToken ct);
}

/// <summary>What a column search found.</summary>
/// <param name="Items">The first columns.</param>
/// <param name="Part">They are a part, a longer text narrows them; <c>null</c> - whole.</param>
public sealed record ColumnDefSearchPage(IReadOnlyList<ColumnDefSearchResult> Items, Common.ListPart? Part);
