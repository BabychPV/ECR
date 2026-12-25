using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Recalculation;

/// <summary>
/// Що саме обчислює формула — одне визначення на всю систему.
/// </summary>
/// <remarks>
/// ⛔ Правило потрібне двічі й у різний час: при ПУБЛІКАЦІЇ, щоб побудувати
/// топологічний порядок, і в РАНТАЙМІ, щоб зрозуміти, яка формула читає
/// результат якої. Дві копії цього правила розійшлися б на першій же правці, і
/// розбіжність була б видима лише як «баланс порахувався раніше за суми, з
/// яких складається» — тобто як неправильне число, а не як помилка.
/// </remarks>
public static class FormulaOutputs
{
    /// <summary>Чи обчислює формула саме цю комірку.</summary>
    /// <param name="formula">Формула-кандидат.</param>
    /// <param name="table">Таблиця, якій вона належить.</param>
    /// <param name="rowKey">Рядок цілі; <c>null</c> — ціль не про рядок.</param>
    /// <param name="columnDefId">Колонка цілі.</param>
    /// <remarks>
    /// ⚠ Формула рівня КОЛОНКИ обчислює свою колонку в кожному рядку, тому
    /// рядок цілі для неї не має значення. Формула рівня РЯДКА — навпаки.
    /// Плутати ці два випадки означає або втратити ребро графа, або додати
    /// зайве: перше дає старі числа, друге — зайвий перерахунок усього.
    /// </remarks>
    public static bool Produces(FormulaDef formula, TableDef table, string? rowKey, int? columnDefId)
    {
        ArgumentNullException.ThrowIfNull(formula);
        ArgumentNullException.ThrowIfNull(table);

        // ⚠ Ключ рядка формули потрібен лише не-колонковим областям; колонкова його не читає.
        return Produces(
            formula,
            formula.Scope == FormulaScope.Column ? null : RowKeyOf(table, formula),
            rowKey,
            columnDefId);
    }

    /// <summary>
    /// Те саме правило, але з УЖЕ відомим ключем рядка формули (<see cref="RowKeyOf"/>).
    /// </summary>
    /// <param name="formula">Формула-кандидат.</param>
    /// <param name="formulaRowKey">
    /// Ключ рядка самої формули (<see cref="RowKeyOf"/>); для колонкової області не читається.
    /// </param>
    /// <param name="rowKey">Рядок цілі; <c>null</c> — ціль не про рядок.</param>
    /// <param name="columnDefId">Колонка цілі.</param>
    /// <remarks>
    /// ⛔ Єдине визначення правила: версія з таблицею лише обчислює <paramref name="formulaRowKey"/> і йде сюди.
    /// Існує, бо <see cref="RowKeyOf"/> — лінійний пошук по рядках таблиці, і індекс формул версії
    /// (<c>RecalculationPlanBuilder</c>) рахує його ОДИН раз на формулу, а не на кожну пару «залежність × формула».
    /// </remarks>
    public static bool Produces(FormulaDef formula, string? formulaRowKey, string? rowKey, int? columnDefId)
    {
        ArgumentNullException.ThrowIfNull(formula);

        // ⚠ Row-скоуп із ЯВНОЮ колонкою обчислює ОДНУ комірку, а не «весь
        // рядок» (аудит 2026-09-16, §1.3). До фіксу тут стояло виключення
        // `&& formula.Scope != FormulaScope.Row`, тобто `ColumnDefId` для
        // Row-скоупу просто ігнорувався: формула звітувала, що виробляє кожну
        // колонку свого рядка, і граф отримував ребра до формул, які з неї
        // нічого не читають. Односторонній надлишок — зайвий перерахунок, а не
        // неправильне число, але й не безкоштовний.
        if (formula.ColumnDefId is { } ownColumn && columnDefId != ownColumn)
        {
            return false;
        }

        return formula.Scope switch
        {
            FormulaScope.Column => formula.ColumnDefId == columnDefId,
            FormulaScope.Row => formulaRowKey == rowKey,
            _ => formula.ColumnDefId == columnDefId && formulaRowKey == rowKey,
        };
    }

