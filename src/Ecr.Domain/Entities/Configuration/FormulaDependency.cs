using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>
/// Розкрита залежність формули. Діапазони рядків матеріалізуються в явний
/// список <c>RowKey</c> на момент <c>Publish</c> — **у рантаймі діапазонів
/// не існує** (B03 §4).
/// </summary>
/// <remarks>
/// Саме тому зміна <c>Ordinal</c> після публікації не змінює результат:
/// формула вже посилається на конкретні рядки, а не на позиції.
/// </remarks>
public sealed class FormulaDependency : Entity<long>
{
    /// <summary>
    /// ✎ hse400-direct-ref P2: вид залежності «документ шаблону-джерела того самого проєкту» — <c>DOCVALUE('&lt;код&gt;', …)</c>.
    /// Ребро без таблиці: <see cref="RowKey"/> — код шаблону, як його написано у формулі, <see cref="SourceTemplateId"/> —
    /// сам шаблон (CHECK <c>CK_FDep_SourceDocument</c>).
    /// </summary>
    public const byte SourceDocumentKind = 6;

    /// <summary>
    /// ✎ no-hardcode PR3: джерело ребра — версія методології (<see cref="MethodologyVersionId"/>); лише ребро
    /// <see cref="SourceDocumentKind"/> (CHECK <c>CK_FDep_Source</c>).
    /// </summary>
    public const byte MethodologyVersionSource = 2;

    /// <summary>✎ no-hardcode PR3: таблицю джерела не розібрано — читаються всі таблиці шаблону-джерела.</summary>
    public const byte SourceTableAny = 0;

    /// <summary>✎ no-hardcode PR3: таблиця — літерал (<see cref="SourceTableDefId"/>).</summary>
    public const byte SourceTableLiteral = 1;

    /// <summary>
    /// ✎ no-hardcode PR3: таблиця — значення поля <see cref="SourceRegistryField"/> запису довідника
    /// <see cref="SourceRegistryDefId"/> (<c>REGFIELD(REGFIND('R', …), 'F')</c>).
    /// </summary>
    public const byte SourceTableRegistry = 2;

    /// <summary>
    /// The dependency reads its table without naming every column: no column at all, or a row condition - the columns of the condition are
    /// only in the text of <see cref="FilterJson"/>, so any column of the table may change what is read.
    /// </summary>
    /// <remarks>The one place of this rule: queries take the expression, code in memory <see cref="ReadsColumn"/>.</remarks>
    public static readonly System.Linq.Expressions.Expression<Func<FormulaDependency, bool>> ReadsAnyColumn =
        d => d.ColumnDefId == null || (d.RowKey == null && d.FilterJson != null);

    private static readonly Func<FormulaDependency, bool> ReadsAnyColumnInMemory = ReadsAnyColumn.Compile();

    /// <summary>Whether a change of the column of the dependency's table can change what it reads (<see cref="ReadsAnyColumn"/>).</summary>
    /// <param name="columnDefId">The changed column.</param>
    public bool ReadsColumn(int columnDefId) => ColumnDefId == columnDefId || ReadsAnyColumnInMemory(this);

    /// <summary>Whether any column of its table counts (<see cref="ReadsAnyColumn"/>).</summary>
    public bool ReadsWholeTable() => ReadsAnyColumnInMemory(this);

    private FormulaDependency() { }

    private FormulaDependency(byte sourceKind, byte dependsOnKind, int sortOrder)
    {
        SourceKind = sourceKind;
        DependsOnKind = dependsOnKind;
        SortOrder = sortOrder;
    }

