// src/Ecr.Infrastructure/Jobs/SourceCascadePendingGate.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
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
/// ✎ b10 (D-567 (4)): Quartz у пам'яті (<c>D-563</c> дозволяє його розробці й малим інсталяціям; типово черга — в базі) пише
/// дзеркало прогресу без цілі й payload, але з <c>DocumentId</c> і <c>JobId = {тип}~{ціль}~{guid}</c> — ціль береться з
/// <c>JobId</c>, і ворота бачать ті самі задачі, що в черзі в базі. Без payload жива задача Quartz на ціль місяця чекає
/// завжди (прохід читача від натискання не відрізнити), задача формул джерела — увесь рік.
/// ⚠ Затвердження джерела за <c>ApprovedOnly</c> ставить задачу впливу ПІСЛЯ свого коміту (<c>SourceApprovalChangeTrigger</c>)
/// — між комітом і постановкою (мілісекунди) ворота її не бачать.
/// </para>
/// <para>
/// The job of the project that will queue the recalculation of opened or migrated months (<see cref="ProjectMonthsJobs"/>) holds
/// the documents it names, and the consumers of these documents, exactly as their own jobs would: it is read by the same statement,
/// so there is no gap when it hands over to them. The recalculation of a whole project after a migration (<c>project{id}-migrate-recalc</c>)
/// is read the same way, and so is any other recalculation named after its project: it holds every document of the project until it has
/// queued their jobs. A job after a change of a registry (<see cref="RegistryImpactJobs"/>) holds the documents it will recalculate. So are the intents these jobs are made
/// from (<see cref="ProjectRecalcIntents"/>), and the intents of an approved or returned source sheet (<see cref="SourceApprovalIntents"/>):
/// when the queue fails after the commit, the documents are held until a retry succeeds.
/// </para>
/// <para>
/// integ-recalc-self-heal: a methodology publish leaves its jobs to the dispatcher of <c>itg.RecalcOutbox</c>, so the gate reads the
/// waiting intents too, claimed ones included. The parts of the document (<see cref="RecalcIntents.MethodologyDocument"/>) come with
/// the jobs in ONE statement: one snapshot, so an intent cannot turn into a job unseen. A publish that is not split yet
/// (<see cref="RecalcIntents.MethodologyPublished"/>) holds what its own plan contains; one whose plan cannot be made holds the
/// documents bound to its methodology and nobody else. For the source documents of a consumer the
/// statement says only whether any part waits; if so, it is sent once more with the parts of exactly those documents.
/// </para>
/// </remarks>
/// <param name="db">Контекст (запит іде в його підключенні й транзакції обробника).</param>
/// <param name="gateCache">Знімок активних зв'язок хука джерела; <c>null</c> — ланок джерел не перевіряти (тести).</param>
/// <param name="graph">Граф залежностей (споживачі зв'язок); <c>null</c> — ланок джерел не перевіряти (тести).</param>
/// <param name="periods">Periods and the project window (<see cref="SourceDataChangedAsync"/>); <c>null</c> (tests) - every month may be recalculated.</param>
/// <param name="clock">Clock for the time of the next attempt; <c>null</c> (tests) - the minutes to it are not counted.</param>
/// <param name="reader">Whose language the name of a methodology is in; <c>null</c> - English.</param>
/// <param name="problems">Log of the publishes whose plan cannot be made; <c>null</c> - silent.</param>
/// <param name="scheduler">
/// The queue: only for the in-memory one the live rows without a target are read, and that means all of them. <c>null</c> (tests) - they are read.
/// </param>
/// <param name="configuration">Source of <see cref="HoldMinutesKey"/>; <c>null</c> - the default limit (tests).</param>
/// <param name="refresh">How long a refresh from the sources may hold; <c>null</c> (tests) - the default.</param>
public sealed partial class SourceCascadePendingGate(
    EcrDbContext db, SourceBindingGateCache? gateCache = null, IDependencyGraphProvider? graph = null,
    IPeriodStore? periods = null, IClock? clock = null, ICurrentUser? reader = null, PublishPlanProblems? problems = null,
    IBackgroundJobScheduler? scheduler = null, IConfiguration? configuration = null, SourceRefreshSettings? refresh = null)
    : ISourceCascadePendingGate
{
    // ✎ D-567 (4), b10: дзеркало Quartz у пам'яті (D-563: розробка й малі інсталяції, типово черга — в базі) — рядок прогресу без
    // TargetKey, Lane і Payload, а JobId = `{тип}~{ціль}~{guid N}` (QuartzJobScheduler.TargetPrefixOf). Ціль такого рядка —
    // JobId без хвоста `~{guid}`: та сама форма, що TargetKey черги в базі. Рядок черги в базі — як доти (TargetKey).
    private const string EffectiveTarget = """
          CROSS APPLY (SELECT COALESCE(q.TargetKey,
                              CASE WHEN q.Lane IS NULL AND LEN(q.JobId) > 34 AND SUBSTRING(q.JobId, LEN(q.JobId) - 32, 1) = N'~'
                                   THEN LEFT(q.JobId, LEN(q.JobId) - 33) END) AS Tk) AS e
        """;

    // The delayed recalculations whose process is gone, as rows `q` (F374): their rows are closed first and queued again after it, and in between the
    // month still waits. Read in the same statement as the live jobs, so none is missed on its way from here to there. The table holds every delayed job of
    // the queue in memory, hundreds after a big change: `jobs` says which rows are looked at before the row of any job is sought.
    private static string LostJobsSql(string jobs) => """
        (SELECT j.JobId, j.JobCode, j.TargetKey, j.Lane, N'Queued' AS [State], w.Payload, j.DocumentId
           FROM itg.PendingDelayedJob AS w
          CROSS APPLY (SELECT TOP (1) p.JobId, p.JobCode, p.TargetKey, p.Lane, p.DocumentId
                         FROM itg.JobProgress AS p WITH (FORCESEEK (PK_JobProgress (JobId)))
                        WHERE p.JobId = w.JobId AND p.[State] = 'Failed' AND p.Attempt IS NULL) AS j
          WHERE w.JobCode = @recalcCode AND
        """ + " " + jobs + ")";

    // ✎ Огляд b11-2 (A, урок 498: звужуємо лише БУДІННЯ, ТРИМАННЯ — завжди консервативне): УСІ живі задачі перерахунку й
    // формул документа — будь-яка ціль (каскад, залежні, натискання, -auto, -dependents-approved, прохід читача, задача формул
    // людини -formula-u{id}) і без цілі (постановка без цілі в Quartz): кожна з них переписує обчислені числа і будить читачів
    // в інших періодах року (якір із річними підсумками, [Period:#k]). `R` — перерахунок, `F` — формули.
    // Kind M: the job of the project that will queue the document (ProjectMonthsJobs); it holds the year like the job of the document.
    // Also M: the start of the night (NightlyRecalculationStart), with its id in the place of the target.
    // `H` - ISourceRefreshJob: a person asked for the newest values of the sources; it reads and writes before any recalculation is queued.
    // `G` - RegistryImpactJobs: a job after a change of a registry; State - its id, Payload - which registries and year it means.
    private static string JobsSql(bool inMemory) => """
        /* ecr:f5-cascade-gate */
        SELECT CASE WHEN e.Tk LIKE @refreshLike THEN N'H' WHEN q.JobCode = @formulaCode OR e.Tk LIKE @formulaLike THEN N'F' ELSE N'R' END AS Kind,
               e.Tk AS TargetKey, q.[State] AS State, q.Payload AS Payload,
               CAST(NULL AS int) AS ConsumerTemplateId, CAST(NULL AS int) AS ConsumerPeriodKind,
               CAST(NULL AS int) AS SourceTemplateId, CAST(NULL AS int) AS SourcePeriodKind,
               CAST(NULL AS bigint) AS RowDocumentId, CAST(NULL AS int) AS RowYear,
               CAST(NULL AS bigint) AS IntentId, CAST(NULL AS int) AS FailedAttempts, CAST(NULL AS datetime2(3)) AS AvailableAt
          FROM itg.JobProgress AS q WITH (INDEX(IX_JobProgress_Document_Active))
        """ + "\n" + EffectiveTarget + "\n" + """
         WHERE q.DocumentId = @doc AND q.DocumentId IS NOT NULL AND q.[State] IN ('Queued', 'Running')
           AND (q.JobCode IN (@recalcCode, @formulaCode) OR e.Tk LIKE @recalcLike OR e.Tk LIKE @formulaLike
                OR (e.Tk LIKE @refreshLike AND q.CreatedAt > DATEADD(MINUTE, -@refreshMinutes, SYSUTCDATETIME())))
        """ + (inMemory
            ? "\nUNION ALL\nSELECT N'R', e.Tk, q.[State], q.Payload, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL\n  FROM " + LostJobsSql("(w.JobId LIKE @recalcLike OR " + NamesNoDocumentSql + ")") + " AS q\n"
                + EffectiveTarget + "\n WHERE q.DocumentId = @doc"
            : "") + "\n" + """
        UNION ALL
        SELECT N'M', months.TargetKey, months.[State], NULL, NULL, NULL, NULL, NULL, @doc, months.PeriodKey / 100, NULL, NULL, NULL
          FROM (
        """ + "\n" + ProjectMonthsJobs.LiveMonthsOfDocumentSql + "\n" + """
               ) AS months
         WHERE months.PeriodKey / 100 = @period / 100
        UNION ALL
        SELECT N'M', migrated.TargetKey, migrated.[State], NULL, NULL, NULL, NULL, NULL, @doc, @period / 100, NULL, NULL, NULL
          FROM (
        """ + "\n" + ProjectMonthsJobs.LiveProjectSql
        + (inMemory ? "\nUNION ALL\n" + ProjectMonthsJobs.InMemoryProjectSql(EffectiveTarget) : "")
        + "\nUNION ALL\n" + NightlyRecalculationStart.LiveSql + "\n) AS migrated"
        + "\nUNION ALL\n" + RegistryImpactJobs.LiveSql(inMemory ? EffectiveTarget : null);

    // fx-registry-change-month-without-run: `G` - the intent that marks the months without a run after a change of a registry (RegistryMonthMarks).
    // It holds like a job after a change of a registry (RegistryImpactJobs): the target names the registry, the year is open, and the gate asks the
    // question of that job for the document. The key of the intent is `registry{id}`.
    private const string RegistryMarkTarget = "CASE WHEN o.Kind = @markKind THEN N'~registry-impact-r' + SUBSTRING(o.DedupKey, 9, 20) + N'-' ELSE o.DedupKey END";

    // integ-recalc-self-heal: `D` - a part (document and year) of a publish, `P` - a publish that is not split into parts yet.
    // UX_RecalcOutbox_Dedup holds the unclaimed intents: a seek per document-year. The claimed ones are outside of it: the narrow index
    // of the pending rows finds them, and only they are looked up in the table. The attempt that a claim has just begun has not failed.
    // `M` and `I` - ProjectRecalcIntents: `M` holds the document like the job it turns into, `I` is another one of the same project and matters only
    // when it names a source document. The claimed intents of all kinds are read in one pass.
    private static readonly string WaitingIntentsSql = """
        SELECT N'D', o.DedupKey, CONVERT(nvarchar(30), o.CreatedAt, 126), o.PayloadJson, NULL, NULL, NULL, NULL, NULL, NULL, o.Id, o.Attempts, o.AvailableAt
          FROM itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind, DedupKey)))
         WHERE o.Kind = @partKind AND o.DedupKey LIKE @partLike AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        UNION ALL
        SELECT N'P', o.DedupKey, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, o.Id, o.Attempts, o.AvailableAt
          FROM itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind)))
         WHERE o.Kind = @publishKind AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        UNION ALL
        SELECT N'G', N'~registry-impact-r' + SUBSTRING(o.DedupKey, 9, 20) + N'-', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
          FROM itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind)))
         WHERE o.Kind = @markKind AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        UNION ALL
        SELECT N'M', waiting.DedupKey, NULL, waiting.Kind, NULL, NULL, NULL, NULL, @doc, @period / 100, waiting.Id, waiting.Attempts, waiting.AvailableAt
          FROM (
        """ + "\n" + ProjectRecalcIntents.WaitingForDocumentSql + "\n" + """
               ) AS waiting
        """;

    // `S` - an approved or returned source sheet, or another state of a source (SourceApprovalIntents): only in the statement of an
    // installation with source links.
    private static string ClaimedIntentsSql(bool withSources) => """
        SELECT CASE WHEN o.Kind = @publishKind THEN N'P' WHEN o.Kind = @partKind THEN N'D' WHEN o.Kind = @markKind THEN N'G'
        """ + (withSources ? $"\n               WHEN o.Kind IN ({SourceApprovalIntents.Kinds}) THEN N'S'" : "")
        + "\n               WHEN " + ProjectRecalcIntents.Names("own.ProjectId", "@doc", "@period / 100") + "\n" + """
                    THEN N'M' ELSE N'I' END,
        """ + (withSources ? $"\n               CASE WHEN o.Kind IN ({SourceApprovalIntents.Kinds}) THEN approval.TargetKey ELSE " + RegistryMarkTarget + " END, " : "\n               " + RegistryMarkTarget + ", ") + "CASE WHEN o.Kind = @partKind THEN CONVERT(nvarchar(30), o.CreatedAt, 126) END,\n" + """
               CASE WHEN o.Kind = @partKind THEN o.PayloadJson WHEN o.Kind = @openedKind THEN o.Kind END, NULL, NULL, NULL, NULL, NULL, NULL,
               o.Id, CASE WHEN o.Attempts > 0 THEN o.Attempts - 1 ELSE 0 END, o.AvailableAt
          FROM itg.RecalcOutbox AS o WITH (INDEX(IX_RecalcOutbox_Pending))
         CROSS JOIN (SELECT (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @doc) AS ProjectId) AS own
        """ + (withSources ? SourceApprovalIntents.OfClaimedSql : "\n")
        + $" WHERE o.DispatchedAt IS NULL AND o.ClaimedUntil IS NOT NULL AND o.Kind IN (@partKind, @publishKind, @markKind, {ProjectRecalcIntents.Kinds}"
        + (withSources ? $", {SourceApprovalIntents.Kinds}) AND (o.Kind NOT IN ({ProjectRecalcIntents.Kinds}) OR {ProjectRecalcIntents.OfProjects})" : ")");

    private static readonly string AnyRecalcLike = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>("doc") + "%";

    // A stored recalculation whose name has no document (`project{id}-...`, or no target at all): any may be the one, only its job says of which document
    // it is. Ranges of the names of recalculations, so the index finds them and the stored jobs of other kinds, with their long payloads, are not read.
    // Between the two ranges are the names `doc{number}`: digits are before letters in every collation. A target that begins with `doc` and a sign
    // would be there too and not be found; no code makes one.
    private static readonly string NamesNoDocumentSql =
        $"((w.JobId >= N'{nameof(IRecalculationJob)}' AND w.JobId < N'{AnyRecalcLike[..^1]}')"
        + $" OR (w.JobId >= N'{AnyRecalcLike[..^1]}a' AND w.JobId < N'{nameof(IRecalculationJob)[..^1]}c'))";

    private static readonly string CascadeSql = Cascade(inMemory: false);

    private static readonly string InMemoryCascadeSql = Cascade(inMemory: true);

    private static string Cascade(bool inMemory) =>
        JobsSql(inMemory) + "\nUNION ALL\n" + WaitingIntentsSql + "\nUNION ALL\n" + UnreadableIntentsSql + "\nUNION ALL\n" + ClaimedIntentsSql(withSources: false);

    // `W` - some unclaimed part waits, of whatever document.
    private const string AnyPartSql = """
        SELECT N'W', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
         WHERE EXISTS (SELECT 1 FROM itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind)))
                        WHERE o.Kind = @partKind AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL)
        """;

    // The unclaimed parts of the source documents of a consumer: one seek per document-year.
    private const string SourcePartsSql = """
        SELECT N'D', o.DedupKey, NULL, o.PayloadJson, NULL, NULL, NULL, NULL, NULL, NULL, o.Id, o.Attempts, o.AvailableAt
          FROM OPENJSON(@sourceParts) WITH (Pattern nvarchar(200) '$') AS s
          JOIN itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind, DedupKey)))
            ON o.Kind = @partKind AND o.DedupKey LIKE s.Pattern AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        """;

    // ⛔ Огляд b9: ціль у черзі в базі — `{тип задачі}~{ціль}` (DbBackgroundJobScheduler.TargetKeyOf).
    private static readonly string AnyFormulaLike = DbBackgroundJobScheduler.TargetKeyOf<IFormulaRecalculationJob>("doc") + "%-formula%";
    private static readonly string SourceChangeLike =
        DbBackgroundJobScheduler.TargetKeyOf<IRegistryImpactRecalculationJob>("source-change-b") + "%";

    // ✎ hse400-direct-ref P2: ціль прямого посилання (ForDirectSourceChange).
    private static readonly string DirectChangeLike =
        DbBackgroundJobScheduler.TargetKeyOf<IRegistryImpactRecalculationJob>("src-t") + "%";

    // Задачі впливу зв'язок — лише живі рядки (фільтровані індекси цілі; дзеркало Quartz — ціль з JobId).
    private static readonly string SourceChangeSql = """
        SELECT N'S', {tk}, q.[State], CAST(NULL AS nvarchar(20)), @t, CAST(@kind AS int), CAST(NULL AS int), CAST(NULL AS int),
               CAST(NULL AS bigint), CAST(NULL AS int), NULL, NULL, NULL
          FROM itg.JobProgress AS q WITH (INDEX({0}))
        {effective}
         WHERE {2} AND @t IS NOT NULL AND ({tk} LIKE N'{source}' OR {tk} LIKE N'{direct}')
        """
        .Replace("{source}", SourceChangeLike, StringComparison.Ordinal)
        .Replace("{direct}", DirectChangeLike, StringComparison.Ordinal);

    // The target of the queue in the database is compared as it is: through EffectiveTarget every live job was looked up in the table.
    private static string SourceChangePart(string index, string where, bool inMemory = false)
        => SourceChangeSql.Replace("{0}", index, StringComparison.Ordinal).Replace("{2}", where, StringComparison.Ordinal)
            .Replace("{effective}", inMemory ? EffectiveTarget : "", StringComparison.Ordinal)
            .Replace("{tk}", inMemory ? "e.Tk" : "q.TargetKey", StringComparison.Ordinal);

    // ✎ Огляд b11-2 (B): живі задачі перерахунку й формул ІНШИХ документів (будь-якої ланки ланцюжка джерел X→A→B) — з шаблоном
    // документа й роком (період з payload чи цілі, рік з payload чи цілі `-y{рік}`); формули — payload (роки комірок).
    // Що з них — СПРАВЖНІ джерела споживача, вирішують граф і вибір документа року (`ActualSourcesAsync`, огляд b11 №3).
    // Only the chosen source documents of the consumer (@sourceDocuments) are asked for, in the second reading: with every document whose
    // template may be a source, the price grew with the documents of the project that wait. TOP inside of APPLY keeps the order: `<> @doc`
    // alone lets the server start from all the live jobs and open the job and the document of each.
    private static string DocumentLinksSql(bool inMemory) => """
        SELECT N'U', e.Tk, q.[State],
               CASE WHEN q.JobCode = @formulaCode OR e.Tk LIKE N'{formula}' THEN q.Payload END,
               @t, CAST(@kind AS int), COALESCE(sd.TemplateId, main.TemplateId),
               CASE WHEN q.JobCode = @formulaCode OR e.Tk LIKE N'{formula}' THEN 1 ELSE 0 END,
               q.DocumentId,
               CASE WHEN q.JobCode = @formulaCode OR e.Tk LIKE N'{formula}' THEN NULL ELSE y.Yr END, NULL, NULL, NULL
          FROM OPENJSON(@sourceDocuments) WITH (Id bigint '$') AS chosen
          JOIN doc.Document AS sd WITH (FORCESEEK) ON sd.Id = chosen.Id
          CROSS APPLY (SELECT TOP (2147483647) j.JobId, j.JobCode, j.TargetKey, j.Lane, j.[State], j.Payload, j.DocumentId
                         FROM itg.JobProgress AS j WITH (INDEX(IX_JobProgress_Document_Active), FORCESEEK)
                        WHERE j.DocumentId = sd.Id AND j.DocumentId IS NOT NULL AND j.[State] IN ('Queued', 'Running'){lost}) AS q
        {effective}
          CROSS APPLY (SELECT CASE WHEN ISJSON(q.Payload) = 1 THEN TRY_CAST(JSON_VALUE(q.Payload, '$.periodKey') AS int) END AS JsonPk,
                              CASE WHEN ISJSON(q.Payload) = 1 THEN TRY_CAST(JSON_VALUE(q.Payload, '$.year') AS int) END AS JsonYear,
                              CASE WHEN CHARINDEX(N'-p', e.Tk) > 0 THEN TRY_CAST(SUBSTRING(e.Tk, CHARINDEX(N'-p', e.Tk) + 2, 6) AS int) END AS TkPk,
                              CASE WHEN CHARINDEX(N'-y', e.Tk) > 0 THEN TRY_CAST(SUBSTRING(e.Tk, CHARINDEX(N'-y', e.Tk) + 2, 4) AS int) END AS TkYear) AS k
          CROSS APPLY (SELECT COALESCE(NULLIF(k.JsonPk, 0) / 100, k.JsonYear, k.TkPk / 100, k.TkYear) AS Yr) AS y
          LEFT JOIN doc.Project AS project ON project.Id = sd.ProjectId
          LEFT JOIN cfg.TemplateVersion AS main ON main.Id = project.TemplateVersionId
         WHERE sd.Id <> @doc AND @t IS NOT NULL
           AND (q.JobCode IN (@recalcCode, @formulaCode) OR e.Tk LIKE N'{recalc}' OR e.Tk LIKE N'{formula}')
        """
        .Replace(
            "{lost}",
            inMemory
                ? " UNION ALL SELECT l.JobId, l.JobCode, l.TargetKey, l.Lane, l.[State], l.Payload, l.DocumentId FROM "
                    + LostJobsSql("(w.JobId LIKE CONCAT(N'{recalcOf}', sd.Id, N'-%') OR " + NamesNoDocumentSql + ")") + " AS l WHERE l.DocumentId = sd.Id"
                : "",
            StringComparison.Ordinal)
        .Replace("{effective}", EffectiveTarget, StringComparison.Ordinal)
        .Replace("{recalcOf}", AnyRecalcLike[..^1], StringComparison.Ordinal)
        .Replace("{recalc}", AnyRecalcLike, StringComparison.Ordinal)
        .Replace("{formula}", AnyFormulaLike, StringComparison.Ordinal);

    // `V` - some other document between the first and the last possible source has a live job: then the chosen sources are found and asked for
    // (DocumentLinksSql). The range may hold documents that are no source; that costs a second reading, never an answer.
    private static string AnyDocumentJobSql(bool inMemory) => """
        SELECT N'V', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
         WHERE @t IS NOT NULL
           AND (EXISTS (SELECT 1 FROM itg.JobProgress AS q WITH (INDEX(IX_JobProgress_Document_Active), FORCESEEK)
                        WHERE q.DocumentId BETWEEN @firstSource AND @lastSource AND q.DocumentId IS NOT NULL AND q.DocumentId <> @doc
                          AND q.[State] IN ('Queued', 'Running'))
        """ + (inMemory
            ? "\n                OR EXISTS (SELECT 1 FROM " + LostJobsSql(MayBeOfASourceSql) + " AS q WHERE q.DocumentId BETWEEN @firstSource AND @lastSource AND q.DocumentId <> @doc)"
            : "") + ")";

    // The document in the name of the job, `{type}~doc{id}-...`; a name without one is not decided here.
    private static readonly string MayBeOfASourceSql = string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"(w.JobId LIKE N'{nameof(IRecalculationJob)}%' AND (w.JobId NOT LIKE N'{AnyRecalcLike}' OR ISNULL(TRY_CAST(SUBSTRING(w.JobId, {AnyRecalcLike.Length}, NULLIF(CHARINDEX(N'-', w.JobId, {AnyRecalcLike.Length}), 0) - {AnyRecalcLike.Length}) AS bigint), @firstSource) BETWEEN @firstSource AND @lastSource))");

    // The possible sources: documents of the project with a template of their own that is a source in the graph, and those without one when
    // the template of the project is. The index of the templates has the project in its key and the document at its end: only the documents asked for are
    // read, and none is opened.
    // @also - sources a test names itself; they may be in another project.
    private const string SourceRangeSql = """
        DECLARE @firstSource bigint = NULL, @lastSource bigint = NULL;
        DECLARE @mainIsSource bit = 0;
        IF @main IN (SELECT CAST(s.[value] AS int) FROM OPENJSON(@sourceTemplates) AS s) SET @mainIsSource = 1;
        SELECT @firstSource = MIN(templated.Id), @lastSource = MAX(templated.Id)
          FROM (SELECT t.Id
                  FROM OPENJSON(@sourceTemplates) AS s
                 INNER LOOP JOIN doc.Document AS t WITH (FORCESEEK(IX_Document_Template(TemplateId, ProjectId)))
                       ON t.TemplateId = CAST(s.[value] AS int) AND t.ProjectId = @project
                UNION ALL
                SELECT t.Id
                  FROM doc.Document AS t WITH (FORCESEEK(IX_Document_Template(TemplateId, ProjectId)))
                 WHERE @mainIsSource = 1 AND t.TemplateId IS NULL AND t.ProjectId = @project) AS templated;
        IF @also <> N'[]'
            SELECT @firstSource = MIN(x.Id), @lastSource = MAX(x.Id)
              FROM (SELECT @firstSource AS Id UNION ALL SELECT @lastSource UNION ALL SELECT CAST(a.[value] AS bigint) FROM OPENJSON(@also) AS a) AS x
             WHERE x.Id IS NOT NULL;
        """;

    private static readonly string ExtendedSql = Extended(inMemory: false);

    private static readonly string InMemoryExtendedSql = Extended(inMemory: true);

    // The version is found before its row is sought: a function in the condition of cfg.TemplateVersion was asked for every template version
    // of the installation, two pages each.
    private static string Extended(bool inMemory) =>
        """
        /* ecr:f5-cascade-gate */
        DECLARE @t int = NULL, @kind tinyint = NULL, @project int = NULL, @main int = NULL, @projects nvarchar(max) = NULL;
        SELECT @t = d.TemplateId, @kind = p.PeriodKind, @project = d.ProjectId
          FROM doc.Document AS d
          JOIN doc.Project AS p ON p.Id = d.ProjectId
         WHERE d.Id = @doc;
        DECLARE @version int = doc.fn_VersionOf(@project, @period);
        SELECT @main = m.TemplateId FROM cfg.TemplateVersion AS m WHERE m.Id = @version;
        SET @t = COALESCE(@t, @main);
        SELECT @projects = CONCAT(N'[', STUFF((
            SELECT CONCAT(N',', x.ProjectId)
              FROM (SELECT @project AS ProjectId UNION SELECT d.ProjectId FROM OPENJSON(@also) AS a JOIN doc.Document AS d ON d.Id = CAST(a.[value] AS bigint)) AS x
             WHERE x.ProjectId IS NOT NULL
               FOR XML PATH(N'')), 1, 1, N''), N']');
        """
        + "\n" + SourceRangeSql + "\n" + JobsSql(inMemory) + "\nUNION ALL\n" + WaitingIntentsSql + "\nUNION ALL\n" + UnreadableIntentsSql + "\nUNION ALL\n" + ClaimedIntentsSql(withSources: true) + "\nUNION ALL\n"
        + "SELECT N'S', approvals.TargetKey, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, approvals.Id, approvals.Attempts, approvals.AvailableAt\n  FROM (\n"
        + SourceApprovalIntents.WaitingSql + "\n) AS approvals\nUNION ALL\n"
        + SourceChangePart("UX_JobProgress_Target_Queued", "q.[State] = 'Queued' AND q.TargetKey IS NOT NULL")
        + "\nUNION ALL\n"
        + SourceChangePart("UX_JobProgress_Target_Running", "q.[State] = 'Running' AND q.TargetKey IS NOT NULL")
        + "\nUNION ALL\n"
        // Дзеркало Quartz: живі рядки без цілі й лейна — пошук за (State, UpdatedAt). Only with the in-memory queue. The id begins with
        // the target and is in the index: the jobs of others are left out before their rows are opened (F431).
        + (inMemory
            ? SourceChangePart(
                "IX_JobProgress_State_UpdatedAt",
                $"q.[State] IN ('Queued', 'Running') AND (q.JobId LIKE N'{SourceChangeLike}' OR q.JobId LIKE N'{DirectChangeLike}')"
                + " AND q.TargetKey IS NULL AND q.Lane IS NULL AND e.Tk IS NOT NULL", inMemory: true) + "\nUNION ALL\n"
            : "")
        + AnyDocumentJobSql(inMemory)

        // Kind K: keys of live project jobs (JobId in the payload column); their payload is read only when the consumer has sources.
        + "\nUNION ALL\nSELECT N'K', keys.TargetKey, keys.[State], keys.JobId, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL\n  FROM (\n"
        + ProjectMonthsJobs.LiveKeysSql + "\n) AS keys WHERE @t IS NOT NULL"

        // Kind I: the unclaimed intents of the same projects as K, by the key of the index; the payload is read as for K. Those of another
        // project cannot name a source, and each would cost the search for the chosen sources.
        + "\nUNION ALL\nSELECT N'I', waiting.DedupKey, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, waiting.Id, waiting.Attempts, waiting.AvailableAt"
        + "\n  FROM (\n" + ProjectRecalcIntents.WaitingOfProjectsSql + "\n) AS waiting WHERE @t IS NOT NULL"
        + "\nUNION ALL\n" + AnyPartSql
        + "\nUNION ALL\nSELECT N'T', NULL, NULL, NULL, @t, CAST(@kind AS int), NULL, NULL, NULL, NULL, NULL, NULL, NULL";

    private static readonly string ExtendedWithSourcesSql = ExtendedSql + "\nUNION ALL\n" + SourcePartsSql + "\nUNION ALL\n" + DocumentLinksSql(inMemory: false);

    private static readonly string InMemoryExtendedWithSourcesSql = InMemoryExtendedSql + "\nUNION ALL\n" + SourcePartsSql + "\nUNION ALL\n" + DocumentLinksSql(inMemory: true);

    /// <inheritdoc />
    public async Task<bool> SourceDataChangedAsync(long documentId, int periodKey, int? sheetDefId, long? sheetCopyId, CancellationToken ct)
        => graph is not null
           && (await new DocumentSourceIssues(db, graph)
                   .ListAsync(documentId, [periodKey], ct, drafts: true, sheet: sheetDefId is { } id ? (id, sheetCopyId) : null)
                   .ConfigureAwait(false)).Count > 0
           // A month no recalculation may write: a refusal that tells to recalculate could not be removed.
           && (await ClosedMonths.OfAsync(periods, documentId, [periodKey], ct).ConfigureAwait(false)).Count == 0;

    /// <summary>What holds the month, without the intents that cannot be read (<see cref="GetPendingReasonAsync"/>).</summary>
    private async Task<CascadePendingReason> FindReasonAsync(long documentId, int periodKey, CancellationToken ct)
    {
        var year = periodKey / 100;
        var documentPrefix = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-");
        _held = null;
        _queueHold = null;
        _asked = (documentId, periodKey);
        _sharedJob = null;

        // Ребра «джерело → споживач» графа (будь-який стан зв'язки) і зв'язки, чиї документні ланки ведуть до каскаду.
        var upstream = await UpstreamAsync(ct).ConfigureAwait(false);

        var links = await SourceFilterAsync(upstream, ct).ConfigureAwait(false);
        var statement = (upstream is null, InMemory) switch
        {
            (true, false) => CascadeSql,
            (true, true) => InMemoryCascadeSql,
            (false, false) => ExtendedSql,
            _ => InMemoryExtendedSql,
        };
        var rows = await ReadRowsAsync(statement, documentId, periodKey, sources: null, links, ct).ConfigureAwait(false);
        RememberUnreadable(documentId, periodKey, rows.FindAll(r => r.Kind == "X"));
        if (await OwnReasonAsync(rows, documentId, documentPrefix, periodKey, ct).ConfigureAwait(false) is var own and not CascadePendingReason.None)
        {
            return own;
        }

        // ✎ hse400-direct-ref P2: проєкт споживача — лише коли рішення від нього залежить (ребро прямого посилання будить лише
        // проєкт джерела): один дрібний запит, лінивий.
        int? consumerProject = null;
        async Task<int> ConsumerProjectAsync()
            => consumerProject ??= await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.ProjectId)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        var self = upstream is null ? null : rows.Find(r => r.Kind == "T" && r.ConsumerTemplateId is not null);
        if (upstream is not null && self is not null && rows.Exists(r => r.Kind == "V"))
        {
            upstream = await WithApprovedMonthsAsync(upstream, self, year, ConsumerProjectAsync, ct).ConfigureAwait(false);
        }

        HashSet<int> templates = upstream is not null && self is not null ? AncestorsOf(upstream, self.ConsumerTemplateId!.Value) : [];
        HashSet<SourceNode>? sources = null;

        // integ-recalc-self-heal: a publish waits, or a document that may be a source has a job, so the sources of the consumer may be about to change.
        if (templates.Count > 0 && rows.Exists(r => r.Kind is "D" or "P" or "W" or "V"))
        {
            sources = await ActualSourcesAsync(upstream!, templates, self!.ConsumerTemplateId!.Value, year, ConsumerProjectAsync, ct)
                .ConfigureAwait(false);
            if (sources.Count > 0 && rows.Exists(r => r.Kind is "W" or "V"))
            {
                // The whole statement again, not only the parts: meanwhile a part may have become a job, and the job a cascade.
                rows = await ReadRowsAsync(
                        InMemory ? InMemoryExtendedWithSourcesSql : ExtendedWithSourcesSql, documentId, periodKey,
                        sources, links, ct)
                    .ConfigureAwait(false);
                if (await OwnReasonAsync(rows, documentId, documentPrefix, periodKey, ct).ConfigureAwait(false) is var later and not CascadePendingReason.None)
                {
                    return later;
                }
            }

            foreach (var source in sources)
            {
                if (HeldByPart(rows, documentId, periodKey, source.DocumentId, source.Year) is var part and not CascadePendingReason.None)
                {
                    return part;
                }
            }
        }

        if (rows.Exists(r => r.Kind == "P")
            && await HeldByPublishAsync(
                    rows, documentId, periodKey, [(documentId, year), .. (sources ?? []).Select(s => (s.DocumentId, s.Year))], ct)
                .ConfigureAwait(false))
        {
            return CascadePendingReason.PublishedMethodology;
        }

        if (upstream is null || self is not { ConsumerTemplateId: { } consumer })
        {
            return CascadePendingReason.None;
        }

        var consumerKind = (PeriodKind)(self.ConsumerPeriodKind ?? 0);

        // Пряма задача впливу джерела до шаблону споживача — її каскад перераховує кожен документ шаблону: рішення без запитів.
        var changes = new List<GateRow>();
        foreach (var row in rows.Where(r => r.Kind == "S"))
        {
            if (DirectSourceChange(upstream, row, consumer, consumerKind, periodKey, out var project)
                && (project is not { } p || p == await ConsumerProjectAsync().ConfigureAwait(false)))
            {
                changes.Add(row);
            }
        }

        if (changes.Count > 0)
        {
            RememberQueueHold(documentId, periodKey, changes);
            return CascadePendingReason.SourceCascade;
        }

        // ✎ Огляд b11 №3 (MEDIUM): через предків — лише СПРАВЖНІ документи-джерела споживача (вибір документа року зв'язки,
        // як у каскаді), лише каскадні зв'язки (Any + RecalculateDependents + читання з документа; ApprovedOnly — ні) і лише
        // роки, що перетинаються шляхом. Шаблонний перелік — дешевий фільтр: без кандидатів запитів більше немає.
        var candidates = rows
            .Where(r => r.Kind == "U"
                ? r.SourceTemplateId is { } t && templates.Contains(t)
                : r.Kind == "S" && SourceChangeReachesTemplates(upstream, templates, r))
            .ToList();
        List<string> projectJobs = templates.Count == 0 ? [] : [.. rows.Where(r => r.Kind == "K").Select(r => r.Payload!)];
        List<long> projectIntents = templates.Count == 0 ? [] : [.. rows.Where(r => r.Kind == "I").Select(r => r.IntentId!.Value)];
        List<GateRow> registryJobs = templates.Count == 0 ? [] : [.. rows.Where(r => r.Kind == "G")];
        if (candidates.Count == 0 && projectJobs.Count == 0 && projectIntents.Count == 0 && registryJobs.Count == 0)
        {
            return CascadePendingReason.None;
        }

        sources ??= await ActualSourcesAsync(upstream, templates, consumer, year, ConsumerProjectAsync, ct).ConfigureAwait(false);
        var pending = candidates.Where(r => ResolvedPends(upstream, sources, r)).ToList();
        if (pending.Count > 0)
        {
            RememberQueueHold(documentId, periodKey, pending);
            return CascadePendingReason.SourceCascade;
        }

        // A source that a job after a change of a registry will recalculate.
        if (await RegistryReachesAsync(registryJobs, [.. sources.Select(s => (s.DocumentId, s.Year))], ct).ConfigureAwait(false))
        {
            return CascadePendingReason.SourceCascade;
        }

        // A source that a job or an intent of its project will queue: the same as a live job of the source document.
        projectJobs.AddRange(registryJobs.Select(r => r.State!));
        if ((projectJobs.Count == 0 && projectIntents.Count == 0) || sources.Count == 0
            || !await ProjectMonthsJobs.NameAnyAsync(db, projectJobs, projectIntents, [.. sources.Select(s => (s.DocumentId, s.Year))], ct).ConfigureAwait(false))
        {
            return CascadePendingReason.None;
        }

        // A document reads the sources of its own project: only the jobs and intents of this project tell whether something runs.
        if (rows.Exists(r => r.Kind == "I" && r.FailedAttempts > 0))
        {
            var project = "project" + (await ConsumerProjectAsync().ConfigureAwait(false)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            RememberQueueHold(documentId, periodKey, [.. rows.Where(r => r.Kind is "K" or "I" && r.TargetKey is { } key && IsOfProject(BareTarget(key), project))]);
        }

        return CascadePendingReason.SourceCascade;
    }

    /// <summary>Sends the statement of the gate.</summary>
    /// <param name="statement">One of the three forms of the statement.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sources">Its chosen source documents, whose jobs and parts are asked for; <c>null</c> - the statement does not ask for them.</param>
    /// <param name="links">Templates that are sources in the graph, and documents a test names as sources (<see cref="SourceFilterAsync"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    private Task<List<GateRow>> ReadRowsAsync(
        string statement, long documentId, int periodKey, IReadOnlyCollection<SourceNode>? sources, (string Templates, string Also) links,
        CancellationToken ct)
    {
        var documentPrefix = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-");
        List<SqlParameter> parameters =
        [
            new("@doc", documentId),
            new("@period", periodKey),
            new("@recalcCode", JobListKinds.RecalculationJobCode),
            new("@formulaCode", JobListKinds.FormulaRecalculationJobCode),
            new("@recalcLike", System.Data.SqlDbType.NVarChar, JobProgress.MaxTargetKeyLength) { Value = QueueKey(documentPrefix) + "%" },
            new("@refreshLike", System.Data.SqlDbType.NVarChar, JobProgress.MaxTargetKeyLength) { Value = DbBackgroundJobScheduler.TargetKeyOf<ISourceRefreshJob>(documentPrefix) + "%" },
            new("@refreshMinutes", (int)(refresh ?? SourceRefreshSettings.Default).MaxHold.TotalMinutes),
            new("@formulaLike", System.Data.SqlDbType.NVarChar, JobProgress.MaxTargetKeyLength) { Value = DbBackgroundJobScheduler.TargetKeyOf<IFormulaRecalculationJob>(documentPrefix) + "formula%" },
            // varchar as the column: with a SQL collation an nvarchar value converts the column, and the forced seek is refused (error 8622).
            new("@partKind", System.Data.SqlDbType.VarChar, RecalcOutboxItem.KindMaxLength) { Value = RecalcIntents.MethodologyDocument },
            new("@publishKind", System.Data.SqlDbType.VarChar, RecalcOutboxItem.KindMaxLength) { Value = RecalcIntents.MethodologyPublished },
            new("@openedKind", System.Data.SqlDbType.VarChar, RecalcOutboxItem.KindMaxLength) { Value = RecalcIntents.OpenedPeriod },
            new("@markKind", System.Data.SqlDbType.VarChar, RecalcOutboxItem.KindMaxLength) { Value = RecalcIntents.RegistryMonthMark },
            new("@partLike", System.Data.SqlDbType.NVarChar, RecalcOutboxItem.DedupKeyMaxLength)
                { Value = PartsOf(documentId, periodKey / 100) + "%" },
            new("@sourceTemplates", System.Data.SqlDbType.NVarChar, -1) { Value = links.Templates },
            new("@also", System.Data.SqlDbType.NVarChar, -1) { Value = links.Also },
            // varchar: the fingerprint is of the bytes of the text.
            new("@nightStart", System.Data.SqlDbType.VarChar, 200) { Value = NightlyRecalculationStart.Parts.Start },
            new("@nightSkipping", System.Data.SqlDbType.VarChar, 200) { Value = NightlyRecalculationStart.Parts.Skipping },
            new("@nightEvery", System.Data.SqlDbType.VarChar, 200) { Value = NightlyRecalculationStart.Parts.Every },
        ];
        if (sources is not null)
        {
            parameters.Add(new("@sourceParts", System.Data.SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(sources.Select(s => PartsOf(s.DocumentId, s.Year) + "%")) });
            parameters.Add(new("@sourceDocuments", System.Data.SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(sources.Select(s => s.DocumentId).Distinct()) });
        }

        return db.Database.SqlQueryRaw<GateRow>(statement, [.. parameters]).ToListAsync(ct);
    }

    /// <summary>What holds the document itself: its live jobs and the parts of a publish that are not jobs yet.</summary>
    /// <remarks>A live job first: while the document is being recalculated, a part that keeps failing is not what to act on.</remarks>
    private async Task<CascadePendingReason> OwnReasonAsync(
        List<GateRow> rows, long documentId, string documentPrefix, int periodKey, CancellationToken ct)
    {
        var year = periodKey / 100;

        // First, because it is the longest and its text says what is going on; the whole year waits, as for the other jobs of the document.
        var refreshed = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"-p{year:D4}");
        if (rows.Exists(r => r.Kind == "H" && r.TargetKey?.Contains(refreshed, StringComparison.Ordinal) == true))
        {
            return CascadePendingReason.SourceRefresh;
        }

        // ✎ Огляд b11/b11-2: будь-яка жива задача перерахунку чи формул документа, що може змінити числа року, — чекає ввесь рік.
        // ✎ b11 (огляд координатора 24.11): причина — для тексту відмови. Каскад залежних документа (`-dependents…`) —
        // це каскад від зміни джерела (D-567); будь-яка інша власна задача (натискання, -auto, прохід читача, формули,
        // SHEETNAME) — власний перерахунок документа.
        var own = rows.Where(r => r.Kind == "M" || (r.Kind == "G" && r.RowDocumentId == documentId) || (r.Kind is "R" or "F" && JobHoldsYear(r.Kind == "F", r.TargetKey, r.Payload, documentId, year))).ToList();
        if (own.Count == 0)
        {
            List<GateRow> registry = [.. rows.Where(r => r.Kind == "G")];
            if (await RegistryReachesAsync(registry, [(documentId, year)], ct).ConfigureAwait(false))
            {
                RememberSharedJob(documentId, periodKey, registry);
                return CascadePendingReason.OwnRecalculation;
            }

            return HeldByPart(rows, documentId, periodKey, documentId, year);
        }

        RememberQueueHold(documentId, periodKey, own);
        RememberSharedJob(documentId, periodKey, own);
        return own.Exists(r => IsDependentsCascade(r, documentPrefix))
            ? CascadePendingReason.SourceCascade
            : CascadePendingReason.OwnRecalculation;
    }

    private static string PartsOf(long documentId, int year) => RecalcIntents.MethodologyDocumentKeyStart(documentId, year);

    /// <summary>Whether the row is a waiting part of a publish for this document and year.</summary>
    private static bool IsPartOf(GateRow row, long documentId, int year)
        => row.Kind == "D" && row.TargetKey is { } key && key.StartsWith(PartsOf(documentId, year), StringComparison.Ordinal);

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

        // Every link reads the year of its consumer, so the chain stays in one year; only a link of the scope "All" may leave it.
        int? onlyYear = bySink.Any(g => g.Any(e => e.Scope.Kind == PeriodScopeKind.All)) ? null : consumerYear;
        var chosen = new Dictionary<(int Edge, int Year), long>(
            ChosenSourcesProbe is not null
                ? await ChosenSourcesProbe(direct, ct).ConfigureAwait(false)
                : direct.Count == 0
                    ? new Dictionary<(int Edge, int Year), long>()
                    : await ChosenDirectAsync(direct, await consumerProject().ConfigureAwait(false), ct, onlyYear).ConfigureAwait(false));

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
        HashSet<int> edgeKeys, int projectId, CancellationToken ct, int? onlyYear = null)
    {
        if (onlyYear is { } year)
        {
            return await ChosenOfYearAsync(edgeKeys, projectId, year, ct).ConfigureAwait(false);
        }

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

    /// <summary>
    /// The same choice for one year, by key: the documents of the source's template from the newest one down, the first that has a table of the
    /// source in the year (as <see cref="DocumentSourceStore.ChosenSourceDocumentAsync"/>). The query over all years reads the instances of every document.
    /// </summary>
    /// <remarks>
    /// A document without a template of its own has the main one of the project. When no document has a table in the year, every one is looked at.
    /// The second list of periods is a key that is not month 1-12 (normally none).
    /// </remarks>
    private async Task<IReadOnlyDictionary<(int Edge, int Year), long>> ChosenOfYearAsync(
        HashSet<int> edgeKeys, int projectId, int year, CancellationToken ct)
    {
        // TOP keeps the question about one document in its place: otherwise the server read the tables of every document first and looked them up
        // in a work table (333 pages for 1,000 documents).
        const string withTable = $"""
            CROSS APPLY (SELECT TOP (1) f.Found FROM (
                    SELECT 1 AS Found
                      FROM OPENJSON(@months) WITH (PeriodKey int '$') AS k
                     INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                           ON i.PeriodKey = k.PeriodKey AND i.DocumentId = d.Id
                     WHERE i.SheetCopyId IS NULL AND {SourceLinks.ReadableTableSql}
                    UNION ALL
                    SELECT 1
                      FROM OPENJSON(@gaps) WITH (Lo int '$[0]', Hi int '$[1]') AS g
                     INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey)))
                           ON i.PeriodKey >= g.Lo AND i.PeriodKey <= g.Hi AND i.DocumentId = d.Id
                     WHERE i.SheetCopyId IS NULL AND {SourceLinks.ReadableTableSql}) AS f) AS has
            """;

        // The own documents of the template, the newest first: the index has the project in its key and the document at its end, so no document is opened
        // and none of another project is read.
        static string Newest(string ofTemplate) => $"""
            SELECT TOP (1) d.Id
              FROM (SELECT TOP (2147483647) named.Id
                      FROM doc.Document AS named WITH (FORCESEEK (IX_Document_Template (TemplateId, ProjectId)))
                     WHERE {ofTemplate} AND named.ProjectId = p.Id
                     ORDER BY named.Id DESC) AS d
                   {withTable}
             ORDER BY d.Id DESC
            """;
        var statement = $"""
            SELECT t.Id AS TemplateId, chosen.Id AS DocumentId
              FROM OPENJSON(@templates) WITH (Id int '$') AS t
             CROSS JOIN (SELECT p.Id, (SELECT v.TemplateId FROM cfg.TemplateVersion AS v WHERE v.Id = p.TemplateVersionId) AS MainTemplateId
                           FROM doc.Project AS p WHERE p.Id = @project AND p.ExcludeFromSources = 0) AS p
             CROSS APPLY (SELECT MAX(x.Id) AS Id
                            FROM (SELECT ({Newest("named.TemplateId = t.Id")}) AS Id
                                  UNION ALL
                                  SELECT ({Newest("p.MainTemplateId = t.Id AND named.TemplateId IS NULL")})) AS x) AS chosen
             WHERE chosen.Id IS NOT NULL
            """;
        var rows = await db.Database.SqlQueryRaw<ChosenRow>(
                statement,
                new SqlParameter("@templates", JsonSerializer.Serialize(edgeKeys.Select(k => -k).Order())),
                new SqlParameter("@project", projectId),
                new SqlParameter("@months", JsonSerializer.Serialize(Enumerable.Range(1, 12).Select(m => (year * 100) + m))),
                new SqlParameter("@gaps", JsonSerializer.Serialize(new[] { new[] { year * 100, year * 100 }, new[] { (year * 100) + 13, (year * 100) + 99 } })))
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => (-r.TemplateId, year), r => r.DocumentId);
    }

    private sealed record ChosenRow(int TemplateId, long DocumentId);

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
            return sources.Any(s => s.DocumentId == document && (rowYears is null || rowYears.Contains(s.Year)))
                   && ReachesApprovedMonth(upstream, document, row.TargetKey);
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
    /// ✎ Огляд b11/b11-2 (A): чи жива задача документа тримає рік <paramref name="year"/>. Тримає КОЖНА
    /// задача перерахунку й формул документа, крім тих, чий рік відомо інший: ціль <c>p{рік}MM…</c>/<c>y{рік}…</c>, задача
    /// формул — комірки чи тіло лише іншого року. Рік невідомий (без цілі й payload, тіло не читається) — тримає.
    /// </summary>
    /// <remarks>The state of the calculation (<c>DocumentCalcStatusStore</c>) names the jobs by the same rule, so the page stops only what the gate stops.</remarks>
    internal static bool JobHoldsYear(bool formulas, string? target, string? payload, long documentId, int year)
    {
        if (formulas)
        {
            return FormulaTouchesYear(payload, year);
        }

        var documentPrefix = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-");
        if (target is { } key && BareTarget(key) is var bare && bare.StartsWith(documentPrefix, StringComparison.Ordinal))
        {
            var rest = bare[documentPrefix.Length..];
            if (rest.Length >= 5 && rest[0] is 'p' or 'y'
                && int.TryParse(rest.AsSpan(1, 4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var targetYear))
            {
                return targetYear == year;
            }
        }

        return PayloadYear(payload) is not { } payloadYear || payloadYear == year;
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
    internal static bool FormulaTouchesYear(string? payload, int year)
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

        if (AutoBindingsProbe is not null)
        {
            return new Upstream(snapshot.TemplateDependencies, [.. await AutoBindingsProbe(ct).ConfigureAwait(false)]);
        }

        var links = await gateCache!.GetAsync(db, ct).ConfigureAwait(false);
        return new Upstream(snapshot.TemplateDependencies, [.. links.Links.Select(b => b.EdgeKey)])
        {
            ApprovedSources = [.. links.ApprovedLinks.Select(b => b.EdgeKey)],
        };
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
        IReadOnlyList<TemplateDependency> Edges, HashSet<int> AutoSources)
    {
        /// <summary>A22: the edges whose readers take approved months only; they hold by <see cref="ApprovedMonths"/>.</summary>
        public HashSet<int> ApprovedSources { get; init; } = [];

        /// <summary>The approved periods of the source documents of <see cref="ApprovedSources"/> (<see cref="WithApprovedMonthsAsync"/>).</summary>
        public ILookup<long, int> ApprovedMonths { get; init; } = Array.Empty<(long, int)>().ToLookup(p => p.Item1, p => p.Item2);
    }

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

    /// <summary>Рядок відповіді воріт.</summary>
    /// <param name="Kind"><c>C</c> — задача каскаду документа; <c>U</c> — ланка джерела; <c>T</c> — шаблон документа.
    /// Intents of a publish: <c>D</c> - part of a document and year, <c>P</c> - not split yet, <c>W</c> - some part waits.</param>
    /// <param name="TargetKey">Ціль.</param>
    /// <param name="State">Стан (<c>Queued</c>/<c>Running</c>).</param>
    /// <param name="Payload">Тіло задачі (<c>R</c>/<c>F</c>; <c>U</c> — лише задачі формул); <c>D</c> - payload of the part.</param>
    /// <param name="ConsumerTemplateId">Шаблон документа за період (<c>T</c>).</param>
    /// <param name="ConsumerPeriodKind">Періодичність проєкту документа (<c>T</c>).</param>
    /// <param name="SourceTemplateId">Шаблон документа ланки (<c>U</c>, документні ланки).</param>
    /// <param name="SourcePeriodKind">Документні ланки (<c>U</c>): 1 — задача формул, 0 — перерахунок.</param>
    /// <param name="RowDocumentId">Документ ланки (<c>U</c>).</param>
    /// <param name="RowYear">Рік перерахунку ланки (<c>U</c>, з payload чи цілі); <c>null</c> — невідомо чи формули.</param>
    /// <param name="IntentId">Intents (<c>D</c>, <c>P</c>): Id.</param>
    /// <param name="FailedAttempts">Intents: attempts that failed.</param>
    /// <param name="AvailableAt">Intents: when the next attempt may start (UTC).</param>
    private sealed record GateRow(
        string Kind, string? TargetKey, string? State, string? Payload, int? ConsumerTemplateId, int? ConsumerPeriodKind,
        int? SourceTemplateId, int? SourcePeriodKind, long? RowDocumentId, int? RowYear, long? IntentId, int? FailedAttempts,
        DateTime? AvailableAt);
}

/// <summary>
/// Розбір цілі задачі впливу: зв'язка <c>source-change-b{зв'язка}-y{рік}[-m{місяць}][-approved]</c> або (✎ hse400-direct-ref
/// P2) пряме посилання <c>src-t{шаблон}-y{рік}[-m{місяць}][-p{проєкт}][-appr]</c>.
/// </summary>
internal static partial class SourceChangeKey
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^src-t(\d+)-y(\d{4})(?:-m(\d{1,2}))?(?:-p(\d+))?(-appr|-noappr)?\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex Pattern();

    /// <summary>Розібрана ціль.</summary>
    /// <param name="EdgeKey">Ключ ребра: від'ємний id шаблону-джерела.</param>
    /// <param name="Year">Рік.</param>
    /// <param name="Month">Місяць; <c>null</c> — увесь рік.</param>
    /// <param name="ProjectId">Проєкт документа-джерела; <c>null</c> — усі.</param>
    /// <param name="Approved">Перекриття «й затверджені»; <c>-noappr</c> (the override was dropped) leaves approved months as they are.</param>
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
            match.Groups[5].Value == "-appr");
        return true;
    }

}
