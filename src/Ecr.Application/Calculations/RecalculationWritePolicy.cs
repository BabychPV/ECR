// src/Ecr.Application/Calculations/RecalculationWritePolicy.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Application.Calculations;

/// <summary>Чому перерахунок не має права писати в період.</summary>
public enum RecalculationWriteDenial
{
    /// <summary>Заперечень немає.</summary>
    None = 0,

    /// <summary>
    /// ✎ recalc-window (план 12.12, §1.2): вікно проєкту закінчилось — перерахунок поза вікном не пише. Місяць, закритий
    /// для вводу, ВСЕРЕДИНІ вікна причиною відмови більше не є (значення <c>1</c> доти було <c>PeriodClosed</c>).
    /// </summary>
    WindowClosed = 1,

    /// <summary>У періоді є поданий або затверджений аркуш (ФВ-9.17).</summary>
    SheetsSubmitted = 2,

    /// <summary>Проєкт архівований або архівується (B69): архівні дані не змінюються, жоден виняток не діє.</summary>
    ProjectArchived = 3,
}

/// <summary>✎ recalc-window: стан вікна проєкту для перерахунку.</summary>
public enum RecalculationWindowState
{
    /// <summary>Вікно активного проєкту відкрите: перерахунок пише й у місяць, закритий для вводу.</summary>
    Open = 0,

    /// <summary>
    /// Вікна немає: воно закінчилось (<c>PeriodEnd + зміщення</c> позаду) або проєкт не активний (чернетка, архів) —
    /// закритий період не перераховується.
    /// </summary>
    Ended = 1,
}

/// <summary>
/// ЄДИНЕ рішення «чи можна писати результати перерахунку в цей період».
/// </summary>
/// <remarks>
/// ⛔ Клас існує тому, що рішення було РОЗМНОЖЕНЕ й через це діяло лише на
/// одному з трьох маршрутів. <c>RunCalculationHandler.HandleAsync</c>
/// (перерахунок проєкту) перевіряв стан періоду сам, у себе в тілі; маршрут
/// ДОКУМЕНТА (<c>RecalculateDocumentHandler</c>) і нічний розклад
/// (<c>NightlyRecalculationScheduling</c>) кладуть <c>IRecalculationJob</c> у
/// чергу НАПРЯМУ, повз цей обробник, а сама задача кличе з нього тільки
/// <c>CompleteAsync</c> — завершення прогону, де періодів немає. Перевірка,
/// що живе в тілі одного з трьох викликачів, не є гейтом: вона є звичкою
/// цього викликача.
///
/// ⚠ Чиста функція без портів — навмисно, з тієї самої причини, що й
/// <c>EditRules</c>: факти («який стан», «чи є подані аркуші») кожен маршрут
/// дістає у своїй гранулярності (проєкт — з <c>IPeriodStore</c>/
/// <c>IWorkflowStore</c>, задача — своїм <c>EcrDbContext</c>), а САМЕ ПРАВИЛО
/// мусить бути одне. Два місця, які вирішують «чи можна писати», рано чи
/// пізно розходяться — і це дефект на рівень вищий за той, що тут лагодиться.
/// </remarks>
public static class RecalculationWritePolicy
{
    /// <summary>Код відмови; стабільний за контрактом (`02-contracts.md` §9).</summary>
    public const string ErrorCode = Domain.Errors.ErrorCodes.RecalculateClosedPeriod;