    /// <summary>Залежність ФОРМУЛИ шаблону.</summary>
    /// <param name="formulaDefId">Формула, яка залежить.</param>
    /// <param name="dependsOnKind">Від чого: комірка, шапка, довідник, інший період.</param>
    /// <param name="tableDefId">Таблиця джерела.</param>
    /// <param name="rowKey"><b>Конкретний</b> рядок; <c>null</c> для предиката.</param>
    /// <param name="columnDefId">Колонка джерела.</param>
    /// <param name="filterJson">Предикат для <c>RowMode = Dynamic</c>.</param>
    /// <param name="periodOffset">Зсув періоду: <c>[Period:-1]</c> → −1.</param>
    /// <param name="sortOrder">Позиція в розкритому діапазоні.</param>
    /// <remarks>
    /// ⛔ Конструктор приймав ЛИШЕ вид і порядок, а решта полів не мала
    /// сетерів узагалі — сутність неможливо було створити з її власними
    /// даними. Тобто таблиця <c>cfg.FormulaDependency</c> не наповнювалася б,
    /// навіть якби хтось спробував: граф залежностей лишався порожній, а
    /// каскадний перерахунок не бачив похідних комірок (<c>A7-63</c>).
    /// </remarks>
    public static FormulaDependency ForFormula(
        int formulaDefId,
        byte dependsOnKind,
        int? tableDefId,
        string? rowKey,
        int? columnDefId,
        string? filterJson,
        short? periodOffset,
        int sortOrder)
        => new(sourceKind: 0, dependsOnKind, sortOrder)
        {
            FormulaDefId = formulaDefId,
            TableDefId = tableDefId,
            RowKey = rowKey,
            ColumnDefId = columnDefId,
            FilterJson = filterJson,
            PeriodOffset = periodOffset,
        };

    /// <summary>Залежність ПРИВ'ЯЗКИ методології.</summary>
    /// <param name="bindingId">Прив'язка, яка залежить.</param>
    /// <param name="dependsOnKind">Від чого.</param>
    /// <param name="tableDefId">Таблиця джерела.</param>
    /// <param name="rowKey">Конкретний рядок.</param>
    /// <param name="columnDefId">Колонка джерела.</param>
    /// <param name="sortOrder">Позиція.</param>
    public static FormulaDependency ForBinding(
        int bindingId,
        byte dependsOnKind,
        int? tableDefId,
        string? rowKey,
        int? columnDefId,
        int sortOrder)
        => new(sourceKind: 1, dependsOnKind, sortOrder)
        {
            BindingId = bindingId,
            TableDefId = tableDefId,
            RowKey = rowKey,
            ColumnDefId = columnDefId,
        };

    /// <summary>
    /// ✎ no-hardcode PR3: ребро <c>DOCVALUE</c> версії методології (скрипт чи формули) — шаблон-джерело кодом
    /// (<see cref="RowKey"/>), id ставить збереження.
    /// </summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="templateCode">Код шаблону-джерела, як його написано у виразі.</param>
    /// <param name="sortOrder">Позиція серед ребер версії.</param>
    public static FormulaDependency ForMethodology(int methodologyVersionId, string templateCode, int sortOrder)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(methodologyVersionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(templateCode);

        return new(MethodologyVersionSource, SourceDocumentKind, sortOrder)
        {
            MethodologyVersionId = methodologyVersionId,
            RowKey = templateCode,
        };
    }

    /// <summary>0 — формула, 1 — прив'язка розрахунку, 2 — версія методології (лише <c>DOCVALUE</c>).</summary>
    public byte SourceKind { get; private set; }

    public int? FormulaDefId { get; private init; }
    public int? BindingId { get; private init; }

    /// <summary>✎ no-hardcode PR3: версія методології ребра <see cref="MethodologyVersionSource"/>.</summary>
    public int? MethodologyVersionId { get; private init; }

    /// <summary>
    /// ✎ no-hardcode PR3: як ребро <c>DOCVALUE</c> називає таблицю джерела — <see cref="SourceTableAny"/>,
    /// <see cref="SourceTableLiteral"/>, <see cref="SourceTableRegistry"/>; <c>null</c> — ребро записане до PR3 (його
    /// доповнює дозапис на старті) або іншого виду.
    /// </summary>
    public byte? SourceTableKind { get; private set; }

    /// <summary>✎ no-hardcode PR3: таблиця джерела (поточна опублікована версія шаблону-джерела на момент запису).</summary>
    public int? SourceTableDefId { get; private set; }

    /// <summary>✎ no-hardcode PR3: довідник R, поле якого дає код таблиці джерела.</summary>
    public int? SourceRegistryDefId { get; private set; }

    /// <summary>✎ no-hardcode PR3: поле F довідника R, значення якого — код таблиці джерела.</summary>
    public string? SourceRegistryField { get; private set; }

    /// <summary>Код таблиці з виразу до прив'язки (<see cref="BindSourceRead"/>); у базі не зберігається.</summary>
    public string? SourceTableCode { get; private set; }

    /// <summary>Код довідника з виразу до прив'язки (<see cref="BindSourceRead"/>); у базі не зберігається.</summary>
    public string? SourceRegistryCode { get; private set; }

