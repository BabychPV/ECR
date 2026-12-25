// src/Ecr.Infrastructure/Jobs/NightlyInputChangeQuery.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>✎ PSS-15: що перевірити для документа — межа <c>since</c> і набори, від яких вона залежить.</summary>
/// <param name="ProjectId">Проєкт документа.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="Since">Межа (UTC): найстарший момент входів актуальних прогонів документа мінус запас.</param>
/// <param name="TemplateVersionIds">Версії шаблону документа за його екземплярами (записи журналу структури).</param>
/// <param name="SourceDocumentIds">Документи-джерела (B179), чиї зміни — вхід документа-споживача; порожньо — не споживач.</param>
internal sealed record NightlyInputProbe(
    int ProjectId, long DocumentId, DateTime Since, int[] TemplateVersionIds, long[] SourceDocumentIds);

/// <summary>
/// ✎ PSS-15 (<c>D-562</c>): чи змінився хоч один вхід документа після межі <c>since</c> — і який саме (перший за
/// <see cref="NightlyReason"/>).
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Не <c>StaleResultsQuery</c>/<c>StaleResultsByIdsQuery</c>, хоч правки комірок і довідники — ті самі джерела: «застарілі
/// результати» картки — питання про РЕЗУЛЬТАТИ МЕТОДОЛОГІЙ за один період (документ без результатів у карту не потрапляє
/// зовсім, правки комірок міряються від <c>StartedAt</c>, довідник — лише ті, що їх читали результати прогону). Пропуск
/// нічного перерахунку — ширше питання «чи дасть перерахунок ДОКУМЕНТА щось нове», і помилка тут ховає перерахунок, а не лише
/// позначку. Тому межа одна на всі входи — <c>COALESCE(InputsAsOfUtc, StartedAt)</c> найстаршого прогону мінус запас, — правки
/// комірок рахуються в будь-якому періоді документа (формули читають інші періоди), а довідники — усі, які документ може читати
/// (<see cref="NightlyChangeDependence"/>). Це надмножина «застарілості»: усе, що карта назвала б
/// застарілим, тут — зміна.
/// </para>
/// <para>
/// Входи (кожен — <c>EXISTS</c> з межею <c>&gt;= since</c>; перевіряються по черзі до першої знайденої, порядок — і є причина):
/// <list type="number">
///   <item>правка комірки документа будь-якого походження, крім <c>Recalculation</c>/<c>CalcError</c>/<c>CalcErrorResolved</c>
///   (людина, імпорт Excel, інтеграція PI й синк подій, дозволи, ручне значення формули), і додавання/видалення рядка
///   (<c>aud.RowChange</c>);</item>
///   <item>екземпляри таблиць документа, створені чи змінені після межі (перенос версії шаблону, нова таблиця, новий період);</item>
///   <item>the data of a registry the document reads (<c>cfg.RegistryDef.DataChangedAt</c>; a change of the definition alone gives no
///   mark, D-163). ✎ fx-nightly-dependent-docs: until <c>cfg.RegistryUse</c> was complete (fx-registry-use-complete) ANY registry counted
///   (review M2(b)). Now the statement still finds any change, and <see cref="NightlyChangeDependence"/> says whether it concerns the
///   document; what is not known does;</item>
///   <item>a publication of a template version (any), and of a methodology the document depends on, also an engine switch
///   (<c>aud.PublicationEvent</c>);</item>
///   <item>журнал структури (<c>aud.StructureChange</c>) версій документа (формули, колонки, правила) і глобальний
///   (<c>TemplateVersionId = 0</c>) — лише типи <see cref="GlobalStructureEntityTypes"/> (огляд M2(a): прив'язки, пакети,
///   довідники; маршрути погодження, звіти, дозволи, інтеграція — ні). Записи періодів (під версією проєкту) не потрібні — їх
///   перехід ловить гілка станів періодів нижче (і B74 не дає читати <c>Project.TemplateVersionId</c>). Крім власних записів перерахунку —
///   <c>SheetRecalc</c> (журнал пропущених/перерахованих аркушів), — і блокувань рядків
///   (<c>RowLock</c>: не вхід розрахунку): інакше нічний прогін сам собі давав би «зміну» щоночі;</item>
///   <item>перехід стану періоду проєкту (<c>doc.Period.StateChangedAt</c>, зокрема Reopen) і виняток «місяць відкрито для
///   документа» (відкрито чи закрито);</item>
///   <item>повернення затвердженого аркуша документа (<c>wf.ApprovalEvent.FromStatus = Approved</c>): поки аркуш був затверджений,
///   перерахунок його пропускав (D-493/D-510) — тепер його треба порахувати. Саме затвердження входом не є;</item>
///   <item>документ-джерело (B179): правка комірки, новий актуальний прогін (результати методологій джерела), будь-яка подія
///   погодження (стан-ворота <c>ApprovedOnly</c>);</item>
///   <item>✎ огляд H1: дотик документа (<c>doc.Document.ModifiedAt</c>, <c>IDocumentStore.TouchAsync</c>) — зміни, яких немає
///   ні в <c>aud.CellChange</c>, ні в <c>aud.RowChange</c> (лише <c>aud.SecurityEvent</c>): шапка документа (<c>HDR.*</c>,
///   <c>DocumentHeaderHandlers</c>), додавання/перейменування/видалення копії аркуша (<c>DocumentSheetCopyHandler</c> — видаляє
///   екземпляри, рядки й комірки без журналу правок), видалення рядка події синком (<c>SourceEventSyncJob</c>). Перерахунок
///   документ не торкає (перевіряє інтеграційний тест «без самопробудження»).</item>
/// </list>
/// </para>
/// <para>
/// ⚠ Індекси: правки комірок — <c>IX_CellChange_DocPeriodChanged</c> (документ, далі межа на вирівняних по <c>ChangedAt</c>
/// партиціях — лише партиції після межі); <c>aud.StructureChange</c>/<c>PublicationEvent</c> — кластерний (<c>ChangedAt</c>,
/// діапазон останньої доби); екземпляри — з ключем партиції (<c>PeriodKey IN</c> періодів проєкту, як
/// <c>RecalculationJob.DocumentInstancesQuery</c>). Запит один на документ за ніч.
/// </para>
/// </remarks>
internal static class NightlyInputChangeQuery
{
    /// <summary>Типи записів журналу структури ВЕРСІЙ ДОКУМЕНТА, які пише сам перерахунок чи які не є входом розрахунку.</summary>
    /// <remarks>
    /// ✎ P-1124-3 (D-NEW, людина 24.11 «можеш прибрати, якщо не потрібні»): тип <c>ReportSnapshot</c> («зріз застарів»,
    /// ФВ-10.5) прибрано з переліку разом із таблицями зрізів: записів цього типу на live 0 (перевірено 24.11), нових ніхто не пише.
    /// </remarks>
    internal static readonly string[] IgnoredStructureEntityTypes =
    [
        RecalculationSkips.AuditEntityType,
        Ecr.Application.Documents.RowLocks.RowLockRules.AuditEntityType,
    ];

