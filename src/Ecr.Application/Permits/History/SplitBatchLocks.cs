// src/Ecr.Application/Permits/History/SplitBatchLocks.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.History;

/// <summary>
/// ✎ b28 (огляд R3 0cdf21a9c, MED): замки аркушів УСЬОГО пакета поділу — одним проходом у каноничному порядку
/// (аркуш ↑, копія ↑, період ↑), до повторних перевірок і PATCH.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Що було. <see cref="SaveCellSplitsHandler"/> брав замки двома незалежними хвилями: спершу повторні перевірки
/// (<see cref="AnnualDecisionRecheck"/>, упорядковані за аркушем/копією/періодом ВЛАСНОГО елемента), потім PATCH кожного
/// екземпляра з сумою (свій порядок). Пакет «вересень без суми + січень із сумою» брав S(вересень), а тоді S(січень) —
/// навхрест до будь-якого власника, що бере місяці року за зростанням (дзеркальне створення рядка — X на кожен місяць,
/// <c>RowWriteLock</c>; затвердження; перерахунок). Він тримав січень–серпень і чекав вересень, поділ — навпаки: дедлок.
/// Так само аркуш-читач стовпця з залежними (інший аркуш) брався в порядку свого елемента, а не глобально.
/// </para>
/// <para>
/// ⚠ Що стало. Ті самі ключі, що взяли б перевірки й PATCH (нічого нового не замикається), беруться наперед одним
/// відсортованим проходом; далі перевірки й PATCH перезапитують уже свої спільні замки — та сама транзакція отримує їх
/// одразу й лише читає стан під ними. Структура документа (спільно) — перед аркушами, як у PATCH (L6-02), і лише коли
/// PATCH у пакеті є.
/// </para>
/// </remarks>
internal static class SplitBatchLocks
{
    /// <summary>Елемент пакета для плану замків.</summary>
    /// <param name="SheetDefId">Аркуш таблиці комірки.</param>
    /// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="InstancePeriod">Період екземпляра таблиці.</param>
    /// <param name="Decision">Дозволене рішення про комірку.</param>
    /// <param name="Patched">Сума є — комірка йде через PATCH.</param>
    public readonly record struct Item(int SheetDefId, long? SheetCopyId, int InstancePeriod, EditDecision Decision, bool Patched);

    /// <summary>Усі спільні замки аркушів пакета: без повторів, аркуш ↑, копія ↑, період ↑.</summary>
    /// <param name="items">Елементи пакета.</param>
    public static IReadOnlyList<DependentReaderLocks.Step> Plan(IEnumerable<Item> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        var steps = new HashSet<(int SheetDefId, long? CopyId, int Period)>();
        foreach (var item in items)
        {
            var decision = item.Decision;
            var annual = decision.AnnualPeriods is { Count: > 0 } periods ? periods : null;
            var own = new SortedSet<int>(annual ?? []);
            if (item.Patched)
            {
                // PATCH (`AllInvolvedPeriods`): період екземпляра завжди + місячна колонка іншого місяця + річні.
                own.Add(item.InstancePeriod);
                if (annual is null && decision.ColumnPeriod is { } column)
                {
                    own.Add(column);
                }
            }
            else if (annual is null)
            {
                // Повторна перевірка місячної комірки без суми — період, що керував рішенням.
                own.Add(AnnualDecisionRecheck.GoverningPeriod(decision, item.InstancePeriod).Value);
            }

            // Аркуші-читачі стовпця з залежними — за місяці року (як у PATCH і повторній перевірці).
            var readers = annual is not null && decision.DependentInput ? decision.DependentReaderSheets ?? [] : [];
            foreach (var step in DependentReaderLocks.Plan(item.SheetDefId, item.SheetCopyId, own, readers, annual ?? []))
            {
                steps.Add((step.SheetDefId, step.CopyId, step.Period));
            }
        }

        return [.. steps
            .OrderBy(s => s.SheetDefId).ThenBy(s => s.CopyId ?? 0).ThenBy(s => s.Period)
            .Select(s => new DependentReaderLocks.Step(s.SheetDefId, s.CopyId, s.Period, Reader: false))];
    }

    /// <summary>Бере структуру (якщо є PATCH) і всі замки плану одним проходом.</summary>
    /// <param name="gate">Замок аркушів; <c>null</c> (тестові фабрики) — нічого наперед.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="items">Елементи пакета.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task EnterAsync(ISheetEditGate? gate, long documentId, IReadOnlyList<Item> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (gate is null)
        {
            return;
        }

        // ⛔ L6-02: структура — ПЕРШОЮ, як у PATCH; ключ один на документ, тож одного виклику досить.
        if (items.Where(i => i.Patched).Select(i => (int?)i.InstancePeriod).Min() is { } patched)
        {
            await gate.EnterStructureForPeriodAsync(documentId, exclusive: false, patched, ct).ConfigureAwait(false);
        }

        foreach (var step in Plan(items))
        {
            await gate.EnterEditOfAsync(documentId, step.SheetDefId, new PeriodKey(step.Period), step.CopyId, ct)
                .ConfigureAwait(false);
        }
    }
}
