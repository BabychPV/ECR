// src/Ecr.Domain/Entities/Workflow/ApprovalEvent.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;

namespace Ecr.Domain.Entities.Workflow;

/// <summary>Дія, що породила запис журналу переходів.</summary>
public enum ApprovalAction : byte
{
    /// <summary>Подання на погодження.</summary>
    Submit = 1,

    /// <summary>Остаточне затвердження (єдиний або останній крок маршруту).</summary>
    Approve = 2,

    /// <summary>Проміжний крок маршруту: стан лишається <c>Submitted</c>.</summary>
    ApproveStep = 3,

    /// <summary>Відхилення з причиною.</summary>
    Reject = 4,

    /// <summary>Повернення в роботу з причиною.</summary>
    Reopen = 5,

    /// <summary>Відкликання поданого автором, доки жоден крок не підписано (<c>BE-31</c>).</summary>
    Recall = 6,

    /// <summary>
    /// Values of a source came into the submitted sheet: it stays <c>Submitted</c>, the reason holds what came and how much of it.
    /// ⛔ Not a decision: whoever looks for the last decision skips it (<see cref="ApprovalEvent.IsDecision"/>).
    /// </summary>
    SourceRefreshed = 7,

    /// <summary>
    /// A person has decided about values of a source that wait for the approved sheet: it stays <c>Approved</c>, the reason holds what was
    /// decided and for how many values. ⛔ Not a decision about the sheet (<see cref="ApprovalEvent.IsDecision"/>).
    /// </summary>
    WaitingValuesDecided = 8,
}

/// <summary>What a <see cref="ApprovalAction.SourceRefreshed"/> row counts; the client shows it as text in the language of the person.</summary>
public static class SourceRefreshWords
{
    /// <summary>Cells changed by a collection or by the events of a source.</summary>
    public const string Cells = "cells";

    /// <summary>Results of methodologies changed by a recalculation.</summary>
    public const string Results = "results";

    /// <summary>New rows of the source that wait until the sheet is returned to work.</summary>
    public const string RowsWaitToAdd = "rowsWaitToAdd";

    /// <summary>Rows the source has no more; they go when the sheet is returned to work.</summary>
    public const string RowsWaitToRemove = "rowsWaitToRemove";

    /// <summary>Cells changed by a refresh from a permit.</summary>
    public const string PermitCells = "permitCells";

    /// <summary>A person decided to leave the approved values and not take those of the source; the sheet stays approved.</summary>
    public const string LeftAsApproved = "leftAsApproved";

    /// <summary>That decision was taken back.</summary>
    public const string LeftTakenBack = "leftTakenBack";

    /// <summary>A person asked for the newest values of the source; what came is a line of its own.</summary>
    public const string Requested = "refreshRequested";
}

/// <summary>
/// Запис журналу переходів стану аркуша за період (<c>BE-11</c>).
/// </summary>
/// <remarks>
/// ⛔ <see cref="ApprovalState"/> тримає лише ОСТАННЄ затвердження, відхилення і
/// перевідкриття, а <c>Submit</c> ще й обнуляє <c>RejectedReason</c> — історії з
/// нього не відновити. Журнал пишеться в тій самій транзакції, що й зміна
/// стану, і лише вставкою: методів зміни в класі немає.
///
/// ⚠ Таблиця починається ПОРОЖНЬОЮ: переходи до міграції
/// <c>BE11ApprovalEvent</c> не відновлювалися. Часткова реконструкція з
/// <c>calc.SubmissionSnapshot</c> і <c>aud.SecurityEvent</c> виглядала б як
/// повна історія, не будучи нею.
/// </remarks>
public sealed class ApprovalEvent : Entity<long>
{
    private ApprovalEvent() { }

    /// <summary>Створює запис переходу.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="fromStatus">Стан ДО дії.</param>
    /// <param name="toStatus">Стан після дії.</param>
    /// <param name="action">Дія.</param>
    /// <param name="byUserId">Хто виконав; <c>null</c> — система.</param>
    /// <param name="at">Момент дії, UTC.</param>
    /// <param name="reason">Причина відхилення або повернення в роботу.</param>
    /// <param name="stepOrdinal">Порядковий номер кроку маршруту, якщо маршрут є.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал (RS).</param>
    public ApprovalEvent(
        long documentId,
        int sheetDefId,
        int periodKey,
        DocumentStatus fromStatus,
        DocumentStatus toStatus,
        ApprovalAction action,
        int? byUserId,
        DateTime at,
        string? reason = null,
        int? stepOrdinal = null,
        long? sheetCopyId = null)
    {
        DocumentId = documentId;
        SheetDefId = sheetDefId;
        PeriodKey = periodKey;
        SheetCopyId = sheetCopyId;
        FromStatus = fromStatus;
        ToStatus = toStatus;
        Action = action;
        ByUserId = byUserId;
        At = at;
        Reason = reason;
        StepOrdinal = stepOrdinal;
    }

    public long DocumentId { get; private set; }
    public int SheetDefId { get; private set; }
    public int PeriodKey { get; private set; }