    /// <summary>
    /// ✎ Огляд M2(a): ГЛОБАЛЬНИЙ журнал структури (<c>TemplateVersionId = 0</c>) будить документи лише цими типами — тими, що
    /// змінюють розрахунок: прив'язки методологій до колонок, фільтр активності рядків методології, імпорт пакета методологій, опис і записи довідників (правила,
    /// ієрархія, зовнішні ключі синку).
    /// </summary>
    /// <remarks>
    /// Поза переліком — свідомо, бо до розрахунку не доходять: маршрути погодження (<c>wf.ApprovalRoute</c>), адміністрування дозволів (<c>cfg.PermitTypeDef</c>, <c>cfg.PermitGroup</c> — значення дозволів
    /// доходять у комірки записом <c>Permit</c>, гілка правок), налаштування інтеграції й політика реєстру джерел (збір пише
    /// комірки — гілка правок), політика періодів проєкту (переходи станів — гілка періодів), чернетки опису довідника
    /// (<c>cfg.RegistryDefinitionDraft</c>, до публікації не діють), видалення рядка синком подій (<c>ext.SourceEventLink</c> —
    /// синк торкається документа, гілка «документ»).
    /// </remarks>
    internal static readonly string[] GlobalStructureEntityTypes =
    [
        "cfg.CalculationBinding",
        Ecr.Application.Calculations.CalculationBindingChange.RowFilterEntityType,
        "calc.MethodologyPackage",
        "cfg.RegistryDef",
        "dic.RegistryEntry",
        "dic.RegistryExternalKey",
    ];

