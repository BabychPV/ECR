// src/Ecr.Infrastructure/Jobs/SourceCascadePendingGate.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// F5 (рішення людини «Заборонити, поки йде перерахунок»): реалізація <see cref="ISourceCascadePendingGate"/> над чергою
/// в базі (<c>itg.JobProgress</c>).
/// </summary>
/// <remarks>
/// <para>
/// Один запит: живі (<c>Queued</c> — і відкладені, і запарковані; <c>Running</c>) рядки документа за фільтрованим
/// <c>IX_JobProgress_Document_Active</c> з ціллю рівно каскаду цього року (<c>doc{id}-y{рік}-dependents</c>,
/// <c>D-566</c>) чи цього періоду (<c>doc{id}-p{період}-dependents</c> — черга без об'єднання, довідник RT-25, повернення
/// покритої задачі). Документ без живої задачі каскаду — порожній результат пошуком за індексом. «З затвердженими»
/// (<c>-dependents-approved</c>) не блокує: вона й так переписує затверджені аркуші.
/// </para>
/// <para>
/// ⛔ ✎ Огляд b11 (HIGH-1/2, рішення координатора 24.11): ворота тримають УВЕСЬ рік документа, поки жива будь-яка задача,
/// що ще може змінити його числа: каскад року (<c>doc{id}-y{рік}-dependents</c>), залежні будь-якого місяця року
/// (<c>doc{id}-p{рік}MM-dependents</c>), прохід читача будь-якого місяця (<see cref="IsReaderPass"/>; у Quartz — будь-яка задача
/// цілі місяця), системна задача формул документа (<c>doc{id}-formula</c> — читачі <c>CrossPeriodFanOut</c>: пізніші місяці
/// й ЯКІР року з річними підсумками) і ланка джерела, що доводить зміну до цього року. Доти ворота відпускали раніші місяці й
/// завершені кроки ланцюжка, а прогін власника місяця читачами будив і раніші періоди (якір, <c>[Period:#k]</c>) — затверджений
/// якір закріплював старий річний підсумок. Будити звужено (PERF-06b) — тримати консервативно.
/// </para>
/// <para>
/// ✎ F5 (огляд b9, п. 1): і живий прохід читача періоду (ціль <c>doc{id}-p{період}</c>, <see cref="IsReaderPass"/>) — крок
/// каскаду й прогін власника ставлять місяцям, що читають його числа (<c>row.X[m]</c>, не-місячна колонка якоря), окремі
/// задачі поза <c>chainPlan</c>: без цього після останнього кроку ланцюжка місяць-читач подавався б зі старим числом.
/// Той самий запит (третя ціль у тому ж пошуку за індексом документа).
/// </para>
/// <para>
/// ✎ F5 (огляд координатора, п. 1): і вікно ДО постановки каскаду. Місяць споживача чекає й тоді, коли жива задача
/// ланцюжка, що до каскаду ПРИВЕДЕ: задача формул (<c>doc{id}-formula…</c>) чи власний перерахунок (<c>doc{id}-p{період}-auto</c>)
/// документа-джерела зв'язки (стан <c>Any</c>, біт <c>RecalculateDependents</c> і читання з документа —
/// <see cref="SourceBindingGateCache"/>, той самий знімок, що в хуку джерела) або задача впливу зв'язки
/// <c>source-change-b{зв'язка}-y{рік}[-m{місяць}]</c> (будь-який стан зв'язки, і <c>ApprovedOnly</c> — її ставить затвердження
/// джерела) — коли шаблон документа є споживачем зв'язки в графі й обсяг ребра (<c>PeriodScope</c>) доводить зміну до
/// періоду (<see cref="Affects"/>). Кожна ланка ставить наступну ДО того, як сама залишить <c>Running</c>, тож читання
/// одним оператором (RCSI) бачить ланцюжок без шпарини.
/// </para>
/// <para>
/// Ціна: граф без жодного ребра «джерело → споживач» — той самий один запит, що доти (0 зайвих). Інакше — ТОЙ САМИЙ
/// один запит, розширений: шаблон документа за період і живі задачі ланцюжків джерел (фільтровані
/// <c>UX_JobProgress_Target_Queued</c>/<c>_Running</c> — лише живі рядки черги). Шаблон-не-споживач — нуль рядків-ланок
/// у рішенні, звернень стільки ж.
/// </para>
/// <para>
/// ✎ b10 (D-567 (4)): Quartz у пам'яті (<c>D-563</c> дозволяє його малим інсталяціям; live — Quartz/InProcess) пише
/// дзеркало прогресу без цілі й payload, але з <c>DocumentId</c> і <c>JobId = {тип}~{ціль}~{guid}</c> — ціль береться з
/// <c>JobId</c>, і ворота бачать ті самі задачі, що в черзі в базі. Без payload жива задача Quartz на ціль місяця чекає
/// завжди (прохід читача від натискання не відрізнити), задача формул джерела — увесь рік.
/// </para>
/// <para>
/// A recalculation stored with its change and not queued yet (<see cref="IRecalcOutbox"/>: migration, opened months, changed rows,
/// methodology publish, approval of a source) holds the document like the job it becomes, but only for <see cref="HoldMinutesKey"/>:
/// for a longer failure of the queue "Validate" warns (<see cref="CascadePendingReason.NotQueuedOverdue"/>). They are read by the same
/// statement.
/// </para>
/// <para>
/// A methodology publish makes its jobs in portions, which takes minutes when many documents are bound. Its intents that have not
/// failed yet hold without that limit and with the reason of the job they become; only one that could not be queued counts the minutes.
/// The parts of the document (<see cref="RecalcIntents.MethodologyDocument"/>) come with the jobs in ONE statement: one snapshot, so an
/// intent cannot turn into a job unseen. A publish that is not split yet (<see cref="RecalcIntents.MethodologyPublished"/>) holds what
/// its own plan contains. For the source documents of a consumer the statement says only whether any part waits; if so, it is sent once
/// more with the parts of exactly those documents.
/// </para>
/// <para>
/// The job of the project that will queue the recalculation of opened or migrated months (<see cref="ProjectMonthsJobs"/>) holds
/// the documents it names, and the consumers of these documents, exactly as their own jobs would: it is read by the same statement,
/// so there is no gap when it hands over to them. The recalculation of a whole project after a migration (<c>project{id}-migrate-recalc</c>)
/// is read the same way: it holds every document of the project until it has queued their jobs.
/// </para>
/// </remarks>
/// <param name="db">Контекст (запит іде в його підключенні й транзакції обробника).</param>
/// <param name="gateCache">Знімок активних зв'язок хука джерела; <c>null</c> — ланок джерел не перевіряти (тести).</param>
/// <param name="graph">Граф залежностей (споживачі зв'язок); <c>null</c> — ланок джерел не перевіряти (тести).</param>
/// <param name="clock">Clock for the age of a waiting intent; <c>null</c> - the system clock (tests).</param>
/// <param name="configuration">Source of <see cref="HoldMinutesKey"/>; <c>null</c> - the default limit (tests).</param>
/// <param name="jobs">The queue: its kind decides whether claimed intents are read too; <c>null</c> - they are (tests).</param>
public sealed class SourceCascadePendingGate(
    EcrDbContext db, SourceBindingGateCache? gateCache = null, IDependencyGraphProvider? graph = null, IClock? clock = null,
    IConfiguration? configuration = null, IBackgroundJobScheduler? jobs = null) : ISourceCascadePendingGate
{
    /// <summary>Configuration key: how long a recalculation that is stored but not queued yet holds submit and approve, minutes.</summary>
    public const string HoldMinutesKey = "Jobs:RecalcOutbox:SubmitHoldMinutes";

    /// <summary>
    /// Default of <see cref="HoldMinutesKey"/>: the first three retries (5 s, 30 s, 2 min) fit in, so a short failure of the queue
    /// never lets old numbers through, and a long one does not stop the work of people.
    /// </summary>
    public const int DefaultHoldMinutes = 5;

    /// <summary>What the last question found, so <see cref="GetWaitingAsync"/> needs no second read.</summary>
    private (long Document, int Period, WaitingRecalculation? Waiting)? _last;

    // ✎ D-567 (4), b10: дзеркало Quartz у пам'яті (D-563, малі інсталяції; live — Quartz/InProcess) — рядок прогресу без
    // TargetKey, Lane і Payload, а JobId = `{тип}~{ціль}~{guid N}` (QuartzJobScheduler.TargetPrefixOf). Ціль такого рядка —
    // JobId без хвоста `~{guid}`: та сама форма, що TargetKey черги в базі. Рядок черги в базі — як доти (TargetKey).
    private const string EffectiveTarget = """
          CROSS APPLY (SELECT COALESCE(q.TargetKey,
                              CASE WHEN q.Lane IS NULL AND LEN(q.JobId) > 34 AND SUBSTRING(q.JobId, LEN(q.JobId) - 32, 1) = N'~'
                                   THEN LEFT(q.JobId, LEN(q.JobId) - 33) END) AS Tk) AS e
        """;

    // ✎ Огляд b11-2 (A, урок 498: звужуємо лише БУДІННЯ, ТРИМАННЯ — завжди консервативне): УСІ живі задачі перерахунку й
    // формул документа — будь-яка ціль (каскад, залежні, натискання, -auto, -dependents-approved, прохід читача, задача формул
    // людини -formula-u{id}) і без цілі (постановка без цілі в Quartz): кожна з них переписує обчислені числа і будить читачів
    // в інших періодах року (якір із річними підсумками, [Period:#k]). `R` — перерахунок, `F` — формули.
    // Kind M: the job of the project that will queue the document (ProjectMonthsJobs); it holds the year like the job of the document.
    private static readonly string CascadeSql = """
        /* ecr:f5-cascade-gate */
        SELECT CASE WHEN q.JobCode = @formulaCode OR e.Tk LIKE @formulaLike THEN N'F' ELSE N'R' END AS Kind,
               e.Tk AS TargetKey, q.[State] AS State, q.Payload AS Payload,
               CAST(NULL AS int) AS ConsumerTemplateId, CAST(NULL AS int) AS ConsumerPeriodKind,
               CAST(NULL AS int) AS SourceTemplateId, CAST(NULL AS int) AS SourcePeriodKind,
               CAST(NULL AS bigint) AS RowDocumentId, CAST(NULL AS int) AS RowYear
          FROM itg.JobProgress AS q WITH (INDEX(IX_JobProgress_Document_Active))
        """ + "\n" + EffectiveTarget + "\n" + """
         WHERE q.DocumentId = @doc AND q.DocumentId IS NOT NULL AND q.[State] IN ('Queued', 'Running')
           AND (q.JobCode IN (@recalcCode, @formulaCode) OR e.Tk LIKE @recalcLike OR e.Tk LIKE @formulaLike)
        UNION ALL
        SELECT N'M', months.TargetKey, months.[State], NULL, NULL, NULL, NULL, NULL, @doc, months.PeriodKey / 100
          FROM (
        """ + "\n" + ProjectMonthsJobs.LiveMonthsOfDocumentSql + "\n" + """
               ) AS months
         WHERE months.PeriodKey / 100 = @period / 100
        UNION ALL
        SELECT N'M', migrated.TargetKey, migrated.[State], NULL, NULL, NULL, NULL, NULL, @doc, @period / 100
          FROM (
        """ + "\n" + ProjectMonthsJobs.LiveMigratedProjectSql + "\n) AS migrated\nUNION ALL\n" + WaitingIntentsSql + ClaimedPlace;

    // Kind I: recalculations stored with their change (itg.RecalcOutbox) and not queued yet. TargetKey - kind of the intent, State -
    // when its change was last made, Payload - its months. The kinds of a project have few rows. The parts of a methodology publish may
    // be thousands, so the key of this document and year is a part of the seek. Kind B: a publish that is not split into parts yet; it
    // names no documents, its plan does. SourcePeriodKind of a publish: 0 - it has not failed yet, 1 - it could not be queued. A key
    // longer than 200 characters is a hash: there the project is compared in the payload.
    private const string WaitingIntentsSql = $"""
        SELECT N'I', o.Kind, {IntentMoment}, CAST(NULL AS nvarchar(max)), NULL, NULL, NULL, NULL, NULL, NULL
          FROM doc.Document AS d
          JOIN itg.RecalcOutbox AS o WITH (INDEX(UX_RecalcOutbox_Dedup), FORCESEEK)
            ON o.Kind = '{RecalcIntents.MigrationRecalc}' AND o.DedupKey = CONCAT(N'project', d.ProjectId)
         WHERE d.Id = @doc AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        UNION ALL
        SELECT N'I', o.Kind, {IntentMoment}, o.PayloadJson, NULL, NULL, NULL, NULL, NULL, NULL
          FROM doc.Document AS d
          JOIN itg.RecalcOutbox AS o WITH (INDEX(UX_RecalcOutbox_Dedup), FORCESEEK)
            ON o.Kind IN ('{RecalcIntents.OpenedPeriod}', '{RecalcIntents.DocumentPeriods}')
           AND (o.DedupKey LIKE CONCAT(N'project', d.ProjectId, N':%')
                OR (o.DedupKey LIKE N'sha:%' AND JSON_VALUE(o.PayloadJson, '$.projectId') = CAST(d.ProjectId AS nvarchar(10))))
         WHERE d.Id = @doc AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        UNION ALL
        SELECT N'I', o.Kind, {IntentMoment}, o.PayloadJson, NULL, NULL, NULL, {IntentFailed}, NULL, NULL
          FROM itg.RecalcOutbox AS o WITH (FORCESEEK (UX_RecalcOutbox_Dedup (Kind, DedupKey)))
         WHERE o.Kind = '{RecalcIntents.MethodologyDocument}' AND o.DedupKey LIKE @partLike
           AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        UNION ALL
        SELECT N'B', o.Kind, {IntentMoment}, o.PayloadJson, NULL, NULL, NULL, {IntentFailed}, NULL, NULL
          FROM itg.RecalcOutbox AS o WITH (FORCESEEK (UX_RecalcOutbox_Dedup (Kind)))
         WHERE o.Kind = '{RecalcIntents.MethodologyPublished}' AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        """;

    // Kind W: some unclaimed part of a publish waits, of whatever document. Kind A: the approval or the return of a source sheet that
    // has not reached its consumers yet, with the template of the source (the consumers are documents of its project).
    private const string WaitingSourceIntentsSql = $"""
        SELECT N'W', '{RecalcIntents.MethodologyDocument}', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
         WHERE @t IS NOT NULL
           AND EXISTS (SELECT 1 FROM itg.RecalcOutbox AS o WITH (INDEX(UX_RecalcOutbox_Dedup), FORCESEEK)
                        WHERE o.Kind = '{RecalcIntents.MethodologyDocument}' AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL)
        UNION ALL
        SELECT N'A', o.Kind, {IntentMoment}, o.PayloadJson, NULL, NULL, v.TemplateId, NULL, source.Id, NULL
          FROM itg.RecalcOutbox AS o WITH (INDEX(UX_RecalcOutbox_Dedup), FORCESEEK)
          JOIN doc.Document AS source ON source.Id = CAST(JSON_VALUE(o.PayloadJson, '$.documentId') AS bigint)
          JOIN doc.Document AS d ON d.Id = @doc AND d.ProjectId = source.ProjectId
          JOIN cfg.SheetDef AS s ON s.Id = CAST(JSON_VALUE(o.PayloadJson, '$.sheetDefId') AS int)
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
         WHERE o.Kind = '{RecalcIntents.SourceApproval}' AND @t IS NOT NULL AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        """;

    // The unclaimed parts of the source documents of a consumer: one seek per document and year.
    private const string SourcePartsSql = $"""
        SELECT N'I', o.Kind, {IntentMoment}, o.PayloadJson, NULL, NULL, NULL, {IntentFailed}, NULL, NULL
          FROM OPENJSON(@sourceParts) WITH (Pattern nvarchar(200) '$') AS s
          JOIN itg.RecalcOutbox AS o WITH (FORCESEEK (UX_RecalcOutbox_Dedup (Kind, DedupKey)))
            ON o.Kind = '{RecalcIntents.MethodologyDocument}' AND o.DedupKey LIKE s.Pattern
           AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        """;

    // The hold counts from the last change that merged into the waiting intent (RecalcOutbox.AddAsync), not from the first one.
    private const string IntentMoment =
        "COALESCE(JSON_VALUE(o.PayloadJson, '$.changedAt'), CONVERT(nvarchar(30), o.CreatedAt, 126))";

    // The dispatcher writes the reason of a failed attempt; a claim alone is not a failure.
    private const string IntentFailed = "CASE WHEN o.LastError IS NULL THEN 0 ELSE 1 END";

    private const string ClaimedPlace = "\n/* claimed intents */\n";

    // An intent the dispatcher holds right now. With the queue in the database the claim commits together with the job, so nobody ever
    // sees one; with another queue it is visible until the job is there (after a crash up to RecalcOutbox.Lease).
    private const string ClaimedIntentsSql = $"""

        UNION ALL
        SELECT CASE WHEN o.Kind = '{RecalcIntents.MethodologyPublished}' THEN N'B' ELSE N'I' END, o.Kind, {IntentMoment}, o.PayloadJson,
               NULL, NULL, NULL,
               CASE WHEN o.Kind IN ('{RecalcIntents.MethodologyDocument}', '{RecalcIntents.MethodologyPublished}') THEN {IntentFailed} END,
               NULL, NULL
          FROM itg.RecalcOutbox AS o WITH (INDEX(IX_RecalcOutbox_Pending))
         WHERE o.DispatchedAt IS NULL AND o.ClaimedUntil IS NOT NULL
           AND (o.Kind IN ('{RecalcIntents.MethodologyDocument}', '{RecalcIntents.MethodologyPublished}')
                OR (o.Kind IN ('{RecalcIntents.MigrationRecalc}', '{RecalcIntents.OpenedPeriod}', '{RecalcIntents.DocumentPeriods}')
                    AND JSON_VALUE(o.PayloadJson, '$.projectId')
                        = (SELECT CAST(d.ProjectId AS nvarchar(10)) FROM doc.Document AS d WHERE d.Id = @doc)))

        """;

    // ⛔ Огляд b9: ціль у черзі в базі — `{тип задачі}~{ціль}` (DbBackgroundJobScheduler.TargetKeyOf).
    private static readonly string AnyRecalcLike = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>("doc") + "%";
    private static readonly string AnyFormulaLike = DbBackgroundJobScheduler.TargetKeyOf<IFormulaRecalculationJob>("doc") + "%-formula%";
    private static readonly string SourceChangeLike =
        DbBackgroundJobScheduler.TargetKeyOf<IRegistryImpactRecalculationJob>("source-change-b") + "%";

    // ✎ hse400-direct-ref P2: ціль прямого посилання (ForDirectSourceChange).
    private static readonly string DirectChangeLike =
        DbBackgroundJobScheduler.TargetKeyOf<IRegistryImpactRecalculationJob>("src-t") + "%";

    // Задачі впливу зв'язок — лише живі рядки (фільтровані індекси цілі; дзеркало Quartz — ціль з JobId).
    private static readonly string SourceChangeSql = """
        SELECT N'S', e.Tk, q.[State], CAST(NULL AS nvarchar(20)), @t, CAST(@kind AS int), CAST(NULL AS int), CAST(NULL AS int),
               CAST(NULL AS bigint), CAST(NULL AS int)
          FROM itg.JobProgress AS q WITH (INDEX({0}))
        {effective}
         WHERE {2} AND @t IS NOT NULL AND (e.Tk LIKE N'{source}' OR e.Tk LIKE N'{direct}')
        """
        .Replace("{effective}", EffectiveTarget, StringComparison.Ordinal)
        .Replace("{source}", SourceChangeLike, StringComparison.Ordinal)
        .Replace("{direct}", DirectChangeLike, StringComparison.Ordinal);

    private static string SourceChangePart(string index, string where)
        => SourceChangeSql.Replace("{0}", index, StringComparison.Ordinal).Replace("{2}", where, StringComparison.Ordinal);

    // ✎ Огляд b11-2 (B): живі задачі перерахунку й формул ІНШИХ документів (будь-якої ланки ланцюжка джерел X→A→B) — з шаблоном
    // документа й роком (період з payload чи цілі, рік з payload чи цілі `-y{рік}`); формули — payload (роки комірок).
    // Одним проходом фільтрованого IX_JobProgress_Document_Active (живих рядків одиниці–сотні); що з них — СПРАВЖНІ джерела
    // споживача, вирішують граф і вибір документа року (`ActualSourcesAsync`, огляд b11 №3).
    private static readonly string DocumentLinksSql = """
        SELECT N'U', e.Tk, q.[State],
               CASE WHEN q.JobCode = @formulaCode OR e.Tk LIKE N'{formula}' THEN q.Payload END,
               @t, CAST(@kind AS int), COALESCE(sd.TemplateId, sv.TemplateId),
               CASE WHEN q.JobCode = @formulaCode OR e.Tk LIKE N'{formula}' THEN 1 ELSE 0 END,
               q.DocumentId,
               CASE WHEN q.JobCode = @formulaCode OR e.Tk LIKE N'{formula}' THEN NULL ELSE y.Yr END
          FROM itg.JobProgress AS q WITH (INDEX(IX_JobProgress_Document_Active))
        {effective}
          CROSS APPLY (SELECT CASE WHEN ISJSON(q.Payload) = 1 THEN TRY_CAST(JSON_VALUE(q.Payload, '$.periodKey') AS int) END AS JsonPk,
                              CASE WHEN ISJSON(q.Payload) = 1 THEN TRY_CAST(JSON_VALUE(q.Payload, '$.year') AS int) END AS JsonYear,
                              CASE WHEN CHARINDEX(N'-p', e.Tk) > 0 THEN TRY_CAST(SUBSTRING(e.Tk, CHARINDEX(N'-p', e.Tk) + 2, 6) AS int) END AS TkPk,
                              CASE WHEN CHARINDEX(N'-y', e.Tk) > 0 THEN TRY_CAST(SUBSTRING(e.Tk, CHARINDEX(N'-y', e.Tk) + 2, 4) AS int) END AS TkYear) AS k
          CROSS APPLY (SELECT COALESCE(NULLIF(k.JsonPk, 0) / 100, k.JsonYear, k.TkPk / 100, k.TkYear) AS Yr,
                              COALESCE(NULLIF(k.JsonPk, 0), k.TkPk) AS Pk) AS y
          JOIN doc.Document AS sd ON sd.Id = q.DocumentId
          LEFT JOIN cfg.TemplateVersion AS sv ON sv.Id = CASE WHEN sd.TemplateId IS NULL THEN doc.fn_VersionOf(sd.ProjectId, COALESCE(y.Pk, @period)) ELSE doc.fn_TemplateVersionOf(sd.ProjectId, sd.TemplateId, COALESCE(y.Pk, @period)) END
         WHERE q.DocumentId IS NOT NULL AND q.[State] IN ('Queued', 'Running') AND q.DocumentId <> @doc AND @t IS NOT NULL
           AND (q.JobCode IN (@recalcCode, @formulaCode) OR e.Tk LIKE N'{recalc}' OR e.Tk LIKE N'{formula}')
        """
        .Replace("{effective}", EffectiveTarget, StringComparison.Ordinal)
        .Replace("{recalc}", AnyRecalcLike, StringComparison.Ordinal)
        .Replace("{formula}", AnyFormulaLike, StringComparison.Ordinal);

    private static readonly string ExtendedSql =
        """
        /* ecr:f5-cascade-gate */
        DECLARE @t int = NULL, @kind tinyint = NULL;
        SELECT @t = COALESCE(d.TemplateId, v.TemplateId), @kind = p.PeriodKind
          FROM doc.Document AS d
          JOIN doc.Project AS p ON p.Id = d.ProjectId
          LEFT JOIN cfg.TemplateVersion AS v ON v.Id = CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, @period) ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, @period) END
         WHERE d.Id = @doc;
        """
        + "\n" + CascadeSql + "\nUNION ALL\n"
        + SourceChangePart("UX_JobProgress_Target_Queued", "q.[State] = 'Queued' AND q.TargetKey IS NOT NULL")
        + "\nUNION ALL\n"
        + SourceChangePart("UX_JobProgress_Target_Running", "q.[State] = 'Running' AND q.TargetKey IS NOT NULL")
        + "\nUNION ALL\n"
        // Дзеркало Quartz: живі рядки без цілі й лейна — пошук за (State, UpdatedAt), живих рядків одиниці.
        + SourceChangePart(
            "IX_JobProgress_State_UpdatedAt",
            "q.[State] IN ('Queued', 'Running') AND q.TargetKey IS NULL AND q.Lane IS NULL AND e.Tk IS NOT NULL")
        + "\nUNION ALL\n" + DocumentLinksSql

        // Kind P: keys of live project jobs (JobId in the payload column); their payload is read only when the consumer has sources.
        + "\nUNION ALL\nSELECT N'P', keys.TargetKey, keys.[State], keys.JobId, NULL, NULL, NULL, NULL, NULL, NULL\n  FROM (\n"
        + ProjectMonthsJobs.LiveKeysSql + "\n) AS keys WHERE @t IS NOT NULL"
        + "\nUNION ALL\n" + WaitingSourceIntentsSql
        + "\nUNION ALL\nSELECT N'T', NULL, NULL, NULL, @t, CAST(@kind AS int), NULL, NULL, NULL, NULL";

    private static readonly string ExtendedWithSourcePartsSql = ExtendedSql + "\nUNION ALL\n" + SourcePartsSql;

    /// <inheritdoc />
    public async Task<bool> IsPendingAsync(long documentId, int periodKey, CancellationToken ct)
        => await GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false)
            is not (CascadePendingReason.None or CascadePendingReason.NotQueuedOverdue);

    /// <inheritdoc />
    public async Task<WaitingRecalculation?> GetWaitingAsync(long documentId, int periodKey, CancellationToken ct)
    {
        if (_last is not { } known || known.Document != documentId || known.Period != periodKey)
        {
            await GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false);
        }

        return _last?.Waiting;
    }

    /// <inheritdoc />
    public async Task<CascadePendingReason> GetPendingReasonAsync(long documentId, int periodKey, CancellationToken ct)
    {
        var intents = new WaitingIntents(clock?.UtcNow ?? DateTime.UtcNow, HoldLimit());
        var reason = await FindReasonAsync(documentId, periodKey, intents, known: null, ct).ConfigureAwait(false);
        if (reason == CascadePendingReason.None && intents.OwnSince is { } changed
            && await CalculatedAfterAsync(documentId, periodKey, changed, ct).ConfigureAwait(false))
        {
            intents.DropOwn();
        }

        _last = (documentId, periodKey, reason is CascadePendingReason.None or CascadePendingReason.NotQueued ? intents.Found : null);
        return reason == CascadePendingReason.None && intents.Found is not null ? CascadePendingReason.NotQueuedOverdue : reason;
    }

    /// <summary>
    /// Whether the numbers of the month come from a run that read its data after the change: somebody has recalculated the document
    /// although the intent still waits. One statement, asked only for an intent over the limit.
    /// </summary>
    private Task<bool> CalculatedAfterAsync(long documentId, int periodKey, DateTime changed, CancellationToken ct)
        => (from d in db.Documents.AsNoTracking()
            join r in db.CalculationRuns.AsNoTracking() on (int?)d.ProjectId equals r.ProjectId
            where d.Id == documentId && r.PeriodKey == periodKey && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus
                  && (r.DocumentId == null || r.DocumentId == documentId) && (r.InputsAsOfUtc ?? r.StartedAt) > changed
            select r.Id).AnyAsync(ct);

    private TimeSpan HoldLimit()
        => TimeSpan.FromMinutes(
            int.TryParse(
                configuration?[HoldMinutesKey], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out var set) && set > 0
                ? set
                : DefaultHoldMinutes);

    /// <summary>The reason that holds the month; an intent over the limit is only remembered in <paramref name="intents"/>.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="intents">Limit and memory of the question.</param>
    /// <param name="known">Its source documents, whose waiting parts are read with the rest; <c>null</c> - not asked for yet.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<CascadePendingReason> FindReasonAsync(
        long documentId, int periodKey, WaitingIntents intents, HashSet<SourceNode>? known, CancellationToken ct)
    {
        var year = periodKey / 100;
        var documentPrefix = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-");

        // Ребра «джерело → споживач» графа (будь-який стан зв'язки) і зв'язки, чиї документні ланки ведуть до каскаду.
        var upstream = await UpstreamAsync(ct).ConfigureAwait(false);

        var rows = await ReadRowsAsync(
                upstream is null ? CascadeSql : known is null ? ExtendedSql : ExtendedWithSourcePartsSql, documentId, periodKey,
                known is null ? null : [.. known.Select(s => PartsOf(s.DocumentId, s.Year) + "%")], ct)
            .ConfigureAwait(false);

        // ✎ Огляд b11/b11-2: будь-яка жива задача перерахунку чи формул документа, що може змінити числа року, — чекає ввесь рік.
        // ✎ b11 (огляд координатора 24.11): причина — для тексту відмови. Каскад залежних документа (`-dependents…`) —
        // це каскад від зміни джерела (D-567); будь-яка інша власна задача (натискання, -auto, прохід читача, формули,
        // SHEETNAME) — власний перерахунок документа.
        var own = rows.Where(r => r.Kind == "M" || (r.Kind is "R" or "F" && HoldsYear(r, documentPrefix, year))).ToList();
        if (own.Count > 0)
        {
            return own.Exists(r => IsDependentsCascade(r, documentPrefix))
                ? CascadePendingReason.SourceCascade
                : CascadePendingReason.OwnRecalculation;
        }

        // A stored recalculation the queue has not taken yet: it holds the year like the job it becomes, but only up to the limit.
        var stored = rows.Where(r => r.Kind == "I").Select(StoredIntent.Of).ToList();
        stored.AddRange(await PublishedAsync(rows, [documentId], ct).ConfigureAwait(false));
        var ownStored = stored.Where(i => i.Names(documentId, year)).ToList();
        if (ownStored.Exists(i => i.InTurn))
        {
            // Its job is the cascade of the year (`doc{id}-y{year}-dependents`), so the reason is the same before and after.
            return CascadePendingReason.SourceCascade;
        }

        if (intents.Hold(ownStored, own: true))
        {
            return CascadePendingReason.NotQueued;
        }

        if (upstream is null || rows.Find(r => r.Kind == "T") is not { ConsumerTemplateId: { } consumer } self)
        {
            return CascadePendingReason.None;
        }

        var consumerKind = (PeriodKind)(self.ConsumerPeriodKind ?? 0);

        // ✎ hse400-direct-ref P2: проєкт споживача — лише коли рішення від нього залежить (ребро прямого посилання будить лише
        // проєкт джерела): один дрібний запит, лінивий.
        int? consumerProject = null;
        async Task<int> ConsumerProjectAsync()
            => consumerProject ??= await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.ProjectId)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        // Пряма задача впливу джерела до шаблону споживача — її каскад перераховує кожен документ шаблону: рішення без запитів.
        foreach (var row in rows.Where(r => r.Kind == "S"))
        {
            if (DirectSourceChange(upstream, row, consumer, consumerKind, periodKey, out var project)
                && (project is not { } p || p == await ConsumerProjectAsync().ConfigureAwait(false)))
            {
                return CascadePendingReason.SourceCascade;
            }
        }

        // ✎ Огляд b11 №3 (MEDIUM): через предків — лише СПРАВЖНІ документи-джерела споживача (вибір документа року зв'язки,
        // як у каскаді), лише каскадні зв'язки (Any + RecalculateDependents + читання з документа; ApprovedOnly — ні) і лише
        // роки, що перетинаються шляхом. Шаблонний перелік — дешевий фільтр: без кандидатів запитів більше немає.
        var templates = AncestorsOf(upstream, consumer);

        // The approval of a source sheet whose consumers are not queued yet: it becomes the job checked above.
        // It changes the numbers of this document itself, unless the way leads through one of its sources.
        var approvals = rows
            .Where(r => r.Kind == "A" && ApprovalReaches(upstream, templates, consumer, consumerKind, r, periodKey))
            .ToLookup(r => !ApprovalReaches(upstream, templates, consumer: 0, consumerKind, r, periodKey), StoredIntent.Of);
        if (intents.Hold(approvals[true], own: true) || intents.Hold(approvals[false]))
        {
            return CascadePendingReason.NotQueued;
        }

        var candidates = rows
            .Where(r => r.Kind == "U"
                ? r.SourceTemplateId is { } t && templates.Contains(t)
                : r.Kind == "S" && SourceChangeReachesTemplates(upstream, templates, r))
            .ToList();
        List<string> projectJobs = templates.Count == 0 ? [] : [.. rows.Where(r => r.Kind == "P").Select(r => r.Payload!)];
        var ofOthers = templates.Count == 0 ? [] : stored.Where(i => i.Documents is not null && !i.Names(documentId, year)).ToList();
        var published = templates.Count > 0 && rows.Exists(r => r.Kind is "W" or "B");
        if (candidates.Count == 0 && projectJobs.Count == 0 && ofOthers.Count == 0 && !published)
        {
            return CascadePendingReason.None;
        }

        var sources = known ?? await ActualSourcesAsync(upstream, templates, consumer, year, ConsumerProjectAsync, ct).ConfigureAwait(false);
        if (known is null && sources.Count > 0 && rows.Exists(r => r.Kind == "W"))
        {
            // The whole statement again, not only the parts: meanwhile a part may have become a job, and the job a cascade.
            intents.Clear();
            return await FindReasonAsync(documentId, periodKey, intents, sources, ct).ConfigureAwait(false);
        }

        if (candidates.Exists(r => ResolvedPends(upstream, sources, r)))
        {
            return CascadePendingReason.SourceCascade;
        }

        // A source that a job of its project will queue: the same as a live job of the source document.
        if (projectJobs.Count > 0 && sources.Count > 0
            && await ProjectMonthsJobs.NameAnyAsync(db, projectJobs, [.. sources.Select(s => (s.DocumentId, s.Year))], ct).ConfigureAwait(false))
        {
            return CascadePendingReason.SourceCascade;
        }

        // A source whose recalculation is stored and not queued: its change reaches this document only after that.
        ofOthers.AddRange(await PublishedAsync(rows, [.. sources.Select(s => s.DocumentId).Distinct()], ct).ConfigureAwait(false));
        var ofSources = ofOthers.Where(i => sources.Any(s => i.Names(s.DocumentId, s.Year))).ToList();
        if (ofSources.Exists(i => i.InTurn))
        {
            return CascadePendingReason.SourceCascade;
        }

        return intents.Hold(ofSources) ? CascadePendingReason.NotQueued : CascadePendingReason.None;
    }

    /// <summary>Sends the statement of the gate.</summary>
    /// <param name="statement">One of the three forms of the statement.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sourceParts">Patterns of the parts of its source documents; <c>null</c> - the statement does not ask for them.</param>
    /// <param name="ct">Cancellation token.</param>
    private Task<List<GateRow>> ReadRowsAsync(
        string statement, long documentId, int periodKey, IReadOnlyList<string>? sourceParts, CancellationToken ct)
    {
        var documentPrefix = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-");
        List<SqlParameter> parameters =
        [
            new("@doc", documentId),
            new("@period", periodKey),
            new("@recalcCode", JobListKinds.RecalculationJobCode),
            new("@formulaCode", typeof(IFormulaRecalculationJob).FullName!),
            new("@recalcLike", QueueKey(documentPrefix) + "%"),
            new("@formulaLike", DbBackgroundJobScheduler.TargetKeyOf<IFormulaRecalculationJob>(documentPrefix) + "formula%"),
            new("@partLike", System.Data.SqlDbType.NVarChar, RecalcOutboxItem.DedupKeyMaxLength)
                { Value = PartsOf(documentId, periodKey / 100) + "%" },
        ];
        if (sourceParts is not null)
        {
            parameters.Add(new("@sourceParts", System.Data.SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(sourceParts) });
        }

        var text = statement.Replace(
            ClaimedPlace, jobs is { EnlistsInCallerTransaction: true } ? "\n" : ClaimedIntentsSql, StringComparison.Ordinal);
        return db.Database.SqlQueryRaw<GateRow>(text, [.. parameters]).ToListAsync(ct);
    }

    private static string PartsOf(long documentId, int year) => RecalcIntents.MethodologyDocumentKeyStart(documentId, year);

    /// <summary>
    /// What the publishes that are not split into parts yet will recalculate of the documents: the planner of the publish itself, read
    /// only for these documents.
    /// </summary>
    private async Task<IReadOnlyList<StoredIntent>> PublishedAsync(List<GateRow> rows, long[] documents, CancellationToken ct)
    {
        var found = new List<StoredIntent>();
        var bindings = new CalculationBindingStore(db);
        foreach (var row in documents.Length == 0 ? [] : rows.Where(r => r.Kind == "B"))
        {
            var versionId = RecalcIntents.Read<RecalcIntents.MethodologyPublishedPayload>(row.Payload!).VersionId;
            var methodology = await db.Methodologies.AsNoTracking()
                .Include(m => m.Versions)
                .FirstOrDefaultAsync(m => m.Versions.Any(v => v.Id == versionId), ct)
                .ConfigureAwait(false);
            if (methodology?.Versions.FirstOrDefault(v => v.Id == versionId) is not { } version)
            {
                continue; // the version is deleted: the intent will be closed without a job
            }

            var plan = await MethodologyPublishRecalculation.PlanAsync(bindings, methodology, version, documents, ct).ConfigureAwait(false);
            if (plan.Count > 0)
            {
                found.Add(new(
                    StoredIntent.Moment(row.State!), null, [.. plan.Select(p => new RecalcIntents.DocumentPeriodsItem(p.DocumentId, p.PeriodKeys))],
                    InTurn: row.SourcePeriodKind == 0));
            }
        }

        return found;
    }

    /// <summary>
    /// Whether the approval or the return of a source sheet leads to the document: an edge of the source that is read only when approved
    /// (another edge follows the cells of the source, not its approval) to the template of the document or of one of its sources.
    /// </summary>
    private static bool ApprovalReaches(
        Upstream upstream, HashSet<int> templates, int consumer, PeriodKind consumerKind, GateRow row, int periodKey)
    {
        var sourcePeriod = RecalcIntents.Read<RecalcIntents.SourceApprovalPayload>(row.Payload!).PeriodKey;
        return upstream.Edges.Any(e => e.SourceTemplateId == row.SourceTemplateId && !upstream.AutoSources.Contains(e.EdgeKey)
                                       && (e.ConsumerTemplateId == consumer || templates.Contains(e.ConsumerTemplateId))
                                       && Affects(e.Scope, sourcePeriod / 100, null, periodKey, consumerKind));
    }

    /// <summary>
    /// Чи власна задача документа — каскад залежних від зміни джерела (<c>doc{id}-y{рік}-dependents…</c>,
    /// <c>doc{id}-p{період}-dependents…</c>, <c>D-566</c>), а не власний перерахунок.
    /// </summary>
    private static bool IsDependentsCascade(GateRow row, string documentPrefix)
        => row.Kind == "R"
           && row.TargetKey is { } key
           && BareTarget(key) is var bare
           && bare.StartsWith(documentPrefix, StringComparison.Ordinal)
           && bare.Contains("-dependents", StringComparison.Ordinal);

    /// <summary>
    /// ✎ Огляд b11 №3 (MEDIUM): справжні документи-джерела споживача (шаблон <paramref name="consumerTemplateId"/>, рік
    /// <paramref name="consumerYear"/>) за ланцюжком каскадних зв'язок до <see cref="RegistryImpactRecalculationRequest.MaxHops"/>
    /// ланок: на кожній ланці — документ, який завантажувач обрав за рік (той самий вибір, що
    /// <see cref="DocumentSourceStore.ChosenSourceDocumentAsync(IReadOnlyCollection{int}, int, CancellationToken, int?)"/>:
    /// найбільший документ з екземплярами таблиць зв'язки за рік, без копій і золотого проєкту), рік ланки — рік споживача
    /// ланки (<c>Month</c>/<c>Year</c>) чи кожен рік джерела (<c>All</c>).
    /// </summary>
    /// <remarks>
    /// Один запит на виклик (<see cref="ChosenDirectAsync"/>): вибір усіх джерел підграфа за всі роки; обхід — у пам'яті.
    /// ✎ hse400-direct-ref P2: ключ — шаблон-джерело; ребро лише прямого посилання (<see cref="TemplateDependency.ProjectScoped"/>)
    /// читає документ ПРОЄКТУ споживача (другий запит того самого виду — лише коли такі ребра є).
    /// </remarks>
    private async Task<HashSet<SourceNode>> ActualSourcesAsync(
        Upstream upstream, HashSet<int> templates, int consumerTemplateId, int consumerYear, Func<Task<int>> consumerProject,
        CancellationToken ct)
    {
        var bySink = upstream.Edges
            .Where(e => upstream.AutoSources.Contains(e.EdgeKey)
                        && (e.ConsumerTemplateId == consumerTemplateId || templates.Contains(e.ConsumerTemplateId)))
            .ToLookup(e => e.ConsumerTemplateId);
        var direct = bySink.SelectMany(g => g.Select(e => e.EdgeKey)).ToHashSet();
        var chosen = new Dictionary<(int Edge, int Year), long>(
            ChosenSourcesProbe is not null
                ? await ChosenSourcesProbe(direct, ct).ConfigureAwait(false)
                : direct.Count == 0
                    ? new Dictionary<(int Edge, int Year), long>()
                    : await ChosenDirectAsync(direct, await consumerProject().ConfigureAwait(false), ct).ConfigureAwait(false));

        var result = new HashSet<SourceNode>();
        var frontier = new List<(int Template, int Year)> { (consumerTemplateId, consumerYear) };
        for (var hop = 0; hop < RegistryImpactRecalculationRequest.MaxHops && frontier.Count > 0; hop++)
        {
            var next = new List<(int Template, int Year)>();
            foreach (var (template, year) in frontier)
            {
                foreach (var edge in bySink[template])
                {
                    IEnumerable<int> edgeYears = edge.Scope.Kind == PeriodScopeKind.All
                        ? chosen.Keys.Where(k => k.Edge == edge.EdgeKey).Select(k => k.Year)
                        : [year];
                    foreach (var sourceYear in edgeYears)
                    {
                        if (chosen.TryGetValue((edge.EdgeKey, sourceYear), out var id)
                            && result.Add(new SourceNode(id, edge.SourceTemplateId, sourceYear)))
                        {
                            next.Add((edge.SourceTemplateId, sourceYear));
                        }
                    }
                }
            }

            frontier = next;
        }

        return result;
    }

    /// <summary>✎ hse400-direct-ref P2: документ-джерело прямого посилання за кожен рік — у ПРОЄКТІ споживача (фільтр ДО вибору).</summary>
    internal async Task<IReadOnlyDictionary<(int Edge, int Year), long>> ChosenDirectAsync(
        HashSet<int> edgeKeys, int projectId, CancellationToken ct)
    {
        var ids = edgeKeys.Select(k => -k).ToList();
        var readable = SourceLinks.ReadableTableIds(db);
        var rows = await (
                from v in db.TemplateVersions.AsNoTracking()
                where ids.Contains(v.TemplateId)
                join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
                where !s.IsDeleted
                join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                where readable.Contains(d.Id)
                join i in db.TableInstances.AsNoTracking() on d.Id equals i.TableDefId
                where i.SheetCopyId == null
                join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                where doc.ProjectId == projectId
                join p in db.Projects.AsNoTracking() on doc.ProjectId equals p.Id
                where !p.ExcludeFromSources
                group i.DocumentId by new { v.TemplateId, Year = i.PeriodKeyValue / 100 } into g
                select new { g.Key.TemplateId, g.Key.Year, DocumentId = g.Max() })
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => (-r.TemplateId, r.Year), r => r.DocumentId);
    }

    /// <summary>Чи ланка (задача документа-джерела чи задача впливу зв'язки до шаблону-джерела) доходить до справжнього джерела.</summary>
    private static bool ResolvedPends(Upstream upstream, HashSet<SourceNode> sources, GateRow row)
    {
        if (row.Kind == "U")
        {
            if (row.RowDocumentId is not { } document)
            {
                return false;
            }

            // Перерахунок — рік з payload чи цілі (невідомий — будь-який); формули людини — роки своїх комірок.
            var rowYears = row.SourcePeriodKind == 1 ? FormulaYears(row.Payload) : row.RowYear is { } y ? [y] : null;
            return sources.Any(s => s.DocumentId == document && (rowYears is null || rowYears.Contains(s.Year)));
        }

        if (row.TargetKey is null
            || !SourceChangeKey.TryParse(BareTarget(row.TargetKey), out var key)
            || key.Approved)
        {
            return false;
        }

        // Каскад задачі впливу перераховує кожен документ шаблону-споживача джерела за рік (усі роки — обсяг «усе»).
        return upstream.Edges.Where(e => e.EdgeKey == key.EdgeKey).Any(e =>
            sources.Any(s => s.TemplateId == e.ConsumerTemplateId && (e.Scope.Kind == PeriodScopeKind.All || s.Year == key.Year)));
    }

    /// <summary>Роки комірок системної задачі формул (<c>cells[].periodKey</c>, запасний — <c>periodKey</c> тіла); <c>null</c> — невідомо.</summary>
    private static HashSet<int>? FormulaYears(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            int? fallback = root.TryGetProperty("periodKey", out var body) && body.ValueKind == JsonValueKind.Number ? body.GetInt32() : null;
            if (!root.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array || cells.GetArrayLength() == 0)
            {
                return fallback is { } only ? [only / 100] : null;
            }

            var found = new HashSet<int>();
            foreach (var cell in cells.EnumerateArray())
            {
                int? period = cell.ValueKind == JsonValueKind.Object
                              && cell.TryGetProperty("periodKey", out var p) && p.ValueKind == JsonValueKind.Number
                    ? p.GetInt32()
                    : fallback;
                if (period is not { } known)
                {
                    return null;
                }

                found.Add(known / 100);
            }

            return found;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Справжній документ-джерело ланцюжка споживача: документ, шаблон, рік.</summary>
    private sealed record SourceNode(long DocumentId, int TemplateId, int Year);

    /// <summary>
    /// ✎ Огляд b11/b11-2 (A): чи жива задача документа <paramref name="row"/> тримає рік <paramref name="year"/>. Тримає КОЖНА
    /// задача перерахунку й формул документа, крім тих, чий рік відомо інший: ціль <c>p{рік}MM…</c>/<c>y{рік}…</c>, задача
    /// формул — комірки чи тіло лише іншого року. Рік невідомий (без цілі й payload, тіло не читається) — тримає.
    /// </summary>
    private static bool HoldsYear(GateRow row, string documentPrefix, int year)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Kind == "F")
        {
            return FormulaTouchesYear(row.Payload, year);
        }

        if (row.TargetKey is { } key && BareTarget(key) is var bare && bare.StartsWith(documentPrefix, StringComparison.Ordinal))
        {
            var rest = bare[documentPrefix.Length..];
            if (rest.Length >= 5 && rest[0] is 'p' or 'y'
                && int.TryParse(rest.AsSpan(1, 4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var targetYear))
            {
                return targetYear == year;
            }
        }

        return PayloadYear(row.Payload) is not { } payloadYear || payloadYear == year;
    }

    /// <summary>Рік тіла перерахунку (<c>periodKey</c> чи <c>year</c>); <c>null</c> — невідомо.</summary>
    private static int? PayloadYear(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("periodKey", out var period) && period.ValueKind == JsonValueKind.Number && period.GetInt32() > 0)
            {
                return period.GetInt32() / 100;
            }

            return root.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
    /// <summary>Чи системна задача формул торкається року: період комірки (<c>cells[].periodKey</c>) чи тіла в році; сумнів — так.</summary>
    private static bool FormulaTouchesYear(string? payload, int year)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return true;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            var fallback = root.TryGetProperty("periodKey", out var body) && body.ValueKind == JsonValueKind.Number
                ? body.GetInt32()
                : (int?)null;
            if (!root.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array || cells.GetArrayLength() == 0)
            {
                return fallback is not { } only || only / 100 == year;
            }

            foreach (var cell in cells.EnumerateArray())
            {
                var period = cell.ValueKind == JsonValueKind.Object
                             && cell.TryGetProperty("periodKey", out var p) && p.ValueKind == JsonValueKind.Number
                    ? p.GetInt32()
                    : fallback;
                if (period is not { } known || known / 100 == year)
                {
                    return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    /// <summary>Ціль задачі перерахунку так, як її пише черга в базі (<c>IRecalculationJob~{ціль}</c>).</summary>
    private static string QueueKey(string target) => DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(target);

    /// <summary>Ціль без префікса типу задачі (<c>{тип}~</c>).</summary>
    private static string BareTarget(string queueKey)
        => queueKey.IndexOf('~', StringComparison.Ordinal) is var at and >= 0 ? queueKey[(at + 1)..] : queueKey;

    /// <summary>Ланки джерел для рішення; <c>null</c> — у графі жодного ребра «джерело → споживач» (запит як доти).</summary>
    private async Task<Upstream?> UpstreamAsync(CancellationToken ct)
    {
        if (graph is null || (gateCache is null && AutoBindingsProbe is null))
        {
            return null;
        }

        var snapshot = await graph.GetAsync(ct).ConfigureAwait(false);
        if (snapshot.TemplateDependencies.Count == 0)
        {
            return null;
        }

        IReadOnlyCollection<int> auto = AutoBindingsProbe is not null
            ? await AutoBindingsProbe(ct).ConfigureAwait(false)
            : [.. (await gateCache!.GetAsync(db, ct).ConfigureAwait(false)).Links.Select(b => b.EdgeKey)];
        return new Upstream(snapshot.TemplateDependencies, [.. auto]);
    }

    /// <summary>Тести: ребра (зв'язки), документні ланки яких ведуть до каскаду (замість знімка <see cref="SourceBindingGateCache"/>).</summary>
    internal Func<CancellationToken, Task<IReadOnlyCollection<int>>>? AutoBindingsProbe { get; init; }

    /// <summary>Тести: обраний документ-джерело зв'язки за рік (замість запиту <see cref="ChosenDirectAsync"/>).</summary>
    internal Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyDictionary<(int Edge, int Year), long>>>? ChosenSourcesProbe { get; init; }

    /// <summary>
    /// ✎ Огляд b11-2 (B): шаблони-ПРЕДКИ споживача — усі, з яких ланцюжок зв'язок (документні ланки ведуть до каскаду,
    /// <see cref="Upstream.AutoSources"/>) доходить до нього, до <see cref="RegistryImpactRecalculationRequest.MaxHops"/> ланок,
    /// без зациклення (відвідані). <c>AnyAll</c> — на шляху є ребро обсягу «усе» (рік не звужує).
    /// </summary>
    private static HashSet<int> AncestorsOf(Upstream upstream, int consumerTemplateId)
    {
        var bySink = upstream.Edges.Where(e => upstream.AutoSources.Contains(e.EdgeKey)).ToLookup(e => e.ConsumerTemplateId);
        var seen = new HashSet<int>();
        var frontier = new List<int> { consumerTemplateId };
        for (var hop = 0; hop < RegistryImpactRecalculationRequest.MaxHops && frontier.Count > 0; hop++)
        {
            var next = new List<int>();
            foreach (var edge in frontier.SelectMany(t => bySink[t]))
            {
                if (seen.Add(edge.SourceTemplateId))
                {
                    next.Add(edge.SourceTemplateId);
                }
            }

            frontier = next;
        }

        return seen;
    }

    /// <summary>Задача впливу джерела, чий шаблон-споживач — шаблон-предок (кандидат на розв'язання документів).</summary>
    private static bool SourceChangeReachesTemplates(Upstream upstream, HashSet<int> templates, GateRow row)
        => row.TargetKey is not null
           && SourceChangeKey.TryParse(BareTarget(row.TargetKey), out var key)
           && !key.Approved
           && upstream.Edges.Any(e => e.EdgeKey == key.EdgeKey && templates.Contains(e.ConsumerTemplateId));

    /// <summary>
    /// Чи задача впливу джерела ПРЯМО до шаблону споживача доведе каскад до його періоду (обсяг ребра). ✎ hse400-direct-ref P2:
    /// ребро лише прямого посилання будить лише проєкт джерела — <paramref name="project"/> (споживач іншого проєкту не чекає).
    /// </summary>
    private static bool DirectSourceChange(
        Upstream upstream, GateRow row, int consumerTemplateId, PeriodKind consumerKind, int periodKey, out int? project)
    {
        project = null;
        if (row.TargetKey is null
            || !SourceChangeKey.TryParse(BareTarget(row.TargetKey), out var key)
            || key.Approved)
        {
            // «З затвердженими» перераховує й затверджені аркуші — затвердження не закріпить старих чисел.
            return false;
        }

        var direct = upstream.Edges.Where(e => e.EdgeKey == key.EdgeKey && e.ConsumerTemplateId == consumerTemplateId).ToList();
        project = direct.Count > 0 && direct.TrueForAll(e => e.ProjectScoped) ? key.ProjectId : null;
        return ScopeOf(direct) is { } scope && Affects(scope, key.Year, key.Month, periodKey, consumerKind);
    }
    private static PeriodScope? ScopeOf(IEnumerable<TemplateDependency> edges)
    {
        PeriodScope? scope = null;
        foreach (var e in edges)
        {
            scope = scope is { } s ? s.Join(e.Scope) : e.Scope;
        }

        return scope;
    }

    /// <summary>
    /// Чи зміна джерела (рік <paramref name="sourceYear"/>, місяць <paramref name="sourceMonth"/>; <c>null</c> — увесь рік)
    /// зачіпає РІК споживача: <c>All</c> — так; <c>Year</c> з маскою літеральних місяців — коли маска містить місяць зміни;
    /// інакше — той самий рік.
    /// </summary>
    /// <remarks>
    /// ⛔ ✎ Огляд b11 (HIGH-1): увесь рік, а не «період-власник і пізніші». Прогін власника місяця будить читачів його чисел,
    /// зокрема РАНІШІ періоди — якір річної розкладки з річними підсумками (<c>PeriodCalendar.AnchorOf</c>) і
    /// <c>[Period:#k]</c>; відпущений раніший місяць затвердили б зі старим підсумком. Будить постановка звужено (PERF-06b),
    /// тримають ворота — рік.
    /// </remarks>
    /// <param name="scope">Обсяг ребер зв'язки.</param>
    /// <param name="sourceYear">Рік зміни джерела.</param>
    /// <param name="sourceMonth">Місяць зміни; <c>null</c> — увесь рік.</param>
    /// <param name="periodKey">Період споживача.</param>
    /// <param name="consumerKind">Періодичність проєкту споживача (не звужує: тримається рік).</param>
    internal static bool Affects(PeriodScope scope, int sourceYear, int? sourceMonth, int periodKey, PeriodKind consumerKind)
    {
        _ = consumerKind;
        if (scope.Kind == PeriodScopeKind.All)
        {
            return true;
        }

        if (sourceYear != periodKey / 100)
        {
            return false;
        }

        return scope.Kind != PeriodScopeKind.Year
               || scope.MonthMask == 0
               || sourceMonth is not { } m
               || (scope.MonthMask & (1 << m)) != 0;
    }

    /// <summary>Ребра графа й ключі ребер, документні ланки яких ведуть до каскаду.</summary>
    private sealed record Upstream(
        IReadOnlyList<TemplateDependency> Edges, HashSet<int> AutoSources);

    /// <summary>
    /// ✎ F5 (огляд b9, п. 1): чи задача цілі <c>doc{id}-p{період}</c> — прохід читача (<c>foreignOwnerPass</c>, його ставить
    /// крок каскаду й прогін власника ПОЗА планом ланцюжка — <c>EnqueueOwnerPeriodReadersAsync</c>) чи натискання, у яке
    /// прохід злився (<c>readerPassMerged</c>, <see cref="DbJobQueue"/>). Звичайне натискання «Перерахувати» місяця не
    /// блокує; payload, що не читається, — теж (каскад такої форми не ставить).
    /// </summary>
    /// <param name="payload">Тіло задачі.</param>
    internal static bool IsReaderPass(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            return json.RootElement.ValueKind == JsonValueKind.Object
                   && (Flag(json.RootElement, "foreignOwnerPass") || Flag(json.RootElement, ReaderPassMergedField));
        }
        catch (JsonException)
        {
            return false;
        }

        static bool Flag(JsonElement root, string name)
            => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// Позначка payload натискання, у яке злився прохід читача (<see cref="DbJobQueue"/>, злиття постановок і поглинання
    /// при поверненні в чергу): воріт вона тримає місяць, поки задача жива.
    /// </summary>
    internal const string ReaderPassMergedField = "readerPassMerged";

    /// <summary>A stored recalculation (<see cref="RecalcIntents"/>) that is not queued yet.</summary>
    /// <param name="Since">When its change was last made (UTC).</param>
    /// <param name="Periods">Its periods for every document of the project; <c>null</c> - all, or <paramref name="Documents"/>.</param>
    /// <param name="Documents">Its documents with their periods; <c>null</c> - every document of the project.</param>
    /// <param name="InTurn">A publish that has not failed: it waits for its turn, so the limit of a failure is not counted.</param>
    private sealed record StoredIntent(
        DateTime Since, IReadOnlyList<int>? Periods, IReadOnlyList<RecalcIntents.DocumentPeriodsItem>? Documents, bool InTurn = false)
    {
        public static StoredIntent Of(GateRow row)
        {
            var since = Moment(row.State!);
            return row.TargetKey switch
            {
                RecalcIntents.OpenedPeriod => new(since, RecalcIntents.Read<RecalcIntents.OpenedPeriodPayload>(row.Payload!).PeriodKeys, null),
                RecalcIntents.DocumentPeriods => new(since, null, RecalcIntents.Read<RecalcIntents.DocumentPeriodsPayload>(row.Payload!).Documents),
                RecalcIntents.MethodologyDocument when RecalcIntents.Read<PublishRecalculationPart>(row.Payload!) is var part
                    => new(since, null, [new(part.DocumentId, part.PeriodKeys)], InTurn: row.SourcePeriodKind == 0),
                _ => new(since, null, null),
            };
        }

        /// <summary>The moment as the statements write it.</summary>
        public static DateTime Moment(string text)
            => DateTime.Parse(
                text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

        /// <summary>Whether the document waits for it in the year (the gate holds whole years, see above).</summary>
        public bool Names(long documentId, int year)
            => Documents is { } named
                ? named.Any(d => d.DocumentId == documentId && d.PeriodKeys.Any(p => p / 100 == year))
                : Periods is null || Periods.Any(p => p / 100 == year);
    }

    /// <summary>Applies the limit to the intents of one question and remembers what is told to the person.</summary>
    private sealed class WaitingIntents(DateTime now, TimeSpan limit)
    {
        private WaitingRecalculation? _ofSources;

        /// <summary>The intent that holds longest, otherwise the oldest one over the limit; <c>null</c> - none.</summary>
        public WaitingRecalculation? Found { get; private set; }

        /// <summary>The last change behind the intents of the document itself; <c>null</c> - only its sources wait, or nothing.</summary>
        public DateTime? OwnSince { get; private set; }

        /// <summary>The document was calculated after <see cref="OwnSince"/>: only the intents of its sources are left.</summary>
        public void DropOwn() => (Found, OwnSince) = (_ofSources, null);

        /// <summary>Forgets what was found: the question is asked again.</summary>
        public void Clear() => (Found, OwnSince, _ofSources) = (null, null, null);

        /// <summary>Whether one of the intents still holds the month.</summary>
        /// <param name="waiting">Intents that change the numbers of the document.</param>
        /// <param name="own">They recalculate the document itself, not a source it reads.</param>
        public bool Hold(IEnumerable<StoredIntent> waiting, bool own = false)
        {
            foreach (var intent in waiting)
            {
                var age = now - intent.Since;
                var found = new WaitingRecalculation(
                    Math.Max(0, (int)age.TotalMinutes), age < limit ? (int)Math.Ceiling((limit - age).TotalMinutes) : 0);
                Found = Longest(Found, found);
                if (own)
                {
                    OwnSince = OwnSince is { } known && known > intent.Since ? known : intent.Since;
                }
                else
                {
                    _ofSources = Longest(_ofSources, found);
                }
            }

            return Found is { HeldMinutes: > 0 };
        }

        private static WaitingRecalculation Longest(WaitingRecalculation? known, WaitingRecalculation next)
            => known is null || next.HeldMinutes > known.HeldMinutes
               || (next.HeldMinutes == known.HeldMinutes && next.WaitingMinutes > known.WaitingMinutes)
                ? next
                : known;
    }

    /// <summary>Рядок відповіді воріт.</summary>
    /// <param name="Kind"><c>C</c> — задача каскаду документа; <c>U</c> — ланка джерела; <c>T</c> — шаблон документа.
    /// <c>I</c>, <c>A</c>, <c>B</c> - stored intents, <c>W</c> - some part of a publish waits, <c>M</c>, <c>P</c> - jobs of a project.</param>
    /// <param name="TargetKey">Ціль.</param>
    /// <param name="State">Стан (<c>Queued</c>/<c>Running</c>).</param>
    /// <param name="Payload">Тіло задачі (<c>R</c>/<c>F</c>; <c>U</c> — лише задачі формул).</param>
    /// <param name="ConsumerTemplateId">Шаблон документа за період (<c>T</c>).</param>
    /// <param name="ConsumerPeriodKind">Періодичність проєкту документа (<c>T</c>).</param>
    /// <param name="SourceTemplateId">Шаблон документа ланки (<c>U</c>, документні ланки).</param>
    /// <param name="SourcePeriodKind">Документні ланки (<c>U</c>): 1 — задача формул, 0 — перерахунок.
    /// An intent of a publish: 0 - it has not failed yet, 1 - it could not be queued.</param>
    /// <param name="RowDocumentId">Документ ланки (<c>U</c>).</param>
    /// <param name="RowYear">Рік перерахунку ланки (<c>U</c>, з payload чи цілі); <c>null</c> — невідомо чи формули.</param>
    private sealed record GateRow(
        string Kind, string? TargetKey, string? State, string? Payload, int? ConsumerTemplateId, int? ConsumerPeriodKind,
        int? SourceTemplateId, int? SourcePeriodKind, long? RowDocumentId, int? RowYear);
}

/// <summary>
/// Розбір цілі задачі впливу: зв'язка <c>source-change-b{зв'язка}-y{рік}[-m{місяць}][-approved]</c> або (✎ hse400-direct-ref
/// P2) пряме посилання <c>src-t{шаблон}-y{рік}[-m{місяць}][-p{проєкт}][-appr]</c>.
/// </summary>
internal static partial class SourceChangeKey
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^src-t(\d+)-y(\d{4})(?:-m(\d{1,2}))?(?:-p(\d+))?(-appr)?\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex Pattern();

    /// <summary>Розібрана ціль.</summary>
    /// <param name="EdgeKey">Ключ ребра: від'ємний id шаблону-джерела.</param>
    /// <param name="Year">Рік.</param>
    /// <param name="Month">Місяць; <c>null</c> — увесь рік.</param>
    /// <param name="ProjectId">Проєкт документа-джерела; <c>null</c> — усі.</param>
    /// <param name="Approved">Перекриття «й затверджені».</param>
    internal readonly record struct Parsed(int EdgeKey, int Year, int? Month, int? ProjectId, bool Approved);

    /// <summary>Розбирає ціль; <c>false</c> — не задача впливу джерела.</summary>
    public static bool TryParse(string target, out Parsed key)
    {
        var match = Pattern().Match(target);
        key = default;
        if (!match.Success)
        {
            return false;
        }

        int Number(int group) => int.Parse(match.Groups[group].ValueSpan, System.Globalization.CultureInfo.InvariantCulture);
        key = new Parsed(
            -Number(1),
            Number(2),
            match.Groups[3].Success ? Number(3) : null,
            match.Groups[4].Success ? Number(4) : null,
            match.Groups[5].Success);
        return true;
    }

}
