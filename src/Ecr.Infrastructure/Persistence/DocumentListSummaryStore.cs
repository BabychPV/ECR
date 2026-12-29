using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IDocumentListSummaryStore"/>: один агрегований запит.</summary>
public sealed class DocumentListSummaryStore(
    EcrDbContext db, Microsoft.Extensions.Caching.Memory.IMemoryCache? cache = null, Ecr.Domain.Abstractions.IClock? clock = null,
    StaleCountsEpoch? epoch = null, Microsoft.Extensions.Logging.ILogger<DocumentListSummaryStore>? log = null,
    IServiceScopeFactory? scopeFactory = null, IDependencyGraphProvider? graph = null, DocumentDependencies.FormulaMentionCache? mentions = null,
    IRowExclusion? exclusion = null)
    : IDocumentListSummaryStore
{
    /// <summary>Стеля карти періоду; у тестах зменшується, щоб довести деградацію без 200 тис. документів.</summary>
    internal int StaleMapMaxDocuments { get; init; } = StaleResultsMapCache.DefaultMaxDocuments;

    /// <summary>Життя запису лічильників застарілих результатів (страховка до епохи й для інших вузлів API).</summary>
    public static readonly TimeSpan StaleCountsTtl = StaleResultsMapCache.Ttl;

    /// <summary>
    /// ✎ B2 L1 (знахідка 14): підставляє SQL-вигляд правила <see cref="PeriodSheetScope"/> у запит смуги на місце позначок
    /// <c>@@PSS_STATE_MONTH@@</c> (період — змінна <c>@pssPeriod</c>) і <c>@@PSS_STATE_YEAR@@</c> (період — колонка
    /// <c>p.PeriodKey</c>). Текст правила — без фігурних дужок, тож шаблон <see cref="FormattableString"/> і його
    /// параметри лишаються цілими.
    /// </summary>
    private static FormattableString WithSheetRule(FormattableString query)
    {
        var format = query.Format
            .Replace("@@PSS_VER_MONTH@@", PeriodSheetScope.SqlMonthVersionTableOfProjects("@pssPeriod", "@pssProjects"), StringComparison.Ordinal)
            .Replace("@@PSS_VER_YEAR@@", PeriodSheetScope.SqlYearVersionTable("@pssFrom", "@pssTo", "@pssProjects"), StringComparison.Ordinal)
            .Replace("@@PSS_STATE_MONTH@@", PeriodSheetScope.SqlStateSheetDefIdMonthTable("s", "d"), StringComparison.Ordinal)
            .Replace("@@PSS_STATE_YEAR@@", PeriodSheetScope.SqlStateSheetDefIdYearTable("s", "d", "p.PeriodKey"), StringComparison.Ordinal);
        return FormattableStringFactory.Create(format, query.GetArguments());
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Сирий SQL, а не LINQ: стан документа — агрегат по аркушах, а лічильник
    /// — агрегат по цих агрегатах; SQL Server не дає агрегувати вираз із
    /// підзапитом, тож потрібна похідна таблиця, якої LINQ тут надійно не дає.
    ///
    /// ⚠ Аркуш складу БЕЗ рядка <c>wf.ApprovalState</c> — чернетка: рядок стану
    /// з'являється лише з першим поданням (<c>S-17</c>). Статуси — значення
    /// <c>DocumentStatus</c>: 0 Draft, 1 Submitted, 2 Approved, 3 Rejected.
    ///
    /// ⚠ <c>PeriodKey</c> стоїть у предикаті обох партиційованих таблиць
    /// (урок <c>WR-05</c>).
    /// </remarks>
    public async Task<DocumentListSummaryResponse> SummarizeAsync(
        int? projectId, int periodKey, IReadOnlyCollection<int>? visibleProjectIds,
        SummaryRestrictions? restrictions, int? currentUserId, CancellationToken ct)
    {
        // ⛔ Схований від читача аркуш не вносить стан (LEFT JOIN нижче його не бачить), а документ
        // проєкту зі звуженням не потрапляє у «З зауваженнями»: збережений підсумок перевірки —
        // по ВСЬОМУ документу, тож рахувати по ньому значить розкрити помилки схованого.

        // Фільтр за проєктом і межа грантів зводяться в ОДИН перелік: сирий
        // запит не вміє «параметр або NULL» без явного типу параметра.
        IEnumerable<int>? allowed = visibleProjectIds;
        if (projectId is { } single)
        {
            allowed = allowed is null ? [single] : allowed.Where(id => id == single);
        }

        var restrict = allowed is null ? 0 : 1;
        IReadOnlyCollection<int>? issueProjects = allowed is null
            ? null
            : [.. allowed.Union((restrictions?.OwnedProjects ?? []).Where(id => projectId is null || id == projectId))];
        var (lists, limited) = Lists(allowed, restrictions);

        // ✎ D-444 (AN-131): документи учасника — ДОДАТКОВО до проєктів (поза забороненими й у межах фільтра проєкту),
        // кожен зі СВОЇМИ схованими аркушами. Без учасника — порожні масиви: та сама кількість запитів.
        // ✎ P45 (борг D-446): «З зауваженнями» для документа-надання — за ВЛАСНИМИ межами (рядок переліку показує
        // `errorCount` лише без схованої таблиці, колонки чи аркуша складу); решта документів — за правилом проєкту.
        var participants = restrictions?.Participants;
        var participantProject = projectId ?? 0;

        // ✎ P-1129-ACCESS (3a): власні документи читача в проєктах режиму власника — як «повний» проєкт, але лише свої.
        // Без них (Legacy) — порожній масив: та сама кількість запитів і ті самі рядки.
        var ownedReader = currentUserId ?? 0;
        var rsReader = restrictions?.RoleScope?.ReaderUserId ?? 0;

        // ✎ B147 (B75): документ, чия версія шаблону за період — без подання й затвердження, має ВЛАСНИЙ стан
        // «без погодження»: у п'ять плиток стану й у лічильники аркушів не входить (старі стани після переносу версії
        // не діють), рахується в `NoApproval`. Ключі — `WorkflowNoneScope` (одне правило з фільтром і рядком переліку);
        // у цьому запиті — лише приєднання готових ключів, без функції версії на рядок.
        var noneJson = (await WorkflowNoneScope.ForPeriodAsync(db, periodKey, ct).ConfigureAwait(false)).Json;

        // fx-doc-list-year-issue-counts: which documents have issues — the same source as the number in the list row. The reader's
        // limits are applied to them in the query below.
        var issuesJson = await DocumentIssueCounts
            .WithIssuesJsonAsync(
                db, exclusion, graph is null ? null : new DocumentSourceNotes(db, graph, mentions), issueProjects, participants?.DocumentIds ?? [], IssueMonths.Month(periodKey), ct).ConfigureAwait(false);

        // ⚠ Без композиції (ToListAsync, не SingleAsync): пакет із табличними змінними підзапитом бути не може.
        var row = (await db.Database
            .SqlQuery<SummaryRow>(WithSheetRule($"""
                -- b25: сховане — у табличні змінні з ключем: OPENJSON у корельованій перевірці розбирався на КОЖЕН рядок складу
                -- (виконавець із 200 документами — 11 с на смугу).
                SET NOCOUNT ON;
                DECLARE @pssPeriod int = {periodKey};   -- B2 L1: період для правила аркуша версії періоду (PeriodSheetScope)
                -- F330: everything the reader's limits are made of, in one table with a key, k as in `Lists`. A table variable for each list was
                -- twelve of them, and most of the time of the strip went into making them. JSON is never read in the condition of a row.
                -- A look-up names the whole key, unused parts too: only then the server knows that at most one row answers.
                DECLARE @list TABLE (k tinyint NOT NULL, a bigint NOT NULL, b int NOT NULL, m int NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL,
                                     PRIMARY KEY (k, a, b, m, c));
                INSERT INTO @list (k, a, b, m, c)
                SELECT DISTINCT l.k, ISNULL(l.a, 0), ISNULL(l.b, 0), 0, ISNULL(l.c, N'') COLLATE DATABASE_DEFAULT
                FROM OPENJSON({lists}) WITH (k tinyint '$.K', a bigint '$.A', b int '$.B', c nvarchar(200) '$.C') l
                UNION ALL
                SELECT 8, CAST(wi.value AS bigint), 0, 0, N'' FROM OPENJSON({issuesJson}) wi;
                -- Hidden sheets apart: asked for every sheet, and most readers have none. The server must see the table empty: from the common one it
                -- expects nearly no sheet to be left, and then goes through all approvals for each cell.
                DECLARE @hidden TABLE (k tinyint NOT NULL, a bigint NOT NULL, b int NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (k, a, b, c));
                INSERT INTO @hidden (k, a, b, c) SELECT k, a, b, c FROM @list WHERE k IN (10, 11);
                -- F330: only the projects the documents below can be of, as for a year: a small project does not pay for the others.
                DECLARE @pssProjects TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @pssProjects (v)
                SELECT CAST(a AS int) FROM @list WHERE k = 1
                UNION SELECT CAST(a AS int) FROM @list WHERE k = 2
                UNION SELECT dp.ProjectId FROM @list pdp JOIN doc.Document dp ON dp.Id = pdp.a WHERE pdp.k = 6
                UNION SELECT pra.Id FROM doc.Project pra WHERE {restrict} = 0;
                -- perf-live-doc96: версія періоду — раз на пару (проєкт, шаблон), а не функцією на кожну пару «рядок складу × аркуш».
                @@PSS_VER_MONTH@@
                SELECT
                    COALESCE(SUM(CASE WHEN x.IsNone = 0 AND x.Rejected = 0 AND x.Submitted = 0 AND x.Approved = 0 THEN 1 ELSE 0 END), 0) AS Draft,
                    COALESCE(SUM(CASE WHEN x.IsNone = 0 AND x.Rejected = 0 AND x.Draft > 0 AND x.Submitted + x.Approved > 0 THEN 1 ELSE 0 END), 0) AS PartlySubmitted,
                    COALESCE(SUM(CASE WHEN x.IsNone = 0 AND x.Rejected = 0 AND x.Draft = 0 AND x.Submitted > 0 THEN 1 ELSE 0 END), 0) AS Submitted,
                    COALESCE(SUM(CASE WHEN x.IsNone = 0 AND x.Sheets > 0 AND x.Approved = x.Sheets THEN 1 ELSE 0 END), 0) AS Approved,
                    COALESCE(SUM(CASE WHEN x.IsNone = 0 AND x.Rejected > 0 THEN 1 ELSE 0 END), 0) AS Rejected,
                    COALESCE(SUM(x.HasIssues), 0) AS WithIssues,
                    COALESCE(SUM(CASE WHEN x.IsNone = 0 THEN x.Approved ELSE 0 END), 0) AS SheetsApproved,
                    COALESCE(SUM(CASE WHEN x.IsNone = 0 THEN x.Sheets ELSE 0 END), 0) AS SheetsTotal,
                    COALESCE(SUM(x.IsNone), 0) AS NoApproval
                FROM (
                    SELECT d.Id,
                           CASE WHEN nk.p IS NULL THEN 0 ELSE 1 END AS IsNone,
                           COUNT(s.SheetDefId) AS Sheets,
                           COALESCE(SUM(CASE WHEN s.SheetDefId IS NOT NULL AND COALESCE(a.Status, 0) = 0 THEN 1 ELSE 0 END), 0) AS Draft,
                           COALESCE(SUM(CASE WHEN a.Status = 1 THEN 1 ELSE 0 END), 0) AS Submitted,
                           COALESCE(SUM(CASE WHEN a.Status = 2 THEN 1 ELSE 0 END), 0) AS Approved,
                           COALESCE(SUM(CASE WHEN a.Status = 3 THEN 1 ELSE 0 END), 0) AS Rejected,
                           CASE WHEN d.Id IN (SELECT a FROM @list WHERE k = 8 AND b = 0 AND m = 0 AND c = N'')
                              AND ((d.Id NOT IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 6 AND b = 0 AND m = 0 AND c = N'')
                                    AND NOT EXISTS (SELECT 1 FROM @list n WHERE {limited} = 1 AND n.k = 9 AND n.a = d.ProjectId AND n.b = ISNULL(d.TemplateId, -1) AND n.m = 0 AND n.c = N'')
                                    AND ({restrict} = 0
                                         OR d.ProjectId IN (SELECT a FROM @list WHERE k = 1 AND b = 0 AND m = 0 AND c = N'')
                                         OR (d.CreatedByUserId = {ownedReader}
                                             AND d.ProjectId IN (SELECT a FROM @list WHERE k = 2 AND b = 0 AND m = 0 AND c = N''))))
                                   OR (d.Id IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 7 AND b = 0 AND m = 0 AND c = N'')
                                       AND NOT EXISTS (SELECT 1
                                                       FROM doc.DocumentSheet si
                                                       JOIN cfg.SheetDef sdi ON sdi.Id = si.SheetDefId
                                                       JOIN @hidden hi
                                                         ON hi.k = 11 AND hi.a = d.Id AND hi.b = 0 AND hi.c = sdi.Code COLLATE DATABASE_DEFAULT
                                                       WHERE si.DocumentId = d.Id AND si.IsIncluded = 1)))
                                THEN 1 ELSE 0 END AS HasIssues
                    FROM @pssProjects pj   -- from the asked projects, not from all documents: the OR below is no way into an index
                    JOIN doc.Document d ON d.ProjectId = pj.v
                    LEFT JOIN OPENJSON({noneJson}) WITH (p int '$.p', t int '$.t') nk   -- B147: документ без погодження (ключі — лише цього періоду)
                      ON nk.p = d.ProjectId
                     AND (nk.t = d.TemplateId OR (nk.t IS NULL AND d.TemplateId IS NULL))
                    LEFT JOIN doc.DocumentSheet s
                      ON s.DocumentId = d.Id AND s.IsIncluded = 1
                     AND @@PSS_STATE_MONTH@@ IS NOT NULL   -- B2 L1: аркуш є у версії періоду (інакше рядок у періоді не рахується)
                     AND NOT EXISTS (SELECT 1
                                     FROM cfg.SheetDef sd
                                     JOIN @hidden h
                                       ON h.k = 10 AND h.a = d.ProjectId AND h.b = ISNULL(d.TemplateId, -1) AND h.c = sd.Code COLLATE DATABASE_DEFAULT
                                     WHERE sd.Id = s.SheetDefId)
                     AND NOT EXISTS (SELECT 1
                                     FROM cfg.SheetDef sdp
                                     JOIN @hidden hp
                                       ON hp.k = 11 AND hp.a = d.Id AND hp.b = 0 AND hp.c = sdp.Code COLLATE DATABASE_DEFAULT
                                     WHERE sdp.Id = s.SheetDefId)
                    LEFT JOIN wf.ApprovalState a
                      ON a.DocumentId = s.DocumentId AND a.SheetDefId = @@PSS_STATE_MONTH@@ AND a.PeriodKey = {periodKey}
                     AND (a.SheetCopyId = s.Id OR (a.SheetCopyId IS NULL AND s.CopyOfId IS NULL))
                    WHERE ({restrict} = 0
                       OR d.ProjectId IN (SELECT a FROM @list WHERE k = 1 AND b = 0 AND m = 0 AND c = N'')
                       OR (d.CreatedByUserId = {ownedReader}
                           AND d.ProjectId IN (SELECT a FROM @list WHERE k = 2 AND b = 0 AND m = 0 AND c = N''))
                       OR (d.Id IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 6 AND b = 0 AND m = 0 AND c = N'')
                           AND ({participantProject} = 0 OR d.ProjectId = {participantProject})
                           AND d.ProjectId NOT IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 3 AND b = 0 AND m = 0 AND c = N'')))
                      -- ✎ P-1201-LIMITS (R3): чужий документ проєкту звуженої ролі — лише з аркушем області в складі (`DocumentRoleScopeQuery`).
                      AND (d.ProjectId NOT IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 4 AND b = 0 AND m = 0 AND c = N'')
                           OR (d.CreatedByUserId = {rsReader} AND d.ProjectId IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 5 AND b = 0 AND m = 0 AND c = N''))
                           OR d.Id IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 6 AND b = 0 AND m = 0 AND c = N'')
                           OR EXISTS (SELECT 1
                                      FROM doc.DocumentSheet rs
                                      JOIN cfg.SheetDef rsd ON rsd.Id = rs.SheetDefId AND rsd.IsDeleted = 0
                                      JOIN @list rk
                                        ON rk.k = 12 AND rk.a = d.ProjectId AND (rk.b = 1 OR rk.c = rsd.Code COLLATE DATABASE_DEFAULT)
                                      WHERE rs.DocumentId = d.Id AND rs.IsIncluded = 1))
                    GROUP BY d.Id, d.ProjectId, d.TemplateId, d.CreatedByUserId, nk.p
                ) x
                """))
            .ToListAsync(ct)
            .ConfigureAwait(false))
            .Single();

        // Застарілі результати - ОКРЕМИЙ запит (великий агрегат вище не чіпаємо): той самий предикат, що дає
        // позначку й фільтр у переліку (`StaleResultsQuery`), по тих самих документах, які читач бачить.
        // ⛔ Проєкти зі звуженням не рахуються - як `WithIssues`.
        // ✎ D-446: документи-надання — лише видимі учасникові цілком (`ParticipantSummaryScope.WholeDocumentIds`).
        var (staleCount, staleMine) = await StaleCountsAsync(
            projectId, periodKey, year: null, allowed?.ToArray(), restrictions, currentUserId, ct).ConfigureAwait(false);

        return new DocumentListSummaryResponse(
            row.Draft, row.Submitted, row.Approved, row.Rejected, row.WithIssues,
            row.SheetsApproved, row.SheetsTotal, staleCount, staleMine, row.PartlySubmitted, row.NoApproval);
    }

    /// <summary>
    /// <c>staleResultsCount</c> / <c>staleResultsMineCount</c>: кількість ВИДИМИХ читачеві документів у карті
    /// застарілості періоду (<see cref="StaleResultsMapCache"/>).
    /// </summary>
    /// <remarks>
    /// LP-45 (етап 2): кешується КАРТА періоду (ідентифікатори й моменти, без видимості), а лічильник щоразу рахується
    /// коротким запитом по <c>doc.Document</c> з межею грантів і звуженням читача. Тому: різні читачі не діляться
    /// ЧИСЛОМ (воно не кешується), створення, видалення й перенесення документа між проєктами видно одразу, а
    /// проєкти зі звуженням, як і раніше, не рахуються (<c>!narrowed.Contains</c>).
    /// Інвалідація карти й межі — у <see cref="StaleResultsMapCache"/>.
    ///
    /// ✎ g4 (координатор 08.11): за РІК (<paramref name="year"/>, <paramref name="periodKey"/> = <c>null</c>) — документи,
    /// застарілі хоч в одному періоді року (об'єднання місячних карт, <see cref="StaleResultsYear"/>), серед видимих
    /// документів проєктів із періодом у році (та сама межа, що й решта зведення року і перелік, <c>WhereProjectYear</c>).
    /// </remarks>
    private async Task<(int All, int Mine)> StaleCountsAsync(
        int? projectId, int? periodKey, int? year, int[]? scope, SummaryRestrictions? restrictions, int? currentUserId,
        CancellationToken ct)
    {
        int[] yearKeys = [];
        if (periodKey is null)
        {
            yearKeys = await StaleResultsYear.PeriodKeysAsync(db, year!.Value, projectId, ct).ConfigureAwait(false);
            if (yearKeys.Length == 0)
            {
                // Жодного актуального прогону в році — застарілих немає, без подальших запитів.
                return (0, 0);
            }
        }

        // Зрізи «проєкт × шаблон» зі звуженням (той самий ключ, що в переліку — `DocumentStore.SliceKey`).
        var narrowed = restrictions?.NarrowedSlices.Select(s => DocumentStore.SliceKey(s.ProjectId, s.TemplateId)).ToArray() ?? [];

        var visible = db.Documents
            .AsNoTracking()
            .Where(d => scope == null || scope.Contains(d.ProjectId));

        // ✎ P-1129-ACCESS (3a): власні документи читача в проєктах режиму власника — до «повних» проєктів (Legacy — без змін).
        var ownedProjects = restrictions?.OwnedProjects?.ToArray() ?? [];
        var ownedReader = currentUserId ?? 0;
        if (ownedProjects.Length > 0)
        {
            visible = db.Documents
                .AsNoTracking()
                .Where(d => scope == null || scope.Contains(d.ProjectId)
                            || (ownedProjects.Contains(d.ProjectId) && d.CreatedByUserId == ownedReader));
        }

        // ✎ D-446: документи-надання, видимі учасникові ЦІЛКОМ, — додатково (поза забороненими проєктами, у межах фільтра
        // проєкту); проєкти зі звуженням виключаються і тут — рівно так, як фільтр `resultsStale` переліку.
        var whole = restrictions?.Participants?.WholeDocumentIds?.ToArray() ?? [];
        if (whole.Length > 0)
        {
            var denied = restrictions!.Participants!.DeniedProjectIds.ToArray();
            visible = db.Documents
                .AsNoTracking()
                .Where(d => (scope == null || scope.Contains(d.ProjectId))
                            || (ownedProjects.Contains(d.ProjectId) && d.CreatedByUserId == ownedReader)
                            || (whole.Contains(d.Id) && !denied.Contains(d.ProjectId)
                                && (projectId == null || d.ProjectId == projectId)));
        }

        if (narrowed.Length > 0)
        {
            visible = visible.Where(d => !narrowed.Contains((long)d.ProjectId * DocumentStore.SliceFactor + (d.TemplateId ?? 0)));
        }

        // ✎ P-1201-LIMITS (R3): та сама межа звуженої ролі, що в переліку й агрегаті вище (документ-надання — поза нею).
        visible = DocumentRoleScopeQuery.Apply(
            db, visible, restrictions?.RoleScope, whole.Length > 0 ? whole : null);

        if (periodKey is null)
        {
            var from = year!.Value * 100;
            var to = (year.Value + 1) * 100;
            visible = visible.Where(d => db.Periods.Any(p => p.ProjectId == d.ProjectId
                                                             && p.PeriodKeyValue > from && p.PeriodKeyValue < to));
        }

        var mapCache = new StaleResultsMapCache(db, cache, clock, epoch, log, StaleMapMaxDocuments, scopeFactory);
        IReadOnlyList<int?> authors = currentUserId is { } me ? [null, me] : [null];
        var maps = periodKey is { } monthKey
            ? await mapCache.GetAsync(monthKey, authors, ct).ConfigureAwait(false)
            : await StaleResultsYear.GetAsync(mapCache, yearKeys, authors, ct).ConfigureAwait(false);

        IQueryable<long> StaleIds(int? byUserId)
            => periodKey is { } key
                ? StaleResultsQuery.Documents(db, key, byUserId).Select(r => r.DocumentId)
                : StaleResultsYear.Documents(db, yearKeys, byUserId);

        // Карта переповнена (понад стелю): прямий запит, як було (1885c2c77) - без кешу.
        if (maps.Any(m => m is null))
        {
            var stale = StaleIds(null);
            var directAll = await visible.CountAsync(d => stale.Contains(d.Id), ct).ConfigureAwait(false);

            var directMine = 0;
            if (currentUserId is { } user && directAll > 0)
            {
                var mineIds = StaleIds(user);
                directMine = await visible.CountAsync(d => mineIds.Contains(d.Id), ct).ConfigureAwait(false);
            }

            return (directAll, directMine);
        }

        var allIds = maps[0]!.Keys.ToArray();
        var all = allIds.Length == 0
            ? 0
            : await visible.CountAsync(d => allIds.Contains(d.Id), ct).ConfigureAwait(false);

        var mine = 0;
        if (maps.Count > 1 && all > 0)
        {
            var mineIds = maps[1]!.Keys.ToArray();
            if (mineIds.Length > 0)
            {
                mine = await visible.CountAsync(d => mineIds.Contains(d.Id), ct).ConfigureAwait(false);
            }
        }
        return (all, mine);
    }
    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Правило року — те саме, що <c>DocumentStore.WhereYearState</c> (фільтр стану переліку за рік): клітинка —
    /// «видимий аркуш складу × РОЗПОЧАТИЙ період проєкту в році» (<c>doc.Period.State &lt;&gt; 0</c>, не <c>Scheduled</c>),
    /// її стан — рядок <c>wf.ApprovalState</c> за цей період (немає рядка — чернетка). Документ: хоч одна клітинка
    /// повернута — <c>Rejected</c>; жодна не подана/затверджена — <c>Draft</c>; є і подана/затверджена, і неподана —
    /// <c>PartlySubmitted</c>; неподаних немає, хоч одна лише подана — <c>Submitted</c>; усі затверджені —
    /// <c>Approved</c>. Отже ті самі CASE, що й за місяць, лише над клітинками замість аркушів. Видимість (гранти,
    /// сховані аркуші, документи-надання) — ті самі предикати, що й у <see cref="SummarizeAsync"/>.
    ///
    /// «З зауваженнями» — документ, у якого за рік є хоч одне зауваження (<see cref="DocumentIssueCounts"/>: те саме число, що в
    /// рядку переліку; та сама межа звуження, що за місяць). <c>SheetsApproved</c>/<c>SheetsTotal</c> — клітинки.
    /// ✎ g4 (координатор 08.11): <c>StaleResultsCount</c>/<c>StaleResultsMineCount</c> — видимі документи (проєкт має
    /// період у році), застарілі хоч в одному періоді року: те саме число, що дає фільтр <c>resultsStale=true</c> переліку
    /// за рік. Окремими запитами (<c>StaleCountsAsync</c>), як і за місяць; жодного актуального прогону в році — один
    /// запит періодів і нулі.
    ///
    /// ⚠ Межі року стоять у предикаті <c>wf.ApprovalState</c> (партиції, урок <c>WR-05</c>).
    /// </remarks>
    public async Task<DocumentListSummaryResponse> SummarizeYearAsync(
        int? projectId, int year, IReadOnlyCollection<int>? visibleProjectIds,
        SummaryRestrictions? restrictions, int? currentUserId, CancellationToken ct)
    {
        var from = year * 100;
        var to = (year + 1) * 100;

        IEnumerable<int>? allowed = visibleProjectIds;
        if (projectId is { } single)
        {
            allowed = allowed is null ? [single] : allowed.Where(id => id == single);
        }

        var restrict = allowed is null ? 0 : 1;
        IReadOnlyCollection<int>? issueProjects = allowed is null
            ? null
            : [.. allowed.Union((restrictions?.OwnedProjects ?? []).Where(id => projectId is null || id == projectId))];
        var (lists, limited) = Lists(allowed, restrictions);

        var participants = restrictions?.Participants;
        var participantProject = projectId ?? 0;

        // ✎ P-1129-ACCESS (3a): власні документи читача в проєктах режиму власника — як «повний» проєкт, але лише свої.
        // Без них (Legacy) — порожній масив: та сама кількість запитів і ті самі рядки.
        var ownedReader = currentUserId ?? 0;
        var rsReader = restrictions?.RoleScope?.ReaderUserId ?? 0;

        // ✎ B147 (B75): рік — ПО ПЕРІОДАХ. Клітинки періоду, де версія документа без подання й затвердження, у правило
        // п'яти станів не входять (версія може змінитися посеред року: місяці з погодженням рахуються як завжди).
        // Документ, у якого ВСІ розпочаті періоди року без погодження (і хоч один розпочатий є), — «без погодження»:
        // поза п'ятьма плитками, у `NoApproval`. Те саме правило — `DocumentStore.WhereYearState`.
        // ⚠ Такий документ клітинок не має зовсім, тож із п'яти плиток потрапив би лише в «чернетки» (жодної поданої
        // клітинки) — саме там і стоїть `x.IsNone = 0`; решта чотири без клітинок його не рахують і так.
        var none = await WorkflowNoneScope.ForYearAsync(db, year, ct).ConfigureAwait(false);
        var noneJson = none.Json;
        var anyNone = none.IsEmpty ? 0 : 1;   // Asked for every cell: without such a month the look-up is left out.
        var issuesJson = await DocumentIssueCounts
            .WithIssuesJsonAsync(
                db, exclusion, graph is null ? null : new DocumentSourceNotes(db, graph, mentions), issueProjects, participants?.DocumentIds ?? [], IssueMonths.Year(year), ct).ConfigureAwait(false);

        // ⚠ Без композиції (ToListAsync, не SingleAsync): пакет із табличними змінними підзапитом бути не може.
        var row = (await db.Database
            .SqlQuery<SummaryRow>(WithSheetRule($"""
                -- b25: сховане — у табличні змінні з ключем: OPENJSON у корельованій перевірці розбирався на КОЖЕН рядок складу
                -- (виконавець із 200 документами — 11 с на смугу).
                SET NOCOUNT ON;
                -- F330: everything the reader's limits are made of, in one table with a key, k as in `Lists`. A table variable for each list was
                -- twelve of them, and most of the time of the strip went into making them. JSON is never read in the condition of a row.
                -- A look-up names the whole key, unused parts too: only then the server knows that at most one row answers.
                DECLARE @list TABLE (k tinyint NOT NULL, a bigint NOT NULL, b int NOT NULL, m int NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL,
                                     PRIMARY KEY (k, a, b, m, c));
                INSERT INTO @list (k, a, b, m, c)
                SELECT DISTINCT l.k, ISNULL(l.a, 0), ISNULL(l.b, 0), 0, ISNULL(l.c, N'') COLLATE DATABASE_DEFAULT
                FROM OPENJSON({lists}) WITH (k tinyint '$.K', a bigint '$.A', b int '$.B', c nvarchar(200) '$.C') l
                UNION ALL
                SELECT 8, CAST(wi.value AS bigint), 0, 0, N'' FROM OPENJSON({issuesJson}) wi
                UNION ALL
                SELECT DISTINCT 13, n.p, ISNULL(n.t, -1), ISNULL(n.k, 0), N''
                FROM OPENJSON({noneJson}) WITH (p int '$.p', t int '$.t', k int '$.k') n;
                -- Hidden sheets apart: asked for every sheet, and most readers have none. The server must see the table empty: from the common one it
                -- expects nearly no sheet to be left, and then goes through all approvals for each cell.
                DECLARE @hidden TABLE (k tinyint NOT NULL, a bigint NOT NULL, b int NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (k, a, b, c));
                INSERT INTO @hidden (k, a, b, c) SELECT k, a, b, c FROM @list WHERE k IN (10, 11);
                -- perf-live-doc96: версія КОЖНОГО періоду року — раз на пару (проєкт, шаблон), а не функцією на кожну клітинку.
                -- F304: only for the projects the documents below can be of; a small project does not pay for the others.
                DECLARE @pssProjects TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @pssProjects (v)
                SELECT CAST(a AS int) FROM @list WHERE k = 1
                UNION SELECT CAST(a AS int) FROM @list WHERE k = 2
                UNION SELECT dp.ProjectId FROM @list pdp JOIN doc.Document dp ON dp.Id = pdp.a WHERE pdp.k = 6
                UNION SELECT pra.Id FROM doc.Project pra WHERE {restrict} = 0;
                DECLARE @pssFrom int = {from};
                DECLARE @pssTo int = {to};
                @@PSS_VER_YEAR@@
                SELECT
                    COALESCE(SUM(CASE WHEN x.IsNone = 0 AND x.Rejected = 0 AND x.Submitted = 0 AND x.Approved = 0 THEN 1 ELSE 0 END), 0) AS Draft,
                    COALESCE(SUM(CASE WHEN x.Rejected = 0 AND x.Draft > 0 AND x.Submitted + x.Approved > 0 THEN 1 ELSE 0 END), 0) AS PartlySubmitted,
                    COALESCE(SUM(CASE WHEN x.Rejected = 0 AND x.Draft = 0 AND x.Submitted > 0 THEN 1 ELSE 0 END), 0) AS Submitted,
                    COALESCE(SUM(CASE WHEN x.Cells > 0 AND x.Approved = x.Cells THEN 1 ELSE 0 END), 0) AS Approved,
                    COALESCE(SUM(CASE WHEN x.Rejected > 0 THEN 1 ELSE 0 END), 0) AS Rejected,
                    COALESCE(SUM(x.HasIssues), 0) AS WithIssues,
                    COALESCE(SUM(x.Approved), 0) AS SheetsApproved,
                    COALESCE(SUM(x.Cells), 0) AS SheetsTotal,
                    COALESCE(SUM(x.IsNone), 0) AS NoApproval
                FROM (
                    SELECT d.Id,
                           CASE WHEN EXISTS (SELECT 1 FROM doc.Period ps
                                             WHERE ps.ProjectId = d.ProjectId AND ps.PeriodKey > {from} AND ps.PeriodKey < {to} AND ps.State <> 0)
                                 AND NOT EXISTS (SELECT 1 FROM doc.Period pl
                                                 WHERE pl.ProjectId = d.ProjectId AND pl.PeriodKey > {from} AND pl.PeriodKey < {to} AND pl.State <> 0
                                                   AND NOT EXISTS (SELECT 1
                                                                   FROM @list nl
                                                                   WHERE {anyNone} = 1 AND nl.k = 13 AND nl.a = d.ProjectId AND nl.m = pl.PeriodKey
                                                                     AND nl.b = ISNULL(d.TemplateId, -1) AND nl.c = N''))
                                THEN 1 ELSE 0 END AS IsNone,
                           COUNT(p.PeriodKey) AS Cells,
                           COALESCE(SUM(CASE WHEN p.PeriodKey IS NOT NULL AND COALESCE(a.Status, 0) = 0 THEN 1 ELSE 0 END), 0) AS Draft,
                           COALESCE(SUM(CASE WHEN a.Status = 1 THEN 1 ELSE 0 END), 0) AS Submitted,
                           COALESCE(SUM(CASE WHEN a.Status = 2 THEN 1 ELSE 0 END), 0) AS Approved,
                           COALESCE(SUM(CASE WHEN a.Status = 3 THEN 1 ELSE 0 END), 0) AS Rejected,
                           CASE WHEN d.Id IN (SELECT a FROM @list WHERE k = 8 AND b = 0 AND m = 0 AND c = N'')
                                 AND ((d.Id NOT IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 6 AND b = 0 AND m = 0 AND c = N'')
                                       AND NOT EXISTS (SELECT 1 FROM @list n WHERE {limited} = 1 AND n.k = 9 AND n.a = d.ProjectId AND n.b = ISNULL(d.TemplateId, -1) AND n.m = 0 AND n.c = N'')
                                       AND ({restrict} = 0
                                            OR d.ProjectId IN (SELECT a FROM @list WHERE k = 1 AND b = 0 AND m = 0 AND c = N'')
                                         OR (d.CreatedByUserId = {ownedReader}
                                             AND d.ProjectId IN (SELECT a FROM @list WHERE k = 2 AND b = 0 AND m = 0 AND c = N''))))
                                      OR (d.Id IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 7 AND b = 0 AND m = 0 AND c = N'')
                                          AND NOT EXISTS (SELECT 1
                                                          FROM doc.DocumentSheet si
                                                          JOIN cfg.SheetDef sdi ON sdi.Id = si.SheetDefId
                                                          JOIN @hidden hi
                                                            ON hi.k = 11 AND hi.a = d.Id AND hi.b = 0 AND hi.c = sdi.Code COLLATE DATABASE_DEFAULT
                                                          WHERE si.DocumentId = d.Id AND si.IsIncluded = 1)))
                                THEN 1 ELSE 0 END AS HasIssues
                    FROM @pssProjects pj   -- F304: from the asked projects, not from all documents: the OR below is no way into an index
                    JOIN doc.Document d ON d.ProjectId = pj.v
                    LEFT JOIN doc.DocumentSheet s WITH (FORCESEEK)   -- F304: else the sheets of all documents are read, and each is written to a worktable
                      ON s.DocumentId = d.Id AND s.IsIncluded = 1
                     AND NOT EXISTS (SELECT 1
                                     FROM cfg.SheetDef sd
                                     JOIN @hidden h
                                       ON h.k = 10 AND h.a = d.ProjectId AND h.b = ISNULL(d.TemplateId, -1) AND h.c = sd.Code COLLATE DATABASE_DEFAULT
                                     WHERE sd.Id = s.SheetDefId)
                     AND NOT EXISTS (SELECT 1
                                     FROM cfg.SheetDef sdp
                                     JOIN @hidden hp
                                       ON hp.k = 11 AND hp.a = d.Id AND hp.b = 0 AND hp.c = sdp.Code COLLATE DATABASE_DEFAULT
                                     WHERE sdp.Id = s.SheetDefId)
                    OUTER APPLY (SELECT p.PeriodKey, st.SheetDefId   -- F304: the sheet of the month is looked up once for a cell
                                 FROM doc.Period p CROSS APPLY (SELECT @@PSS_STATE_YEAR@@ AS SheetDefId) st
                     WHERE s.SheetDefId IS NOT NULL AND p.ProjectId = d.ProjectId
                     AND p.PeriodKey > {from} AND p.PeriodKey < {to} AND p.State <> 0
                     AND st.SheetDefId IS NOT NULL   -- B2 L1: клітинка — лише там, де аркуш є у версії ЦЬОГО періоду
                     AND NOT EXISTS (SELECT 1   -- B147: період без погодження клітинок не дає
                                     FROM @list nk
                                     WHERE {anyNone} = 1 AND nk.k = 13 AND nk.a = d.ProjectId AND nk.m = p.PeriodKey
                                       AND nk.b = ISNULL(d.TemplateId, -1) AND nk.c = N'')) p
                    LEFT JOIN wf.ApprovalState a
                      ON a.DocumentId = s.DocumentId AND a.SheetDefId = p.SheetDefId AND a.PeriodKey = p.PeriodKey
                     AND a.PeriodKey > {from} AND a.PeriodKey < {to}
                     AND (a.SheetCopyId = s.Id OR (a.SheetCopyId IS NULL AND s.CopyOfId IS NULL))
                    WHERE ({restrict} = 0
                       OR d.ProjectId IN (SELECT a FROM @list WHERE k = 1 AND b = 0 AND m = 0 AND c = N'')
                       OR (d.CreatedByUserId = {ownedReader}
                           AND d.ProjectId IN (SELECT a FROM @list WHERE k = 2 AND b = 0 AND m = 0 AND c = N''))
                       OR (d.Id IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 6 AND b = 0 AND m = 0 AND c = N'')
                           AND ({participantProject} = 0 OR d.ProjectId = {participantProject})
                           AND d.ProjectId NOT IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 3 AND b = 0 AND m = 0 AND c = N'')))
                      -- ✎ g2 (макет 08.11): рік — лише документи проєктів із періодом у цьому році (та сама межа, що
                      -- в переліку, `DocumentStore.WhereProjectYear`); раніше рік без проєктів рахував чужі документи Draft.
                      AND EXISTS (SELECT 1 FROM doc.Period py
                                  WHERE py.ProjectId = d.ProjectId AND py.PeriodKey > {from} AND py.PeriodKey < {to})
                      -- ✎ P-1201-LIMITS (R3): чужий документ проєкту звуженої ролі — лише з аркушем області в складі (`DocumentRoleScopeQuery`).
                      AND (d.ProjectId NOT IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 4 AND b = 0 AND m = 0 AND c = N'')
                           OR (d.CreatedByUserId = {rsReader} AND d.ProjectId IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 5 AND b = 0 AND m = 0 AND c = N''))
                           OR d.Id IN (SELECT a FROM @list WHERE {limited} = 1 AND k = 6 AND b = 0 AND m = 0 AND c = N'')
                           OR EXISTS (SELECT 1
                                      FROM doc.DocumentSheet rs
                                      JOIN cfg.SheetDef rsd ON rsd.Id = rs.SheetDefId AND rsd.IsDeleted = 0
                                      JOIN @list rk
                                        ON rk.k = 12 AND rk.a = d.ProjectId AND (rk.b = 1 OR rk.c = rsd.Code COLLATE DATABASE_DEFAULT)
                                      WHERE rs.DocumentId = d.Id AND rs.IsIncluded = 1))
                    GROUP BY d.Id, d.ProjectId, d.TemplateId, d.CreatedByUserId
                ) x
                """))
            .ToListAsync(ct)
            .ConfigureAwait(false))
            .Single();

        var (staleCount, staleMine) = await StaleCountsAsync(
            projectId, periodKey: null, year, allowed?.ToArray(), restrictions, currentUserId, ct).ConfigureAwait(false);

        return new DocumentListSummaryResponse(
            row.Draft, row.Submitted, row.Approved, row.Rejected, row.WithIssues,
            row.SheetsApproved, row.SheetsTotal, staleCount, staleMine, row.PartlySubmitted, row.NoApproval);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<DocumentSlice, long>> SampleDocumentPerSliceAsync(
        IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        if (projectIds.Count == 0)
        {
            return new Dictionary<DocumentSlice, long>();
        }

        var ids = projectIds.ToArray();
        var rows = await db.Documents
            .AsNoTracking()
            .Where(d => ids.Contains(d.ProjectId))
            .GroupBy(d => new { d.ProjectId, d.TemplateId })
            .Select(g => new { g.Key.ProjectId, g.Key.TemplateId, DocumentId = g.Min(d => d.Id) })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => new DocumentSlice(r.ProjectId, r.TemplateId), r => r.DocumentId);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<DocumentSlice, long>> SampleOwnDocumentPerSliceAsync(
        IReadOnlyCollection<int> projectIds, int ownerUserId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        if (projectIds.Count == 0)
        {
            return new Dictionary<DocumentSlice, long>();
        }

        var ids = projectIds.ToArray();
        var rows = await db.Documents
            .AsNoTracking()
            .Where(d => ids.Contains(d.ProjectId) && d.CreatedByUserId == ownerUserId)
            .GroupBy(d => new { d.ProjectId, d.TemplateId })
            .Select(g => new { g.Key.ProjectId, g.Key.TemplateId, DocumentId = g.Min(d => d.Id) })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => new DocumentSlice(r.ProjectId, r.TemplateId), r => r.DocumentId);
    }

    /// <summary>
    /// The limits of the reader as one JSON list for <c>@list</c>. <c>k</c>, the kind: 1 project, 2 project of which only the own documents are seen,
    /// 3 project no grant opens, 4 project with a narrowed role, 5 the same with the own documents seen anyway, 6 document of a participant,
    /// 7 such a document whose issues may be counted, 9 narrowed project and template, 10 hidden sheet of those, 11 hidden sheet of a participant's
    /// document, 12 sheet of a narrowed role (<c>b = 1</c>: every sheet). The query adds 8, a document with issues, and for a year 13, a month
    /// without approval (<c>m</c>).
    /// <c>a</c> is the project or the document, <c>b</c> the template (<c>-1</c>: none), <c>c</c> the code of the sheet.
    /// <c>Limited</c> is 0 when there is nothing of the kinds 3 to 9: most readers, and then their look-ups are left out for every document.
    /// </summary>
    private static (string Json, int Limited) Lists(IEnumerable<int>? allowed, SummaryRestrictions? restrictions)
    {
        var participants = restrictions?.Participants;
        var role = restrictions?.RoleScope;
        List<ListRow> rows =
        [
            .. (allowed ?? []).Select(p => new ListRow(1, p)),
            .. (restrictions?.OwnedProjects ?? []).Select(p => new ListRow(2, p)),
            .. (participants?.DeniedProjectIds ?? []).Select(p => new ListRow(3, p)),
            .. (role?.ProjectIds ?? []).Select(p => new ListRow(4, p)),
            .. (role?.OwnedProjectIds ?? []).Select(p => new ListRow(5, p)),
            .. (participants?.DocumentIds ?? []).Select(d => new ListRow(6, d)),
            .. (participants?.IssueDocumentIds ?? []).Select(d => new ListRow(7, d)),
            .. (restrictions?.NarrowedSlices ?? []).Select(s => new ListRow(9, s.ProjectId, s.TemplateId ?? -1)),
            .. (restrictions?.HiddenSheets ?? []).Select(h => new ListRow(10, h.Slice.ProjectId, h.Slice.TemplateId ?? -1, h.SheetCode)),
            .. (participants?.HiddenSheets ?? []).Select(h => new ListRow(11, h.DocumentId, 0, h.SheetCode)),
            .. (role?.Sheets ?? []).Select(s => new ListRow(12, s.ProjectId, s.SheetCode is null ? 1 : 0, s.SheetCode)),
        ];
        return (JsonSerializer.Serialize(rows, ListOptions), rows.Exists(r => r.K is >= 3 and <= 9) ? 1 : 0);
    }

    private static readonly JsonSerializerOptions ListOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    private readonly record struct ListRow(int K, long A, int B = 0, string? C = null);

    /// <summary>Рядок агрегату; імена колонок — імена властивостей.</summary>
    public sealed record SummaryRow(
        int Draft, int PartlySubmitted, int Submitted, int Approved, int Rejected, int WithIssues, int SheetsApproved,
        int SheetsTotal, int NoApproval);
}
