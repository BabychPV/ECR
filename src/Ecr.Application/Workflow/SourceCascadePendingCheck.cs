// src/Ecr.Application/Workflow/SourceCascadePendingCheck.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;

namespace Ecr.Application.Workflow;

/// <summary>
/// F5 (рішення людини «Заборонити, поки йде перерахунок»): відмова подання й затвердження аркуша споживача, поки його
/// місяць чекає перерахунку в каскаді від зміни документа-джерела (<see cref="ISourceCascadePendingGate"/>) — той самий
/// код <c>ECR-SUB-4221</c>, що й інші ділові відмови подання (B80 <c>sourceMonthNotApproved</c>), свій <c>messageKey</c>.
/// </summary>
/// <remarks>
/// Відхилення, відкликання й повернення в роботу не блокуються: вони не закріплюють чисел.
/// </remarks>
public static class SourceCascadePendingCheck
{
    /// <summary>Ключ каталогу відмови.</summary>
    public const string MessageKey = "err.ECR-SUB-4221.sourceCascadePending";

    /// <summary>
    /// ✎ b11 (огляд координатора 24.11): ключ відмови, коли тримає ВЛАСНА жива задача перерахунку чи формул документа
    /// (огляд b11-2 (A)), а не каскад від джерела — текст D-567 про «зміну джерела (HSE400)» тут був би неправдою.
    /// </summary>
    public const string OwnRecalculationMessageKey = "err.ECR-SUB-4221.ownRecalculationPending";

    /// <summary>integ-submitted-sheet-receives-pi: refusal key while a refresh from PI of the period is still running.</summary>
    public const string SourceRefreshMessageKey = "err.ECR-SUB-4221.sourceRefreshPending";

    /// <summary>Кидає <see cref="BusinessRuleException"/>, якщо місяць документа ще чекає каскаду від зміни джерела.</summary>
    /// <param name="gate">Ворота; <c>null</c> (тестові фабрики обробників) — перевірки немає.</param>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKey">Період аркуша.</param>
    /// <param name="action">Назва дії для тексту в журналі («Подання», «Затвердження»).</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task EnsureNotPendingAsync(
        ISourceCascadePendingGate? gate, long documentId, int periodKey, string action, CancellationToken ct)
    {
        var refusal = await FindAsync(gate, documentId, periodKey, action, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            throw refusal;
        }
    }

    /// <summary>
    /// ✎ validate-submit-parity: та сама відмова, що кидає <see cref="EnsureNotPendingAsync"/>, але БЕЗ кидання — «Перевірити»
    /// показує її знахідкою. <c>null</c> — ворота немає або перерахунок не йде.
    /// </summary>
    public static async Task<BusinessRuleException?> FindAsync(
        ISourceCascadePendingGate? gate, long documentId, int periodKey, string action, CancellationToken ct)
    {
        if (gate is null)
        {
            return null;
        }

        var reason = await gate.GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (reason == CascadePendingReason.None)
        {
            return null;
        }

        // integ-submitted-sheet-receives-pi (DESIGN §5): a refresh from PI is still running - its own text.
        if (reason == CascadePendingReason.SourceRefresh)
        {
            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{action}: period {periodKey} of document {documentId} is still being refreshed from PI."),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SourceRefreshMessageKey,
                    ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                });
        }

        var own = reason == CascadePendingReason.OwnRecalculation;
        var message = own
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{action} неможливе: період {periodKey} документа {documentId} ще перераховується (жива задача перерахунку чи формул документа).")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{action} неможливе: період {periodKey} документа {documentId} ще перераховується після зміни документа-джерела.");
        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            message,
            new Dictionary<string, object?>
            {
                ["messageKey"] = own ? OwnRecalculationMessageKey : MessageKey,
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
            });
    }
}