    /// <summary>
    /// fx-nightly-dependent-docs: those of <see cref="GlobalStructureEntityTypes"/> that name a registry - the definition, an entry, an
    /// external key; they count only for the documents that read it (<see cref="NightlyChangeDependence"/>).
    /// </summary>
    internal static readonly string[] RegistryStructureEntityTypes = [.. GlobalStructureEntityTypes[3..]];

    /// <summary>Типи публікацій, що змінюють розрахунок.</summary>
    internal static readonly string[] PublicationEntityTypes = ["TemplateVersion", "calc.MethodologyVersion"];

    /// <summary>Перша знайдена зміна входу після межі; <c>null</c> — нічого не змінилось.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="probe">Документ і межа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="memory">What the documents of one night share; <c>null</c> - nothing is kept.</param>
    /// <remarks>
    /// ✎ Огляд L4: один <c>CASE WHEN EXISTS … WHEN EXISTS …</c> — гілки перевіряються по черзі й зупиняються на першій
    /// знайденій (доти <c>UNION ALL</c> рахував усі). Причина — номер першої гілки, що спрацювала (<see cref="NightlyReason"/>).
    /// Актуальний прогін документа-джерела шукається через його проєкт — префікс фільтрованого
    /// <c>UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId) WHERE Status = 'Current'</c>, а не за самим
    /// <c>DocumentId</c>, з якого не починається жоден індекс.
    /// </remarks>
    public static Task<NightlyReason?> FirstChangeAsync(
        EcrDbContext db, NightlyInputProbe probe, CancellationToken ct, NightlyDependenceMemory? memory = null)
        => FirstChangeAsync(db, probe, cellBranch: true, ct, memory);

    /// <summary>
    /// Те саме, що <see cref="FirstChangeAsync(EcrDbContext, NightlyInputProbe, CancellationToken, NightlyDependenceMemory)"/>; <paramref name="cellBranch"/>
    /// = <c>false</c> — без гілки 1 (правки комірок і рядків документа): ✎ PERF-01 (<c>D-564a</c>) перевіряє їх ПОМІСЯЧНО
    /// окремим запитом (<see cref="MonthCellChangesAsync"/>), а решту гілок — цим самим текстом, щоб правило «що є входом» не
    /// розійшлося з нічним (<c>D-562</c>).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="probe">Документ і межа.</param>
    /// <param name="cellBranch">Перевіряти гілку 1 (правки комірок і рядків документа будь-якого періоду).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="memory">What the documents of one night share; <c>null</c> - nothing is kept.</param>
    public static async Task<NightlyReason?> FirstChangeAsync(
        EcrDbContext db, NightlyInputProbe probe, bool cellBranch, CancellationToken ct, NightlyDependenceMemory? memory = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(probe);

        var since = Utc(probe.Since);
        var first = await FirstChangeAsync(db, probe, cellBranch, since, everyRegistryAndMethodology: true, ct).ConfigureAwait(false);

        // The year button (no cell branch) keeps the wide answer: it checks the source documents itself and passes none here, so what
        // they read is not known.
        if (!cellBranch || first is not (NightlyReason.Registry or NightlyReason.Publication or NightlyReason.Configuration))
        {
            return first;
        }

        // A global change is found. The other branches are asked again without it: they are behind it in the statement.
        var dependent = await NightlyChangeDependence.ReasonAsync(db, probe, since, memory ?? new NightlyDependenceMemory(), ct)
            .ConfigureAwait(false);
        if (dependent is NightlyReason.Registry)
        {
            return dependent;
        }

        var rest = await FirstChangeAsync(db, probe, cellBranch, since, everyRegistryAndMethodology: false, ct).ConfigureAwait(false);
        return dependent is null || rest < dependent ? rest : dependent;
    }

