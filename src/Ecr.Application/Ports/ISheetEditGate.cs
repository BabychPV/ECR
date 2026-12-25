using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Серіалізація подання аркуша і правок його комірок на ключі
/// «документ × аркуш × період».
/// </summary>
/// <remarks>
/// ⛔ Навіщо. Правка перевіряла стан аркуша (<c>EditRules</c>, <c>DocumentSubmitted</c>)
/// ПОЗА своєю транзакцією запису, а подання не брало жодного блокування до
/// <c>SaveChanges</c>. Під <c>READ_COMMITTED_SNAPSHOT ON</c> правка, що
/// приходила, поки подання ще не зафіксоване, бачила <c>Draft</c> і проходила;
/// зріз подання (<c>calc.SubmissionSnapshot</c>) її не містив, а жива комірка й
/// журнал (<c>aud.CellChange</c>) — містили
/// (<c>docs/build/UX-PASS-2026-09-23.md</c>, <c>SubmitEditRaceTests</c>).
///
/// ⚠ Два режими, а не один: правки між собою НЕ серіалізуються (спільний
/// режим сумісний сам із собою), тож звичайне збереження не стоїть у черзі за
/// сусідом. Чекають лише правка й подання ТОГО САМОГО аркуша за ТОЙ САМИЙ
/// період — одне на одне.
///
/// ⛔ Обидва методи — лише ВСЕРЕДИНІ відкритої транзакції: блокування
/// тримається до її коміту чи відкату, і саме це робить «перевірив стан — записав»
/// атомарним.
///
/// ⚠ Блокування не взято вчасно (тайм-аут або жертва дедлоку) — обидва методи
/// кидають <c>ConcurrencyConflictException</c> з кодом <c>ECR-DOC-4091</c>
/// («аркуш зайнятий, повторіть за мить»), а не збій сервера.
/// </remarks>
public interface ISheetEditGate
{
    /// <summary>
    /// Спільне блокування під запис комірок аркуша; повертає стан аркуша,
    /// прочитаний ПІСЛЯ того, як блокування взято.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Стан аркуша; <see cref="DocumentStatus.Draft"/>, якщо рядка стану ще немає.
    /// Подання, яке йшло паралельно, до цього моменту вже зафіксоване або відкочене.
    /// </returns>
    public Task<DocumentStatus> EnterEditAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Те саме спільне блокування, що й <see cref="EnterEditAsync"/>, але БЕЗ черги:
    /// не можна взяти одразу (аркуш подається або подання вже чекає в черзі) —
    /// <c>ConcurrencyConflictException</c> <c>ECR-DOC-4091</c> негайно.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Стан аркуша, прочитаний після того, як блокування взято.</returns>
    /// <remarks>
    /// ⛔ X6-02: для багатоаркушевого писаря, що ВЖЕ тримає спільні блокування
    /// інших аркушів. Черга <c>sp_getapplock</c> — FIFO: чекаючи наступний аркуш
    /// (до 30 с) і тримаючи попередні, він ставив у чергу за собою подання тих
    /// аркушів, а за поданнями — автозбереження всіх, хто їх правив, хоча з
    /// аркушем, на який він чекав, вони нічого спільного не мали. Відмова
    /// відкочує транзакцію писаря — він звільняє все й повторює пізніше.
    /// </remarks>
    public Task<DocumentStatus> EnterEditNoWaitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Виняткове блокування під подання аркуша: чекає, доки зафіксуються правки,
    /// що вже пишуть, і не пускає нових до коміту подання.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task EnterSubmitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// <see cref="EnterEditAsync"/> для КОПІЇ аркуша (RS): власне
    /// блокування і власний стан копії за період.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша (оригінал — <see cref="EnterEditAsync"/>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Стан копії; <see cref="DocumentStatus.Draft"/>, якщо рядка стану ще немає.</returns>
    /// <remarks>
    /// ⚠ Типова реалізація (обгортки в тестах) знає лише оригінал; справжня — <c>SheetEditGate</c>.
    /// </remarks>
    public Task<DocumentStatus> EnterCopyEditAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => throw new NotSupportedException("Блокування копії аркуша не реалізовано цією обгорткою.");

    /// <summary>
    /// <see cref="EnterEditNoWaitAsync"/> для КОПІЇ аркуша (RS).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Стан копії, прочитаний після того, як блокування взято.</returns>
    public Task<DocumentStatus> EnterCopyEditNoWaitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => throw new NotSupportedException("Блокування копії аркуша не реалізовано цією обгорткою.");

