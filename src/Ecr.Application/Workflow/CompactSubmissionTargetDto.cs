// src/Ecr.Application/Workflow/CompactSubmissionTargetDto.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Workflow;

/// <summary>
/// ✎ perf-doc93: стан місяця аркуша — те, що <see cref="MonthColumnStatusDto"/> повторював у КОЖНІЙ місячній колонці
/// (стан, права й перешкода джерела залежать лише від періоду, не від колонки).
/// </summary>
/// <param name="PeriodKey">Період місяця.</param>
/// <param name="SheetStatus">Стан аркуша за цей період.</param>
/// <param name="CanDecide">Як <see cref="MonthColumnStatusDto.CanDecide"/>.</param>
/// <param name="CanRecall">Як <see cref="MonthColumnStatusDto.CanRecall"/>.</param>
/// <param name="CanReturn">Як <see cref="MonthColumnStatusDto.CanReturn"/>.</param>
/// <param name="UnapprovedSourcePeriodKey">Як <see cref="MonthColumnStatusDto.UnapprovedSourcePeriodKey"/>.</param>
/// <param name="UnapprovedSourcePeriodKind">As in MonthColumnStatusDto.</param>
public sealed record MonthStateDto(
    int PeriodKey,
    DocumentStatus SheetStatus,
    bool CanDecide,
    bool CanRecall,
    bool CanReturn,
    int? UnapprovedSourcePeriodKey,
    string? UnapprovedSourcePeriodKind = null);

