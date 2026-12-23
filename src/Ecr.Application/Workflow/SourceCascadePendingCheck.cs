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

    /// <summary>
    /// Catalog key: nothing is queued, but the month was calculated from source data that has changed since. Submission would fix
    /// the old numbers; the person recalculates the document first.
    /// </summary>
    public const string SourceDataChangedMessageKey = "err.ECR-SUB-4221.sourceDataChanged";

    /// <summary>
    /// Whether the sheet was calculated from source data that has changed since. Asked BEFORE the locks of a submission: the answer
    /// reads the state of the source document, and holding the sheet does not keep a source from changing anyway - a change one
    /// moment later would find the sheet submitted.
    /// </summary>
    /// <param name="gate">The gate; <c>null</c> - no check.</param>
    /// <param name="documentId">Consumer document.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="sheetDefId">The sheet being submitted; <c>null</c> - the check of the whole document.</param>
    /// <param name="sheetCopyId">The copy of the sheet; <c>null</c> - the original.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<bool> IsOutdatedAsync(
        ISourceCascadePendingGate? gate, long documentId, int periodKey, int? sheetDefId, long? sheetCopyId, CancellationToken ct)
        => gate is not null
           && await gate.SourceDataChangedAsync(documentId, periodKey, sheetDefId, sheetCopyId, ct).ConfigureAwait(false);

    /// <summary>
    /// The refusal of a SUBMISSION: a pending recalculation (<see cref="FindAsync"/>), otherwise numbers from older source data.
    /// Approval asks only the first: a submitted sheet keeps what was submitted.
    /// </summary>
    /// <param name="gate">The gate; <c>null</c> - no check.</param>
    /// <param name="documentId">Consumer document.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="outdated">Answer of <see cref="IsOutdatedAsync"/>.</param>
    /// <param name="action">Name of the action for the log text.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<BusinessRuleException?> FindForSubmissionAsync(
        ISourceCascadePendingGate? gate, long documentId, int periodKey, bool outdated, string action, CancellationToken ct)
    {
        var pending = await FindAsync(gate, documentId, periodKey, action, ct).ConfigureAwait(false);
        if (pending is not null || !outdated)
        {
            return pending;
        }

        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Submission refused: source data of period {periodKey} of document {documentId} changed after its last calculation."),
            new Dictionary<string, object?>
            {
                ["messageKey"] = SourceDataChangedMessageKey,
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
            });
    }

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