    /// <summary>Чи можна писати перерахунок у період проєкту з таким станом вікна.</summary>
    /// <param name="window">Чинний стан вікна проєкту (<see cref="WindowOf(ProjectStatus, ProjectWindow, DateTime)"/>).</param>
    /// <param name="state">
    /// Ефективний стан періоду для документа (з винятками: місяць відкрито для документа, обхід адміністратора AC-45).
    /// </param>
    /// <param name="hasSubmittedSheets">Чи «рахувати нічого»: у періоді затверджено кожен аркуш області.</param>
    /// <returns><see cref="RecalculationWriteDenial.None"/> — писати можна.</returns>
    /// <remarks>
    /// ⛔ ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 1): перерахунок дозволений у КОЖНОМУ
    /// місяці всередині вікна проєкту (<c>PeriodStart → PeriodEnd + зміщення</c>), зокрема закритому для вводу. Відмова —
    /// лише поза вікном (після його кінця) і для архівного проєкту (<see cref="CheckProject(ProjectStatus, bool, bool)"/>). Доти відмовляв стан
    /// <c>Closed</c> (ФВ-9.7, D-468: «шлях один — Reopen»); винятки, вигадані для перерахунку закритого місяця
    /// (<c>PermitsAfterEdit</c>, <c>ClosedYearAnchorRule</c> — якір січня B24), разом із цим прибрано.
    /// <para>
    /// ⚠ Поза вікном відмовляє лише ЗАКРИТИЙ для вводу місяць: місяць, у який ввід відкрито (повторне відкриття,
    /// виняток документа, обхід адміністратора), рахується і після кінця вікна, як доти, — інваріант «правку дозволено ⇒
    /// перерахунок дозволено» (AC-3, квіз 04.12) лишається чинним без окремого <c>PermitsAfterEdit</c>.
    /// «Ще не відкрито» (<c>Scheduled</c> активного проєкту, D-575) — не відмова, а вилучення зі скоупу; його вирішує
    /// викликач, як доти. Слід зміни чисел у закритому для вводу місяці — позначка аркуша
    /// (<c>RecalculationSkips.AuditRecalculatedAfterInputClosed</c>).
    /// </para>
    /// </remarks>
    public static RecalculationWriteDenial Check(RecalculationWindowState window, PeriodState state, bool hasSubmittedSheets)
    {
        if (window == RecalculationWindowState.Ended && state == PeriodState.Closed)
        {
            return RecalculationWriteDenial.WindowClosed;
        }

        return hasSubmittedSheets
            ? RecalculationWriteDenial.SheetsSubmitted
            : RecalculationWriteDenial.None;
    }

    /// <summary>
    /// ✎ recalc-window: ЄДИНЕ правило «вікно проєкту для перерахунку відкрите чи закінчилось» — для всіх маршрутів
    /// (кнопка проєкту й документа, автоперерахунок, задача, нічний розклад, чип стану розрахунку).
    /// </summary>
    /// <param name="status">Стан проєкту.</param>
    /// <param name="window">Вікно проєкту з <see cref="IProjectWindowResolver"/> (не шаблону: рішення — про вікно ПРОЄКТУ).</param>
    /// <param name="nowUtc">Момент рішення.</param>
    /// <remarks>
    /// ⚠ Вікно відкрите лише в АКТИВНОГО проєкту й лише до <c>EndsAtUtc</c>. Чернетка й архів вікна не мають — для них
    /// закритий період відмовляє, як і до рішення 12.12 (консервативно: у чернетці закритих періодів за побудовою немає —
    /// <c>A7-25</c>, архів додатково відсікає <see cref="CheckProject(ProjectStatus, bool, bool)"/>). До початку вікна відмови немає: там періоди
    /// <c>Scheduled</c> і вилучаються правилом D-575.
    /// </remarks>
    public static RecalculationWindowState WindowOf(ProjectStatus status, ProjectWindow window, DateTime nowUtc)
        => status == ProjectStatus.Active && nowUtc < window.EndsAtUtc
            ? RecalculationWindowState.Open
            : RecalculationWindowState.Ended;

