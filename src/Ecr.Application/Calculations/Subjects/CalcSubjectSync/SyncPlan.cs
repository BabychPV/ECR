// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncPlan.cs
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>Рішення ID-звірки.</summary>
/// <param name="DeleteKeys">Рядки, яких немає в джерелі, у відкритих періодах — видалити.</param>
/// <param name="Conflicts">Такі ж рядки в погоджених періодах — лише проблема (B69).</param>
/// <param name="SkippedDeletes">Видалень пропущено запобіжником.</param>
/// <param name="SkipReason">Чому пропущено; <c>null</c> — звірку виконано.</param>
public sealed record ReconcilePlan(
    IReadOnlyList<string> DeleteKeys, IReadOnlyList<CalcSubjectSyncConflict> Conflicts, int SkippedDeletes, string? SkipReason)
{
    /// <summary>Звірку виконано (не пропущено запобіжником).</summary>
    public bool Reconciled => SkipReason is null;
}

/// <summary>Рішення дельти.</summary>
/// <param name="Upserts">Нові й змінені рядки відкритих періодів.</param>
/// <param name="Conflicts">Нові чи змінені рядки погоджених періодів — лише проблема (B69).</param>
/// <param name="Unchanged">Рядків без змін (хеш той самий).</param>
public sealed record DeltaPlan(IReadOnlyList<CalcSubjectRowWrite> Upserts, IReadOnlyList<CalcSubjectSyncConflict> Conflicts, int Unchanged);

/// <summary>
/// ✎ integ-calc-pi-1 (AC-3, DESIGN §3; еталон legacy <c>*_Sync</c>): чисті рішення синку — що видалити після ID-звірки, що
/// записати з дельти.
/// </summary>
/// <remarks>
/// ⛔ Запобіжники legacy: джерело порожнє при наявних рядках, або <c>джерело × 2 &lt; наявних</c>, або перелік ID обрізано
/// стелею — НІЧОГО не видаляється, лише лічильник <c>SkippedDeletes</c> і причина. ⛔ Погоджений період (B69) — лише
/// проблема, рядок не змінюється й не зникає.
/// </remarks>
public static class SyncPlan
{
    /// <summary>Причина пропуску: джерело порожнє.</summary>
    public const string SourceEmptyReason = "source returned no event IDs while stored rows exist: deletes skipped";

    /// <summary>Причина пропуску: джерело неправдоподібно мале.</summary>
    public const string SourceTooSmallReason = "source returned less than half of stored events: deletes skipped";

    /// <summary>Причина пропуску: перелік ID обрізано стелею.</summary>
    public const string SourceTruncatedReason = "event ID list hit the ceiling: deletes skipped";

    /// <summary>Причина проблеми: подія зникла з джерела.</summary>
    public const string MissingAfterApprovalReason = "event removed in source after the period was approved";

    /// <summary>Причина проблеми: рядок змінився чи зʼявився в джерелі.</summary>
    public const string ChangedAfterApprovalReason = "row changed in source after the period was approved";

    /// <summary>ID-звірка: наші рядки діапазону, чиїх ID подій немає серед ID джерела.</summary>
    /// <param name="sourceIds">ID подій джерела в діапазоні.</param>
    /// <param name="sourceTruncated">Перелік ID обрізано.</param>
    /// <param name="stored">Наші рядки в діапазоні.</param>
    /// <param name="approvedPeriods">Погоджені періоди.</param>
    public static ReconcilePlan Reconcile(
        IReadOnlyCollection<string> sourceIds, bool sourceTruncated, IReadOnlyList<CalcSubjectRowHead> stored, IReadOnlySet<int> approvedPeriods)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(approvedPeriods);

        var ids = sourceIds as IReadOnlySet<string> ?? sourceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = stored.Where(r => !ids.Contains(r.EventId)).ToList();
        if (missing.Count == 0)
        {
            return new ReconcilePlan([], [], 0, null);
        }

        var storedEvents = stored.Select(r => r.EventId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var reason = sourceTruncated ? SourceTruncatedReason
            : sourceIds.Count == 0 ? SourceEmptyReason
            : (long)sourceIds.Count * 2 < storedEvents ? SourceTooSmallReason
            : null;
        if (reason is not null)
        {
            return new ReconcilePlan([], [], missing.Count, reason);
        }

        var conflicts = missing.Where(r => approvedPeriods.Contains(r.PeriodKey))
            .Select(r => new CalcSubjectSyncConflict(r.RowKey, r.PeriodKey, MissingAfterApprovalReason))
            .ToList();
        var deletes = missing.Where(r => !approvedPeriods.Contains(r.PeriodKey)).Select(r => r.RowKey).ToList();
        return new ReconcilePlan(deletes, conflicts, 0, null);
    }

    /// <summary>Дельта: нові й змінені (за хешем) рядки; у погоджених періодах — лише проблема.</summary>
    /// <param name="read">Прочитані рядки.</param>
    /// <param name="stored">Наші рядки за ключем.</param>
    /// <param name="approvedPeriods">Погоджені періоди.</param>
    public static DeltaPlan Delta(
        IReadOnlyList<CalcSubjectRowWrite> read, IReadOnlyDictionary<string, CalcSubjectRowHead> stored, IReadOnlySet<int> approvedPeriods)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(approvedPeriods);

        var upserts = new List<CalcSubjectRowWrite>();
        var conflicts = new List<CalcSubjectSyncConflict>();
        var unchanged = 0;
        foreach (var row in read)
        {
            var existing = stored.GetValueOrDefault(row.RowKey);
            if (existing is not null && string.Equals(existing.ValuesHash, row.ValuesHash, StringComparison.Ordinal))
            {
                unchanged++;
                continue;
            }

            if (approvedPeriods.Contains(row.PeriodKey) || (existing is not null && approvedPeriods.Contains(existing.PeriodKey)))
            {
                conflicts.Add(new CalcSubjectSyncConflict(row.RowKey, existing?.PeriodKey ?? row.PeriodKey, ChangedAfterApprovalReason));
                continue;
            }

            upserts.Add(row);
        }

        return new DeltaPlan(upserts, conflicts, unchanged);
    }

    /// <summary>Новий водяний знак: найбільший час зміни прочитаних рядків, не менший за попередній.</summary>
    /// <param name="previous">Попередній.</param>
    /// <param name="read">Прочитані рядки.</param>
    public static DateTime? Watermark(DateTime? previous, IEnumerable<CalcSubjectRowWrite> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var max = read.Select(r => r.ModifiedAt).Where(m => m is not null).DefaultIfEmpty(null).Max();
        return max is null ? previous : previous is null || max > previous ? max : previous;
    }
}