    private static async Task<NightlyReason?> FirstChangeAsync(
        EcrDbContext db, NightlyInputProbe probe, bool cellBranch, DateTime since, bool everyRegistryAndMethodology, CancellationToken ct)
    {
        var cells = cellBranch ? 1 : 0;
        var every = everyRegistryAndMethodology ? 1 : 0;
        var versions = JsonSerializer.Serialize(probe.TemplateVersionIds);
        var sources = JsonSerializer.Serialize(probe.SourceDocumentIds);
        var approved = (byte)DocumentStatus.Approved;
        var changesNothing = (byte)Ecr.Domain.Entities.Workflow.ApprovalEvent.ChangesNothing;

        // ⚠ Переліки рядків — окремими параметрами, а не OPENJSON: значення OPENJSON мають колацію бази, і порівняння з
        // колонкою іншої колації дало б 468 замість відповіді.
        var (ignored0, ignored1) = (IgnoredStructureEntityTypes[0], IgnoredStructureEntityTypes[1]);
        var (global0, global1, global2, global3, global4, global5) = (
            GlobalStructureEntityTypes[0], GlobalStructureEntityTypes[1], GlobalStructureEntityTypes[2],
            GlobalStructureEntityTypes[3], GlobalStructureEntityTypes[4], GlobalStructureEntityTypes[5]);
        var (published0, published1) = (PublicationEntityTypes[0], PublicationEntityTypes[1]);
        var (recalc, calcError, calcResolved) =
            (CellChangeOrigins.Recalculation, CellChangeOrigins.CalcError, CellChangeOrigins.CalcErrorResolved);

        var codes = await db.Database
            .SqlQuery<int>(WithSheetStart($"""
                /* ecr:nightly-input-change */
                SELECT CASE
                  WHEN {cells} = 1
                   AND (EXISTS (SELECT 1 FROM aud.CellChange AS c
                                 WHERE c.DocumentId = {probe.DocumentId} AND c.ChangedAt >= {since}
                                   AND c.Origin NOT IN ({recalc}, {calcError}, {calcResolved}))
                     OR EXISTS (SELECT 1 FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId)))
                                 WHERE rc.DocumentId = {probe.DocumentId} AND rc.ChangedAt >= {since}
                                   AND (NOT (/*mark of another month: rc*/)
                                        OR NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS mr
                                                         JOIN cfg.TableDef AS mt ON mt.Id = rc.TableDefId
                                                        WHERE mr.ProjectId = {probe.ProjectId} AND mr.PeriodKey = rc.PeriodKey
                                                          AND mr.Status = N'Current'
                                                          AND (mr.DocumentId IS NULL OR mr.DocumentId = {probe.DocumentId})
                                                          AND COALESCE(/*start, if it calculated the sheet*/, mr.InputsAsOfUtc, mr.StartedAt)
                                                              > rc.ChangedAt))))
                    THEN 1
                  WHEN EXISTS (SELECT 1 FROM doc.TableInstance AS ti
                                WHERE ti.PeriodKey IN (SELECT p.PeriodKey FROM doc.Period AS p WHERE p.ProjectId = {probe.ProjectId})
                                  AND ti.DocumentId = {probe.DocumentId}
                                  AND (ti.CreatedAt >= {since} OR ti.ModifiedAt >= {since}))
                    THEN 2
                  WHEN {every} = 1 AND EXISTS (SELECT 1 FROM cfg.RegistryDef AS rd WHERE rd.DataChangedAt >= {since})
                    THEN 3
                  WHEN EXISTS (SELECT 1 FROM aud.PublicationEvent AS pe
                                WHERE pe.ChangedAt >= {since}
                                  AND (pe.EntityType = {published0} OR ({every} = 1 AND pe.EntityType = {published1})))
                    THEN 4
                  WHEN EXISTS (SELECT 1 FROM aud.StructureChange AS sc
                                WHERE sc.ChangedAt >= {since}
                                  AND ((sc.TemplateVersionId = 0
                                        AND (sc.EntityType IN ({global0}, {global1}, {global2})
                                             OR ({every} = 1 AND sc.EntityType IN ({global3}, {global4}, {global5}))))
                                       OR (sc.TemplateVersionId IN (SELECT CAST([value] AS int) FROM OPENJSON({versions}))
                                           AND sc.EntityType NOT IN ({ignored0}, {ignored1}))))
                    THEN 5
                  WHEN EXISTS (SELECT 1 FROM doc.Period AS pp
                                WHERE pp.ProjectId = {probe.ProjectId} AND pp.StateChangedAt >= {since})
                    OR EXISTS (SELECT 1 FROM doc.DocumentPeriodReopen AS dr
                                WHERE dr.DocumentId = {probe.DocumentId}
                                  AND (dr.OpenedAt >= {since} OR dr.ClosedAt >= {since}))
                    THEN 6
                  WHEN EXISTS (SELECT 1 FROM wf.ApprovalEvent AS e
                                WHERE e.DocumentId = {probe.DocumentId} AND e.At >= {since} AND e.FromStatus = {approved}
                                  AND e.Action <> {changesNothing})
                    THEN 7
                  WHEN EXISTS (SELECT 1
                                 FROM OPENJSON({sources}) AS s
                                 JOIN doc.Document AS sd ON sd.Id = CAST(s.[value] AS bigint)
                                WHERE EXISTS (SELECT 1 FROM aud.CellChange AS sc2
                                               WHERE sc2.DocumentId = sd.Id AND sc2.ChangedAt >= {since}
                                                 AND sc2.Origin NOT IN ({recalc}, {calcError}, {calcResolved}))
                                   OR EXISTS (SELECT 1 FROM calc.CalculationRun AS sr
                                               WHERE sr.ProjectId = sd.ProjectId AND sr.DocumentId = sd.Id
                                                 AND sr.Status = N'Current' AND COALESCE(sr.FinishedAt, sr.StartedAt) >= {since})
                                   OR EXISTS (SELECT 1 FROM wf.ApprovalEvent AS se
                                               WHERE se.DocumentId = sd.Id AND se.At >= {since} AND se.Action <> {changesNothing}))
                    THEN 8
                  WHEN EXISTS (SELECT 1 FROM doc.Document AS dm
                                WHERE dm.Id = {probe.DocumentId} AND dm.ModifiedAt >= {since})
                    THEN 9
                  ELSE 0
                END AS Value
                """))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return codes.Count == 0 || codes[0] == 0 ? null : (NightlyReason)codes[0];
    }

