// src/Ecr.Application/Workflow/GetSourceImpactHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>Залежний документ × період у відповіді оцінки впливу.</summary>
/// <param name="BindingCode">Код зв'язки.</param>
/// <param name="TemplateCode">Код шаблону залежного документа.</param>
/// <param name="DocumentId">Залежний документ.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="DocumentKey">Бізнес-ключ документа.</param>
/// <param name="PeriodKey">Період залежного документа.</param>
/// <param name="Approved">Період затверджено (перерахунок його не чіпає, він застаріє).</param>
/// <param name="WillRecalculate">Період буде перераховано (незатверджений).</param>
/// <param name="Sheets">Аркуші залежного документа за період: які буде, а які не буде перераховано (затверджені пропускаються).</param>
/// <param name="SkipReason">
/// Чому не буде перераховано: <c>approved</c> — затверджений період перерахунок пропускає (D-493/D-510); <c>dependentsOff</c> —
/// зв'язка не перераховує залежних; <c>notWritable</c> — у період писати не можна; <c>closed</c> — період закритий, а вікно
/// проєкту закінчилось чи проєкт в архіві (закритий для вводу місяць У ВІКНІ перераховується); інакше <c>null</c>.
/// </param>
/// <param name="Reason">
/// ✎ Чому період у переліку: <c>sourceMonth</c> — володіє зміненим місяцем джерела; <c>sourceYear</c> — зміну не звужено до
/// місяців (<see cref="SourceImpactDto.WholeYearReason"/>); <c>readsYear</c> — шаблон читає джерело за рік; <c>crossMonth</c> —
/// формули читають обчислені числа місяця <paramref name="ReadsPeriodKey"/>; <c>readerPass</c> — методологія читає числа
/// перерахованого місяця.
/// </param>
/// <param name="ReadsPeriodKey">Для <c>crossMonth</c> — місяць, числа якого читає період; інакше <c>null</c>.</param>
public sealed record SourceImpactConsumerDto(
    string BindingCode, string TemplateCode, long DocumentId, string ProjectCode, string DocumentKey, int PeriodKey, bool Approved,
    bool WillRecalculate, string? SkipReason, IReadOnlyList<SourceImpactSheetDto> Sheets, string Reason, int? ReadsPeriodKey);

/// <summary>Аркуш залежного періоду в оцінці впливу.</summary>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="SheetCode">Код аркуша.</param>
/// <param name="Approved">Аркуш затверджено (без рядка стану — ні).</param>
/// <param name="WillRecalculate">Аркуш буде перераховано (не затверджений).</param>
public sealed record SourceImpactSheetDto(int SheetDefId, string SheetCode, bool Approved, bool WillRecalculate);

/// <summary>Вплив дії над документом-джерелом на залежні документи (B80 N5, D-554).</summary>
/// <param name="Action"><c>approve</c> | <c>reopen</c>.</param>
/// <param name="Policy">Політика: <c>None</c> | <c>Warn</c> | <c>ConfirmWithReason</c> | <c>Block</c>.</param>
/// <param name="Required">Дія потребує підтвердження (чи відмовляє): політика не <c>None</c> і є затверджені залежні.</param>
/// <param name="Blocked">Дію відхилить сервер (<c>Block</c> і є затверджені залежні).</param>
/// <param name="ReasonRequired">Підтвердження потребує причини (<c>ConfirmWithReason</c>).</param>
/// <param name="ImpactHash">Відбиток впливу: його клієнт повертає в <c>confirmedImpact.hash</c>.</param>
/// <param name="SourceMonths">Місяці джерела <c>yyyyMM</c>, які зміна донесе до каскаду (увесь рік — усі місяці року).</param>
/// <param name="DependentCount">Усього залежних періодів.</param>
/// <param name="ApprovedCount">З них затверджених.</param>
/// <param name="CanRecalculateApproved">Викликач має право <c>Calculation.RecalculateApprovedDependents</c> (діалог показує галочку «й затверджені»).</param>
/// <param name="WholeYearReason">
/// ✎ Чому зміну джерела не звужено до місяців (каскад будить увесь рік споживачів): <c>periodApproval</c> |
/// <c>editedMonthsUnknown</c> | <c>queueWithoutMonths</c> | <c>annualColumn</c> | <c>sourceSpreadsMonths</c>; <c>null</c> — звужено.
/// </param>
/// <param name="Consumers">УСІ залежні (метадані: документ, шаблон, період, статус; без даних комірок), не більше <see cref="GetSourceImpactHandler.MaxConsumers"/>; решту показує <c>DependentCount</c>.</param>
public sealed record SourceImpactDto(
    string Action,
    string Policy,
    bool Required,
    bool Blocked,
    bool ReasonRequired,
    string ImpactHash,
    IReadOnlyList<int> SourceMonths,
    int DependentCount,
    int ApprovedCount,
    IReadOnlyList<SourceImpactConsumerDto> Consumers,
    bool CanRecalculateApproved,
    string? WholeYearReason);

