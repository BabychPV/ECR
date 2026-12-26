// src/Ecr.Application/Projects/Rollover/ProjectSuccessorFactory.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Projects.Rollover;

/// <summary>Від чийого імені створюється наступник.</summary>
/// <param name="UserId">Користувач; <c>null</c> — система (завдання переходу року).</param>
/// <param name="CorrelationId">Кореляція для журналів.</param>
public sealed record ProjectRolloverActor(int? UserId, string? CorrelationId)
{
    /// <summary>Умовний Id системи в журналах — та сама умовність, що в задачах (<c>PeriodStateJob.SystemUserId</c>).</summary>
    public const int SystemUserId = 0;

    /// <summary>Id автора в журналах: користувач або 0 — «system».</summary>
    public int AuditUserId => UserId ?? SystemUserId;
}

/// <summary>Чим закінчилась спроба створити наступника.</summary>
public enum ProjectSuccessorOutcome
{
    /// <summary>Чернетку створено.</summary>
    Created = 1,

    /// <summary>Попередника немає.</summary>
    NotFound = 2,

    /// <summary>Попередник не на один календарний рік.</summary>
    NotSingleYear = 3,

    /// <summary>Наступник уже є.</summary>
    SuccessorExists = 4,

    /// <summary>Код наступника зайнятий.</summary>
    CodeTaken = 5,

    /// <summary>Код наступника не відповідає правилу коду (задовгий тощо).</summary>
    CodeInvalid = 6,

    /// <summary>
    /// ✎ project-window (етап 7, §10.6 п. 1): рік наступника вже перенесено в архів (<c>itg.ArchiveRun</c>) — проєкт на нього
    /// не створюється.
    /// </summary>
    YearArchived = 7,

    /// <summary>F250: the periods of the project have no place for the month columns of <see cref="ProjectSuccessorResult.Misfit"/>.</summary>
    MonthColumnsNeedMonths = 8,
}

/// <summary>Результат фабрики.</summary>
/// <param name="Outcome">Чим закінчилось.</param>
/// <param name="Code">Код наступника (створеного або того, що не вдалося зайняти).</param>
/// <param name="SuccessorProjectId">Створений наступник (або наявний — для <see cref="ProjectSuccessorOutcome.SuccessorExists"/>).</param>
/// <param name="Copied">Що перенесено.</param>
/// <param name="Templates">Скільки шаблонів приєднано до наступника.</param>
public sealed record ProjectSuccessorResult(
    ProjectSuccessorOutcome Outcome, string? Code = null, int? SuccessorProjectId = null, ProjectRolloverCopy? Copied = null,
    int Templates = 0)
{
    /// <summary>The version of <see cref="ProjectSuccessorOutcome.MonthColumnsNeedMonths"/>.</summary>
    public TemplateVersionName? Misfit { get; init; }
}