    /// <summary>
    /// The text of the night. A night writes marks "another month changed" itself and then calculates the marked months, so a mark counts only
    /// until a run that starts later and calculated its sheet. ⛔ A run of another sheet does not: then the moment of the inputs it took over is
    /// compared, as in the boundary of the night.
    /// </summary>
    private static FormattableString WithSheetStart(FormattableString sql)
        => OutOfDateMarks.Written(System.Runtime.CompilerServices.FormattableStringFactory.Create(
            sql.Format.Replace("/*start, if it calculated the sheet*/", FullCalculation.SinceOfSheet("mr", "mt.SheetDefId"), StringComparison.Ordinal),
            sql.GetArguments()));

    /// <summary>
    /// ✎ PERF-01 (<c>D-564a</c>): гілка «правки комірок і рядків» ПОМІСЯЧНО — для кожного місяця <paramref name="months"/> річної
    /// розкладки один код: <c>0</c> — нічого, <see cref="MonthInputCode"/> — змінився вхід місяця, <see cref="MonthDerivedCode"/> —
    /// після його актуального прогону ХТОСЬ ІНШИЙ переписав його похідні комірки (каскад формул з іншого місяця).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="anchor">Якір року (найраніший місяць календаря року): власник не-місячних колонок.</param>
    /// <param name="months">Місяць, межа входів (<c>since</c>, з запасом) і кінець його актуального прогону.</param>
    /// <param name="yearWideInputs">
    /// Вхід будь-якого місяця року — вхід КОЖНОГО місяця: скрипт методології документа читає місячні колонки (<c>row.X[m]</c>,
    /// будь-який місяць), тож місяць m може залежати від введеного в місяці p. Діапазон — ключі року (<paramref name="yearFrom"/>
    /// … <paramref name="yearTo"/>).
    /// </param>
    /// <param name="yearFrom">Найменший ключ року.</param>
    /// <param name="yearTo">Найбільший ключ року.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="derivedUpTo">
    /// Derived cells only up to this id of the journal; <c>null</c> - all. For a question about the state before a run that has written since.
    /// </param>
    /// <returns>Код за місяцем (лише місяці з <paramref name="months"/>).</returns>
    /// <remarks>
    /// <para>
    /// The mark "a number this month reads changed in another month" stands in the journal of the rows and is no row
    /// (<see cref="OutOfDateMarks.IsOfOtherMonth"/>): <see cref="MonthMarkedCode"/> for its own month, nothing for the others. It is compared with the
    /// moment of the inputs without the margin: the margin is for an edit whose moment was taken before its transaction, and
    /// <c>JournalOrder</c> never lets a mark be earlier than the start of a run that has not read the number.
    /// </para>
    /// <para>
    /// Входи місяця <c>m</c> (походження — будь-яке, крім <c>Recalculation</c>/<c>CalcError</c>/<c>CalcErrorResolved</c>,
    /// <c>ChangedAt ≥ since</c>):
    /// <list type="bullet">
    ///   <item>правка комірки ПЕРІОДУ <c>m</c> — місячна колонка <c>C_Mm</c> живе в періоді свого місяця (<c>MonthRoutedCellStore</c>);</item>
    ///   <item>правка НЕ-місячної колонки в ЯКОРІ — загальні дані року, їх читає кожен місяць (D-540); консервативно — будь-якої
    ///   не-місячної колонки якоря, і нероутованої таблиці теж (зайвий місяць дешевший за пропущений);</item>
    ///   <item>додавання/видалення рядка документа В БУДЬ-ЯКОМУ періоді (<c>aud.RowChange</c>) — рядок року стоїть в екземплярах
    ///   кількох місяців.</item>
    /// </list>
    /// </para>
    /// <para>
    /// Похідні (✎ огляд H2: <c>aud.CellChange.Id &gt; CellChangeWatermark</c> актуального прогону — без годинників; <c>ChangedAt</c> — лише межа діапазону): комірка періоду <c>m</c> чи не-місячна
    /// комірка якоря, записана перерахунком ПІСЛЯ прогону <c>m</c>. Власний прогін <c>m</c> пише свої комірки між стартом і кінцем
    /// під локом документа; усе пізніше — каскад формул іншого місяця (<c>[Period:-1]</c>, <c>[Period:#k]</c>, читання введеної
    /// місячної колонки з усіх періодів року, Q-17; річні підсумки якоря), і методології <c>m</c> рахувалися зі старих чисел.
    /// Саме ця гілка доводить міжперіодну залежність ДАНИМИ: каскад пише лише ЗМІНЕНЕ значення, тож місяць, чия формула лише
    /// формально читає змінену колонку (<c>[Period].Sequence = 3 ? [X_M03] : …</c>), не будиться.
    /// </para>
    /// <para>⚠ Індекс — <c>IX_CellChange_DocPeriodChanged</c> (документ, період, момент); якір — один період.</para>
    /// <para>
    /// ✎ recalc-perf (AC-4 fx-live-b64-meds, копія live b88): кожен <c>EXISTS</c> по <c>aud.CellChange</c> — <c>FORCESEEK</c>. Без
    /// нього оптимізатор із цілі «один рядок» обирав скан <c>PK_CellChange</c> (момент, Id) для гілки якоря: 10 сканів усього
    /// журналу (5,9 млн рядків) — 1,02 млн читань і 12–16 с на кожне натискання «Перерахувати»; з підказкою — 718 читань, 7 мс.
    /// Журнал росте з кожною правкою всіх документів, тож скан ріс би разом із ним.
    /// </para>
    /// </remarks>
    public static async Task<IReadOnlyDictionary<int, int>> MonthCellChangesAsync(
        EcrDbContext db, long documentId, int anchor, IReadOnlyList<MonthInputProbe> months, CancellationToken ct,
        bool yearWideInputs = false, int yearFrom = 0, int yearTo = 0, long? derivedUpTo = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(months);

        var result = new Dictionary<int, int>();
        if (months.Count == 0)
        {
            return result;
        }

        // Аргументи: {0} документ, {1} якір, {2..4} походження «не вхід», {5} увесь рік, {6}/{7} межі року, далі по три на місяць
        // (період, since, кінець).
        // And the end of the watermark, the margin of a submission, the moment of the inputs without the margin.
        var args = new List<object?>
        {
            documentId, anchor, CellChangeOrigins.Recalculation, CellChangeOrigins.CalcError, CellChangeOrigins.CalcErrorResolved,
            yearWideInputs ? 1 : 0, yearFrom, yearTo, CellChangeOrigins.SubmitRecalculationCorrelation,
            derivedUpTo ?? long.MaxValue,
        };
        var values = new System.Text.StringBuilder();
        foreach (var month in months)
        {
            var at = args.Count;
            args.Add(month.PeriodKey);
            args.Add(Utc(month.Since));
            args.Add(Utc(month.FinishedAt));
            args.Add(month.Watermark);
            args.Add(Utc(month.FinishedAt) - SubmitRecalculationMargin);
            args.Add(Utc(month.Inputs));
            values.Append(values.Length == 0 ? "(" : ", (")
                .Append(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{{{at}}}, {{{at + 1}}}, {{{at + 2}}}, {{{at + 3}}}, {{{at + 4}}}, {{{at + 5}}})");
        }

        var sql = $$"""
            /* ecr:month-input-change */
            SELECT m.P AS PeriodKey,
                   CASE
                     WHEN EXISTS (SELECT 1 FROM aud.CellChange AS c WITH (FORCESEEK)
                                   WHERE c.DocumentId = {0} AND c.PeriodKey = m.P AND c.ChangedAt >= m.Since
                                     AND c.Origin NOT IN ({2}, {3}, {4}))
                       OR EXISTS (SELECT 1 FROM aud.CellChange AS a WITH (FORCESEEK)
                                    JOIN cfg.ColumnDef AS cd ON cd.Id = a.ColumnDefId
                                   WHERE a.DocumentId = {0} AND a.PeriodKey = {1} AND m.P <> {1} AND a.ChangedAt >= m.Since
                                     AND a.Origin NOT IN ({2}, {3}, {4}) AND cd.IsMonthColumn = 0)
                       OR EXISTS (SELECT 1 FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId)))
                                   WHERE rc.DocumentId = {0} AND rc.ChangedAt >= m.Since AND NOT ({{OutOfDateMarks.IsOfOtherMonth("rc")}}))
                       OR ({5} = 1 AND EXISTS (SELECT 1 FROM aud.CellChange AS y WITH (FORCESEEK)
                                               WHERE y.DocumentId = {0} AND y.PeriodKey BETWEEN {6} AND {7}
                                                 AND y.ChangedAt >= m.Since AND y.Origin NOT IN ({2}, {3}, {4})))
                       THEN {{MonthInputCode}}
                     WHEN EXISTS (SELECT 1 FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                                   WHERE rc.DocumentId = {0} AND rc.PeriodKey = m.P AND rc.ChangedAt >= m.Inputs
                                     AND {{OutOfDateMarks.IsOfOtherMonth("rc")}})
                       THEN {{MonthMarkedCode}}
                     WHEN EXISTS (SELECT 1 FROM aud.CellChange AS d WITH (FORCESEEK)
                                   WHERE d.DocumentId = {0} AND d.PeriodKey = m.P AND d.Id > m.Watermark AND d.Id <= {9} AND d.ChangedAt >= DATEADD(hour, -6, m.Finished)
                                     AND d.Origin IN ({2}, {3}, {4}))
                       OR EXISTS (SELECT 1 FROM aud.CellChange AS ad WITH (FORCESEEK)
                                    JOIN cfg.ColumnDef AS acd ON acd.Id = ad.ColumnDefId
                                   WHERE ad.DocumentId = {0} AND ad.PeriodKey = {1} AND m.P <> {1} AND ad.Id > m.Watermark AND ad.Id <= {9} AND ad.ChangedAt >= DATEADD(hour, -6, m.Finished)
                                     AND ad.Origin IN ({2}, {3}, {4}) AND acd.IsMonthColumn = 0)
                       OR EXISTS (SELECT 1 FROM aud.CellChange AS sm WITH (FORCESEEK)
                                   WHERE sm.DocumentId = {0} AND (sm.PeriodKey = m.P OR (sm.PeriodKey = {1} AND m.P <> {1}))
                                     AND sm.ChangedAt >= m.SubmitSince AND sm.CorrelationId = {8})
                       THEN {{MonthDerivedCode}}
                     ELSE 0
                   END AS Code
              FROM (VALUES {{values}}) AS m (P, Since, Finished, Watermark, SubmitSince, Inputs)
            """;

        // Рядків рівно стільки, скільки місяців у VALUES (≤ 12 на рік) — межа в самому запиті.
        var query = db.Database
            .SqlQuery<MonthChangeRow>(System.Runtime.CompilerServices.FormattableStringFactory.Create(sql, [.. args]));
        var rows = await query.ToListAsync(ct).ConfigureAwait(false);

        foreach (var row in rows)
        {
            result[row.PeriodKey] = row.Code;
        }

        return result;
    }

