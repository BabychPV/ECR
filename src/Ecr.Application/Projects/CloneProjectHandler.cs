using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Projects;

/// <summary>
/// Клонує проєкт разом із налаштуваннями на наступний звітний рік.
/// </summary>
/// <remarks>
/// ⛔ **Дані документів не клонуються НІКОЛИ.** Новий проєкт — це новий
/// звітний рік із порожніми формами; перенесені числа перетворилися б на
/// «минулорічні дані, які всі забули оновити», і виявилося б це вже у
/// відправленому звіті.
///
/// Клонуються рівно налаштування: версія шаблону, періодичність, політика
/// періодів і пояс майданчика.
/// </remarks>
public sealed class CloneProjectHandler(
    IPeriodStore periods,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    Security.IAccessDecisionService access,
    IUserStore users,
    ITemplateVersionStore? templateStore = null,
    IArchivedYearCheck? archivedYears = null)
{
    /// <summary>Створює проєкт-копію з новим кодом.</summary>
    /// <param name="sourceProjectId">Проєкт-джерело.</param>
    /// <param name="newCode">Код нового проєкту.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор створеного проєкту.</returns>
    public async Task<int> HandleAsync(int sourceProjectId, string newCode, CancellationToken ct)
    {
        // ⛔ Право перевіряється ТУТ (`A7-53`). До цього ендпоінт мав лише
        // `[Authorize]`, тобто оголошене контрактом право не перевіряв ніхто.
        var profile = await Security.PermissionCheck
            .RequireAsync(access, currentUser, "Project.Manage", ct)
            .ConfigureAwait(false);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot create projects.",
                         new Dictionary<string, object?>
                         {
                             // Наявний ключ: той самий факт «сесія без користувача»,
                             // що вже несе решта дій запису.
                             ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite",
                         });

        // ⛔ `ECR-PRJ-0404`: клонується ПРОЄКТ, і його відсутність не має нічого
        // спільного з «період поза межами проєкту». Старий код до того ж казав
        // цифрами 422 при статусі 404 (`P-25`, рядок 4).
        //
        // ⛔ S17: невидимий проєкт-джерело — та сама відповідь, що й неіснуючий
        // (`ProjectVisibility`). Доти існування перевірялося ДО гранта, і
        // різниця 404/403 розповідала, які id проєктів існують.
        ProjectVisibility.RequireKnownByRole(profile, sourceProjectId);

        var source = await periods.FindProjectAsync(sourceProjectId, ct).ConfigureAwait(false)
                     ?? throw ProjectVisibility.NotFound(sourceProjectId);

        // ⛔ Q-179 (аудит фази 2, авторизація): грант на проєкт-ДЖЕРЕЛО, не
        // лише глобальне `Project.Manage` — рішення людини. Клонування читає
        // повний склад налаштувань джерела; без цього користувач із гранта
        // Manage на ОДИН проєкт міг клонувати БУДЬ-ЯКИЙ чужий.
        if (profile.LevelFor(Ecr.Domain.Enums.ResourceKind.Project, sourceProjectId)
            < Ecr.Domain.Enums.GrantLevel.Manage)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No Manage grant on project {sourceProjectId}.",
                new Dictionary<string, object?>
                {
                    // Наявний ключ: той самий факт «немає гранта Manage на
                    // проєкт», що вже несуть ті самі три обробники, що й
                    // .project вище.
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectManageGrant",
                    ["projectId"] = sourceProjectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // Рік зсувається на один: клон робиться заради наступного звітного
        // періоду, і залишити ті самі дати означало б два проєкти з однаковими
        // PeriodKey — тобто конфлікт у партиційному ключі (R-A6).
        var mainVersionId = source.TemplateVersionId;
        Project Build() => new(
            EcrCode.Create(newCode),
            source.NameL10n,
            source.PeriodStart.AddYears(1),
            source.PeriodEnd.AddYears(1),
            mainVersionId,
            source.PeriodKind,
            source.PeriodPolicyId,
            source.TimeZoneId,

            // ⛔ T6/#37 і T6/#36: обидва — з ДЖЕРЕЛА, а не перечитані з поточної
            // політики. Клон копіює НАЛАШТУВАННЯ проєкту (коментар класу вище).
            // ✎ project-window (етап 2, §5.2 п. 8): зміщення вікна — «власне/як у
            // системі» джерела, а не застигле чинне число: джерело, що успадковує
            // системне типове, дає клон, який теж успадковує.
            source.WindowOffsetDays,
            source.CustomPeriodCount);

        // ✎ access-med AC-4: клон бере ті самі шаблони й той самий (зсунутий) період — шаблон з лімітом на рік у багаторічному
        // проєкті відхиляється так само, як у приєднанні (AttachProjectTemplateHandler).
        var versionIds = source.Templates.Select(t => t.CurrentTemplateVersionId).ToList();
        if (templateStore is not null && source.PeriodStart.Year != source.PeriodEnd.Year)
        {
            foreach (var versionId in versionIds)
            {
                if (await templateStore.FindTemplateOfVersionAsync(versionId, ct).ConfigureAwait(false) is { } found)
                {
                    AttachProjectTemplateHandler.EnsureLimitFitsYears(spansMultipleYears: true, found, sourceProjectId);
                }
            }
        }

        // F250: a copy is a new project. The source, made before the rule, stays as it is. The main version too: a project of before the list of
        // templates has no other.
        await MonthColumnGuard.EnsureFitsAsync(templateStore, source.PeriodKind, [mainVersionId, .. versionIds], ct).ConfigureAwait(false);

        // ⚠ Помилка введення (код) — до транзакції, а не всередині неї.
        _ = Build();

        // ✎ project-window (етап 7, §10.6 п. 1): рік клону, уже перенесений в архів, — відмова.
        await Archive.ArchivedYearGuard.EnsureNotArchivedAsync(
                archivedYears, source.PeriodStart.AddYears(1), source.PeriodEnd.AddYears(1), ct)
            .ConfigureAwait(false);

        // ⛔ Q-244 (той самий клас дефекту, що Q-243): два `SaveChangesAsync`
        // із записом аудиту МІЖ ними комітилися ОКРЕМО одне від одного —
        // перший, щоб отримати `clone.Id` для аудиту, другий — після аудиту.
        // Збій між будь-якими двома кроками лишав або проєкт без аудиту про
        // його створення, або (якби порядок був зворотний) аудит про клон,
        // якого в даних немає.
        //
        // ⛔ Аудит-пас 5: клон не отримував ЖОДНОГО гранта на щойно
        // створений проєкт — той самий дефект, який `Q-179` уже виправив для
        // `CreateProjectHandler` (спільний механізм — `ProjectOwnershipGrant`).
        // Без цього творець клону не міг сам активувати/архівувати чи погодити
        // власний клон, доки хтось не видасть грант окремим кроком.
        //
        // ⛔ Клон, його аудит і грант власності — ОДИН коміт. Доти грант ішов
        // другою транзакцією після коміту клону: збій на ній лишав клон без
        // власника, якого ніхто не бачив і не міг навіть видалити.
        return await ProjectOwnershipGrant.CreateOwnedAsync(
            users, access, audit, uow, currentUser, clock,
            profile, "Project.Manage", "CloneProjectOwnership",
            async innerCt =>
            {
                // Будується всередині: повтор транзакції стратегією не має
                // додавати вже відстежувану (і відкочену) сутність удруге.
                var clone = Build();

                // ✎ B74 P1 (подвійний запис): шаблони джерела з їхніми чинними версіями (FindProjectAsync їх завантажує).
                // Джерело без рядків doc.ProjectTemplate (до ремонту) дає клон без них - доповнить блок ремонту 99-epilogue.sql.
                foreach (var template in source.Templates)
                {
                    clone.AttachTemplate(template.TemplateId, template.CurrentTemplateVersionId);

                    // ✎ project-window (етап 2, §5.2 п. 8): правило шаблону — як у джерела (вид, набір зсувів, зміщення).
                    clone.Templates[^1].CopyRuleFrom(template);
                }

                // ✎ AC-35: новий проєкт — у режимі власника; режим джерела (Legacy) не копіюється.
                clone.ChangeDocumentAccessMode(DocumentAccessMode.OwnerScoped);

                // ✎ project-window (етап 2, рішення 24-A): власник клону — той, хто клонує (не власник джерела).
                clone.AssignOwner(userId);

                // ⚠ Періоди НЕ копіюються: їх будує PeriodCalendar за датами нового
                // проєкту. Скопійовані, вони принесли б із собою стани і межі старого
                // року — включно з Closed, який зробив би новий проєкт мертвим.
                await periods.AddProjectAsync(clone, innerCt).ConfigureAwait(false);
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

                await audit.WriteStructureChangeAsync(
                    new StructureChangeRecord(
                        clock.UtcNow,
                        TemplateVersionId: clone.TemplateVersionId,
                        EntityType: "Project",
                        EntityId: clone.Id,
                        ChangeClass: ChangeClass.Safe,
                        Operation: "Clone",
                        OldJson: JsonSerializer.Serialize(new { sourceProjectId, code = source.Code }),
                        NewJson: JsonSerializer.Serialize(new { projectId = clone.Id, code = clone.Code }),
                        ChangeReason: StoredMessage.Encode("audit.reason.projectCloned", ("code", source.Code)),
                        ChangedByUserId: userId,
                        CorrelationId: currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);

                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
                return clone.Id;
            },
            ct).ConfigureAwait(false);
    }
}