/// <summary>
/// ✎ project-window (план 12.12, етап 5, §8.2): створює проєкт наступного року як ЧЕРНЕТКУ — спільно для дії людини й
/// завдання переходу року. Від поточного користувача не залежить: автор передається явно (система — <c>null</c>).
/// </summary>
/// <remarks>
/// <para>
/// Переноситься: дати +1 рік, код і назва із заміною року, політика, пояс, вид періоду, кількість нестандартних періодів,
/// режим доступу до документів, власник, зміщення вікна («власне/як у системі»), правила потоків, налаштування переходу
/// року, шаблони з тією самою версією та правилами, маршрути погодження рівня проєкту, доступи, області дії ролей,
/// прив'язки потоків і проєкт-джерело документів на новий рік.
/// </para>
/// <para>
/// ⛔ НЕ переноситься: документи, дані, періоди, повторні відкриття, закріплений поточний період, часова шкала версій,
/// журнал перейменувань колонок.
/// </para>
/// <para>
/// Усе — однією транзакцією: проєкт, перенесене, рядок <c>doc.ProjectRollover</c>, <c>aud.StructureChange</c>
/// (<c>Project</c> / <c>Rollover</c>) і <c>aud.SecurityEvent</c> про перенесені доступи. Прав НЕ перевіряє — це робить
/// викликач (обробник дії); завдання діє від системи.
/// </para>
/// </remarks>
public sealed class ProjectSuccessorFactory(
    IPeriodStore periods,
    IProjectRolloverStore rollovers,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IAccessProfileInvalidator? profiles = null,

    // ✎ project-window (етап 6): лист «чернетку створено» і перелік отримувачів наступника; `null` — тестові фабрики.
    ProjectRolloverNotifier? notifier = null,
    IProjectRolloverRecipientStore? recipients = null,
    IArchivedYearCheck? archivedYears = null,
    ITemplateVersionStore? versions = null)
{
    /// <summary>Тип сутності в журналі структурних змін.</summary>
    public const string AuditEntityType = "Project";

    /// <summary>Операція в журналі структурних змін.</summary>
    public const string AuditOperation = "Rollover";

    /// <summary>Тип події журналу безпеки: доступи попередника перенесено на наступника.</summary>
    public const string AccessCopiedEventType = "ProjectRolloverAccessCopied";

    /// <summary>Створює чернетку наступного року.</summary>
    /// <param name="predecessorProjectId">Попередник.</param>
    /// <param name="code">Код наступника; <c>null</c> — за правилом (заміна року або суфікс).</param>
    /// <param name="actor">Автор.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectSuccessorResult> CreateAsync(
        int predecessorProjectId, string? code, ProjectRolloverActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);

        ProjectSuccessorResult? result = null;
        await uow.ExecuteInTransactionAsync(
            async token => result = await CreateInTransactionAsync(predecessorProjectId, code, actor, token).ConfigureAwait(false),
            ct).ConfigureAwait(false);

        // ⚠ Після коміту: доступи й області дії ролей змінились — профілі перечитуються (як після зміни грантів ролі).
        if (result is { Outcome: ProjectSuccessorOutcome.Created, Copied: { } copied } && copied.Grants + copied.RoleScopes > 0)
        {
            profiles?.InvalidateAll();
        }

        return result!;
    }

    private async Task<ProjectSuccessorResult> CreateInTransactionAsync(
        int predecessorProjectId, string? code, ProjectRolloverActor actor, CancellationToken ct)
    {
        // ⛔ Замок на попередника — до перевірки «наступника ще немає»: дві одночасні спроби йдуть по черзі.
        if (!await rollovers.LockPredecessorAsync(predecessorProjectId, ct).ConfigureAwait(false))
        {
            return new ProjectSuccessorResult(ProjectSuccessorOutcome.NotFound);
        }

        var source = await periods.FindProjectAsync(predecessorProjectId, ct).ConfigureAwait(false);
        if (source is null)
        {
            return new ProjectSuccessorResult(ProjectSuccessorOutcome.NotFound);
        }

        if (!ProjectRolloverNaming.IsSingleCalendarYear(source.PeriodStart, source.PeriodEnd))
        {
            return new ProjectSuccessorResult(ProjectSuccessorOutcome.NotSingleYear);
        }

        if (await rollovers.FindSuccessorAsync(source.Id, ct).ConfigureAwait(false) is { } existing)
        {
            return new ProjectSuccessorResult(ProjectSuccessorOutcome.SuccessorExists, existing.Code, existing.Id);
        }

        var year = source.PeriodStart.Year;
        var newCode = string.IsNullOrWhiteSpace(code) ? ProjectRolloverNaming.NextYearText(source.Code, year) : code.Trim();
        if (!EcrCode.TryCreate(newCode, out var ecrCode))
        {
            return new ProjectSuccessorResult(ProjectSuccessorOutcome.CodeInvalid, newCode);
        }

        if (await rollovers.CodeExistsAsync(ecrCode.Value, ct).ConfigureAwait(false))
        {
            return new ProjectSuccessorResult(ProjectSuccessorOutcome.CodeTaken, ecrCode.Value);
        }

        // ✎ project-window (етап 7, §10.6 п. 1): рік наступника, уже перенесений в архів, — не для нового проєкту.
        if (archivedYears is not null)
        {
            var start = source.PeriodStart.AddYears(1);
            var end = source.PeriodEnd.AddYears(1);
            var archived = await archivedYears
                .ArchivedPeriodKeysAsync((start.Year * 100) + start.Month, (end.Year * 100) + end.Month, ct)
                .ConfigureAwait(false);
            if (archived.Count > 0)
            {
                return new ProjectSuccessorResult(ProjectSuccessorOutcome.YearArchived, ecrCode.Value);
            }
        }

        var successor = new Project(
            ecrCode,
            ProjectRolloverNaming.NextYearName(source.NameL10n, year),
            source.PeriodStart.AddYears(1),
            source.PeriodEnd.AddYears(1),
            source.TemplateVersionId,
            source.PeriodKind,
            source.PeriodPolicyId,
            source.TimeZoneId,

            // «Власне/як у системі» — як у попередника, а не застигле чинне число (§8.2).
            source.WindowOffsetDays,
            source.CustomPeriodCount);

        var versionIds = new List<int>();
        foreach (var template in source.Templates)
        {
            // Та сама версія, що в попередника (рішення 18-A); правило шаблону копіюється.
            var versionId = template.CurrentTemplateVersionId;
            versionIds.Add(versionId);
            successor.AttachTemplate(template.TemplateId, versionId);
            successor.Templates[^1].CopyRuleFrom(template);
        }

        // F250: the next year is a new project; the present one, made before the rule, stays as it is.
        if (await MonthColumnGuard.FindMisfitAsync(versions, source.PeriodKind, versionIds, ct).ConfigureAwait(false) is { } misfit)
        {
            return new ProjectSuccessorResult(ProjectSuccessorOutcome.MonthColumnsNeedMonths, ecrCode.Value) { Misfit = misfit };
        }

        // Режим доступу — як у старому (22-A); власник і правила потоків — як у попередника.
        successor.ChangeDocumentAccessMode(source.DocumentAccessMode);
        successor.AssignOwner(source.OwnerUserId);
        successor.ChangeStreamEnforcement(source.StreamEnforcement);
        successor.ChangeRollover(source.RolloverEnabled, source.RolloverLeadDays);
        successor.SetPredecessor(source.Id);

        // ⚠ Періоди НЕ копіюються (як у клоні): їх будує календар за датами нового проєкту.
        await periods.AddProjectAsync(successor, ct).ConfigureAwait(false);
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        var copied = await rollovers.CopyBoundSettingsAsync(source, successor, ct).ConfigureAwait(false);

        // ✎ Етап 6: власний перелік отримувачів переходу року переходить на наступника (наступний рік — ті самі люди).
        var copiedRecipients = recipients is null
            ? 0
            : await recipients.CopyAsync(source.Id, successor.Id, ct).ConfigureAwait(false);

        var now = clock.UtcNow;
        var targetYear = (short)successor.PeriodStart.Year;
        var rollover = await rollovers.FindAsync(source.Id, ct).ConfigureAwait(false);
        if (rollover is null)
        {
            rollover = new ProjectRollover(source.Id, targetYear, now);
            rollovers.Add(rollover);
        }

        // ✎ 15.12: пояснення — ключем каталогу (ProjectRolloverMessage), мовою читача на клієнті.
        rollover.MarkCreated(successor.Id, actor.UserId, now, ProjectRolloverMessage.ForCopy(copied));

        // ⛔ Етап 6 (§9 п.4): лист — у ЦІЙ транзакції (рядок черги без власного SaveChanges): відкат створення = листа
        // немає. Лише для чернетки, створеної ЗАВДАННЯМ: людина, що створила її дією, про неї знає.
        if (actor.UserId is null && notifier is not null)
        {
            await notifier
                .DraftCreatedAsync(source.Id, source.Code, successor.Id, successor.Code, targetYear, ct)
                .ConfigureAwait(false);
        }

        await audit.WriteStructureChangeAsync(
            new StructureChangeRecord(
                now,
                // ⚠ Нуль, як у зміні вікна: перехід року — дія над проєктом, не над версією шаблону (B74).
                TemplateVersionId: 0,
                EntityType: AuditEntityType,
                EntityId: successor.Id,
                ChangeClass: ChangeClass.Safe,
                Operation: AuditOperation,
                OldJson: JsonSerializer.Serialize(new { predecessorProjectId = source.Id, code = source.Code }),
                NewJson: JsonSerializer.Serialize(new
                {
                    projectId = successor.Id,
                    code = successor.Code,
                    targetYear,
                    automatic = actor.UserId is null,
                    templates = successor.Templates.Count,
                    copied.Routes,
                    copied.Grants,
                    copied.RoleScopes,
                    copied.StreamBindings,
                    copied.StreamBindingsSkipped,
                    copied.SourceProjects,
                    copied.SourceProjectsSkipped,
                    recipients = copiedRecipients,
                }),
                ChangeReason: StoredMessage.Encode(
                    "audit.reason.projectRolledOver",
                    ("code", source.Code),
                    ("year", targetYear.ToString(CultureInfo.InvariantCulture))),
                ChangedByUserId: actor.AuditUserId,
                CorrelationId: actor.CorrelationId),
            ct).ConfigureAwait(false);

        if (copied.Grants + copied.RoleScopes > 0)
        {
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, AccessCopiedEventType, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        predecessorProjectId = source.Id,
                        projectId = successor.Id,
                        grants = copied.Grants,
                        roleScopes = copied.RoleScopes,

                        // ✎ Варіант B: чиї саме області дістали наступника і з якими ВЛАСНИМИ межами періодів
                        // (межі попередника не змінюються). Без меж — `periodFrom`/`periodTo` порожні.
                        roleScopeChanges = copied.RoleScopeChanges.Select(c => new
                        {
                            assignmentId = c.AssignmentId,
                            roleId = c.RoleId,
                            userId = c.UserId,
                            principalSid = c.PrincipalSid,
                            periodFrom = c.PeriodFrom,
                            periodTo = c.PeriodTo,
                        }),
                    }),
                    actor.AuditUserId, actor.CorrelationId),
                ct).ConfigureAwait(false);
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        return new ProjectSuccessorResult(
            ProjectSuccessorOutcome.Created, successor.Code, successor.Id, copied, successor.Templates.Count);
    }
}
