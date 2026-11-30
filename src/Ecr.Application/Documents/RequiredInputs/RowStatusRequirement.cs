// src/Ecr.Application/Documents/RequiredInputs/RowStatusRequirement.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.RequiredInputs;

/// <summary>
/// ✎ R3 row-active-condition F2 (AC-6, P-1129-STATUSREQ): колонка статусу правила таблиці «Rows excluded when» обов'язкова
/// (Block для подання, НЕ для збереження) у рядку, де введено бодай одне значення поза статусом.
/// </summary>
/// <remarks>
/// <para>
/// Діє лише для правила з <c>StatusRequired</c> (наявні версії — <c>false</c>; AC-7: новою версією шаблону). Порожній
/// статус так само не рахується (D-425) — вимога лише називає причину людині.
/// </para>
/// <para>
/// Виняток (Q4, дефолт «повністю формульні»): службові рядки (група/підсумок/примітка/заголовок) і комірки, які заповнює
/// формула шаблону (колонкова, рядкова чи формула комірки рядка), «введенням» не вважаються — тож підсумковий рядок 7b S3_9
/// (лише ƒ) позначки не отримує; рядок, де поруч із формулою є власний ввід, — отримує. Дефолт статусу (C-5/B175) у
/// незаписаній комірці — статус заповнено.
/// </para>
/// </remarks>
internal static class RowStatusRequirement
{
    /// <summary>Колонки, введення в які робить рядок «з даними» (без статусу, обчислених і «лише для читання»).</summary>
    /// <param name="table">Таблиця версії.</param>
    /// <param name="statusColumnDefId">Колонка статусу.</param>
    internal static IReadOnlyList<int> DataColumns(TableDef table, int statusColumnDefId)
    {
        ArgumentNullException.ThrowIfNull(table);
        var columnFormulas = table.Formulas
            .Where(f => !f.IsDeleted && f.RowDefId is null && f.ColumnDefId is not null)
            .Select(f => f.ColumnDefId!.Value)
            .ToHashSet();
        return [.. table.Columns
            .Where(c => !c.IsDeleted && !c.IsComputed && !c.IsReadOnly && c.Id != statusColumnDefId && !columnFormulas.Contains(c.Id))
            .Select(c => c.Id)];
    }

    /// <summary>Чи статус рядка — обов'язковий і порожній.</summary>
    /// <param name="rule">Правило таблиці.</param>
    /// <param name="table">Таблиця версії.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="dataColumns">Колонки даних (<see cref="DataColumns"/>, раз на таблицю).</param>
    /// <param name="hasInput">Чи колонка має ВВЕДЕНЕ значення (не обчислене) у рядку.</param>
    /// <param name="statusText">Текст збереженого статусу; <c>null</c> — порожньо або запису немає.</param>
    /// <param name="statusStored">Чи є запис комірки статусу (явна порожнеча дефолту не має).</param>
    internal static bool IsMissing(
        TableRowExclusionRule? rule, TableDef table, string rowKey, IReadOnlyList<int> dataColumns, Func<int, bool> hasInput,
        string? statusText, bool statusStored)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(dataColumns);
        ArgumentNullException.ThrowIfNull(hasInput);
        if (rule is not { StatusRequired: true } || statusText is not null)
        {
            return false;
        }

        var rowDef = table.Rows.FirstOrDefault(r => !r.IsDeleted && string.Equals(r.RowKeyValue, rowKey, StringComparison.Ordinal));
        if (rowDef is not null && rowDef.RowKind != RowKind.Item)
        {
            return false;
        }

        if (!statusStored && Recalculation.ColumnDefaultValues.HasEffectiveDefault(table, rowKey, rule.StatusColumnDefId))
        {
            return false;
        }

        var rowFormulas = rowDef is null
            ? null
            : table.Formulas.Where(f => !f.IsDeleted && f.RowDefId == rowDef.Id).ToList();
        if (rowFormulas is { Count: > 0 } && rowFormulas.Any(f => f.ColumnDefId is null))
        {
            // Формула всього рядка — рядок формульний.
            return false;
        }

        var formulaCells = rowFormulas?.Select(f => f.ColumnDefId!.Value).ToHashSet();
        return dataColumns
            .Any(c => (formulaCells is null || !formulaCells.Contains(c)) && hasInput(c));
    }
}
