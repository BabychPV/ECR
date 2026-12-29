namespace Ecr.Expressions.Binding;

/// <summary>
/// ✎ hse400-direct-ref P1 (AC-5/AC-6): шаблони-джерела для <c>DOCVALUE</c> — шаблони з одним документом на проєкт
/// (<c>cfg.Template.SingleDocumentPerProject</c>, сьогодні HSE400) з таблицями і рядками ПОТОЧНОЇ версії.
/// </summary>
/// <remarks>
/// Для перевірки виразу (редактор, публікація: невідомий шаблон/таблиця/рядок — помилка) і для вибору в редакторі.
/// </remarks>
public interface ISourceTemplateShapes
{
    /// <summary>Шаблон-джерело за кодом (без регістру); <c>null</c> — такого шаблону-джерела немає.</summary>
    /// <param name="templateCode">Код шаблону.</param>
    public SourceTemplateShape? Find(string templateCode);
}

/// <summary>Шаблон-джерело і таблиці його поточної версії.</summary>
/// <param name="Code">Код шаблону.</param>
/// <param name="Tables">Таблиці з рядками.</param>
/// <param name="TablesWithoutMonthColumns">
/// integ-source-doc-reader-generic (Q3): tables of the current version that DOCVALUE cannot read (no month columns): a reference
/// to one is rejected with a clear error instead of reading nothing.
/// </param>
public sealed record SourceTemplateShape(
    string Code, IReadOnlyList<SourceTableShape> Tables, IReadOnlyList<string>? TablesWithoutMonthColumns = null)
{
    /// <summary>Whether the current version has this table without month columns (case-insensitive).</summary>
    /// <param name="tableCode">Table code.</param>
    public bool HasTableWithoutMonthColumns(string tableCode)
        => TablesWithoutMonthColumns?.Contains(tableCode, StringComparer.OrdinalIgnoreCase) == true;

    /// <summary>Таблиця за кодом (без регістру).</summary>
    /// <param name="tableCode">Код таблиці.</param>
    public SourceTableShape? FindTable(string tableCode)
        => Tables.FirstOrDefault(t => string.Equals(t.Code, tableCode, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Таблиця шаблону-джерела.</summary>
/// <param name="Code">Код таблиці.</param>
/// <param name="Rows">Рядки, які читає <c>DOCVALUE</c> (показники складу).</param>
/// <param name="ResultColumns">Month columns that a methodology fills: DOCVALUE takes stored cells and finds nothing there.</param>
public sealed record SourceTableShape(string Code, IReadOnlyList<string> Rows, IReadOnlyList<string>? ResultColumns = null)
{
    /// <summary>Чи є такий рядок (без регістру).</summary>
    /// <param name="row">Рядок.</param>
    public bool HasRow(string row) => Rows.Contains(row, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Шаблони-джерела, зібрані в пам'яті.</summary>
/// <param name="templates">Шаблони.</param>
public sealed class SourceTemplateCatalog(IEnumerable<SourceTemplateShape> templates) : ISourceTemplateShapes
{
    private readonly Dictionary<string, SourceTemplateShape> _byCode =
        templates.GroupBy(t => t.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Усі шаблони-джерела за кодом.</summary>
    public IReadOnlyCollection<SourceTemplateShape> All => _byCode.Values;

    /// <inheritdoc />
    public SourceTemplateShape? Find(string templateCode)
        => _byCode.GetValueOrDefault(templateCode);
}