    /// <summary>
    /// <see cref="EnterSubmitAsync"/> для КОПІЇ аркуша (RS): подання копії
    /// не чекає на правки оригіналу й навпаки.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task EnterCopySubmitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => throw new NotSupportedException("Блокування копії аркуша не реалізовано цією обгорткою.");

    /// <summary>
    /// Блокування СТРУКТУРИ документа (L6-02): спільне — під будь-який запис у
    /// документ (комірки, рядки, подання, імпорт, шапка), виняткове — під перенос
    /// документа на іншу версію шаблону. Повертає <c>Project.TemplateVersionId</c>
    /// документа, прочитаний ПІСЛЯ того, як блокування взято; <c>null</c> — документа
    /// немає.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="exclusive"><c>true</c> — перенос версії; <c>false</c> — запис.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Навіщо. Перенос (<c>MigrateDocumentVersionHandler</c>) блокував лише рядок
    /// <c>doc.Project</c>, якого писарі не беруть: правка, що комітилася між
    /// плануванням переносу і його <c>DELETE</c>, губилась, а правка, що будувала
    /// контекст ДО переносу, писала під старим <c>ColumnDefId</c>.
    ///
    /// ⚠ Порядок блокувань ЗАВЖДИ: <c>doc-structure</c> → <c>doc-header</c> →
    /// <c>sheet-edit</c>, і структура — ПЕРШОЮ дією транзакції. Перенос бере
    /// виняткові на всі документи проєкту за зростанням <c>DocumentId</c>.
    ///
    /// ⚠ Писар порівнює повернуту версію з тією, за якою будував запит
    /// (<see cref="Documents.DocumentStructure.EnsureUnchanged"/>): розбіжність —
    /// <c>409 ECR-DOC-4091 structureChanged</c>, а не запис під чужою структурою.
    ///
    /// ⛔ X8-05 (R6): виняткове бере й видалення документа (<c>DeleteDocumentHandler</c>).
    /// Повернуто <c>null</c> (документ видалено, поки писар готував запит) — наступне
    /// блокування аркуша чи шапки ЦЬОГО документа в тій самій транзакції відмовляє
    /// <c>404 ECR-DOC-0404</c>: запис не доходить до FK 547.
    /// </remarks>
    public Task<int?> EnterStructureAsync(long documentId, bool exclusive, CancellationToken ct);

    /// <summary>
    /// Те саме, але повертає версію шаблону, що діє за ПЕРІОД <paramref name="periodKey"/> (шкала версій проєкту, RPT-STABLE
    /// Part B), а не чинну версію проєкту: писар порівнює її з версією екземпляра періоду. <c>null</c> період -
    /// чинна версія проєкту (як у трьохаргументному виклику).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="exclusive">Виняткове блокування.</param>
    /// <param name="periodKey">Період запису; <c>null</c> - без періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⚠ Типова реалізація (обгортки у тестах) ігнорує період.</remarks>
    public Task<int?> EnterStructureForPeriodAsync(long documentId, bool exclusive, int? periodKey, CancellationToken ct)
        => EnterStructureAsync(documentId, exclusive, ct);

    /// <summary>
    /// Блокування ШАПКИ документа (L6-06): виняткове — правка шапки, спільне —
    /// подання аркуша (воно валідує шапку й кладе її у зріз).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="exclusive"><c>true</c> — правка шапки; <c>false</c> — подання.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Окремий ключ, а не <c>doc-structure</c> винятково: інакше кожна правка
    /// шапки чекала б на всі збереження комірок документа, а вони — на неї.
    /// Береться ПІСЛЯ структури й ДО блокування аркуша.
    /// </remarks>
    public Task EnterHeaderAsync(long documentId, bool exclusive, CancellationToken ct);

    /// <summary>
    /// ✎ B75: чи бачило спільне блокування аркуша документа за період (<see cref="EnterEditAsync"/> і копієві варіанти)
    /// незняті блокування рядків (<c>doc.RowLock</c>, без умови строку) — тим самим запитом, що й стан аркуша, ПІСЛЯ
    /// того, як блокування взято. Записувачі за цією ознакою вирішують, чи перечитувати блокування рядків під замком.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <returns>
    /// <c>true</c> — блокування є або невідомо (типова реалізація обгорток у тестах і період, замок якого ще не брали):
    /// перевірка під замком тоді виконується (fail-closed).
    /// </returns>
    public bool RowLocksSeen(long documentId, int periodKey) => true;

