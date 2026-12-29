using Ecr.Application.Errors;
using Ecr.Application.Periods.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Periods;

/// <summary>Календар періодів проєкту для UI (ФВ-1.13).</summary>
/// <remarks>
/// ⚠ Межі віддаються в **поясі майданчика**, а не в UTC. «Кінець січня» на
/// майданчику і в UTC — різні моменти, і саме на цій різниці ламається
/// закриття періоду опівночі (D-68). У базі вони зберігаються в UTC — інакше
/// порівняння в запитах залежало б від поясу; переводить їх саме цей шар,
/// один раз і на межі системи.
/// </remarks>
public sealed class GetPeriodCalendarHandler(
    IPeriodStore periods,
    Security.IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    ICampaignSummaryStore sheetCounts,
    // ✎ project-window (етап 2, §5.2 п. 9): чинне зміщення вікна проєкту; `null` (тести) — 45 і вбудований резолвер.
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    IProjectRecalculationFailures? recalculationFailures = null)
{
    /// <summary>Повертає календар проєкту.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="withSheetCounts">
    /// Додати <c>NotSubmittedSheets</c> до кожного періоду (UI-33, D1). За замовчуванням ні: календар читають на
    /// кожній сторінці документів, а агрегат по аркушах потрібен лише сторінці періодів.
    /// </param>
    /// <param name="withRecalculationFailure">
    /// Add <see cref="PeriodCalendarDto.RecalculationFailure"/>: one more statement, so only the project page asks for it.
    /// </param>
    /// <param name="known">C06: the reader's profile the caller has already read in this request; <c>null</c> - it is read here.</param>
    public async Task<PeriodCalendarDto> HandleAsync(
        int projectId, CancellationToken ct, bool withSheetCounts = false, bool withRecalculationFailure = false,
        Security.AccessProfile? known = null)
    {
        // ⛔ Право перевіряється ТУТ (`A7-53`). До цього ендпоінт мав лише
        // `[Authorize]`, тобто оголошене контрактом право не перевіряв ніхто.
        var profile = known ?? await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, "Document.View", ct)
            .ConfigureAwait(false);

        // ⛔ Q-246: `Document.View` — глобальне право «працює з документами
        // взагалі», не «бачить кожен проєкт» (саме тому `ListProjectsHandler`
        // фільтрує перелік проєктів за грантом). Без гранта будь-хто з
        // `Document.View` бачив повний календар ЧУЖОГО проєкту.
        // ⚠ D-214: календар — рівень документа, його відкриває й роль, звужена
        // аркушами чи періодами (`SeesDocumentsOf` — саме так і рахує
        // `ProjectVisibility`).
        //
        // ⛔ S17: і відмова на чужий проєкт — та сама, що на неіснуючий
        // (`ECR-PRJ-0404`, `ProjectVisibility`), а не `403`: різниця 404/403
        // розповідала, які id проєктів існують.
        // ✎ D-443: учасник документа без ролі на проєкт бачить календар проєкту свого документа (сторінка документа
        // вибирає за ним період) — лише з діючим наданням у документі цього проєкту і без заборони проєкту. Відмова —
        // та сама 404, що й на чужий проєкт.
        var byParticipation = !profile.SeesDocumentsOf(projectId)
                              && profile.HasDocumentParticipations
                              && await access.ParticipatesInProjectAsync(profile, projectId, ct).ConfigureAwait(false);
        if (!byParticipation)
        {
            // ✎ P-1129-ACCESS (3c): у режимі власника — і власник без ViewAll (Legacy — рівно RequireVisible).
            byParticipation = await ProjectVisibility.RequireKnownAsync(access, profile, projectId, ct).ConfigureAwait(false);
        }

        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw ProjectVisibility.NotFound(projectId);

        // ⛔ ФВ-6.14: право — у ЦЬОМУ проєкті (учасник документа — правом, яке дає надання, D-443).
        if (!byParticipation)
        {
            Security.PermissionCheck.RequireIn(profile, "Document.View", projectId);
        }

        var zone = TimeZoneInfo.FindSystemTimeZoneById(project.TimeZoneId);

        // ⛔ Q-337, lane 2 UI-аудиту: сторінка Periods показувала «Grace
        // until»/«Range» без жодного зв'язку з чотирма цифрами політики
        // (`Open offset`/`Grace offset`/`Hard-close offset`/`Year grace`) —
        // ярлик `+15/45` у формі створення проєкту показує лише два з
        // чотирьох, і НЕ на цій сторінці взагалі. Політика проєкту вже
        // завантажується для інших операцій (`RecomputeBoundaries` під час
        // побудови календаря) — тут вона потрібна лише для тултипів клієнта,
        // тож окремий запит виправданий саме цим.
        var policy = await periods.GetPolicyAsync(project.PeriodPolicyId, ct).ConfigureAwait(false);

        // ⛔ R-8: не подані аркуші — лише читачу, який бачить усі аркуші проєкту (немає заборон і низьких грантів,
        // проєкт відкритий без звуження ролі); інакше `null`. Запит не виконується взагалі, коли число не віддається.
        var notSubmitted = withSheetCounts && Security.SheetVisibility.SeesAllSheets(profile, projectId)
            ? await sheetCounts.NotSubmittedSheetsByPeriodAsync(projectId, ct).ConfigureAwait(false)
            : null;

        // ✎ project-window (§5.2 п. 9): ЧИННЕ зміщення вікна проєкту — своє або системне типове (резолвер), а не число
        // політики. Поле контракту лишається тим самим (`projectYearGraceOffsetDays`), клієнт працює без змін.
        var window = await windowResolver.ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), ct)
            .ConfigureAwait(false);

        // ✎ F-2 (рішення власника 17.12, «шаблон не може бути ширшим за проєкт»): межі місяця в календарі — не пізніше
        // кінця вікна проєкту, min(політика, вікно); та сама межа, за якою стан закриває місяць (YearGraceWindow.Clip).
        var items = project.Periods
            .OrderBy(p => p.PeriodKeyValue)
            .Select(p => new PeriodDto(
                p.Id,
                p.PeriodKeyValue,
                p.PeriodKeyValue / 100,
                p.Sequence,

                // Стан — ЗБЕРЕЖЕНЕ значення (ФВ-1.12): тут воно читається, а не
                // перераховується. Інакше два запити на межі доби показали б
                // різні календарі.
                p.State,
                ToSite(p.ComputedOpenAt, zone),
                ToSite(Clip(p.ComputedCloseAt, window), zone),
                ToSite(Clip(p.ComputedGraceAt, window), zone),

                // Поточний період — підказка UI, а не правило доступу (D-77).
                project.CurrentPeriodId == p.Id,
                p.ReopenedUntil is { } until ? ToSite(until, zone) : null,

                // ⛔ Календарний кінець періоду — та сама дата, що й
                // `PeriodBounds.PeriodEnd` у PATCH комірок. Клієнт не виводить її
                // з `PeriodKey`: для квартальних і річних проєктів `YYYYMM` хибний
                // (D1-02, `PeriodKey.cs`).
                p.PeriodEnd,
                notSubmitted is null ? null : notSubmitted.GetValueOrDefault(p.PeriodKeyValue),
                p.PeriodStart))
            .ToList();

        // The number is of the whole project, like the sheets that are not submitted: only for a reader of the whole project.
        var failure = withRecalculationFailure && recalculationFailures is not null
                      && profile.SeesDocumentsOf(projectId) && Security.SheetVisibility.SeesAllSheets(profile, projectId)
            ? await recalculationFailures.LastAsync(projectId, ct).ConfigureAwait(false)
            : null;

        var policyDto = new PeriodPolicyDto(
            policy.Id, policy.Code, policy.OpenOffsetDays, policy.GraceOffsetDays,
            policy.HardCloseOffsetDays, policy.YearGraceOffsetDays);

        return new PeriodCalendarDto(
            project.Id, project.TimeZoneId, project.PeriodKind, project.CurrentPeriodMode, policyDto, items,
            window.OffsetDays)
        {
            WindowOffsetDays = project.WindowOffsetDays,
            WindowOffsetSource = window.Source,
            EffectiveWindowOffsetDays = window.OffsetDays,
            WindowEndsAtUtc = window.EndsAtUtc,
            RecalculationFailure = failure is null
                ? null
                : new ProjectRecalculationFailureDto(failure.FailedAt, failure.Documents, failure.ErrorCode),
        };
    }

    /// <summary>Межа місяця, обрізана кінцем вікна проєкту (F-2); непорахована межа лишається як є.</summary>
    private static DateTime Clip(DateTime utc, ProjectWindow window)
        => utc == default ? utc : window.Grace.Clip(utc);

    /// <summary>UTC → момент у поясі майданчика зі збереженим зсувом.</summary>
    private static DateTimeOffset ToSite(DateTime utc, TimeZoneInfo zone)
        => TimeZoneInfo.ConvertTime(
            new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), zone);
}
