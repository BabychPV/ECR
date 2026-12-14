// src/Ecr.Application/Calculations/Subjects/CalcSubjectService.SourceYears.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// ✎ project-window (екран «рік → проєкт-джерело», після етапу 4f): записи <c>calc.CalcSubjectSourceProject</c> суб'єкта —
/// перелік, додавання чи заміна проєкту на рік, видалення запису року.
/// </summary>
/// <remarks>
/// Права: читання — <see cref="ViewPermission"/>; запис і видалення — ті самі два права, що й зміна налаштувань потоку
/// (<see cref="CalcSubjectStreamService.ManagePermission"/> І <see cref="CalcSubjectStreamService.SourceBindingPermission"/>).
/// Нового права немає.
/// <para>
/// ⛔ Рік із погодженими місяцями суб'єкта незмінний: ні видалити запис, ні поставити інший проєкт — погоджені числа
/// пораховано з документів саме цього проєкту. Спершу місяці повертають у роботу (повернення саме вимагає
/// відкритого вікна проєкту-власника місяця); щойно погоджених місяців року немає — проєкт заміняють, і запуск місяця рахує
/// з документів нового проєкту. Той самий проєкт повторно — без змін.
/// </para>
/// <para>
/// ⛔ project-window (рішення власника 14.12 «закрите вікно блокує все однаково»): під новими правилами потоків рік, у якому
/// ХОЧ ОДИН місяць має проєкта-власника поза вікном (<see cref="CalcSubjectWindowGuard.ClosedMonthsOfYear"/>), незмінний —
/// запис не додається, не заміняється й не видаляється (409 <see cref="CalcSubjectWindowGuard.SourceYearKey"/>). Такі місяці
/// вже не перераховуються, тож зміна проєкту-джерела лишила б їхні числа порахованими з іншого проєкту, ніж каже запис, —
/// та сама логіка, що й «хоч один погоджений місяць». Вікно продовжено — запис знову змінюється. Повтор того самого
/// проєкту й видалення відсутнього запису — без змін і без відмови. Під старими правилами перевірки немає.
/// </para>
/// <para>
/// ⛔ Причина зміни обов'язкова (до <see cref="SourceYearReasonMaxLength"/> символів) для додавання, заміни й видалення:
/// перевіряється одразу після року, ДО читання стану, тож запит без причини — 422 завжди, і тоді, коли запис уже такий
/// самий чи його немає (відповідь не залежить від стану). Причина йде в <c>ChangeReason</c> журналу; повтор без змін
/// журналу не пише — його причина нікуди не записується.
/// </para>
/// <para>
/// Гонка двох перших записів на той самий рік: другого відбиває первинний ключ — <c>409</c>
/// <see cref="SourceYearConcurrentKey"/> (сховище), а не сирий виняток бази.
/// </para>
/// <para>
/// Перевірка погоджених місяців і запис — однією транзакцією під блоком періодів року; журнал — <c>aud.StructureChange</c>
/// (<see cref="SourceYearAuditEntityType"/> / <c>Set</c> чи <c>Remove</c>, <c>EntityId</c> — суб'єкт) тією ж транзакцією.
/// Правило «один потік — один об'єкт» стосується прив'язок потоку (<c>calc.CalcSubjectProject</c>), а не проєкту-джерела
/// документів: записи років його не зачіпають.
/// </para>
/// </remarks>
public sealed partial class CalcSubjectService
{
    /// <summary>Тип сутності в журналі структурних змін.</summary>
    public const string SourceYearAuditEntityType = "CalcSubjectSourceProject";

    /// <summary>Операція журналу: проєкт року поставлено чи замінено.</summary>
    public const string SourceYearSetOperation = "Set";

    /// <summary>Операція журналу: запис року прибрано.</summary>
    public const string SourceYearRemoveOperation = "Remove";

    /// <summary>Ключ: рік поза межами.</summary>
    public const string SourceYearInvalidKey = "err.ECR-CALC-0422.calcSubjectSourceYearInvalid";

    /// <summary>Ключ: проєкту немає (або викликач його не бачить).</summary>
    public const string SourceYearProjectUnknownKey = "err.ECR-CALC-0422.calcSubjectSourceYearProjectUnknown";