    /// <summary>
    /// ✎ D-603/D-118 (пакетний запис): для кожної цілі ПО ЧЕРЗІ — спільне блокування структури документа за період
    /// (<see cref="EnterStructureForPeriodAsync"/>), і лише коли воно взяте, проєкт не переноситься, а версія під ним та
    /// сама, що <see cref="SheetEditTarget.ExpectedVersion"/>, — спільне блокування аркуша (копії) і його стан
    /// (<see cref="EnterEditAsync"/> / <see cref="EnterCopyEditAsync"/>). Рівно ті самі кроки й той самий порядок, що й
    /// поштучні виклики; справжня реалізація — одним зверненням на всі блокування і одним читанням станів.
    /// </summary>
    /// <param name="targets">Цілі в порядку блокування (його визначає викликач).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Наслідок кожної цілі — у порядку <paramref name="targets"/>.</returns>
    /// <remarks>
    /// ⚠ Відмова блокування (зайнято, перенос, документ видалено) — не виняток, а наслідок цілі
    /// (<see cref="SheetEditEntry.StructureRefusal"/> / <see cref="SheetEditEntry.SheetRefusal"/>), той самий, що кинув би
    /// поштучний виклик; решта цілей ідуть далі, як і поштучно в пакеті. Збій (не <see cref="Errors.EcrException"/>) —
    /// виняток.
    /// </remarks>
    public async Task<IReadOnlyList<SheetEditEntry>> EnterEditsAsync(
        IReadOnlyList<SheetEditTarget> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var entries = new List<SheetEditEntry>(targets.Count);
        foreach (var target in targets)
        {
            int? version;
            try
            {
                version = await EnterStructureForPeriodAsync(target.DocumentId, exclusive: false, target.PeriodKey, ct)
                    .ConfigureAwait(false);
            }
            catch (Errors.EcrException refusal)
            {
                entries.Add(new SheetEditEntry(null, refusal, null, null));
                continue;
            }

            if (version is { } locked && locked != target.ExpectedVersion)
            {
                entries.Add(new SheetEditEntry(version, null, null, null));
                continue;
            }

            try
            {
                var status = target.SheetCopyId is { } copy
                    ? await EnterCopyEditAsync(target.DocumentId, target.SheetDefId, new PeriodKey(target.PeriodKey), copy, ct)
                        .ConfigureAwait(false)
                    : await EnterEditAsync(target.DocumentId, target.SheetDefId, new PeriodKey(target.PeriodKey), ct)
                        .ConfigureAwait(false);
                entries.Add(new SheetEditEntry(version, null, null, status));
            }
            catch (Errors.EcrException refusal)
            {
                entries.Add(new SheetEditEntry(version, null, refusal, null));
            }
        }

        return entries;
    }

    /// <summary>
    /// Shared locks of several sheets of ONE document, in the caller's order, and their states read after the last lock. The
    /// structure of the document must be locked already. The real gate does it in one call to the server.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheets">Sheets in the order of locking.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The state of each sheet, in the order of <paramref name="sheets"/>.</returns>
    /// <remarks>A refused lock throws what <see cref="EnterEditAsync"/> throws for that sheet.</remarks>
    public async Task<IReadOnlyList<DocumentStatus>> EnterSheetsAsync(
        long documentId, IReadOnlyList<SheetPeriod> sheets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        var statuses = new List<DocumentStatus>(sheets.Count);
        foreach (var sheet in sheets)
        {
            statuses.Add(sheet.SheetCopyId is { } copy
                ? await EnterCopyEditAsync(documentId, sheet.SheetDefId, new PeriodKey(sheet.PeriodKey), copy, ct).ConfigureAwait(false)
                : await EnterEditAsync(documentId, sheet.SheetDefId, new PeriodKey(sheet.PeriodKey), ct).ConfigureAwait(false));
        }

        return statuses;
    }

    /// <summary>
    /// As <see cref="EnterSheetsAsync"/>, but only the first sheet is waited for, while nothing is held (X6-02): one of the others that is
    /// being submitted refuses at once with <c>ECR-DOC-4091</c>, and the caller repeats its transaction.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheets">Sheets in the order of locking.</param>
    /// <param name="holdsAny">The transaction already holds sheets: the first one is not waited for either.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The state of each sheet, in the order of <paramref name="sheets"/>.</returns>
    public async Task<IReadOnlyList<DocumentStatus>> EnterSheetsWaitingForFirstAsync(
        long documentId, IReadOnlyList<SheetPeriod> sheets, bool holdsAny, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        var statuses = new List<DocumentStatus>(sheets.Count);
        foreach (var sheet in sheets)
        {
            var month = new PeriodKey(sheet.PeriodKey);
            var entered = (sheet.SheetCopyId, Wait: !holdsAny && statuses.Count == 0) switch
            {
                ({ } copy, true) => EnterCopyEditAsync(documentId, sheet.SheetDefId, month, copy, ct),
                ({ } copy, false) => EnterCopyEditNoWaitAsync(documentId, sheet.SheetDefId, month, copy, ct),
                (null, true) => EnterEditAsync(documentId, sheet.SheetDefId, month, ct),
                (null, false) => EnterEditNoWaitAsync(documentId, sheet.SheetDefId, month, ct),
            };
            statuses.Add(await entered.ConfigureAwait(false));
        }

        return statuses;
    }

