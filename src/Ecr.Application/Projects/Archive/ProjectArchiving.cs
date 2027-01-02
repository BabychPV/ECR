using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Projects.Archive;

/// <summary>Залежності позначки архіву — спільні для кнопки й завдання.</summary>
/// <param name="Periods">Сховище періодів (замок рядків, свіжі стани).</param>
/// <param name="Uow">Одиниця роботи.</param>
/// <param name="DocumentReopens">Винятки документів; <c>null</c> — тестові фабрики.</param>
/// <param name="Readiness">Факти готовності; <c>null</c> — тестові фабрики (без перевірки аркушів).</param>
/// <param name="Audit">Журнал; <c>null</c> — тестові фабрики (без запису).</param>
/// <param name="WindowDefaults">Системне типове вікна; <c>null</c> — 45.</param>
/// <param name="WindowResolver">Резолвер вікна; <c>null</c> — вбудований.</param>
/// <param name="Notifier">
/// ✎ етап 7, порція 2 (P2): листи автопозначки — «не готовий» і «заархівовано»; викликаються ВСЕРЕДИНІ транзакції позначки.
/// <c>null</c> — без листів (кнопка, тестові фабрики).
/// </param>
/// <param name="Held">
/// Told, right before the refusal of the button, which submitted sheets hold the year: the caller names those the person sees, after the locks are gone.
/// </param>
public sealed record ProjectArchivingPorts(
    IPeriodStore Periods,
    IUnitOfWork Uow,
    IDocumentPeriodReopenStore? DocumentReopens,
    IArchiveReadinessStore? Readiness,
    IAuditWriter? Audit,
    IProjectWindowDefaults? WindowDefaults,
    IProjectWindowResolver? WindowResolver,
    IArchiveReadinessNotifier? Notifier = null,
    Action<IReadOnlyList<SheetPeriodStatus>>? Held = null);

/// <summary>Чим закінчилась спроба позначки.</summary>
/// <param name="Archived">Проєкт позначено заархівованим.</param>
/// <param name="Readiness">Оцінка готовності (під замком); <c>null</c> — сховища фактів немає.</param>
/// <param name="VersionMove">Left alone: a move of the project to another version of a template has not ended.</param>
public sealed record ProjectArchivingResult(bool Archived, ArchiveReadiness? Readiness, bool VersionMove = false);

/// <summary>
/// ✎ project-window (етап 7, §10.1): позначка «заархівовано» — ОДНЕ ядро для кнопки (<see cref="ArchiveProjectHandler"/>) і
/// завдання (<see cref="ProjectAutoArchiveRunner"/>): та сама транзакція й те саме блокування рядків періодів.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ B81 (F13 #877): перелік винятків документів і позначка — в ОДНІЙ транзакції під <c>UPDLOCK</c> рядків періодів
/// проєкту (порядок — за <c>Id</c>). Відкриття винятку й повторне відкриття місяця беруть замок рядка свого періоду й під
/// ним перечитують стан проєкту — дві дії серіалізуються.
/// </para>
/// <para>
/// ⛔ Гонка з повторним відкриттям місяця (§10.7): агрегат проєкту прочитано ДО замка, а відстежувані сутності EF при
/// повторному читанні не оновлюються — повторне відкриття, закомічене між читанням і замком, лишалося б невидимим, і
/// проєкт заархівувався б із відкритим місяцем. Тому під замком стани періодів перечитуються без відстеження й звіряються
/// зі збереженими на момент читання; розбіжність — відмова «проєкт змінився, повторіть» (кнопка) або пропуск до наступного
/// прогону (завдання).
/// </para>
/// <para>
/// ⛔ Листи автопозначки (<see cref="ProjectArchivingPorts.Notifier"/>, ризик №6 плану порції 2) — у ТІЙ САМІЙ транзакції:
/// «заархівовано» — тим самим <c>SaveChanges</c>, що й позначка; «не готовий» — власним <c>SaveChanges</c> після відкидання
/// зсунутих у пам'яті станів періодів (їх фіксує задача станів). Збій листа відкочує позначку, збій позначки — лист.
/// </para>
/// <para>
/// ⛔ Дані не рухаються: позначка змінює лише стан проєкту (і переходи періодів, що вже мали статися). <c>arc.*</c> не
/// читається й не пишеться — фізичне перенесення лишається окремою дією (§10.3).
/// </para>
/// </remarks>
public static class ProjectArchiving
{
    /// <summary>Тип сутності в журналі структурних змін.</summary>
    public const string AuditEntityType = "Project";