    /// <summary>The columns the live formulas of the table write into; a formula of a row without a column writes into all of them.</summary>
    /// <param name="table">Table with its formulas.</param>
    public static HashSet<int> ColumnsOf(TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);

        var columns = new HashSet<int>();
        foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
        {
            if (formula.ColumnDefId is { } column)
            {
                columns.Add(column);
            }
            else if (formula.Scope == FormulaScope.Row)
            {
                columns.UnionWith(table.Columns.Select(c => c.Id));
            }
        }

        return columns;
    }

    /// <summary>
    /// The columns that have a source of numbers in the formulas of the table: a formula names the column, or every row has a formula of its own
    /// (<see cref="EveryRowHasOwn"/>). Not <see cref="ColumnsOf"/>: a formula of the total alone writes into the column and leaves the other rows empty.
    /// </summary>
    /// <param name="table">Table with its formulas and rows.</param>
    public static HashSet<int> SourcedColumnsOf(TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return EveryRowHasOwn(table)
            ? ColumnsOf(table)
            : [.. table.Formulas.Where(f => !f.IsDeleted).Select(f => f.ColumnDefId).OfType<int>()];
    }

    /// <summary>
    /// Every row of data has a formula that names no column, and people add no rows. Headings and notes need none. The same rule for a query is
    /// <c>RowFormulaTables.EveryRowHasOwn</c>.
    /// </summary>
    /// <param name="table">Table with its formulas and rows.</param>
    private static bool EveryRowHasOwn(TableDef table)
    {
        if (table.RowMode != TableRowMode.Fixed)
        {
            return false;
        }

        var withFormula = table.Formulas
            .Where(f => f is { IsDeleted: false, Scope: FormulaScope.Row, ColumnDefId: null })
            .Select(f => f.RowDefId)
            .OfType<int>()
            .ToHashSet();
        var rows = table.Rows.Where(r => r is { IsDeleted: false, RowKind: RowKind.Item or RowKind.Balance }).ToList();
        return rows.Count > 0 && rows.TrueForAll(r => withFormula.Contains(r.Id));
    }

    /// <summary>
    /// The cells that the formulas of the rows fill: such a formula, when it names no column, writes every column of its row that takes a number.
    /// It makes a total. One that makes a text or a date is not known before it is worked out (<see cref="FormulaTargetTypes"/>); its cells do not
    /// count here.
    /// </summary>
    /// <param name="table">Table with its formulas and rows.</param>
    /// <returns>Whether such a formula writes the cell of a row and a column.</returns>
    public static Func<string, int, bool> TotalsOfRows(TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var rows = table.Formulas
            .Where(f => f is { IsDeleted: false, Scope: FormulaScope.Row, ColumnDefId: null })
            .Select(f => RowKeyOf(table, f))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        if (rows.Count == 0)
        {
            return static (_, _) => false;
        }

        var columns = table.Columns
            .Where(c => !c.IsDeleted && FormulaTargetTypes.Accepts(c.DataType, Ecr.Expressions.Ast.ExpressionValueType.Number))
            .Select(c => c.Id)
            .ToHashSet();
        return (rowKey, columnDefId) => rows.Contains(rowKey) && columns.Contains(columnDefId);
    }

    /// <summary>Ключ рядка, якому належить формула; <c>null</c> — формула не рядкова.</summary>
    public static string? RowKeyOf(TableDef table, FormulaDef formula)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(formula);

        return formula.RowDefId is { } rowId
            ? table.Rows.FirstOrDefault(r => r.Id == rowId)?.RowKeyValue
            : null;
    }

    /// <summary>The row keys of the table by row id: for a caller that asks about all its formulas, <see cref="RowKeyOf"/> searches for each.</summary>
    /// <param name="table">Table with its rows.</param>
    internal static Dictionary<int, string> RowKeysOf(TableDef table)
    {
        var keys = new Dictionary<int, string>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            // The first row of an id, as in RowKeyOf.
            keys.TryAdd(row.Id, row.RowKeyValue);
        }

        return keys;
    }
}