    /// <summary>Ключ: проєкт не відповідає рокові запису.</summary>
    public const string SourceYearMismatchKey = "err.ECR-CALC-0422.calcSubjectSourceYearMismatch";

    /// <summary>Ключ: проєкт в архіві або архівується.</summary>
    public const string SourceYearProjectArchivedKey = "err.ECR-CALC-0409.calcSubjectSourceYearProjectArchived";

    /// <summary>Ключ: рік має погоджені місяці — запис незмінний.</summary>
    public const string SourceYearApprovedKey = "err.ECR-CALC-0409.calcSubjectSourceYearApproved";

    /// <summary>Ключ: причина зміни обов'язкова.</summary>
    public const string SourceYearReasonRequiredKey = "err.ECR-REQ-0422.calcSubjectSourceYearReasonRequired";

    /// <summary>Ключ: запис на цей рік щойно створив інший запит (гонка на первинному ключі).</summary>
    public const string SourceYearConcurrentKey = "err.ECR-CALC-0409.calcSubjectSourceYearConcurrent";

    /// <summary>Найдовша причина зміни запису року — та сама межа, що в поверненні місяця в роботу.</summary>
    public const int SourceYearReasonMaxLength = CalcSubjectPeriod.MaxReopenReasonLength;

    /// <summary>Записи «рік → проєкт-джерело» суб'єкта.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права перегляду.</exception>
    /// <exception cref="NotFoundException">Суб'єкта немає.</exception>
    public async Task<CalcSubjectSourceYearsDto> ListSourceYearsAsync(int subjectId, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, ViewPermission, ct).ConfigureAwait(false);
        _ = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);
        return await SourceYearsAsync(subjectId, profile, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Проєкти, які можна поставити джерелом на рік: видимі викликачеві, не в архіві, відповідають рокові
    /// (<see cref="CalcSubjectSourceCandidate.Covers"/>) — рівно ті, які прийме <see cref="SetSourceYearAsync"/>.
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="year">Рік періоду.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає прав зміни налаштувань потоку.</exception>
    /// <exception cref="NotFoundException">Суб'єкта немає.</exception>
    /// <exception cref="BusinessRuleException">422 — рік поза межами.</exception>
    public async Task<IReadOnlyList<CalcSubjectSourceCandidateDto>> ListSourceYearCandidatesAsync(int subjectId, int year, CancellationToken ct)
    {
        var profile = await RequireSourceYearWriteAsync(ct).ConfigureAwait(false);
        _ = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);
        _ = RequireYear(year);
        var projects = await store.ListSourceCandidatesAsync(ct).ConfigureAwait(false);
        return
        [
            .. projects
                .Where(p => p.Covers(year) && ProjectVisibility.IsVisible(profile, p.ProjectId))
                .Select(p => new CalcSubjectSourceCandidateDto(p.ProjectId, p.ProjectCode, p.PeriodStart, p.PeriodEnd)),
        ];
    }

    /// <summary>Ставить проєкт-джерело на рік: додає запис або заміняє проєкт.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="year">Рік періоду.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="reason">Причина зміни; обов'язкова, іде в журнал.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає прав зміни налаштувань потоку.</exception>
    /// <exception cref="NotFoundException">Суб'єкта немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// 422 — рік поза межами, причини немає чи вона задовга, проєкту немає, проєкт не відповідає рокові; 409 — проєкт в
    /// архіві, рік має місяці із закритим вікном проєкту-власника (нові правила) або погоджені місяці, запис на рік щойно
    /// створив інший запит.
    /// </exception>
    public async Task<CalcSubjectSourceYearsDto> SetSourceYearAsync(
        int subjectId, int year, int? projectId, string? reason, CancellationToken ct)
    {
        var profile = await RequireSourceYearWriteAsync(ct).ConfigureAwait(false);
        var subject = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);
        var key = RequireYear(year);
        var why = RequireReason(reason);

        // ⛔ Невидимий проєкт — та сама відмова, що й неіснуючий: відповідь не каже, чи є проєкт із таким Id.
        var candidate = projectId is { } id && ProjectVisibility.IsVisible(profile, id)
            ? await store.FindSourceCandidateAsync(id, ct).ConfigureAwait(false)
            : null;
        if (candidate is null)
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyInvalid,
                "Проєкту-джерела немає або він вам недоступний.",
                new Dictionary<string, object?> { ["messageKey"] = SourceYearProjectUnknownKey, ["field"] = "projectId" });
        }

        if (candidate.Archived)
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyConflict,
                $"Проєкт {candidate.ProjectCode} в архіві: джерелом документів розрахунку він бути не може.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SourceYearProjectArchivedKey,
                    ["field"] = "projectId",
                    ["projectCode"] = candidate.ProjectCode,
                });
        }

        if (!candidate.Covers(year))
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyInvalid,
                $"Проєкт {candidate.ProjectCode} не відповідає {year} рокові: його дати {candidate.PeriodStart:yyyy-MM-dd} — {candidate.PeriodEnd:yyyy-MM-dd}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SourceYearMismatchKey,
                    ["field"] = "projectId",
                    ["projectCode"] = candidate.ProjectCode,
                    ["year"] = Text(year),
                    ["from"] = candidate.PeriodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["to"] = candidate.PeriodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                });
        }

        var (work, journal) = SourceYearWriters();
        await work.ExecuteInTransactionAsync(async innerCt =>
        {
            var approved = await store.LockApprovedPeriodsOfYearAsync(subjectId, year, innerCt).ConfigureAwait(false);
            var current = (await store.ListSourceYearsAsync(subjectId, innerCt).ConfigureAwait(false)).FirstOrDefault(r => r.Year == year);
            if (current?.ProjectId == candidate.ProjectId)
            {
                // Той самий проєкт — без змін і без запису в журнал (повтор запиту безпечний).
                return;
            }

            await RequireOpenWindowOfYearAsync(subject, year, innerCt).ConfigureAwait(false);
            if (current is not null && approved.Count > 0)
            {
                throw Approved(subject, year, approved);
            }

            var before = await store.SetSourceYearAsync(subjectId, key, candidate.ProjectId, innerCt).ConfigureAwait(false);
            await journal.WriteStructureChangeAsync(
                SourceYearChange(
                    profile,
                    subject,
                    SourceYearSetOperation,
                    before is null ? null : new { calcSubjectCode = subject.Code, year, projectId = before, projectCode = current?.ProjectCode },
                    new { calcSubjectCode = subject.Code, year, projectId = (int?)candidate.ProjectId, projectCode = (string?)candidate.ProjectCode },
                    why),
                innerCt).ConfigureAwait(false);
            await work.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await SourceYearsAsync(subjectId, profile, ct).ConfigureAwait(false);
    }

    /// <summary>Прибирає запис проєкту-джерела на рік; запису немає — без змін.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="year">Рік періоду.</param>
    /// <param name="reason">Причина видалення; обов'язкова, іде в журнал.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає прав зміни налаштувань потоку.</exception>
    /// <exception cref="NotFoundException">Суб'єкта немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// 422 — рік поза межами, причини немає чи вона задовга; 409 — рік має місяці із закритим вікном проєкту-власника (нові
    /// правила) або погоджені місяці.
    /// </exception>
    public async Task<CalcSubjectSourceYearsDto> RemoveSourceYearAsync(int subjectId, int year, string? reason, CancellationToken ct)
    {
        var profile = await RequireSourceYearWriteAsync(ct).ConfigureAwait(false);
        var subject = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);
        var key = RequireYear(year);
        var why = RequireReason(reason);

        var (work, journal) = SourceYearWriters();
        await work.ExecuteInTransactionAsync(async innerCt =>
        {
            var approved = await store.LockApprovedPeriodsOfYearAsync(subjectId, year, innerCt).ConfigureAwait(false);
            var current = (await store.ListSourceYearsAsync(subjectId, innerCt).ConfigureAwait(false)).FirstOrDefault(r => r.Year == year);
            if (current is null)
            {
                return;
            }

            await RequireOpenWindowOfYearAsync(subject, year, innerCt).ConfigureAwait(false);
            if (approved.Count > 0)
            {
                throw Approved(subject, year, approved);
            }

            _ = await store.RemoveSourceYearAsync(subjectId, key, innerCt).ConfigureAwait(false);
            await journal.WriteStructureChangeAsync(
                SourceYearChange(
                    profile,
                    subject,
                    SourceYearRemoveOperation,
                    new { calcSubjectCode = subject.Code, year, projectId = (int?)current.ProjectId, projectCode = (string?)current.ProjectCode },
                    null,
                    why),
                innerCt).ConfigureAwait(false);
            await work.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await SourceYearsAsync(subjectId, profile, ct).ConfigureAwait(false);
    }

    private async Task<CalcSubjectSourceYearsDto> SourceYearsAsync(int subjectId, AccessProfile profile, CancellationToken ct)
    {
        var rows = await store.ListSourceYearsAsync(subjectId, ct).ConfigureAwait(false);
        return new CalcSubjectSourceYearsDto(
            subjectId,
            [
                .. rows.Select(r => ProjectVisibility.IsVisible(profile, r.ProjectId)
                    ? new CalcSubjectSourceYearDto(r.Year, r.ProjectId, r.ProjectCode, r.Archived, r.ApprovedMonths)
                    // Проєкт, якого викликач не бачить, — без Id і коду: рядок є (рік зайнятий), чий — не сказано.
                    : new CalcSubjectSourceYearDto(r.Year, null, null, r.Archived, r.ApprovedMonths)),
            ],
            PermissionCheck.IsGranted(profile, CalcSubjectStreamService.ManagePermission)
            && PermissionCheck.IsGranted(profile, CalcSubjectStreamService.SourceBindingPermission),
            CalcSubjectSourceProject.MinYear,
            CalcSubjectSourceProject.MaxYear);
    }

    /// <summary>
    /// ✎ project-window (рішення власника 14.12): рік із місяцями, чий проєкт-власник під новими правилами поза вікном, —
    /// відмова; перевіряється першою (повернення погодженого місяця в роботу саме вимагає відкритого вікна).
    /// </summary>
    private async Task RequireOpenWindowOfYearAsync(CalcSubjectInfo subject, int year, CancellationToken ct)
    {
        var links = await streamLinks.ProjectsAsync(subject.Id, ct).ConfigureAwait(false);
        var closed = CalcSubjectWindowGuard.ClosedMonthsOfYear(links, year, clock.UtcNow);
        if (closed.Count > 0)
        {
            throw CalcSubjectWindowGuard.SourceYearRefused(subject, year, closed);
        }
    }

    private async Task<AccessProfile> RequireSourceYearWriteAsync(CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, CalcSubjectStreamService.ManagePermission, ct).ConfigureAwait(false);
        _ = await PermissionCheck.RequireAsync(access, currentUser, CalcSubjectStreamService.SourceBindingPermission, ct).ConfigureAwait(false);
        return profile;
    }

    private (IUnitOfWork Work, IAuditWriter Journal) SourceYearWriters()
        => (uow ?? throw new InvalidOperationException("CalcSubjectService створено без IUnitOfWork: запис років неможливий."),
            audit ?? throw new InvalidOperationException("CalcSubjectService створено без IAuditWriter: запис років неможливий."));

    private StructureChangeRecord SourceYearChange(
        AccessProfile profile, CalcSubjectInfo subject, string operation, object? before, object? after, string reason)
        => new(
            clock.UtcNow,
            // ⚠ Нуль, як у поверненні місяця в роботу: налаштування розрахунку версії шаблону не належить.
            TemplateVersionId: 0,
            EntityType: SourceYearAuditEntityType,
            EntityId: subject.Id,
            ChangeClass: ChangeClass.Guarded,
            Operation: operation,
            OldJson: before is null ? null : JsonSerializer.Serialize(before),
            NewJson: after is null ? null : JsonSerializer.Serialize(after),
            ChangeReason: reason,
            ChangedByUserId: profile.UserId,
            CorrelationId: currentUser.CorrelationId);

    private static short RequireYear(int year)
        => year is >= CalcSubjectSourceProject.MinYear and <= CalcSubjectSourceProject.MaxYear
            ? (short)year
            : throw new BusinessRuleException(
                ErrorCodes.MethodologyInvalid,
                $"Рік — від {CalcSubjectSourceProject.MinYear} до {CalcSubjectSourceProject.MaxYear}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SourceYearInvalidKey,
                    ["field"] = "year",
                    ["min"] = Text(CalcSubjectSourceProject.MinYear),
                    ["max"] = Text(CalcSubjectSourceProject.MaxYear),
                });

    /// <summary>Відмова гонки: запис на рік щойно створив інший запит (первинний ключ таблиці).</summary>
    /// <param name="year">Рік запису.</param>
    public static BusinessRuleException SourceYearConcurrent(int year)
        => new(
            ErrorCodes.MethodologyConflict,
            $"Запис проєкту-джерела на {year} рік щойно створив інший запит: перечитайте записи й, якщо треба, замініть проєкт.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = SourceYearConcurrentKey,
                ["year"] = Text(year),
            });

    /// <summary>Причина зміни: обрізана з країв, непорожня, до <see cref="SourceYearReasonMaxLength"/> символів.</summary>
    private static string RequireReason(string? reason)
    {
        var trimmed = reason?.Trim() ?? string.Empty;
        return trimmed.Length > 0 && trimmed.Length <= SourceYearReasonMaxLength
            ? trimmed
            : throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Причина зміни проєкту-джерела року обов'язкова, до {SourceYearReasonMaxLength} символів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SourceYearReasonRequiredKey,
                    ["field"] = "reason",
                    ["max"] = Text(SourceYearReasonMaxLength),
                });
    }

    private static BusinessRuleException Approved(CalcSubjectInfo subject, int year, IReadOnlyList<int> approved)
        => new(
            ErrorCodes.MethodologyConflict,
            $"Розрахунок {subject.Code}: у {year} році погоджено місяців — {approved.Count}; проєкт-джерело цього року не змінюється. Спершу поверніть ці місяці в роботу.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = SourceYearApprovedKey,
                ["code"] = subject.Code,
                ["year"] = Text(year),
                ["count"] = Text(approved.Count),
                ["periods"] = string.Join(", ", approved.Select(Text)),
            });

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Запит «поставити проєкт-джерело на рік».</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Reason">Причина зміни; обов'язкова, іде в журнал.</param>
public sealed record SetCalcSubjectSourceYearRequest(int? ProjectId, string? Reason);