    /// <summary>Операція в журналі.</summary>
    public const string AuditOperation = "Archive";

    /// <summary>Ключ причини в журналі: позначка людиною (конверт <see cref="StoredMessage"/>).</summary>
    public const string ManualReasonKey = "audit.reason.projectArchived";

    /// <summary>Ключ причини в журналі: позначка завданням (рік готовий).</summary>
    public const string AutomaticReasonKey = "audit.reason.projectAutoArchived";

    /// <summary>Скільки аркушів перелічується в тексті відмови.</summary>
    public const int MaxListedSheets = MessageNames.MaxListed;

    /// <summary>Незакриті періоди проєкту на момент <paramref name="now"/> (переходи, що вже мали статися, фіксуються).</summary>
    /// <param name="project">Проєкт із періодами.</param>
    /// <param name="now">Момент.</param>
    /// <param name="window">Вікно проєкту.</param>
    public static List<int> AdvanceAndListOpen(Project project, DateTime now, ProjectWindow window)
    {
        ArgumentNullException.ThrowIfNull(project);

        // ⛔ F-08: стан — на `now`, а не збережений годинною задачею (див. ArchiveProjectHandler).
        var states = new Domain.Services.PeriodStateCalculator();
        var yearGrace = window.PeriodGrace;
        foreach (var period in project.Periods)
        {
            period.AdvanceTo(states.Effective(period, now, yearGrace), now);
        }

        // ⚠ D-204: у вікні року ЗАКРИТИЙ період року теж не закритий, поки діє автоповернення (системний Reopen).
        return project.Periods
            .Where(p => p.State is not PeriodState.Closed || (yearGrace is { } held && held.HoldsInGrace(p, now)))
            .Select(p => p.PeriodKeyValue)
            .Order()
            .ToList();
    }

    /// <summary>Ставить позначку під замком.</summary>
    /// <param name="ports">Залежності.</param>
    /// <param name="project">Проєкт (агрегат, прочитаний до виклику; періоди ще НЕ зсунуті <see cref="AdvanceAndListOpen"/>).</param>
    /// <param name="mode">Хто ставить позначку.</param>
    /// <param name="actorUserId">Автор; 0 — система.</param>
    /// <param name="correlationId">Кореляція.</param>
    /// <param name="now">Момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="ConcurrencyConflictException">
    /// Лише в режимі <see cref="ArchiveMode.Manual"/>: незакриті періоди, винятки документів, подані-непогоджені аркуші,
    /// стани періодів змінились під час дії.
    /// </exception>
    public static async Task<ProjectArchivingResult> ArchiveAsync(
        ProjectArchivingPorts ports,
        Project project,
        ArchiveMode mode,
        int actorUserId,
        string? correlationId,
        DateTime now,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ports);
        ArgumentNullException.ThrowIfNull(project);

        var projectId = project.Id;
        if (mode == ArchiveMode.Manual)
        {
            project.EnsureCanBeArchived();
        }

        // Збережені стани на момент читання — до зсуву (звірка під замком нижче).
        var stored = project.Periods.ToDictionary(p => p.PeriodKeyValue, p => p.State);

        var window = await ports.WindowResolver
            .ResolveAsync(ports.WindowDefaults, ProjectWindowFacts.Of(project), ct)
            .ConfigureAwait(false);
        var open = AdvanceAndListOpen(project, now, window);

