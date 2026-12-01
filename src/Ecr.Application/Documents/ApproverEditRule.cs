// src/Ecr.Application/Documents/ApproverEditRule.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// Чи користувач саме зараз може ВИРІШУВАТИ щодо поданого аркуша (Approve/Reject) — погоджувач поточного кроку.
/// </summary>
/// <remarks>
/// ✎ P-1201-SUBMIT-LOCK (людина 01.12): права ПРАВИТИ подане тут більше немає (D-442/D-445 скасовано) — лишилося лише
/// «може вирішувати», за яким клієнт показує Approve/Reject. Назви маршруту й поля (<c>approver-edit</c>,
/// <c>canApproverEdit</c>) — як були: контракт клієнта не змінюється.
/// <para>
/// ⚠ Правило — <see cref="IAccessDecisionService.CanApproveAsync"/>: видимість, аркуш у стані <c>Submitted</c>,
/// роль ПОТОЧНОГО кроку маршруту, грант <c>Approve</c>, не симуляція й не інтеграційний запис.
/// </para>
/// </remarks>
public static class ApproverEditRule
{
    /// <summary>Чи користувач саме зараз — погоджувач поточного кроку цього поданого аркуша.</summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="profile">Профіль прав користувача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="sheetCopyId">Копія аркуша (RS); <c>null</c> — оригінал.</param>
    /// <returns><c>true</c> — рішення (Approve/Reject) сервер пропустить.</returns>
    public static async Task<bool> IsCurrentStepApproverAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey,
        CancellationToken ct, long? sheetCopyId = null)
    {
        ArgumentNullException.ThrowIfNull(access);

        var decision = await access
            .CanApproveOfAsync(profile, documentId, sheetDefId, periodKey, sheetCopyId, ct)
            .ConfigureAwait(false);

        return decision.IsAllowed;
    }
}

/// <summary>Чи може поточний користувач вирішувати щодо поданого аркуша (Approve/Reject).</summary>
/// <param name="CanApproverEdit">
/// <c>true</c> — аркуш поданий, і користувач — погоджувач ПОТОЧНОГО кроку маршруту: клієнт показує Approve/Reject.
/// Правити подане не може ніхто; назва поля — історична (контракт не змінюється).
/// </param>
public sealed record ApproverEditAvailabilityDto(bool CanApproverEdit);

/// <summary>
/// Підказка клієнту «чи пропустить сервер рішення (Approve/Reject) цього користувача».
/// </summary>
/// <remarks>
/// ⚠ Окремий маршрут, а не поле <c>DocumentSummary</c>/<c>DocumentTableDto</c>: перше — спільне з переліком
/// документів, друге — СТРУКТУРА, яку екран читає раз на відкриття. «Чия черга» змінюється з кожним погодженням
/// кроку, а ключ запиту клієнта лежить під префіксом документа × періоду, який скидає кожна дія робочого
/// процесу — та сама схема, що в <c>GET …/recall</c>.
/// </remarks>
public sealed class GetApproverEditAvailabilityHandler(
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на перегляд документа (`02-contracts.md` §9).</summary>
    public const string Permission = "Document.View";

    /// <summary>Рішення для аркуша документа за період.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="sheetCopyId">Копія аркуша (RS); <c>null</c> — оригінал.</param>
    public async Task<ApproverEditAvailabilityDto> HandleAsync(
        long documentId, int sheetDefId, int periodKey, CancellationToken ct, long? sheetCopyId = null)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ Невидимий документ — 404, як і `GET /documents/{id}` (B-08): відповідь «false» розкривала б, що він є.
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        return new ApproverEditAvailabilityDto(
            await ApproverEditRule
                .IsCurrentStepApproverAsync(access, profile, documentId, sheetDefId, PeriodKey.Parse(periodKey), ct, sheetCopyId)
                .ConfigureAwait(false));
    }
}
