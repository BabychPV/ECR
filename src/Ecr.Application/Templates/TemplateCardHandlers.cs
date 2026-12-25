// src/Ecr.Application/Templates/TemplateCardHandlers.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates;

// Картка шаблону: читання, перейменування, архівування (директива №15, BE-26).
//
// ⛔ Архівування має сенс лише разом із лічильником залежних, тому він їде ТІЄЮ
// САМОЮ відповіддю (`TemplateCard.Dependents`). Кнопка «не пропонувати більше»,
// натиснута без числа «на цьому шаблоні 412 документів у 7 проєктах», — це
// рішення наосліп.
//
// ⚠ Код шаблону НЕ редагується: це бізнес-ключ, за яким шаблон шукають, і форма
// створення прямо обіцяє «змінити потім не можна» (`templates.codeHint`). Опису
// мовами в моделі немає взагалі — у `cfg.Template` лише `NameL10n` і
// `TagsJson`; колонка під опис — це міграція, тобто окремий PR.

/// <summary>Картка шаблону з лічильником залежних. Право <c>Template.View</c>.</summary>
public sealed class GetTemplateCardHandler(
    ITemplateVersionStore templates, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Право перегляду шаблонів (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.View";

    /// <summary>Повертає картку шаблону.</summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-TMPL-0404</c> — шаблону немає.</exception>
    public async Task<TemplateCard> HandleAsync(int templateId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        return await templates.FindCardAsync(templateId, ct).ConfigureAwait(false)
               ?? throw NotFound(templateId);
    }

    /// <summary>Спільна відмова «шаблону немає» — ключ каталогу вже в сіді.</summary>
    internal static NotFoundException NotFound(int templateId)
        => new(
            ErrorCodes.TemplateNotFound,
            $"Template {templateId} not found.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0404.template",
                ["templateId"] = templateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
}

/// <summary>Перейменування шаблону. Право <c>Template.Edit</c>.</summary>
public sealed class RenameTemplateHandler(
    ITemplateVersionStore templates,
    IAccessDecisionService access,
    IUnitOfWork uow,
    ICurrentUser currentUser)
{
    /// <summary>Право редагування шаблонів (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Змінює назву шаблону й повертає оновлену картку.</summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="name">Назва мовами каталогу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-TMPL-0404</c> — шаблону немає.</exception>
    /// <exception cref="DomainException"><c>ECR-TMPL-0422</c> — назви немає жодною мовою.</exception>
    public async Task<TemplateCard> HandleAsync(
        int templateId, IReadOnlyDictionary<string, string> name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        // ⛔ ВІДСТЕЖУВАНИЙ шаблон: копія без відстеження прийняла б `Rename` і
        // не записала б нічого — правка «пройшла б» і зникла.
        var template = await templates.FindTemplateAsync(templateId, ct).ConfigureAwait(false)
                       ?? throw GetTemplateCardHandler.NotFound(templateId);

        // ⚠ Порівняння мов без урахування регістру — так само, як усюди, де
        // будується `LocalizedText` із мережі (`SheetDefHandlers`): `EN` і `en`
        // не є двома різними мовами.
        template.Rename(new LocalizedText(new Dictionary<string, string>(name, StringComparer.OrdinalIgnoreCase)));

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        return await templates.FindCardAsync(templateId, ct).ConfigureAwait(false)
               ?? throw GetTemplateCardHandler.NotFound(templateId);
    }
}

/// <summary>
/// ✎ B151: скільки документів шаблону дозволено в проєкті — один чи скільки завгодно. Право <c>Template.Edit</c>.
/// </summary>
/// <remarks>
/// ⛔ Увімкнення «один на проєкт» при наявних дублікатах ВІДМОВЛЯЄ (<c>409 ECR-TMPL-0409</c>,
/// <c>singleDocumentDuplicates</c>) і називає документи-дублікати — лише ті, які цьому користувачеві видно, плюс
/// загальну кількість. Прапорець пишеться першим (X-замок рядка шаблону), дублікати шукаються після нього в тій
/// самій транзакції: створення, що читає прапорець під спільним замком (<c>CreateDocumentHandler</c>), або вже
/// закомітилось і потрапляє в перелік, або чекає й бачить увімкнений прапорець.
/// </remarks>
public sealed class SetTemplateDocumentPolicyHandler(
    ITemplateVersionStore templates,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Право редагування шаблонів (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string EventType = "TemplateDocumentPolicyChanged";

    /// <summary>Задає правило «один документ на проєкт» і повертає оновлену картку.</summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="single"><c>true</c> — один документ на проєкт; <c>false</c> — скільки завгодно.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-TMPL-0404</c> — шаблону немає.</exception>
    /// <exception cref="DomainException"><c>ECR-TMPL-0409</c> — у проєктах уже є кілька документів шаблону.</exception>
    public Task<TemplateCard> HandleAsync(int templateId, bool single, CancellationToken ct)
        => HandleAsync(templateId, single, yearEditWindow: null, ct);

    /// <summary>Задає правило «один документ на проєкт» і (b14) вікно року й повертає оновлену картку.</summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="single"><c>true</c> — один документ на проєкт; <c>false</c> — скільки завгодно.</param>
    /// <param name="yearEditWindow">
    /// ✎ b14 (D-579): «вікно редагування = рік проєкту + зміщення»; <c>null</c> — без змін.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-TMPL-0404</c> — шаблону немає.</exception>
    /// <exception cref="DomainException"><c>ECR-TMPL-0409</c> — у проєктах уже є кілька документів шаблону.</exception>
    public Task<TemplateCard> HandleAsync(int templateId, bool single, bool? yearEditWindow, CancellationToken ct)
        => HandleAsync(templateId, TemplateDocumentLimit.FromSingle(single), yearEditWindow, ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (AC-7, порція 4): задає ліміт документів шаблону на проєкт (<c>null</c> — без ліміту) і вікно року.
    /// </summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="limit">Ліміт числом або старим перемикачем.</param>
    /// <param name="yearEditWindow">Вікно року; <c>null</c> — без змін.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-TMPL-0422</c> — ліміт менший за 1.</exception>
    /// <exception cref="DomainException"><c>ECR-TMPL-0409</c> — у проєктах документів уже більше за ліміт.</exception>
    public async Task<TemplateCard> HandleAsync(
        int templateId, TemplateDocumentLimit limit, bool? yearEditWindow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(limit);

        if (limit.Max is < 1 or > MaxLimit)
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Ліміт документів на проєкт — ціле число 1..{MaxLimit} або порожньо.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.documentLimitInvalid",
                    ["max"] = MaxLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         ErrorCodes.Unauthorized, "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        int? limitBefore = null;
        int? limitAfter = null;
        var before = false;
        var single = false;
        var windowBefore = false;
        await uow.ExecuteInTransactionAsync(
            async innerCt =>
            {
                var template = await templates.FindTemplateAsync(templateId, innerCt).ConfigureAwait(false)
                               ?? throw GetTemplateCardHandler.NotFound(templateId);

                before = template.SingleDocumentPerProject;
                windowBefore = template.YearEditWindow;
                limitBefore = template.MaxDocumentsPerProject ?? (before ? 1 : null);
                single = limit.Keep ? before : limit.IsNumber ? limit.Max == 1 : limit.Single;

                // ✎ P-1129-ACCESS (3b, AC-7): ліміт (його читає правило створення) іде в ногу з перемикачем — лише коли перемикач
                // ЗМІНЕНО: збереження самого вікна року (single = false) не стирає ліміту 3 (HSE401).
                // ✎ Порція 4: ліміт числом задає обидва (булеве — похідне).
                if (limit.Keep)
                {
                    // ✎ access-med AC-5: ліміт не чіпаємо.
                }
                else if (limit.IsNumber)
                {
                    template.SetMaxDocumentsPerProject(limit.Max);
                }
                else
                {
                    template.SetSingleDocumentPerProject(single);
                    if (single != before)
                    {
                        template.SetMaxDocumentsPerProject(single ? 1 : null);
                    }
                }

                limitAfter = template.MaxDocumentsPerProject ?? (single ? 1 : null);

                if (yearEditWindow is { } window)
                {
                    template.SetYearEditWindow(window);
                }
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

                // ✎ project-window (етап 2): до появи правил шаблону в UI перемикач діє на вже приєднаний шаблон, як на main.
                if (yearEditWindow is { } changed && changed != windowBefore)
                {
                    await templates.SyncYearEditWindowRuleAsync(templateId, changed, innerCt).ConfigureAwait(false);
                }

                // ✎ Порція 4: ліміт з'явився або знизився — документів у жодному проєкті не має бути більше за нього. Ліміт 1 —
                // рівно колишня відмова B151 (той самий ключ і деталі).
                if (limitAfter is { } max && (limitBefore is null || max < limitBefore))
                {
                    // ✎ P-1129-ACCESS (3c, B4): ліміт «на рік» — лише коли всі проєкти шаблону охоплюють один рік.
                    var multiYear = await templates.FindMultiYearProjectsAsync(templateId, innerCt).ConfigureAwait(false);
                    if (multiYear.Count > 0)
                    {
                        throw MultiYearConflict(profile, templateId, multiYear);
                    }

                    var over = await templates.FindDocumentsOverLimitAsync(templateId, max, innerCt).ConfigureAwait(false);
                    if (over.Count > 0)
                    {
                        throw max == 1
                            ? await DuplicatesConflictAsync(profile, templateId, over, innerCt).ConfigureAwait(false)
                            : await BelowExistingAsync(profile, templateId, max, over, innerCt).ConfigureAwait(false);
                    }
                }
            },
            ct).ConfigureAwait(false);

        var card = await templates.FindCardAsync(templateId, ct).ConfigureAwait(false)
                   ?? throw GetTemplateCardHandler.NotFound(templateId);

        if (before != single || limitBefore != limitAfter || windowBefore != card.YearEditWindow)
        {
            // ⚠ Після коміту — як в архівування: журнал пише власним підключенням і не відкочується.
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    EventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        templateId,
                        code = card.Code,
                        singleDocumentPerProject = single,
                        maxDocumentsPerProject = limitAfter,
                        maxDocumentsPerProjectBefore = limitBefore,
                        yearEditWindow = card.YearEditWindow,
                        yearEditWindowBefore = windowBefore,
                    }),
                    userId,
                    currentUser.CorrelationId),
                ct).ConfigureAwait(false);
        }

        return card;
    }

    /// <summary>Найбільший ліміт, який приймає налаштування.</summary>
    public const int MaxLimit = 10_000;

    /// <summary>Лише видимі документи: перелік чужих розкривав би, що в невидимих проєктах є документи.</summary>
    private async Task<List<TemplateDuplicateDocument>> VisibleAsync(
        AccessProfile profile, IReadOnlyList<TemplateDuplicateDocument> documents, CancellationToken ct)
    {
        var visible = new List<TemplateDuplicateDocument>();
        foreach (var document in documents)
        {
            if ((await access.CanReadDocumentAsync(profile, document.DocumentId, ct).ConfigureAwait(false)).IsAllowed)
            {
                visible.Add(document);
            }
        }

        return visible;
    }

    /// <summary>✎ P-1129-ACCESS (AC-7): новий ліміт менший за наявну кількість документів у якомусь проєкті.</summary>
    /// <remarks>P-1201-LIMITS: кількість — лише коли викликач бачить УСІ ці документи.</remarks>
    private async Task<DomainException> BelowExistingAsync(
        AccessProfile profile, int templateId, int max, IReadOnlyList<TemplateDuplicateDocument> over, CancellationToken ct)
    {
        var visible = await VisibleAsync(profile, over, ct).ConfigureAwait(false);
        var seesAll = visible.Count == over.Count;
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = seesAll
                ? "err.ECR-TMPL-0409.documentLimitBelowExisting"
                : "err.ECR-TMPL-0409.documentLimitBelowExistingHidden",
            ["templateId"] = templateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["limit"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["documentIds"] = visible.Select(d => d.DocumentId).ToList(),
        };
        if (seesAll)
        {
            details["count"] = over.GroupBy(d => d.ProjectId).Max(g => g.Count()).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return new DomainException(
            "ECR-TMPL-0409", $"Template {templateId}: projects already hold more documents than {max}; the limit was not set.", details);
    }

    /// <summary>B4: 409 — ліміт потребує проєктів одного року; називаються лише проєкти, відомі викликачеві.</summary>
    private static DomainException MultiYearConflict(AccessProfile profile, int templateId, IReadOnlyList<int> projects)
        => new(
            "ECR-TMPL-0409",
            $"Шаблон {templateId}: ліміт документів на рік не вмикається — проєктів, що охоплюють більше одного року: {projects.Count}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0409.templateLimitNeedsSingleYearProject",
                ["templateId"] = templateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["projectCount"] = projects.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["projectIds"] = projects.Where(p => profile.SeesDocumentsOf(p) || profile.MayOwnDocumentsIn(p)).ToList(),
            });

    /// <summary>Відмова з переліком видимих дублікатів; загальна кількість — лише коли видно всі.</summary>
    private async Task<DomainException> DuplicatesConflictAsync(
        AccessProfile profile, int templateId, IReadOnlyList<TemplateDuplicateDocument> duplicates, CancellationToken ct)
    {
        var visible = await VisibleAsync(profile, duplicates, ct).ConfigureAwait(false);
        var message = $"Template {templateId}: projects already hold several documents each; 'one document per project' cannot be enabled.";
        if (visible.Count == 0)
        {
            return new DomainException(
                "ECR-TMPL-0409", message, new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0409.singleDocumentDuplicatesHidden",
                    ["templateId"] = templateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = "err.ECR-TMPL-0409.singleDocumentDuplicates",
            ["templateId"] = templateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["documentIds"] = visible.Select(d => d.DocumentId).ToList(),
            ["visibleCount"] = visible.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["documents"] = MessageNames.Listed([.. visible.Select(d => $"{d.ProjectCode} / {d.DocumentName}")]),
        };

        // P-1201-LIMITS: загальна кількість — лише коли видно всі дублікати.
        if (visible.Count == duplicates.Count)
        {
            details["duplicateCount"] = duplicates.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return new DomainException("ECR-TMPL-0409", message, details);
    }
}

/// <summary>✎ P-1129-ACCESS (AC-7): ліміт документів шаблону на проєкт — числом або старим перемикачем «один».</summary>
/// <param name="IsNumber"><c>true</c> — задано числом (<paramref name="Max"/>).</param>
/// <param name="Max">Ліміт; <c>null</c> — без ліміту.</param>
/// <param name="Single">Старий перемикач; діє, коли <paramref name="IsNumber"/> = <c>false</c>.</param>
/// <param name="Keep">✎ access-med AC-5: поля ліміту не передано (змінюється лише вікно року) — ліміт лишається як був.</param>
public sealed record TemplateDocumentLimit(bool IsNumber, int? Max, bool Single, bool Keep = false)
{
    /// <summary>Ліміт числом; <c>null</c> — без ліміту.</summary>
    /// <param name="max">Ліміт.</param>
    public static TemplateDocumentLimit Of(int? max) => new(true, max, max == 1);

    /// <summary>Старий перемикач «один документ на проєкт» (приймається ще один реліз).</summary>
    /// <param name="single">Перемикач.</param>
    public static TemplateDocumentLimit FromSingle(bool single) => new(false, null, single);

    /// <summary>
    /// ✎ P-1129-ACCESS (AC-7): старе булеве — лише коли передано саме його й без числа (один реліз сумісності). ✎ access-med AC-5:
    /// лише вікно року (полів ліміту немає) — ліміт не стирається; очистити ліміт — запит без вікна року (<c>null</c>).
    /// </summary>
    /// <param name="single">Старе булеве.</param>
    /// <param name="max">Ліміт числом.</param>
    /// <param name="yearEditWindow">Вікно року.</param>
    public static TemplateDocumentLimit FromRequest(bool? single, int? max, bool? yearEditWindow)
        => single is { } legacy && max is null
            ? FromSingle(legacy)
            : single is null && max is null && yearEditWindow is not null
                ? Unchanged
                : Of(max);

    /// <summary>✎ access-med AC-5: ліміт не змінюється (зберігається лише вікно року).</summary>
    public static TemplateDocumentLimit Unchanged { get; } = new(false, null, false, Keep: true);
}

/// <summary>
/// Архівування шаблону й повернення його в обіг. Право <c>Template.Edit</c>.
/// </summary>
/// <remarks>
/// ⚠ Право НОВЕ не заводиться: архівування — це редагування картки шаблону, а
/// не окрема влада. Право, видане під одну кнопку, довелося б окремо роздати
/// всім, хто вже веде шаблони, і матриця доступу виросла б без жодної нової
/// межі (<c>BE-28</c> — саме про ціну зайвих прав).
/// </remarks>
public sealed class SetTemplateArchivedHandler(
    ITemplateVersionStore templates,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Право редагування шаблонів (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Тип події журналу безпеки: шаблон архівовано.</summary>
    public const string ArchivedEventType = "TemplateArchived";

    /// <summary>Тип події журналу безпеки: шаблон повернено в обіг.</summary>
    public const string RestoredEventType = "TemplateRestored";

    /// <summary>Архівує шаблон або повертає його в обіг.</summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="archived"><c>true</c> — архівувати, <c>false</c> — повернути в обіг.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Оновлена картка разом із лічильником залежних.</returns>
    /// <exception cref="NotFoundException"><c>ECR-TMPL-0404</c> — шаблону немає.</exception>
    /// <exception cref="DomainException">
    /// <c>ECR-TMPL-0409</c> — перехід заборонений: шаблон уже в цьому стані.
    /// </exception>
    public async Task<TemplateCard> HandleAsync(int templateId, bool archived, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        // ⚠ `RequireAsync` уже відмовила анонімові — сюди доходить лише
        // названий користувач; кидок лишається, бо автор події журналу не може
        // бути «невідомо хто».
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         ErrorCodes.Unauthorized, "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var template = await templates.FindTemplateAsync(templateId, ct).ConfigureAwait(false)
                       ?? throw GetTemplateCardHandler.NotFound(templateId);

        // ⛔ Перехід ухвалює ДОМЕН, а не цей обробник: повторне архівування —
        // `ECR-TMPL-0409`, і саме суфікс `-0409` робить із нього 409, а не 422
        // (`ExceptionHandlingMiddleware.Map`).
        if (archived)
        {
            template.Archive(clock.UtcNow);
        }
        else
        {
            template.Restore();
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        var card = await templates.FindCardAsync(templateId, ct).ConfigureAwait(false)
                   ?? throw GetTemplateCardHandler.NotFound(templateId);

        // ⛔ Журнал пишеться ПІСЛЯ збереження. `IAuditWriter` комітить власним
        // підключенням одразу (`AuditWriter.CreateCommand`), тож запис перед
        // збереженням лишив би доказ події, якої не сталося, — той самий вибір,
        // що в `ReopenPeriodHandler` і `RunConsistencyCheckHandler`.
        //
        // ⚠ Лічильники йдуть У ЗАПИС. Через рік питання буде не «хто
        // заархівував», а «скільки роботи це зачепило», і відповідь мусить
        // лишитися в журналі: перерахувати її заднім числом уже не вийде.
        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow,
                archived ? ArchivedEventType : RestoredEventType,
                TargetUserId: null,
                TargetRoleId: null,
                JsonSerializer.Serialize(new
                {
                    templateId,
                    code = card.Code,
                    versions = card.Dependents.Versions,
                    projects = card.Dependents.Projects,
                    documents = card.Dependents.Documents,
                }),
                userId,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        return card;
    }
}