    /// <summary>
    /// ✎ Повторний огляд L-a: записи перерахунку ПОДАННЯ (<see cref="CellChangeOrigins.SubmitRecalculationCorrelation"/>) — без лока
    /// документа, тож їхній <c>Id</c> може бути не більший за межу журналу прогону, що завершився паралельно: вони будять місяць і
    /// за часом — від кінця прогону мінус цей запас (той самий, що межа входів D-562).
    /// </summary>
    internal static readonly TimeSpan SubmitRecalculationMargin = TimeSpan.FromMinutes(60);

    /// <summary>Код <see cref="MonthCellChangesAsync"/>: змінився вхід місяця.</summary>
    public const int MonthInputCode = 1;

    /// <summary>Код <see cref="MonthCellChangesAsync"/>: похідні комірки місяця переписано після його прогону.</summary>
    public const int MonthDerivedCode = 10;

    /// <summary>Code of <see cref="MonthCellChangesAsync"/>: the month has a mark that a number it reads changed in another month.</summary>
    public const int MonthMarkedCode = 11;

    private static DateTime Utc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

}

/// <summary>✎ PERF-01: рядок <see cref="NightlyInputChangeQuery.MonthCellChangesAsync"/>.</summary>
/// <param name="PeriodKey">Місяць.</param>
/// <param name="Code">Код.</param>
internal sealed record MonthChangeRow(int PeriodKey, int Code);

/// <summary>✎ PERF-01: місяць для <see cref="NightlyInputChangeQuery.MonthCellChangesAsync"/>.</summary>
/// <param name="PeriodKey">Місяць.</param>
/// <param name="Since">Межа входів: <c>COALESCE(InputsAsOfUtc, StartedAt)</c> актуального прогону мінус запас (D-562).</param>
/// <param name="Watermark">
/// ✎ Огляд H2: <c>CalculationRun.CellChangeWatermark</c> актуального прогону — «записано після прогону» = <c>aud.CellChange.Id</c>
/// більший (без годинників Api і воркера).
/// </param>
/// <param name="FinishedAt">Кінець прогону — лише межа діапазону пошуку (мінус 6 год на розбіжність годинників), не рішення.</param>
/// <param name="Inputs">The moment of the inputs of that run without the margin of <paramref name="Since"/>, for the marks of the month.</param>
internal sealed record MonthInputProbe(int PeriodKey, DateTime Since, long Watermark, DateTime FinishedAt, DateTime Inputs);
