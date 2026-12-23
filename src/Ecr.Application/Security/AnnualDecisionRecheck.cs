using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>
/// ✎ B79 (Q9): повторна перевірка РІЧНОГО рішення про комірку під замками аркушів року — для записувачів, які беруть
/// рішення <see cref="IAccessDecisionService.CanEditCellAsync"/> поза транзакцією, але пишуть не через
/// <c>PatchCellsHandler</c> (історія дозволу рядка, частини поділу місяця).
/// </summary>
/// <remarks>
/// <para>
/// Те саме правило, що в <c>PatchCellsHandler.CheckLockedColumnPeriods</c>: стовпець із залежними розрахунками
/// (<see cref="EditDecision.DependentInput"/>) — <see cref="DependentMonthsRule"/> (затверджений місяць відхиляє,
/// поданий ні); решта річних комірок — агрегат <see cref="AnnualPeriodRule.AggregateStatus"/> (текст якоря пише й
/// поданий рік, AN-142). Місяць, затверджений між рішенням і комітом, запис відхиляє.
/// </para>
/// <para>
/// ⚠ Лише для річного рішення (<see cref="EditDecision.AnnualPeriods"/>): нерічні комірки цих записувачів — як і доти.
/// Замки — спільні, за зростанням ключа періоду, як у PATCH (затвердження бере той самий замок винятково).
/// </para>
/// </remarks>
public static class AnnualDecisionRecheck
{
    /// <summary>
    /// ✎ b27 (огляд R3): період, стан якого керував нерічним рішенням: місячна колонка таблиці «місяці в колонках» —
    /// період КОЛОНКИ (<see cref="EditDecision.ColumnPeriod"/>), інакше — період екземпляра таблиці. Саме його повторна
    /// перевірка бере під замок і читає (як <c>PatchCellsHandler.CheckLockedColumnPeriods</c>); за ним же — порядок замків.
    /// </summary>
    /// <param name="decision">Рішення про комірку.</param>
    /// <param name="instancePeriod">Ключ періоду екземпляра таблиці комірки.</param>
    public static PeriodKey GoverningPeriod(EditDecision decision, int instancePeriod)
        => new(decision.ColumnPeriod ?? instancePeriod);