/// <summary>
/// ✎ perf-doc93: <see cref="SubmissionTargetDto"/> без повторів (<c>GET …/submission-targets/compact</c>): замість
/// <see cref="SubmissionTargetDto.MonthColumns"/> (колонка × стан) — стани місяців і таблиці «місяці в колонках»; колонки
/// місяців — <see cref="MonthColumnCodes"/>. <see cref="Expand"/> відновлює повну форму без втрат.
/// </summary>
/// <remarks>
/// ⚠ Причина: Land (doc 96, 20 аркушів) — 2,95 МБ відповіді, з них 2,14 МБ — <c>monthColumns</c>, що дублювали
/// <c>monthColumnCodes</c> і несли той самий стан місяця в кожній колонці.
/// </remarks>
/// <param name="TargetPeriodKey">Як у <see cref="SubmissionTargetDto"/>.</param>
/// <param name="NextPeriodKey">Як у <see cref="SubmissionTargetDto"/>.</param>
/// <param name="Periods">Як у <see cref="SubmissionTargetDto"/>.</param>
/// <param name="MonthStates">Стан кожного місяця, що має місячні колонки, за зростанням періоду.</param>
/// <param name="MonthTables">Таблиці, колонки яких мають стан місяця (у порядку <see cref="MonthColumnCodes"/>).</param>
/// <param name="AnchorUnapprovedSourcePeriodKey">Як у <see cref="SubmissionTargetDto"/>.</param>
/// <param name="MonthColumnCodes">Як у <see cref="SubmissionTargetDto"/>.</param>
/// <param name="AnchorUnapprovedSourcePeriodKind">As in SubmissionTargetDto.</param>
public sealed record CompactSubmissionTargetDto(
    int? TargetPeriodKey,
    int? NextPeriodKey,
    IReadOnlyList<SubmissionPeriodDto> Periods,
    IReadOnlyList<MonthStateDto> MonthStates,
    IReadOnlyList<int> MonthTables,
    int? AnchorUnapprovedSourcePeriodKey,
    IReadOnlyList<MonthColumnRefDto>? MonthColumnCodes,
    string? AnchorUnapprovedSourcePeriodKind = null)
{
    /// <summary>
    /// Компактна форма, якщо вона відновлює повну без втрат (стан однаковий у всіх колонок місяця, кожна колонка стану є в
    /// <see cref="SubmissionTargetDto.MonthColumnCodes"/> у тому самому порядку); інакше <c>null</c> — віддавай повну.
    /// </summary>
    public static CompactSubmissionTargetDto? TryFrom(SubmissionTargetDto target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var states = new SortedDictionary<int, MonthStateDto>();
        var tables = new List<int>();
        foreach (var column in target.MonthColumns)
        {
            var state = new MonthStateDto(
                column.PeriodKey, column.SheetStatus, column.CanDecide, column.CanRecall, column.CanReturn,
                column.UnapprovedSourcePeriodKey, column.UnapprovedSourcePeriodKind);
            if (states.TryGetValue(column.PeriodKey, out var seen))
            {
                if (seen != state)
                {
                    return null;
                }
            }
            else
            {
                states[column.PeriodKey] = state;
            }

            if (!tables.Contains(column.TableDefId))
            {
                tables.Add(column.TableDefId);
            }
        }

        // ✎ огляд #1079: стани зводяться до коду колонки за НОМЕРОМ місяця — два роки з тим самим місяцем (грудень
        // минулого й поточного) компактна форма не розрізнить: лише повна.
        if (states.Keys.Select(k => k % 100).Distinct().Count() != states.Count)
        {
            return null;
        }

        var compact = new CompactSubmissionTargetDto(
            target.TargetPeriodKey, target.NextPeriodKey, target.Periods, [.. states.Values], tables,
            target.AnchorUnapprovedSourcePeriodKey, target.MonthColumnCodes, target.AnchorUnapprovedSourcePeriodKind);

        // Без втрат — або повна форма: розбіжність (колонка поза кодами, інший порядок) не має мовчки змінити відповідь.
        return compact.Expand().MonthColumns.SequenceEqual(target.MonthColumns) ? compact : null;
    }

    /// <summary>Повна форма — та сама, що дав би <c>GET …/submission-target</c>.</summary>
    public SubmissionTargetDto Expand()
    {
        var byMonth = new Dictionary<int, MonthStateDto>();
        foreach (var state in MonthStates)
        {
            byMonth.TryAdd(state.PeriodKey % 100, state); // однакові місяці різних років TryFrom не стискає
        }

        var monthTables = MonthTables.ToHashSet();
        var columns = new List<MonthColumnStatusDto>();
        foreach (var code in MonthColumnCodes ?? [])
        {
            if (monthTables.Contains(code.TableDefId) && byMonth.TryGetValue(code.MonthNumber, out var s))
            {
                columns.Add(new MonthColumnStatusDto(
                    code.TableDefId, code.ColumnCode, code.MonthNumber, s.PeriodKey, s.SheetStatus, s.CanDecide,
                    s.CanRecall, s.CanReturn, s.UnapprovedSourcePeriodKey, s.UnapprovedSourcePeriodKind));
            }
        }

        return new SubmissionTargetDto(
            TargetPeriodKey, NextPeriodKey, Periods, columns, AnchorUnapprovedSourcePeriodKey, MonthColumnCodes,
            AnchorUnapprovedSourcePeriodKind);
    }
}

/// <summary>✎ perf-doc93: елемент компактної пакетної відповіді цілей подання.</summary>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
/// <param name="Target">Компактна ціль; <c>null</c> разом із <paramref name="Full"/> — запитай окремо.</param>
/// <param name="Full">Повна ціль, якщо компактна форма її не відновила б без втрат (захист; на практиці <c>null</c>).</param>
public sealed record CompactSubmissionTargetItemDto(
    int SheetDefId, long? SheetCopyId, CompactSubmissionTargetDto? Target, SubmissionTargetDto? Full = null)
{
    /// <summary>Компактний елемент з повного.</summary>
    public static CompactSubmissionTargetItemDto From(SubmissionTargetItemDto item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Target is null)
        {
            return new CompactSubmissionTargetItemDto(item.SheetDefId, item.SheetCopyId, null);
        }

        var compact = CompactSubmissionTargetDto.TryFrom(item.Target);
        return compact is null
            ? new CompactSubmissionTargetItemDto(item.SheetDefId, item.SheetCopyId, null, item.Target)
            : new CompactSubmissionTargetItemDto(item.SheetDefId, item.SheetCopyId, compact);
    }
}
