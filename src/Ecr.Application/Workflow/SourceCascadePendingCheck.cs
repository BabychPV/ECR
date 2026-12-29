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

    /// <summary>Catalog key: a stored recalculation of the project cannot be read (<see cref="CascadePendingReason.NotQueued"/>).</summary>
    public const string NotQueuedMessageKey = "err.ECR-SUB-4221.recalculationNotQueued";

    /// <summary>
    /// Catalog key of a WARNING, not of a refusal: that recalculation is older than the limit
    /// (<see cref="CascadePendingReason.NotQueuedOverdue"/>).
    /// </summary>
    public const string OverdueMessageKey = "err.ECR-SUB-4221.recalculationOverdue";

    /// <summary>integ-recalc-self-heal: a methodology was published and the recalculation starts in a moment; nothing to do.</summary>
    public const string PublishWaitingMessageKey = "err.ECR-SUB-4221.publishWaiting";

    /// <summary>The recalculation of the document after a publish cannot be queued; the reader may recalculate it by hand.</summary>
    public const string PublishFailingMessageKey = "err.ECR-SUB-4221.publishFailing";

    /// <summary>The same for a reader who may not recalculate: the text names who may.</summary>
    public const string PublishFailingNoRightMessageKey = "err.ECR-SUB-4221.publishFailingNoRight";

    /// <summary>The same for a reader who may not see one of the months to be recalculated: none is named.</summary>
    public const string PublishFailingHiddenMessageKey = "err.ECR-SUB-4221.publishFailingHidden";

    /// <summary>The same for a source document: that one has to be recalculated.</summary>
    public const string PublishSourceFailingMessageKey = "err.ECR-SUB-4221.publishSourceFailing";

    /// <summary>The same for a reader who may open the source document, but may not see one of its months: none is named.</summary>
    public const string PublishSourceFailingMonthsHiddenMessageKey = "err.ECR-SUB-4221.publishSourceFailingMonthsHidden";

    /// <summary>The same for a reader who may not open the source document: neither it nor its months are named, as in Issues.</summary>
    public const string PublishSourceFailingHiddenMessageKey = "err.ECR-SUB-4221.publishSourceFailingHidden";

    /// <summary>The publish could not even be divided into documents: a recalculation by hand does not help.</summary>
    public const string PublishNotPreparedMessageKey = "err.ECR-SUB-4221.publishNotPrepared";

    /// <summary>The recalculation of the document after a change of its project cannot be queued.</summary>
    public const string QueueFailingMessageKey = "err.ECR-SUB-4221.queueFailing";

    /// <summary>A month was opened and its recalculation cannot be queued; the reader may recalculate the document, and that is enough.</summary>
    public const string OpenedMonthFailingMessageKey = "err.ECR-SUB-4221.openedMonthFailing";

    /// <summary>The same for a reader who may not recalculate: the text names who may.</summary>
    public const string OpenedMonthFailingNoRightMessageKey = "err.ECR-SUB-4221.openedMonthFailingNoRight";

    /// <summary>The same for a reader who may not see one of those months: none is named.</summary>
    public const string OpenedMonthFailingHiddenMessageKey = "err.ECR-SUB-4221.openedMonthFailingHidden";

    /// <summary>The same for a recalculation after a change of a source document.</summary>
    public const string QueueSourceFailingMessageKey = "err.ECR-SUB-4221.queueSourceFailing";

    /// <summary>The recalculation of the whole project waits or runs, and the document has no job of its own yet.</summary>
    public const string ProjectPendingMessageKey = "err.ECR-SUB-4221.projectRecalculationPending";

    /// <summary>The same for the recalculation after a change of a registry.</summary>
    public const string RegistryPendingMessageKey = "err.ECR-SUB-4221.registryRecalculationPending";

    /// <summary>Somebody asked for the newest values of the sources, and they are on their way.</summary>
    public const string SourceRefreshMessageKey = "err.ECR-SUB-4221.sourceRefreshPending";

    /// <summary>All texts about a published methodology.</summary>
    public static IReadOnlyList<string> PublishMessageKeys { get; } =
    [
        PublishWaitingMessageKey, PublishFailingMessageKey, PublishFailingNoRightMessageKey, PublishFailingHiddenMessageKey,
        PublishSourceFailingMessageKey, PublishSourceFailingMonthsHiddenMessageKey, PublishSourceFailingHiddenMessageKey, PublishNotPreparedMessageKey,
    ];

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
    /// <param name="mayRecalculate">Whether the reader may recalculate the whole document; asked only when a publish or the recalculation of an opened month keeps failing.</param>
    /// <param name="maySeeSource">Whether the reader may open the source document (its id); <c>null</c> - no, it is not named.</param>
    /// <param name="seesMonth">Whether the reader sees a month of a document (<see cref="Documents.NamedMonths.For"/>); <c>null</c> - no, no month is named.</param>
    /// <param name="names">Names of the periods; <c>null</c> - they are written as months.</param>
    public static async Task<BusinessRuleException?> FindForSubmissionAsync(
        ISourceCascadePendingGate? gate, long documentId, int periodKey, bool outdated, string action, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? mayRecalculate = null, Func<long, CancellationToken, Task<bool>>? maySeeSource = null,
        Func<long, int, CancellationToken, Task<bool>>? seesMonth = null, PeriodNames? names = null)
    {
        var pending = await FindAsync(gate, documentId, periodKey, action, ct, mayRecalculate, maySeeSource, seesMonth, names).ConfigureAwait(false);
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
    /// <param name="mayRecalculate">
    /// Whether the reader may recalculate the whole document; asked only when a publish or the recalculation of an opened month keeps failing. <c>null</c> - no.
    /// </param>
    /// <param name="maySeeSource">Whether the reader may open the source document (its id); <c>null</c> - no, it is not named.</param>
    /// <param name="seesMonth">Whether the reader sees a month of a document (<see cref="Documents.NamedMonths.For"/>); <c>null</c> - no, no month is named.</param>
    /// <param name="names">Names of the periods; <c>null</c> - they are written as months.</param>
    public static async Task EnsureNotPendingAsync(
        ISourceCascadePendingGate? gate, long documentId, int periodKey, string action, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? mayRecalculate = null, Func<long, CancellationToken, Task<bool>>? maySeeSource = null,
        Func<long, int, CancellationToken, Task<bool>>? seesMonth = null, PeriodNames? names = null)
    {
        var refusal = await FindAsync(gate, documentId, periodKey, action, ct, mayRecalculate, maySeeSource, seesMonth, names).ConfigureAwait(false);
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
        ISourceCascadePendingGate? gate, long documentId, int periodKey, string action, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? mayRecalculate = null, Func<long, CancellationToken, Task<bool>>? maySeeSource = null,
        Func<long, int, CancellationToken, Task<bool>>? seesMonth = null, PeriodNames? names = null)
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

        if (reason == CascadePendingReason.SourceRefresh)
        {
            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{action}: the newest values of the sources are on their way to period {periodKey} of document {documentId}."),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SourceRefreshMessageKey,
                    ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                });
        }

        if (reason == CascadePendingReason.NotQueued)
        {
            var waiting = await gate.GetWaitingAsync(documentId, periodKey, ct).ConfigureAwait(false);
            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Refused: a stored recalculation of the project of document {documentId} cannot be read (intent {waiting?.IntentId})."),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = NotQueuedMessageKey,
                    ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                    ["minutes"] = Math.Max(1, waiting?.HeldMinutes ?? 1).ToString(CultureInfo.InvariantCulture),
                    ["intentId"] = waiting?.IntentId.ToString(CultureInfo.InvariantCulture),
                });
        }

        if (reason == CascadePendingReason.PublishedMethodology
            && await gate.GetPublishHoldAsync(documentId, periodKey, ct).ConfigureAwait(false) is { } hold)
        {
            return await PublishRefusalAsync(hold, documentId, periodKey, action, mayRecalculate, maySeeSource, seesMonth, names, ct).ConfigureAwait(false);
        }

        var own = reason == CascadePendingReason.OwnRecalculation;
        if (await gate.GetQueueHoldAsync(documentId, periodKey, ct).ConfigureAwait(false) is { } failing)
        {
            var opened = own ? failing.OpenedMonths : null;
            var openedText = opened is null ? null : await Documents.NamedMonths.TextAsync(documentId, opened, seesMonth, ct, names).ConfigureAwait(false);
            var key = opened is null
                ? own ? QueueFailingMessageKey : QueueSourceFailingMessageKey
                : openedText is null ? OpenedMonthFailingHiddenMessageKey
                : mayRecalculate is not null && await mayRecalculate(ct).ConfigureAwait(false)
                    ? OpenedMonthFailingMessageKey
                    : OpenedMonthFailingNoRightMessageKey;
            var details = new Dictionary<string, object?>
            {
                ["messageKey"] = key,
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                ["attempts"] = failing.FailedAttempts.ToString(CultureInfo.InvariantCulture),
                ["minutes"] = failing.RetryInMinutes.ToString(CultureInfo.InvariantCulture),
                ["nextAttemptAt"] = failing.NextAttemptAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["intentId"] = failing.IntentId.ToString(CultureInfo.InvariantCulture),
            };
            if (openedText is not null)
            {
                details["months"] = openedText;
            }

            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{action}: period {periodKey} of document {documentId} waits for a recalculation that could not be queued (intent {failing.IntentId}, failed attempts: {failing.FailedAttempts})."),
                details);
        }

        if (own && await gate.GetSharedJobAsync(documentId, periodKey, ct).ConfigureAwait(false) is { } shared)
        {
            return new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{action}: period {periodKey} of document {documentId} waits for a job of many documents (registry: {shared.OfRegistry}, {shared.Percent}%, {shared.Ahead} ahead, {shared.Minutes} min)."),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = shared.OfRegistry ? RegistryPendingMessageKey : ProjectPendingMessageKey,
                    ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                    ["percent"] = shared.Percent.ToString(CultureInfo.InvariantCulture),
                    ["ahead"] = shared.Ahead.ToString(CultureInfo.InvariantCulture),
                    ["minutes"] = shared.Minutes.ToString(CultureInfo.InvariantCulture),
                });
        }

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
    /// The warning of "Validate" after <see cref="FindAsync"/> found no refusal: a stored recalculation that cannot be read is older than it
    /// may hold the month, so nothing stops the submission although the numbers may be old.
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
            "A stored recalculation of this project cannot be read; the numbers of this document may be out of date.",
            TableDefId: 0,
            RowKey: null,
            ColumnCode: null,
            BlocksSave: false,
            MessageKey: OverdueMessageKey,
            Params: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                ["minutes"] = waiting.WaitingMinutes.ToString(CultureInfo.InvariantCulture),
                ["intentId"] = waiting.IntentId.ToString(CultureInfo.InvariantCulture),
            });
    }

    private static async Task<BusinessRuleException> PublishRefusalAsync(
        PublishHold hold, long documentId, int periodKey, string action, Func<CancellationToken, Task<bool>>? mayRecalculate,
        Func<long, CancellationToken, Task<bool>>? maySeeSource, Func<long, int, CancellationToken, Task<bool>>? seesMonth, PeriodNames? names,
        CancellationToken ct)
    {
        // The rule of the Issues panel (GetCalculationIssuesHandler): a source document is named only to a reader who may open it.
        var named = hold is { FailedAttempts: > 0, SourceDocumentId: { } sourceId } && maySeeSource is not null
                    && await maySeeSource(sourceId, ct).ConfigureAwait(false);
        // The months are of the document to be recalculated: the limits of the source are asked for a source.
        var ofSource = hold.SourceDocument is not null;
        var months = hold is { FailedAttempts: > 0, PeriodKeys.Count: > 0 } && (named || !ofSource)
            ? await Documents.NamedMonths
                .TextAsync(ofSource ? hold.SourceDocumentId!.Value : documentId, hold.PeriodKeys, seesMonth, ct, names).ConfigureAwait(false)
            : null;
        var key = hold switch
        {
            { FailedAttempts: 0 } => PublishWaitingMessageKey,
            { PeriodKeys.Count: 0 } => PublishNotPreparedMessageKey,
            { SourceDocument: not null } => !named ? PublishSourceFailingHiddenMessageKey
                : months is null ? PublishSourceFailingMonthsHiddenMessageKey
                : PublishSourceFailingMessageKey,
            _ when months is null => PublishFailingHiddenMessageKey,
            _ => mayRecalculate is not null && await mayRecalculate(ct).ConfigureAwait(false)
                ? PublishFailingMessageKey
                : PublishFailingNoRightMessageKey,
        };
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = key,
            ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
            ["methodology"] = hold.Methodology,
        };
        if (hold.FailedAttempts > 0)
        {
            details["attempts"] = hold.FailedAttempts.ToString(CultureInfo.InvariantCulture);
            details["minutes"] = hold.RetryInMinutes.ToString(CultureInfo.InvariantCulture);
            details["nextAttemptAt"] = hold.NextAttemptAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            details["intentId"] = hold.IntentId.ToString(CultureInfo.InvariantCulture);
            if (months is not null)
            {
                details["months"] = months;
            }

            if (named && hold.SourceDocument is { } source)
            {
                details["sourceDocument"] = source;
            }
        }

        return new BusinessRuleException(
            ErrorCodes.SubmitBlocked,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{action}: period {periodKey} of document {documentId} waits for the recalculation after the publish of '{hold.Methodology}' (intent {hold.IntentId}, failed attempts: {hold.FailedAttempts})."),
            details);
    }
}