/// <summary>Запит «прибрати запис проєкту-джерела року».</summary>
/// <param name="Reason">Причина видалення; обов'язкова, іде в журнал.</param>
public sealed record RemoveCalcSubjectSourceYearRequest(string? Reason);

/// <summary>Проєкт, який можна поставити джерелом документів на рік.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код.</param>
/// <param name="PeriodStart">Перший день проєкту.</param>
/// <param name="PeriodEnd">Останній день проєкту.</param>
public sealed record CalcSubjectSourceCandidateDto(int ProjectId, string ProjectCode, DateOnly PeriodStart, DateOnly PeriodEnd);

/// <summary>Записи «рік → проєкт-джерело» суб'єкта й право їх змінювати.</summary>
/// <param name="CalcSubjectId">Суб'єкт.</param>
/// <param name="Items">Записи, від старих років до нових.</param>
/// <param name="CanManage">Викликач може додавати, заміняти й видаляти записи.</param>
/// <param name="MinYear">Найменший рік запису.</param>
/// <param name="MaxYear">Найбільший рік запису.</param>
public sealed record CalcSubjectSourceYearsDto(
    int CalcSubjectId, IReadOnlyList<CalcSubjectSourceYearDto> Items, bool CanManage, int MinYear, int MaxYear);

/// <summary>Запис «рік → проєкт-джерело».</summary>
/// <param name="Year">Рік періоду.</param>
/// <param name="ProjectId">Проєкт; <c>null</c> — викликач його не бачить.</param>
/// <param name="ProjectCode">Код проєкту; <c>null</c> — викликач його не бачить.</param>
/// <param name="ProjectArchived">Проєкт в архіві або архівується — запуск періодів року відмовляє.</param>
/// <param name="ApprovedMonths">Скільки місяців року погоджено; більше нуля — запис незмінний.</param>
public sealed record CalcSubjectSourceYearDto(int Year, int? ProjectId, string? ProjectCode, bool ProjectArchived, int ApprovedMonths);