/// <summary>
/// B80 N5 (D-554): <c>GET /documents/{id}/source-impact</c> — що зачепить затвердження чи повернення в роботу аркуша
/// документа-джерела: залежні документи й місяці, які вже затверджено, політика зв'язки і відбиток впливу.
/// </summary>
/// <remarks>
/// ⚠ Читання, без змін. Видимість — як у самої дії (документ і аркуш, <c>404</c> інакше); залежні документи показуються УСІ
/// (рішення людини 19.11: людина має бачити все, щоб розуміти, що станеться) — лише метадані, без даних комірок.
/// </remarks>
public sealed class GetSourceImpactHandler(
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IDocumentStore documents,
    IWorkflowStore workflow,
    ISourceImpactAssessor assessor)
{
    /// <summary>Скільки залежних віддає відповідь найбільше (решта лічиться).</summary>
    public const int MaxConsumers = 500;

    /// <summary>Причина пропуску: період затверджено.</summary>
    public const string SkipReasonApproved = "approved";

    /// <summary>Вплив дії.</summary>
    /// <param name="documentId">Документ-джерело.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="action"><c>approve</c> чи <c>reopen</c>.</param>
    /// <param name="sheetCopyId">Копія аркуша; не <c>null</c> — впливу немає (копія залежних не годує).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="editedMonths">
    /// ✎ Для <c>edit</c> річного/квартального джерела — місяці (1–12) МІСЯЧНИХ колонок правки; <c>null</c> — невідомо (увесь рік).
    /// </param>
    public async Task<SourceImpactDto> HandleAsync(
        long documentId, int sheetDefId, int periodKey, string action, long? sheetCopyId, CancellationToken ct,
        IReadOnlyCollection<int>? editedMonths = null)
    {
        var change = action?.ToUpperInvariant() switch
        {
            "APPROVE" => SourceApprovalChange.Approved,
            "REOPEN" => SourceApprovalChange.Reopened,
            "EDIT" => SourceApprovalChange.Edited,
            _ => throw new BusinessRuleException(
                Ecr.Domain.Errors.ErrorCodes.RequestInvalid,
                "action: approve | reopen.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.sourceImpactActionInvalid" }),
        };

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });
        var key = PeriodKey.Parse(periodKey);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        await Documents.DocumentVisibility.RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);
        await Documents.DocumentVisibility
            .RequireSheetVisibleAsync(documents, access, profile, documentId, sheetDefId, key, ct).ConfigureAwait(false);

        // Дія, що джерела не змінює, впливу не має: копія аркуша; повернення НЕ із затвердженого; проміжний крок маршруту
        // (лише остаточне затвердження міняє те, що бачать залежні) — ті самі умови, що й у самої дії.
        var name = change switch
        {
            SourceApprovalChange.Approved => "approve",
            SourceApprovalChange.Reopened => "reopen",
            _ => "edit",
        };
        var canRecalculateApproved = PermissionCheck.IsGranted(profile, SourceImpactCheck.RecalculateApprovedPermission);
        if (sheetCopyId is not null
            || !await ActionChangesSourceAsync(documentId, sheetDefId, key, change, ct).ConfigureAwait(false))
        {
            return new SourceImpactDto(
                name, nameof(DocumentSourcePolicy.None), false, false, false, string.Empty, [], 0, 0, [], canRecalculateApproved, null);
        }

        var impact = await assessor
            .AssessAsync(documentId, sheetDefId, periodKey, change, change == SourceApprovalChange.Edited ? editedMonths : null, ct)
            .ConfigureAwait(false);

        // ✎ Рішення людини 19.11 (D-554): людина бачить УСІХ залежних, щоб розуміти, що станеться, — лише метадані
        // (документ, шаблон, період, статус), без даних комірок і без посилання на відкриття; права перегляду не питаємо.
        var visible = impact.Consumers
            .Take(MaxConsumers)
            .Select(c => new SourceImpactConsumerDto(
                c.BindingCode, c.TemplateCode, c.DocumentId, c.ProjectCode, c.DocumentKey, c.PeriodKey, c.Approved,
                WillRecalculate: c.WillRecalculate, SkipReason: c.SkipReason,
                Sheets: c.Sheets
                    .Select(sh => new SourceImpactSheetDto(sh.SheetDefId, sh.SheetCode, sh.Approved, c.WillRecalculate && !sh.Approved))
                    .ToList(),
                Reason: c.Reason,
                ReadsPeriodKey: c.ReadsPeriodKey))
            .ToList();

        return new SourceImpactDto(
            name,
            impact.Policy.ToString(),
            // Правка комірки — лише відомості: сервер її не блокує й підтвердження не вимагає (рішення людини 19.11).
            change != SourceApprovalChange.Edited && impact.Required,
            change != SourceApprovalChange.Edited && impact.Required && impact.Policy == DocumentSourcePolicy.Block,
            change != SourceApprovalChange.Edited && impact.Required && impact.Policy == DocumentSourcePolicy.ConfirmWithReason,
            impact.Hash,
            impact.SourceMonths,
            impact.Consumers.Count,
            impact.ApprovedCount,
            visible,
            canRecalculateApproved,
            impact.WholeYearReason);
    }

    private async Task<bool> ActionChangesSourceAsync(
        long documentId, int sheetDefId, PeriodKey key, SourceApprovalChange change, CancellationToken ct)
    {
        // Правка комірки — стану аркуша не питаємо: чернетка може й не мати рядка стану.
        if (change == SourceApprovalChange.Edited)
        {
            return true;
        }

        var sheets = await workflow.GetSheetsAsync(documentId, key, ct).ConfigureAwait(false);
        var state = sheets.FirstOrDefault(s => s.SheetDefId == sheetDefId && s.SheetCopyId is null);
        if (state is null)
        {
            return false;
        }

        if (change == SourceApprovalChange.Reopened)
        {
            return state.Status == Domain.Enums.DocumentStatus.Approved;
        }

        if (state.Status != Domain.Enums.DocumentStatus.Submitted)
        {
            return false;
        }

        var step = await access.CurrentApprovalStepOfAsync(documentId, sheetDefId, key, null, ct).ConfigureAwait(false);
        return step is not { NextStepId: not null };
    }
}