    /// <summary>Бере спільні замки аркуша за місяці року рішення й повторює правило на прочитаних станах.</summary>
    /// <param name="gate">Замок аркуша; <c>null</c> при річному рішенні — відмова (fail-closed).</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш таблиці комірки.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="decision">Дозволене рішення про комірку, прийняте поза транзакцією.</param>
    /// <param name="deniedCount">Скільки комірок відхиляє відмова (для <c>deniedCount</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="ownPeriod">
    /// ✎ b27 (P-1201-SUBMIT-LOCK): період, що керував рішенням (<see cref="GoverningPeriod"/>: місячна колонка — її
    /// період, інакше — період екземпляра таблиці). Рішення НЕ річне (місячна комірка) — стан аркуша
    /// цього періоду перечитується під спільним замком: подання (або затвердження) між рішенням і комітом запис
    /// відхиляє, бо подане не править ніхто. <c>null</c> — як було: нерічне рішення не повторюється.
    /// </param>
    /// <exception cref="AccessDeniedException"><c>ECR-ACCS-0403</c>, <c>deniedCells</c> з причиною під замком.</exception>
    public static async Task EnsureAsync(
        ISheetEditGate? gate, long documentId, int sheetDefId, long? sheetCopyId, EditDecision decision, int deniedCount,
        CancellationToken ct, PeriodKey? ownPeriod = null)
    {
        if (decision.AnnualPeriods is not { Count: > 0 } annual)
        {
            if (ownPeriod is { } own)
            {
                await EnsureOwnPeriodAsync(gate, documentId, sheetDefId, sheetCopyId, own, deniedCount, ct).ConfigureAwait(false);
            }

            return;
        }

        // ⛔ fail-closed: рішення річне, а замка для повторної перевірки немає — писати не можна. У проді замок
        // вприснуто завжди (DependencyInjection); `null` можливий лише в тестових фабриках.
        if (gate is null)
        {
            throw new InvalidOperationException(
                "Річне рішення про комірку потребує повторної перевірки під замком аркуша, але замка немає.");
        }

        // ✎ B79 (квіз 16.11): аркуші-читачі стовпця з залежними — у каноничному порядку разом з аркушем правки.
        var readers = decision.DependentInput ? decision.DependentReaderSheets ?? [] : [];
        var locked = new Dictionary<int, DocumentStatus>(annual.Count);
        var readerStatuses = await DependentReaderLocks
            .EnterAsync(
                gate, documentId, DependentReaderLocks.Plan(sheetDefId, sheetCopyId, annual, readers, annual),
                async period => locked[period] = await gate
                    .EnterEditOfAsync(documentId, sheetDefId, new PeriodKey(period), sheetCopyId, ct)
                    .ConfigureAwait(false),
                ct)
            .ConfigureAwait(false);

        if (decision.DependentInput)
        {
            // ✎ Квіз 16.11: власні місяці — лише коли стовпець читає формула цього ж аркуша.
            if (!decision.DependentOnlyOtherSheets)
            {
                DependentMonthsRule.ThrowIfLocked(annual, locked, deniedCount, sheetDefId, decision.ApprovedBeforeRow);
            }
            else if (AnnualPeriodRule.AggregateStatus(annual.Select(period => locked[period])) == DocumentStatus.Approved)
            {
                // ✎ F13 AU: читає лише інший аркуш — власний рік, затверджений цілком (агрегат), лишається замкненим
                // (`DocumentApproved`), як у рішенні (`AccessDecisionService.Decide`, причина стану перед правилом
                // залежних) і в PATCH; поданий рік поблажку зберігає.
                throw Denied(EditDenyReason.DocumentApproved, deniedCount);
            }
            else if (decision.SharedYearInput)
            {
                // fx-shared-value-edit-in-approved-month: the own year is approved in part, and that already refuses a
                // shared value, whoever reads it.
                DependentMonthsRule.ThrowIfLocked(annual, locked, deniedCount, sheetDefId, decision.ApprovedBeforeRow);
            }

            DependentReaderLocks.ThrowIfLocked(readers, annual, readerStatuses, deniedCount, decision.ApprovedBeforeRow);
            return;
        }

        var aggregate = AnnualPeriodRule.AggregateStatus(annual.Select(period => locked[period]));

        // fx-shared-value-edit-in-approved-month: one approved month refuses any shared value of the year sheet. A year
        // approved as a whole keeps its own reason (DocumentApproved) below, as in the decision made before the lock.
        if (decision.SharedYearInput && aggregate != DocumentStatus.Approved)
        {
            DependentMonthsRule.ThrowIfLocked(annual, locked, deniedCount, sheetDefId, decision.ApprovedBeforeRow);
        }
        if (decision.AnnualTextOnly && aggregate == DocumentStatus.Submitted)
        {
            return;
        }

        var reason = aggregate switch
        {
            DocumentStatus.Submitted => (EditDenyReason?)EditDenyReason.DocumentSubmitted,
            DocumentStatus.Approved => EditDenyReason.DocumentApproved,
            _ => null,
        };

        if (reason is { } denied)
        {
            throw Denied(denied, deniedCount);
        }
    }

    /// <summary>Місячна комірка: стан аркуша ЇЇ періоду під спільним замком; подано чи затверджено — відмова.</summary>
    private static async Task EnsureOwnPeriodAsync(
        ISheetEditGate? gate, long documentId, int sheetDefId, long? sheetCopyId, PeriodKey period, int deniedCount,
        CancellationToken ct)
    {
        // ⚠ Замка немає лише в тестових фабриках (у проді вприснуто завжди) — нерічне рішення, як і доти, не повторюється.
        // Річне fail-closed (вище): воно ніколи не обходилось без замка.
        if (gate is null)
        {
            return;
        }

        var status = await gate.EnterEditOfAsync(documentId, sheetDefId, period, sheetCopyId, ct).ConfigureAwait(false);
        var reason = status switch
        {
            DocumentStatus.Submitted => (EditDenyReason?)EditDenyReason.DocumentSubmitted,
            DocumentStatus.Approved => EditDenyReason.DocumentApproved,
            _ => null,
        };

        if (reason is { } denied)
        {
            throw Denied(denied, deniedCount);
        }
    }

    private static AccessDeniedException Denied(EditDenyReason reason, int deniedCount)
        => new(
            "ECR-ACCS-0403",
            $"Заборонених комірок у запиті: {deniedCount}. Причина першої: {reason}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.deniedCells",
                ["deniedCount"] = deniedCount.ToString(CultureInfo.InvariantCulture),
                ["reason"] = reason.ToString(),
            });
}