    /// <summary>Те саме для сутності проєкту: системне типове зміщення читається лише коли проєкт його успадковує.</summary>
    /// <param name="project">Проєкт.</param>
    /// <param name="resolver">Резолвер вікна; <c>null</c> — вбудований.</param>
    /// <param name="defaults">Системне типове; <c>null</c> — вбудоване.</param>
    /// <param name="nowUtc">Момент рішення.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async ValueTask<(RecalculationWindowState State, ProjectWindow Window)> WindowOfAsync(
        Domain.Entities.Documents.Project project, IProjectWindowResolver? resolver, IProjectWindowDefaults? defaults,
        DateTime nowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        var window = await Projects.ProjectWindowResolution
            .ResolveAsync(resolver, defaults, ProjectWindowFacts.Of(project), ct)
            .ConfigureAwait(false);
        return (WindowOf(project.Status, window, nowUtc), window);
    }

    /// <summary>Чи можна писати перерахунок у проєкт із таким станом (B69).</summary>
    /// <param name="status">Стан проєкту.</param>
    /// <param name="isArchiving">Чи триває архівація.</param>
    /// <returns><see cref="RecalculationWriteDenial.ProjectArchived"/> — проєкт архівований чи архівується.</returns>
    /// <remarks>
    /// ⛔ B69 (слово людини: «заархівовані дані не мають змінюватися»). Окремо від <see cref="Check"/> навмисно: виняток
    /// «місяць відкрито для документа» (<c>doc.DocumentPeriodReopen</c>) піднімає ЗАКРИТИЙ період до <c>Grace</c> ще до
    /// <see cref="Check"/>, і виняток, що пережив архівацію, пускав ручний перерахунок в архівований проєкт. Стан
    /// ПРОЄКТУ цим винятком не підміняється.
    /// </remarks>
    public static RecalculationWriteDenial CheckProject(ProjectStatus status, bool isArchiving)
        => status == ProjectStatus.Archived || isArchiving
            ? RecalculationWriteDenial.ProjectArchived
            : RecalculationWriteDenial.None;

    /// <summary>
    /// ✎ P6b (project-window §7a #5): те саме, що <see cref="CheckProject(ProjectStatus, bool)"/>, і ще — період ПЕРЕНЕСЕНО в
    /// архів (останній завершений прогін <c>itg.ArchiveRun</c> проєкту, що покрив його, — <c>ToArchive</c>).
    /// </summary>
    /// <param name="status">Статус проєкту.</param>
    /// <param name="isArchiving">Чи йде архівація.</param>
    /// <param name="periodTransferred">Чи дані періоду лежать в <c>arc.*</c>.</param>
    /// <remarks>
    /// ⛔ Перенесений рік належить лише архівованим проєктам (<c>arc.usp_ArchiveYear</c>, THROW 50012), тож статусу проєкту
    /// зазвичай досить. Але відколи резолв екземпляра знаходить архівні екземпляри (P6b), прогін, що якось пройшов би
    /// перевірку статусу (повернення проєкту з архіву до повернення даних, ручна правка статусу), писав би ГАРЯЧІ
    /// <c>calc.*</c>/<c>doc.*</c> за перенесений період, — тому відмова й за самим фактом перенесення.
    /// </remarks>
    public static RecalculationWriteDenial CheckProject(ProjectStatus status, bool isArchiving, bool periodTransferred)
        => periodTransferred ? RecalculationWriteDenial.ProjectArchived : CheckProject(status, isArchiving);

    /// <summary>Пояснення відмови для людини; містить ключ періоду.</summary>
    /// <param name="denial">Причина відмови.</param>
    /// <param name="periodKey">Період, якого стосується відмова.</param>
    /// <remarks>
    /// ⚠ Ключ періоду в тексті обов'язковий: запит на перерахунок буває на
    /// цілий рік, і «період закрито» без номера змушує оператора шукати, який
    /// саме з дванадцяти.
    /// </remarks>
    public static string Explain(RecalculationWriteDenial denial, int periodKey)
    {
        var key = periodKey.ToString(CultureInfo.InvariantCulture);

        return denial switch
        {
            RecalculationWriteDenial.WindowClosed =>
                $"Вікно проєкту закінчилось: період {key} більше не перераховується. "
                + "Щоб перерахувати, продовжте вікно проєкту (зміщення після кінця року) "
                + "або відкрийте місяць повторно (Reopen).",

            RecalculationWriteDenial.SheetsSubmitted =>
                $"Період {key} має подані аркуші: перерахунок змінив би числа, "
                + "які вже пішли на погодження. Штатний шлях — Reopen (ФВ-9.17).",

            RecalculationWriteDenial.ProjectArchived =>
                $"Проєкт архівований або архівується: його дані (період {key}) не перераховуються (B69).",

            _ => $"Період {key} перераховувати можна.",
        };
    }

    /// <summary>Ключ каталогу для причини відмови (<c>err.ECR-CALC-4221.&lt;причина&gt;</c>).</summary>
    /// <param name="denial">Причина відмови.</param>
    public static string MessageKey(RecalculationWriteDenial denial) => denial switch
    {
        RecalculationWriteDenial.WindowClosed => "err.ECR-CALC-4221.windowClosed",
        RecalculationWriteDenial.SheetsSubmitted => "err.ECR-CALC-4221.sheetsSubmitted",
        RecalculationWriteDenial.ProjectArchived => "err.ECR-CALC-4221.projectArchived",
        _ => throw new ArgumentOutOfRangeException(nameof(denial), denial, "There is no denial."),
    };

    /// <summary>
    /// Відмова перерахунку — однакова для всіх трьох маршрутів (проєкт, документ, задача).
    /// </summary>
    /// <param name="denial">Причина відмови (не <see cref="RecalculationWriteDenial.None"/>).</param>
    /// <param name="periodKey">Період, якого стосується відмова.</param>
    /// <param name="documentId">Документ, якщо маршрут про нього знає.</param>
    /// <param name="projectId">Project, when the route knows no document.</param>
    /// <remarks>
    /// Сирі <c>periodKey</c> (число) і <c>denial</c> лишаються для клієнта без змін;
    /// резолвер підставляє лише рядки, тому для тексту — окреме поле <c>period</c>. The document or the project beside it says whether the
    /// key is a month, a quarter or a year (<c>ReadableNames</c>).
    /// </remarks>
    public static Errors.BusinessRuleException Reject(
        RecalculationWriteDenial denial, int periodKey, object? documentId = null, int? projectId = null)
    {
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = MessageKey(denial),
            ["period"] = periodKey.ToString(CultureInfo.InvariantCulture),
            ["periodKey"] = periodKey,
            ["denial"] = denial.ToString(),
        };

        if (documentId is not null)
        {
            details["documentId"] = documentId;
        }

        if (projectId is { } project)
        {
            details["projectId"] = project.ToString(CultureInfo.InvariantCulture);
        }

        return new Errors.BusinessRuleException(ErrorCode, Explain(denial, periodKey), details);
    }

    /// <summary>
    /// The month stopped being writable while the recalculation ran: the write is rolled back. Closed - a state conflict, the job
    /// repeats without the month; archived - a verdict with its own text, a repeat changes nothing.
    /// </summary>
    /// <param name="denial">Reason (not <see cref="RecalculationWriteDenial.None"/>).</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <remarks>The parameters are text: the stored reason of a job keeps only strings.</remarks>
    public static Exception ChangedMidRun(RecalculationWriteDenial denial, long documentId, int periodKey)
    {
        var document = documentId.ToString(CultureInfo.InvariantCulture);
        var period = periodKey.ToString(CultureInfo.InvariantCulture);
        return denial == RecalculationWriteDenial.ProjectArchived
            ? Reject(denial, periodKey, document)
            : new Errors.ConcurrencyConflictException(
                "ECR-CALC-0409",
                $"Period {period} of document {document} was closed during the recalculation: nothing was written.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.recalcStateChanged",
                    ["documentId"] = document,
                    ["periodKey"] = period,
                });
    }
}