        if (open.Count > 0)
        {
            if (mode == ArchiveMode.Automatic)
            {
                return new ProjectArchivingResult(false, null);
            }

            // ⚠ Перелік незакритих — у подробицях: людині треба знати, які саме періоди закрити.
            throw new ConcurrencyConflictException(
                "ECR-PRD-0409",
                $"Проєкт {projectId} має незакриті періоди: архівація неможлива.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.openPeriods",
                    ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                    ["projectCode"] = project.Code,
                    ["periodKeys"] = open,
                    ["count"] = open.Count.ToString(CultureInfo.InvariantCulture),
                    ["periods"] = PeriodsText(open),
                    ["periodKind"] = project.PeriodKind.ToString(),
                });
        }

        ProjectArchivingResult? result = null;
        await ports.Uow.ExecuteInTransactionAsync(async innerCt =>
        {
            result = null;

            // ⚠ Порядок замків — за Id: дві архівації одного проєкту не зустрічаються навхрест.
            foreach (var period in project.Periods.OrderBy(p => p.Id))
            {
                _ = await ports.Periods.LockAsync(period.Id, innerCt).ConfigureAwait(false);
            }

            // ⛔ Гонка з повторним відкриттям місяця: свіжі стани під замком — ті самі, що прочитані.
            var fresh = await ports.Periods.GetPeriodStatesAsync(projectId, null, innerCt).ConfigureAwait(false);
            var changed = fresh
                .Where(f => !stored.TryGetValue(f.PeriodKey, out var was) || was != f.State)
                .Select(f => f.PeriodKey)
                .Order()
                .ToList();
            if (changed.Count > 0)
            {
                if (mode == ArchiveMode.Automatic)
                {
                    result = new ProjectArchivingResult(false, null);
                    return;
                }

                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Періоди проєкту {projectId} змінились під час архівації: повторіть.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.archivePeriodsChanged",
                        ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                        ["projectCode"] = project.Code,
                        ["periodKeys"] = changed,
                        ["count"] = changed.Count.ToString(CultureInfo.InvariantCulture),
                        ["periods"] = PeriodsText(changed),
                        ["periodKind"] = project.PeriodKind.ToString(),
                    });
            }

            // F325: a move to another version locks the row of the project; until it ends, neither its sheets nor its states are to be judged. After the
            // months, as the update of this row below and the job of the months do it, and only now: what is refused above doesn't take this lock.
            // F328: exclusive, so a submission that has asked "is it archived" and has not ended is waited for here, before the sheets are judged.
            await ports.Periods.LockProjectForArchivingAsync(projectId, innerCt).ConfigureAwait(false);
            if (await ports.Periods.IsVersionMoveUnfinishedAsync(projectId, innerCt).ConfigureAwait(false))
            {
                if (mode == ArchiveMode.Automatic)
                {
                    result = new ProjectArchivingResult(false, null, VersionMove: true);
                    return;
                }

                throw new ConcurrencyConflictException(
                    "ECR-PRD-0409",
                    $"Project {projectId} is being moved to another version of its template: it can't be archived now.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0409.archiveVersionMove",
                        ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                        ["projectCode"] = project.Code,
                    });
            }

            ArchiveReadiness? readiness = null;
            if (ports.Readiness is not null)
            {
                var data = await ports.Readiness.ReadAsync(projectId, now, innerCt).ConfigureAwait(false);
                readiness = ArchiveReadinessRule.Evaluate(new ArchiveReadinessFacts(now, window.EndsAtUtc, [], data)) with { PeriodKind = project.PeriodKind };
                if (mode == ArchiveMode.Automatic)
                {
                    if (!readiness.IsReady)
                    {
                        if (ports.Notifier is not null)
                        {
                            // ⚠ Зсунуті в пам'яті стани періодів не зберігаються — лише лист і відбиток його причин.
                            var code = project.Code;
                            ports.Readiness.DiscardChanges();
                            await ports.Notifier.NotReadyAsync(projectId, code, readiness, innerCt).ConfigureAwait(false);
                            await ports.Uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
                        }

                        result = new ProjectArchivingResult(false, readiness);
                        return;
                    }
                }
                else if (readiness.SubmittedNotApproved.Count > 0)
                {
                    ports.Held?.Invoke(readiness.SubmittedNotApproved);
                    throw SubmittedNotApproved(projectId, readiness.SubmittedNotApproved);
                }
            }

            if (ports.DocumentReopens is not null)
            {
                var reopens = await ports.DocumentReopens.ListActiveForProjectAsync(projectId, now, innerCt).ConfigureAwait(false);
                if (reopens.Count > 0)
                {
                    if (mode == ArchiveMode.Automatic)
                    {
                        result = new ProjectArchivingResult(false, readiness);
                        return;
                    }

                    throw DocumentReopensActive(project, reopens);
                }
            }

            project.Archive(now);

            if (mode == ArchiveMode.Automatic && ports.Notifier is not null)
            {
                await ports.Notifier.ArchivedAsync(projectId, project.Code, innerCt).ConfigureAwait(false);
            }

            if (ports.Audit is not null)
            {
                await ports.Audit.WriteStructureChangeAsync(
                    new StructureChangeRecord(
                        now,
                        // ⚠ Нуль, як у зміні вікна: стан — властивість проєкту, не версії шаблону.
                        TemplateVersionId: 0,
                        EntityType: AuditEntityType,
                        EntityId: projectId,
                        ChangeClass: ChangeClass.Guarded,
                        Operation: AuditOperation,
                        OldJson: JsonSerializer.Serialize(new { status = nameof(ProjectStatus.Active) }),
                        NewJson: JsonSerializer.Serialize(new
                        {
                            status = nameof(ProjectStatus.Archived),
                            mode = mode.ToString(),
                            waivedSheets = readiness?.WaivedSheets ?? 0,
                            returnedSheets = readiness?.Returned.Count ?? 0,
                            windowEndsAtUtc = window.EndsAtUtc,
                        }),
                        ChangeReason: StoredMessage.Encode(
                            mode == ArchiveMode.Automatic ? AutomaticReasonKey : ManualReasonKey,
                            ("code", project.Code),
                            ("waived", (readiness?.WaivedSheets ?? 0).ToString(CultureInfo.InvariantCulture))),
                        ChangedByUserId: actorUserId,
                        CorrelationId: correlationId),
                    innerCt).ConfigureAwait(false);
            }

            await ports.Uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            result = new ProjectArchivingResult(true, readiness);
        }, ct).ConfigureAwait(false);

        return result!;
    }

    /// <summary>Відмова кнопки: є подані, але не погоджені аркуші — з переліком.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="sheets">Аркуші.</param>
    /// <param name="named">Those of them the person sees; the others are only counted. <c>null</c> - all.</param>
    public static ConcurrencyConflictException SubmittedNotApproved(
        int projectId, IReadOnlyList<SheetPeriodStatus> sheets, IReadOnlyList<SheetPeriodStatus>? named = null)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        var listed = (named ?? sheets).Take(MaxListedSheets).ToList();
        var rest = Rest(sheets.Count - listed.Count, listed.Count);

        return new ConcurrencyConflictException(
            "ECR-PRD-0409",
            $"Проєкт {projectId} має подані, але не погоджені аркуші ({sheets.Count}): архівація неможлива.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRD-0409.archiveSubmittedNotApproved",
                ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                ["count"] = sheets.Count.ToString(CultureInfo.InvariantCulture),
                ["sheets"] = string.Join(", ", listed.Select(s => Describe(s, s.SheetCode))) + rest,
                ["sheetNames"] = MessageNames.Compose(
                    listed.Select(s => s.SheetName),
                    language => string.Join(", ", listed.Select(s => Describe(s, MessageNames.Text(s.SheetName, language, s.SheetCode)))) + rest),
                ["items"] = listed
                    .Select(s => new { documentId = s.DocumentId, document = s.DocumentName, sheet = s.SheetCode, periodKey = s.PeriodKey })
                    .ToList(),
            });
    }

    /// <summary>End of a list in a refusal: how many sheets it does not name.</summary>
    /// <param name="more">How many.</param>
    /// <param name="listed">How many are named before it.</param>
    internal static string Rest(int more, int listed)
        => more <= 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"{(listed > 0 ? " " : string.Empty)}… (+{more})");

    private static ConcurrencyConflictException DocumentReopensActive(Project project, IReadOnlyList<ProjectDocumentReopenItem> reopens)
    {
        var projectId = project.Id;
        var reopenedPeriods = reopens.Select(r => r.PeriodKey).Distinct().Order().ToList();
        return new ConcurrencyConflictException(
            "ECR-PRD-0409",
            $"Проєкт {projectId} має діючі відкриття місяців для документів: архівація неможлива.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRD-0409.openDocumentReopens",
                ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                ["periodKeys"] = reopenedPeriods,
                ["periods"] = PeriodsText(reopenedPeriods),
                ["periodKind"] = project.PeriodKind.ToString(),
                ["documentCount"] = reopens.Select(r => r.DocumentId).Distinct().Count().ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>The periods for the sentence; the error pipeline names them in the language of the reader.</summary>
    private static string PeriodsText(List<int> periodKeys)
        => MessageNames.Listed([.. periodKeys.Select(k => k.ToString(CultureInfo.InvariantCulture))]);

    /// <summary>«Документ / аркуш (РРРРММ)» — рядок переліку у відмові.</summary>
    private static string Describe(SheetPeriodStatus sheet, string called)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{sheet.DocumentName} / {called}{(sheet.CopyOrdinal > 1 ? $" #{sheet.CopyOrdinal}" : string.Empty)} ({sheet.PeriodKey})");
}