    /// <summary>
    /// As <see cref="EnterSheetsAsync"/>, for a submission or an approval that holds its month alone and writes a number the other months show too.
    /// It waits for all of them together no longer than the setting <c>Database:SheetOtherMonthsTimeoutSeconds</c>: its own month is locked meanwhile.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheets">The other months of the sheet, ascending.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The state of each sheet, in the order of <paramref name="sheets"/>.</returns>
    /// <remarks>
    /// Waiting while holding is safe here. Everybody who waits for several months of a sheet takes them ascending, and the submission of a later
    /// month needs no other month. If two do block each other, the server ends one of them, and it gets the same refusal.
    /// </remarks>
    /// <exception cref="Errors.ConcurrencyConflictException"><c>ECR-DOC-4091</c> with the month that is busy.</exception>
    public Task<IReadOnlyList<DocumentStatus>> EnterOtherMonthsAsync(long documentId, IReadOnlyList<SheetPeriod> sheets, CancellationToken ct)
        => EnterSheetsAsync(documentId, sheets, ct);

    /// <summary>
    /// <see cref="EnterSheetsAsync"/>, but the sheets that get new rows are locked exclusively, as <see cref="EnterSubmitAsync"/> does it.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheets">Sheets in the order of locking.</param>
    /// <param name="exclusive">Those of <paramref name="sheets"/> to lock exclusively.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The state of each sheet, read after the last lock, in the order of <paramref name="sheets"/>.</returns>
    public async Task<IReadOnlyList<DocumentStatus>> EnterSheetsWithRowsAsync(
        long documentId, IReadOnlyList<SheetPeriod> sheets, IReadOnlySet<SheetPeriod> exclusive, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        ArgumentNullException.ThrowIfNull(exclusive);
        foreach (var sheet in sheets)
        {
            if (exclusive.Contains(sheet))
            {
                await this.EnterSubmitOfAsync(documentId, sheet.SheetDefId, new PeriodKey(sheet.PeriodKey), sheet.SheetCopyId, ct).ConfigureAwait(false);
            }
            else
            {
                await EnterSheetsAsync(documentId, [sheet], ct).ConfigureAwait(false);
            }
        }

        return await EnterSheetsAsync(documentId, sheets, ct).ConfigureAwait(false);   // the locks are held: only the states
    }
}

/// <summary>A sheet (or its copy) of a month (<see cref="ISheetEditGate.EnterSheetsAsync"/>).</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="SheetCopyId">Copy; <c>null</c> for the original.</param>
/// <param name="PeriodKey">Month.</param>
public readonly record struct SheetPeriod(int SheetDefId, long? SheetCopyId, int PeriodKey);

/// <summary>✎ D-603/D-118: ціль пакетного входу в правку (<see cref="ISheetEditGate.EnterEditsAsync"/>).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="PeriodKey">Період (структура — за періодом, аркуш — за цим періодом).</param>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="SheetCopyId">Копія аркуша (RS); <c>null</c> — оригінал.</param>
/// <param name="ExpectedVersion">Версія шаблону, за якою готувався запис: інша під блокуванням структури — аркуш не береться.</param>
public sealed record SheetEditTarget(long DocumentId, int PeriodKey, int SheetDefId, long? SheetCopyId, int ExpectedVersion);

/// <summary>✎ D-603/D-118: наслідок однієї цілі <see cref="ISheetEditGate.EnterEditsAsync"/>.</summary>
/// <param name="Version">Версія під блокуванням структури (<see cref="ISheetEditGate.EnterStructureForPeriodAsync"/>).</param>
/// <param name="StructureRefusal">Відмова блокування структури; тоді решти кроків не було.</param>
/// <param name="SheetRefusal">Відмова блокування аркуша (зайнято, документ видалено).</param>
/// <param name="Status">Стан аркуша під блокуванням; <c>null</c> — аркуш не брався.</param>
public sealed record SheetEditEntry(int? Version, Exception? StructureRefusal, Exception? SheetRefusal, DocumentStatus? Status);