    /// <summary>
    /// Копія аркуша; <c>null</c> — оригінал (RS). ⚠ Без FK навмисно: журнал — історія, він переживає
    /// видалення копії так само, як зрізи.
    /// </summary>
    public long? SheetCopyId { get; private set; }

    public DocumentStatus FromStatus { get; private set; }
    public DocumentStatus ToStatus { get; private set; }
    public ApprovalAction Action { get; private set; }

    /// <summary>Хто виконав дію; <c>null</c> — системний перехід.</summary>
    public int? ByUserId { get; private set; }

    public DateTime At { get; private set; }
    public string? Reason { get; private set; }

    /// <summary>The owner in whose place the person acted; <c>null</c> - nobody's.</summary>
    public int? StoodInForUserId { get; private set; }

    public int? StepOrdinal { get; private set; }

    /// <summary>Notes in whose place the person acted.</summary>
    /// <param name="ownerUserId">The owner; <c>null</c> - nobody's.</param>
    /// <returns>This event.</returns>
    public ApprovalEvent InPlaceOf(int? ownerUserId)
    {
        StoodInForUserId = ownerUserId;
        return this;
    }

    /// <summary>Whether the action is a decision about the sheet, not a note about its values.</summary>
    /// <param name="action">Action.</param>
    public static bool IsDecision(ApprovalAction action) => action is not (ApprovalAction.SourceRefreshed or ApprovalAction.WaitingValuesDecided);

    /// <summary>
    /// The action that changes neither a value nor a state: whoever asks "has anything changed since" (the nightly recalculation, the month
    /// of a source document) leaves it out.
    /// </summary>
    public const ApprovalAction ChangesNothing = ApprovalAction.WaitingValuesDecided;

    /// <summary>Values of a source came into a submitted sheet, which stays submitted.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
    /// <param name="what">What came: one of the words of <see cref="SourceRefreshWords"/>.</param>
    /// <param name="count">How many cells or rows.</param>
    /// <param name="byUserId">Who asked for it; <c>null</c> — the system.</param>
    /// <param name="at">When, UTC.</param>
    public static ApprovalEvent SourceRefreshed(
        long documentId, int sheetDefId, int periodKey, long? sheetCopyId, string what, int count, int? byUserId, DateTime at)
        => new(
            documentId, sheetDefId, periodKey, DocumentStatus.Submitted, DocumentStatus.Submitted, ApprovalAction.SourceRefreshed,
            byUserId, at, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{what}={count}"), stepOrdinal: null, sheetCopyId);

    /// <summary>A person decided about values of a source that wait for an approved sheet; the sheet stays approved.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
    /// <param name="left">The approved values are left; <c>false</c> — that decision is taken back.</param>
    /// <param name="count">How many values.</param>
    /// <param name="byUserId">Who decided.</param>
    /// <param name="at">When, UTC.</param>
    public static ApprovalEvent WaitingValuesDecided(
        long documentId, int sheetDefId, int periodKey, long? sheetCopyId, bool left, int count, int byUserId, DateTime at)
        => new(
            documentId, sheetDefId, periodKey, DocumentStatus.Approved, DocumentStatus.Approved, ApprovalAction.WaitingValuesDecided, byUserId, at,
            string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{(left ? SourceRefreshWords.LeftAsApproved : SourceRefreshWords.LeftTakenBack)}={count}"),
            stepOrdinal: null, sheetCopyId);

    /// <summary>A person asked for the newest values of the source; the state of the sheet does not change.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet on his screen.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
    /// <param name="status">State of the sheet.</param>
    /// <param name="byUserId">Who asked.</param>
    /// <param name="at">When, UTC.</param>
    public static ApprovalEvent SourceRefreshRequested(
        long documentId, int sheetDefId, int periodKey, long? sheetCopyId, DocumentStatus status, int byUserId, DateTime at)
        => new(
            documentId, sheetDefId, periodKey, status, status, ApprovalAction.SourceRefreshed, byUserId, at, $"{SourceRefreshWords.Requested}=1",
            stepOrdinal: null, sheetCopyId);

    /// <summary>Запис переходу зі стану <paramref name="fromStatus"/> у поточний стан аркуша.</summary>
    /// <param name="state">Стан ПІСЛЯ дії.</param>
    /// <param name="fromStatus">Стан, знятий ДО дії.</param>
    /// <param name="action">Дія.</param>
    /// <param name="byUserId">Хто виконав; <c>null</c> — система.</param>
    /// <param name="at">Момент дії, UTC.</param>
    /// <param name="reason">Причина, якщо дія її вимагає.</param>
    /// <param name="stepOrdinal">Крок маршруту, якщо є.</param>
    /// <param name="stoodInForUserId">The owner in whose place the person acted; <c>null</c> - nobody's.</param>
    public static ApprovalEvent For(
        ApprovalState state,
        DocumentStatus fromStatus,
        ApprovalAction action,
        int? byUserId,
        DateTime at,
        string? reason = null,
        int? stepOrdinal = null,
        int? stoodInForUserId = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new ApprovalEvent(
            state.DocumentId, state.SheetDefId, state.PeriodKey,
            fromStatus, state.Status, action, byUserId, at, reason, stepOrdinal, state.SheetCopyId)
        {
            StoodInForUserId = stoodInForUserId,
        };
    }
}