    /// <summary>0 Cell, 1 Header, 2 Registry, 3 CrossPeriod, 4 CrossProject, 5 CrossPeriodAbsolute (WW-03: k у <c>PeriodOffset</c>), 6 SourceDocument (DOCVALUE).</summary>
    public byte DependsOnKind { get; private set; }

    /// <summary>
    /// ✎ hse400-direct-ref P2: шаблон-джерело ребра <see cref="SourceDocumentKind"/>; для інших видів — <c>null</c>.
    /// </summary>
    public int? SourceTemplateId { get; private set; }

    public int? TableDefId { get; private init; }

    /// <summary>**Конкретний** рядок, не діапазон.</summary>
    public string? RowKey { get; private init; }

    public int? ColumnDefId { get; private init; }

    /// <summary>Предикат для <c>RowMode = Dynamic</c>: списку рядків наперед не існує.</summary>
    public string? FilterJson { get; private init; }

    /// <summary>Зсув періоду: <c>[Period:-1]</c> → −1; для виду 5 — номер періоду року k.</summary>
    public short? PeriodOffset { get; private init; }

    /// <summary>Позиція в розкритому діапазоні.</summary>
    public int SortOrder { get; private set; }

    /// <summary>✎ hse400-direct-ref P2: прив'язує ребро <see cref="SourceDocumentKind"/> до шаблону-джерела (код → id при збереженні).</summary>
    /// <param name="templateId">Шаблон-джерело.</param>
    /// <exception cref="InvalidOperationException">Ребро іншого виду.</exception>
    public void BindSourceTemplate(int templateId)
    {
        if (DependsOnKind != SourceDocumentKind)
        {
            throw new InvalidOperationException("Шаблон-джерело має лише ребро DOCVALUE (вид 6).");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(templateId);
        SourceTemplateId = templateId;
    }

    /// <summary>✎ no-hardcode PR3: що читає <c>DOCVALUE</c> — таблицю-літерал, поле довідника чи невідомо (кодами з виразу).</summary>
    /// <param name="kind"><see cref="SourceTableAny"/>, <see cref="SourceTableLiteral"/> чи <see cref="SourceTableRegistry"/>.</param>
    /// <param name="tableCode">Код таблиці (для літерала).</param>
    /// <param name="registryCode">Код довідника R (для довідника).</param>
    /// <param name="registryField">Поле F довідника (для довідника).</param>
    /// <exception cref="InvalidOperationException">Ребро іншого виду.</exception>
    public void DescribeSourceRead(byte kind, string? tableCode, string? registryCode, string? registryField)
    {
        if (DependsOnKind != SourceDocumentKind)
        {
            throw new InvalidOperationException("Таблицю джерела має лише ребро DOCVALUE (вид 6).");
        }

        var literal = kind == SourceTableLiteral && !string.IsNullOrWhiteSpace(tableCode);
        var registry = kind == SourceTableRegistry && !string.IsNullOrWhiteSpace(registryCode) && !string.IsNullOrWhiteSpace(registryField);
        SourceTableKind = literal ? SourceTableLiteral : registry ? SourceTableRegistry : SourceTableAny;
        SourceTableCode = literal ? tableCode : null;
        SourceRegistryCode = registry ? registryCode : null;
        SourceRegistryField = registry ? registryField : null;
        SourceTableDefId = null;
        SourceRegistryDefId = null;
    }

    /// <summary>
    /// ✎ no-hardcode PR3: id таблиці чи довідника за кодами <see cref="DescribeSourceRead"/>. Чого не знайдено — ребро
    /// стає <see cref="SourceTableAny"/> (усі таблиці шаблону-джерела: консервативно, як до PR3).
    /// </summary>
    /// <param name="tableDefId">Таблиця джерела за <see cref="SourceTableCode"/>; <c>null</c> — не знайдено.</param>
    /// <param name="registryDefId">Довідник за <see cref="SourceRegistryCode"/>; <c>null</c> — не знайдено.</param>
    public void BindSourceRead(int? tableDefId, int? registryDefId)
    {
        if (SourceTableKind == SourceTableLiteral && tableDefId is > 0)
        {
            SourceTableDefId = tableDefId;
        }
        else if (SourceTableKind == SourceTableRegistry && registryDefId is > 0)
        {
            SourceRegistryDefId = registryDefId;
        }
        else if (SourceTableKind is not null)
        {
            DescribeSourceRead(SourceTableAny, null, null, null);
        }
    }
}
