using System.Runtime.CompilerServices;
using System.Text.Json;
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
            .Replace("@@PSS_VER_MONTH@@", PeriodSheetScope.SqlMonthVersionTable("@pssPeriod"), StringComparison.Ordinal)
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
        var (hiddenJson, narrowedJson) = RestrictionsJson(restrictions);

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
        var projectsJson = JsonSerializer.Serialize(allowed ?? []);

        // ✎ D-444 (AN-131): документи учасника — ДОДАТКОВО до проєктів (поза забороненими й у межах фільтра проєкту),
        // кожен зі СВОЇМИ схованими аркушами. Без учасника — порожні масиви: та сама кількість запитів.
        var participants = restrictions?.Participants;
        var participantDocsJson = JsonSerializer.Serialize(participants?.DocumentIds ?? []);
        var participantDeniedJson = JsonSerializer.Serialize(participants?.DeniedProjectIds ?? []);
        var participantHiddenJson = JsonSerializer.Serialize(
            (participants?.HiddenSheets ?? []).Select(h => new { d = h.DocumentId, c = h.SheetCode }));
        var participantProject = projectId ?? 0;

        // ✎ P45 (борг D-446): «З зауваженнями» для документа-надання — за ВЛАСНИМИ межами (рядок переліку показує
        // `errorCount` лише без схованої таблиці, колонки чи аркуша складу); решта документів — за правилом проєкту.
        var participantIssueJson = JsonSerializer.Serialize(participants?.IssueDocumentIds ?? []);

        // ✎ P-1129-ACCESS (3a): власні документи читача в проєктах режиму власника — як «повний» проєкт, але лише свої.
        // Без них (Legacy) — порожній масив: та сама кількість запитів і ті самі рядки.
        var ownedJson = JsonSerializer.Serialize(restrictions?.OwnedProjects ?? []);
        var ownedReader = currentUserId ?? 0;
        var (rsProjects, rsSheets, rsOwned, rsReader) = DocumentRoleScopeQuery.Json(restrictions?.RoleScope);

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
                -- perf-live-doc96: версія періоду — раз на пару (проєкт, шаблон), а не функцією на кожну пару «рядок складу × аркуш».
                @@PSS_VER_MONTH@@
                DECLARE @hidden TABLE (p int NOT NULL, t int NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (p, t, c));   -- t = -1: документ без шаблону
                INSERT INTO @hidden (p, t, c)
                SELECT DISTINCT h.p, h.t, h.c COLLATE DATABASE_DEFAULT
                FROM OPENJSON({hiddenJson}) WITH (p int '$.p', t int '$.t', c nvarchar(200) '$.c') h
                WHERE h.p IS NOT NULL AND h.t IS NOT NULL AND h.c IS NOT NULL;
                DECLARE @participantHidden TABLE (d bigint NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (d, c));
                INSERT INTO @participantHidden (d, c)
                SELECT DISTINCT h.d, h.c COLLATE DATABASE_DEFAULT
                FROM OPENJSON({participantHiddenJson}) WITH (d bigint '$.d', c nvarchar(200) '$.c') h
                WHERE h.d IS NOT NULL AND h.c IS NOT NULL;
                -- ✎ P-1201-LIMITS (R3), b25: пари області звуженої ролі — раз у табличну змінну (c = NULL — будь-який аркуш проєкту).
                DECLARE @roleSheets TABLE (p int NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NULL, INDEX ix_p (p));
                INSERT INTO @roleSheets (p, c)
                SELECT DISTINCT r.p, r.code COLLATE DATABASE_DEFAULT
                FROM OPENJSON({rsSheets}) WITH (p int '$.p', code nvarchar(200) '$.c') r
                WHERE r.p IS NOT NULL;
                -- ✎ b29 role-scope-lows (AC-1): переліки межі читача — раз у табличні змінні з ключем; доти OPENJSON стояв у
                -- предикаті КОЖНОГО рядка документа (IN/NOT IN/EXISTS), і план міг розбирати JSON на кожен документ.
                DECLARE @projects TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @projects (v) SELECT DISTINCT CAST(j.value AS int) FROM OPENJSON({projectsJson}) j WHERE j.value IS NOT NULL;
                DECLARE @owned TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @owned (v) SELECT DISTINCT CAST(o.value AS int) FROM OPENJSON({ownedJson}) o WHERE o.value IS NOT NULL;
                DECLARE @participantDocs TABLE (v bigint NOT NULL PRIMARY KEY);
                INSERT INTO @participantDocs (v) SELECT DISTINCT CAST(pd.value AS bigint) FROM OPENJSON({participantDocsJson}) pd WHERE pd.value IS NOT NULL;
                DECLARE @participantDenied TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @participantDenied (v) SELECT DISTINCT CAST(dn.value AS int) FROM OPENJSON({participantDeniedJson}) dn WHERE dn.value IS NOT NULL;
                DECLARE @participantIssue TABLE (v bigint NOT NULL PRIMARY KEY);
                INSERT INTO @participantIssue (v) SELECT DISTINCT CAST(pix.value AS bigint) FROM OPENJSON({participantIssueJson}) pix WHERE pix.value IS NOT NULL;
                DECLARE @narrowed TABLE (p int NOT NULL, t int NOT NULL, PRIMARY KEY (p, t));
                INSERT INTO @narrowed (p, t) SELECT DISTINCT n.p, n.t FROM OPENJSON({narrowedJson}) WITH (p int '$.p', t int '$.t') n WHERE n.p IS NOT NULL AND n.t IS NOT NULL;
                DECLARE @withIssues TABLE (v bigint NOT NULL PRIMARY KEY);
                INSERT INTO @withIssues (v) SELECT CAST(wi.value AS bigint) FROM OPENJSON({issuesJson}) wi;
                DECLARE @rsProjects TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @rsProjects (v) SELECT DISTINCT CAST(rp.value AS int) FROM OPENJSON({rsProjects}) rp WHERE rp.value IS NOT NULL;
                DECLARE @rsOwned TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @rsOwned (v) SELECT DISTINCT CAST(ro.value AS int) FROM OPENJSON({rsOwned}) ro WHERE ro.value IS NOT NULL;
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
                           CASE WHEN d.Id IN (SELECT v FROM @withIssues)
                              AND ((d.Id NOT IN (SELECT v FROM @participantDocs)
                                    AND NOT EXISTS (SELECT 1 FROM @narrowed n WHERE n.p = d.ProjectId AND n.t = ISNULL(d.TemplateId, -1))
                                    AND ({restrict} = 0
                                         OR d.ProjectId IN (SELECT v FROM @projects)
                                         OR (d.CreatedByUserId = {ownedReader}
                                             AND d.ProjectId IN (SELECT v FROM @owned))))
                                   OR (d.Id IN (SELECT v FROM @participantIssue)
                                       AND NOT EXISTS (SELECT 1
                                                       FROM doc.DocumentSheet si
                                                       JOIN cfg.SheetDef sdi ON sdi.Id = si.SheetDefId
                                                       JOIN @participantHidden hi
                                                         ON hi.d = d.Id AND hi.c = sdi.Code COLLATE DATABASE_DEFAULT
                                                       WHERE si.DocumentId = d.Id AND si.IsIncluded = 1)))
                                THEN 1 ELSE 0 END AS HasIssues
                    FROM doc.Document d
                    LEFT JOIN OPENJSON({noneJson}) WITH (p int '$.p', t int '$.t') nk   -- B147: документ без погодження (ключі — лише цього періоду)
                      ON nk.p = d.ProjectId
                     AND (nk.t = d.TemplateId OR (nk.t IS NULL AND d.TemplateId IS NULL))
                    LEFT JOIN doc.DocumentSheet s
                      ON s.DocumentId = d.Id AND s.IsIncluded = 1
                     AND @@PSS_STATE_MONTH@@ IS NOT NULL   -- B2 L1: аркуш є у версії періоду (інакше рядок у періоді не рахується)
                     AND NOT EXISTS (SELECT 1
                                     FROM cfg.SheetDef sd
                                     JOIN @hidden h
                                       ON h.p = d.ProjectId AND h.t = ISNULL(d.TemplateId, -1) AND h.c = sd.Code COLLATE DATABASE_DEFAULT
                                     WHERE sd.Id = s.SheetDefId)
                     AND NOT EXISTS (SELECT 1
                                     FROM cfg.SheetDef sdp
                                     JOIN @participantHidden hp
                                       ON hp.d = d.Id AND hp.c = sdp.Code COLLATE DATABASE_DEFAULT
                                     WHERE sdp.Id = s.SheetDefId)
                    LEFT JOIN wf.ApprovalState a
                      ON a.DocumentId = s.DocumentId AND a.SheetDefId = @@PSS_STATE_MONTH@@ AND a.PeriodKey = {periodKey}
                     AND (a.SheetCopyId = s.Id OR (a.SheetCopyId IS NULL AND s.CopyOfId IS NULL))
                    WHERE ({restrict} = 0
                       OR d.ProjectId IN (SELECT v FROM @projects)
                       OR (d.CreatedByUserId = {ownedReader}
                           AND d.ProjectId IN (SELECT v FROM @owned))
                       OR (d.Id IN (SELECT v FROM @participantDocs)
                           AND ({participantProject} = 0 OR d.ProjectId = {participantProject})
                           AND d.ProjectId NOT IN (SELECT v FROM @participantDenied)))
                      -- ✎ P-1201-LIMITS (R3): чужий документ проєкту звуженої ролі — лише з аркушем області в складі (`DocumentRoleScopeQuery`).
                      AND (d.ProjectId NOT IN (SELECT v FROM @rsProjects)
                           OR (d.CreatedByUserId = {rsReader} AND d.ProjectId IN (SELECT v FROM @rsOwned))
                           OR d.Id IN (SELECT v FROM @participantDocs)
                           OR EXISTS (SELECT 1
                                      FROM doc.DocumentSheet rs
                                      JOIN cfg.SheetDef rsd ON rsd.Id = rs.SheetDefId AND rsd.IsDeleted = 0
                                      JOIN @roleSheets rk
                                        ON rk.p = d.ProjectId AND (rk.c IS NULL OR rk.c = rsd.Code COLLATE DATABASE_DEFAULT)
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

        var (hiddenJson, narrowedJson) = RestrictionsJson(restrictions);

        IEnumerable<int>? allowed = visibleProjectIds;
        if (projectId is { } single)
        {
            allowed = allowed is null ? [single] : allowed.Where(id => id == single);
        }

        var restrict = allowed is null ? 0 : 1;
        IReadOnlyCollection<int>? issueProjects = allowed is null
            ? null
            : [.. allowed.Union((restrictions?.OwnedProjects ?? []).Where(id => projectId is null || id == projectId))];
        var projectsJson = JsonSerializer.Serialize(allowed ?? []);

        var participants = restrictions?.Participants;
        var participantDocsJson = JsonSerializer.Serialize(participants?.DocumentIds ?? []);
        var participantDeniedJson = JsonSerializer.Serialize(participants?.DeniedProjectIds ?? []);
        var participantHiddenJson = JsonSerializer.Serialize(
            (participants?.HiddenSheets ?? []).Select(h => new { d = h.DocumentId, c = h.SheetCode }));
        var participantProject = projectId ?? 0;
        var participantIssueJson = JsonSerializer.Serialize(participants?.IssueDocumentIds ?? []);

        // ✎ P-1129-ACCESS (3a): власні документи читача в проєктах режиму власника — як «повний» проєкт, але лише свої.
        // Без них (Legacy) — порожній масив: та сама кількість запитів і ті самі рядки.
        var ownedJson = JsonSerializer.Serialize(restrictions?.OwnedProjects ?? []);
        var ownedReader = currentUserId ?? 0;
        var (rsProjects, rsSheets, rsOwned, rsReader) = DocumentRoleScopeQuery.Json(restrictions?.RoleScope);

        // ✎ B147 (B75): рік — ПО ПЕРІОДАХ. Клітинки періоду, де версія документа без подання й затвердження, у правило
        // п'яти станів не входять (версія може змінитися посеред року: місяці з погодженням рахуються як завжди).
        // Документ, у якого ВСІ розпочаті періоди року без погодження (і хоч один розпочатий є), — «без погодження»:
        // поза п'ятьма плитками, у `NoApproval`. Те саме правило — `DocumentStore.WhereYearState`.
        // ⚠ Такий документ клітинок не має зовсім, тож із п'яти плиток потрапив би лише в «чернетки» (жодної поданої
        // клітинки) — саме там і стоїть `x.IsNone = 0`; решта чотири без клітинок його не рахують і так.
        var noneJson = (await WorkflowNoneScope.ForYearAsync(db, year, ct).ConfigureAwait(false)).Json;
        var issuesJson = await DocumentIssueCounts
            .WithIssuesJsonAsync(
                db, exclusion, graph is null ? null : new DocumentSourceNotes(db, graph, mentions), issueProjects, participants?.DocumentIds ?? [], IssueMonths.Year(year), ct).ConfigureAwait(false);

        // ⚠ Без композиції (ToListAsync, не SingleAsync): пакет із табличними змінними підзапитом бути не може.
        var row = (await db.Database
            .SqlQuery<SummaryRow>(WithSheetRule($"""
                -- b25: сховане — у табличні змінні з ключем: OPENJSON у корельованій перевірці розбирався на КОЖЕН рядок складу
                -- (виконавець із 200 документами — 11 с на смугу).
                SET NOCOUNT ON;
                DECLARE @hidden TABLE (p int NOT NULL, t int NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (p, t, c));   -- t = -1: документ без шаблону
                INSERT INTO @hidden (p, t, c)
                SELECT DISTINCT h.p, h.t, h.c COLLATE DATABASE_DEFAULT
                FROM OPENJSON({hiddenJson}) WITH (p int '$.p', t int '$.t', c nvarchar(200) '$.c') h
                WHERE h.p IS NOT NULL AND h.t IS NOT NULL AND h.c IS NOT NULL;
                DECLARE @participantHidden TABLE (d bigint NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (d, c));
                INSERT INTO @participantHidden (d, c)
                SELECT DISTINCT h.d, h.c COLLATE DATABASE_DEFAULT
                FROM OPENJSON({participantHiddenJson}) WITH (d bigint '$.d', c nvarchar(200) '$.c') h
                WHERE h.d IS NOT NULL AND h.c IS NOT NULL;
                -- ✎ P-1201-LIMITS (R3), b25: пари області звуженої ролі — раз у табличну змінну (c = NULL — будь-який аркуш проєкту).
                DECLARE @roleSheets TABLE (p int NOT NULL, c nvarchar(200) COLLATE DATABASE_DEFAULT NULL, INDEX ix_p (p));
                INSERT INTO @roleSheets (p, c)
                SELECT DISTINCT r.p, r.code COLLATE DATABASE_DEFAULT
                FROM OPENJSON({rsSheets}) WITH (p int '$.p', code nvarchar(200) '$.c') r
                WHERE r.p IS NOT NULL;
                -- ✎ b29 role-scope-lows (AC-1): переліки межі читача — раз у табличні змінні з ключем; доти OPENJSON стояв у
                -- предикаті КОЖНОГО рядка документа (IN/NOT IN/EXISTS), і план міг розбирати JSON на кожен документ.
                DECLARE @projects TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @projects (v) SELECT DISTINCT CAST(j.value AS int) FROM OPENJSON({projectsJson}) j WHERE j.value IS NOT NULL;
                DECLARE @owned TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @owned (v) SELECT DISTINCT CAST(o.value AS int) FROM OPENJSON({ownedJson}) o WHERE o.value IS NOT NULL;
                DECLARE @participantDocs TABLE (v bigint NOT NULL PRIMARY KEY);
                INSERT INTO @participantDocs (v) SELECT DISTINCT CAST(pd.value AS bigint) FROM OPENJSON({participantDocsJson}) pd WHERE pd.value IS NOT NULL;
                -- perf-live-doc96: версія КОЖНОГО періоду року — раз на пару (проєкт, шаблон), а не функцією на кожну клітинку.
                -- F304: only for the projects the documents below can be of; a small project does not pay for the others.
                DECLARE @pssProjects TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @pssProjects (v)
                SELECT v FROM @projects
                UNION SELECT v FROM @owned
                UNION SELECT dp.ProjectId FROM @participantDocs pdp JOIN doc.Document dp ON dp.Id = pdp.v
                UNION SELECT pra.Id FROM doc.Project pra WHERE {restrict} = 0;
                DECLARE @pssFrom int = {from};
                DECLARE @pssTo int = {to};
                @@PSS_VER_YEAR@@
                DECLARE @participantDenied TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @participantDenied (v) SELECT DISTINCT CAST(dn.value AS int) FROM OPENJSON({participantDeniedJson}) dn WHERE dn.value IS NOT NULL;
                DECLARE @participantIssue TABLE (v bigint NOT NULL PRIMARY KEY);
                INSERT INTO @participantIssue (v) SELECT DISTINCT CAST(pix.value AS bigint) FROM OPENJSON({participantIssueJson}) pix WHERE pix.value IS NOT NULL;
                DECLARE @narrowed TABLE (p int NOT NULL, t int NOT NULL, PRIMARY KEY (p, t));
                INSERT INTO @narrowed (p, t) SELECT DISTINCT n.p, n.t FROM OPENJSON({narrowedJson}) WITH (p int '$.p', t int '$.t') n WHERE n.p IS NOT NULL AND n.t IS NOT NULL;
                DECLARE @withIssues TABLE (v bigint NOT NULL PRIMARY KEY);
                INSERT INTO @withIssues (v) SELECT CAST(wi.value AS bigint) FROM OPENJSON({issuesJson}) wi;
                DECLARE @rsProjects TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @rsProjects (v) SELECT DISTINCT CAST(rp.value AS int) FROM OPENJSON({rsProjects}) rp WHERE rp.value IS NOT NULL;
                DECLARE @rsOwned TABLE (v int NOT NULL PRIMARY KEY);
                INSERT INTO @rsOwned (v) SELECT DISTINCT CAST(ro.value AS int) FROM OPENJSON({rsOwned}) ro WHERE ro.value IS NOT NULL;
                DECLARE @none TABLE (p int NOT NULL, k int NOT NULL, t int NOT NULL, PRIMARY KEY (p, k, t));   -- t = -1: документ без шаблону
                INSERT INTO @none (p, k, t)
                SELECT DISTINCT n.p, n.k, ISNULL(n.t, -1)
                FROM OPENJSON({noneJson}) WITH (p int '$.p', t int '$.t', k int '$.k') n
                WHERE n.p IS NOT NULL AND n.k IS NOT NULL;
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
                                                                   FROM @none nl
                                                                   WHERE nl.p = d.ProjectId AND nl.k = pl.PeriodKey
                                                                     AND nl.t = ISNULL(d.TemplateId, -1)))
                                THEN 1 ELSE 0 END AS IsNone,
                           COUNT(p.PeriodKey) AS Cells,
                           COALESCE(SUM(CASE WHEN p.PeriodKey IS NOT NULL AND COALESCE(a.Status, 0) = 0 THEN 1 ELSE 0 END), 0) AS Draft,
                           COALESCE(SUM(CASE WHEN a.Status = 1 THEN 1 ELSE 0 END), 0) AS Submitted,
                           COALESCE(SUM(CASE WHEN a.Status = 2 THEN 1 ELSE 0 END), 0) AS Approved,
                           COALESCE(SUM(CASE WHEN a.Status = 3 THEN 1 ELSE 0 END), 0) AS Rejected,
                           CASE WHEN d.Id IN (SELECT v FROM @withIssues)
                                 AND ((d.Id NOT IN (SELECT v FROM @participantDocs)
                                       AND NOT EXISTS (SELECT 1 FROM @narrowed n WHERE n.p = d.ProjectId AND n.t = ISNULL(d.TemplateId, -1))
                                       AND ({restrict} = 0
                                            OR d.ProjectId IN (SELECT v FROM @projects)
                                         OR (d.CreatedByUserId = {ownedReader}
                                             AND d.ProjectId IN (SELECT v FROM @owned))))
                                      OR (d.Id IN (SELECT v FROM @participantIssue)
                                          AND NOT EXISTS (SELECT 1
                                                          FROM doc.DocumentSheet si
                                                          JOIN cfg.SheetDef sdi ON sdi.Id = si.SheetDefId
                                                          JOIN @participantHidden hi
                                                            ON hi.d = d.Id AND hi.c = sdi.Code COLLATE DATABASE_DEFAULT
                                                          WHERE si.DocumentId = d.Id AND si.IsIncluded = 1)))
                                THEN 1 ELSE 0 END AS HasIssues
                    FROM @pssProjects pj   -- F304: from the asked projects, not from all documents: the OR below is no way into an index
                    JOIN doc.Document d ON d.ProjectId = pj.v
                    LEFT JOIN doc.DocumentSheet s WITH (FORCESEEK)   -- F304: else the sheets of all documents are read, and each is written to a worktable
                      ON s.DocumentId = d.Id AND s.IsIncluded = 1
                     AND NOT EXISTS (SELECT 1
                                     FROM cfg.SheetDef sd
                                     JOIN @hidden h
                                       ON h.p = d.ProjectId AND h.t = ISNULL(d.TemplateId, -1) AND h.c = sd.Code COLLATE DATABASE_DEFAULT
                                     WHERE sd.Id = s.SheetDefId)
                     AND NOT EXISTS (SELECT 1
                                     FROM cfg.SheetDef sdp
                                     JOIN @participantHidden hp
                                       ON hp.d = d.Id AND hp.c = sdp.Code COLLATE DATABASE_DEFAULT
                                     WHERE sdp.Id = s.SheetDefId)
                    OUTER APPLY (SELECT p.PeriodKey, st.SheetDefId   -- F304: the sheet of the month is looked up once for a cell
                                 FROM doc.Period p CROSS APPLY (SELECT @@PSS_STATE_YEAR@@ AS SheetDefId) st
                     WHERE s.SheetDefId IS NOT NULL AND p.ProjectId = d.ProjectId
                     AND p.PeriodKey > {from} AND p.PeriodKey < {to} AND p.State <> 0
                     AND st.SheetDefId IS NOT NULL   -- B2 L1: клітинка — лише там, де аркуш є у версії ЦЬОГО періоду
                     AND NOT EXISTS (SELECT 1   -- B147: період без погодження клітинок не дає
                                     FROM @none nk
                                     WHERE nk.p = d.ProjectId AND nk.k = p.PeriodKey
                                       AND nk.t = ISNULL(d.TemplateId, -1))) p
                    LEFT JOIN wf.ApprovalState a
                      ON a.DocumentId = s.DocumentId AND a.SheetDefId = p.SheetDefId AND a.PeriodKey = p.PeriodKey
                     AND a.PeriodKey > {from} AND a.PeriodKey < {to}
                     AND (a.SheetCopyId = s.Id OR (a.SheetCopyId IS NULL AND s.CopyOfId IS NULL))
                    WHERE ({restrict} = 0
                       OR d.ProjectId IN (SELECT v FROM @projects)
                       OR (d.CreatedByUserId = {ownedReader}
                           AND d.ProjectId IN (SELECT v FROM @owned))
                       OR (d.Id IN (SELECT v FROM @participantDocs)
                           AND ({participantProject} = 0 OR d.ProjectId = {participantProject})
                           AND d.ProjectId NOT IN (SELECT v FROM @participantDenied)))
                      -- ✎ g2 (макет 08.11): рік — лише документи проєктів із періодом у цьому році (та сама межа, що
                      -- в переліку, `DocumentStore.WhereProjectYear`); раніше рік без проєктів рахував чужі документи Draft.
                      AND EXISTS (SELECT 1 FROM doc.Period py
                                  WHERE py.ProjectId = d.ProjectId AND py.PeriodKey > {from} AND py.PeriodKey < {to})
                      -- ✎ P-1201-LIMITS (R3): чужий документ проєкту звуженої ролі — лише з аркушем області в складі (`DocumentRoleScopeQuery`).
                      AND (d.ProjectId NOT IN (SELECT v FROM @rsProjects)
                           OR (d.CreatedByUserId = {rsReader} AND d.ProjectId IN (SELECT v FROM @rsOwned))
                           OR d.Id IN (SELECT v FROM @participantDocs)
                           OR EXISTS (SELECT 1
                                      FROM doc.DocumentSheet rs
                                      JOIN cfg.SheetDef rsd ON rsd.Id = rs.SheetDefId AND rsd.IsDeleted = 0
                                      JOIN @roleSheets rk
                                        ON rk.p = d.ProjectId AND (rk.c IS NULL OR rk.c = rsd.Code COLLATE DATABASE_DEFAULT)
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

    /// <summary>Сховане й звужене читача для обох зведень: зріз «проєкт × шаблон», шаблон <c>-1</c> — документ без шаблону.</summary>
    private static (string Hidden, string Narrowed) RestrictionsJson(SummaryRestrictions? restrictions)
        => (JsonSerializer.Serialize((restrictions?.HiddenSheets ?? [])
                .Select(h => new { p = h.Slice.ProjectId, t = h.Slice.TemplateId ?? -1, c = h.SheetCode })),
            JsonSerializer.Serialize((restrictions?.NarrowedSlices ?? [])
                .Select(s => new { p = s.ProjectId, t = s.TemplateId ?? -1 })));

    /// <summary>Рядок агрегату; імена колонок — імена властивостей.</summary>
    public sealed record SummaryRow(
        int Draft, int PartlySubmitted, int Submitted, int Approved, int Rejected, int WithIssues, int SheetsApproved,
        int SheetsTotal, int NoApproval);
}
