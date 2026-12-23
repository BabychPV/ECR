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

    /// <summary>Catalog key: the recalculation is stored but not queued yet, the system does it by itself (<see cref="CascadePendingReason.NotQueued"/>).</summary>
    public const string NotQueuedMessageKey = "err.ECR-SUB-4221.recalculationNotQueued";

    /// <summary>
    /// Catalog key of a WARNING, not of a refusal: the recalculation has not been queued for longer than the limit
    /// (<see cref="CascadePendingReason.NotQueuedOverdue"/>).
    /// </summary>
    public const string OverdueMessageKey = "err.ECR-SUB-4221.recalculationOverdue";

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
        if (reason is CascadePendingReason.None or CascadePendingReason.NotQueuedOverdue)
        {
            return null;
        }

        if (reason == CascadePendingReason.NotQueued)
        {
            var waiting = await gate.GetWaitingAsync(documentId, periodKey, ct).ConfigureAwait(false);
            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Refused: the recalculation of period {periodKey} of document {documentId} is stored but not queued yet."),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = NotQueuedMessageKey,
                    ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                    ["minutes"] = Math.Max(1, waiting?.HeldMinutes ?? 1).ToString(CultureInfo.InvariantCulture),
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

    /// <summary>
    /// The warning of "Validate" after <see cref="FindAsync"/> found no refusal: a stored recalculation waits longer than it may hold
    /// the month, so nothing stops the submission although the numbers may be old.
    /// </summary>
    /// <param name="gate">The gate; <c>null</c> - no check.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The warning; <c>null</c> - nothing waits, or it still holds.</returns>
    public static async Task<Validation.ValidationMessage?> FindOverdueAsync(
        ISourceCascadePendingGate? gate, long documentId, int periodKey, CancellationToken ct)
    {
        if (gate is null
            || await gate.GetWaitingAsync(documentId, periodKey, ct).ConfigureAwait(false) is not { HeldMinutes: 0 } waiting)
        {
            return null;
        }

        return new Validation.ValidationMessage(
            Domain.Enums.ValidationSeverity.Warning,
            ErrorCodes.SubmitBlocked,
            "The recalculation of this document is stored and still waits to be queued; the numbers may be out of date.",
            TableDefId: 0,
            RowKey: null,
            ColumnCode: null,
            BlocksSave: false,
            MessageKey: OverdueMessageKey,
            Params: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                ["minutes"] = waiting.WaitingMinutes.ToString(CultureInfo.InvariantCulture),
            });
    }
}
