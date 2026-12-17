using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="ICampaignSummaryStore"/> (<c>BE-22</c>).</summary>
/// <remarks>
/// ⚠ Перелік проєктів LINQ дає точно, а от «стан документа
/// — найгірший зі станів його аркушів» лишається агрегатом по агрегату, якого
/// SQL Server не бере без похідної таблиці (той самий привід до сирого SQL, що
/// й у <see cref="DocumentListSummaryStore"/>). Рядки йдуть по щонайбільше
/// <c>limit</c> проєктах; підсумки — одним агрегатом по всіх проєктах періоду.
/// </remarks>
public sealed class CampaignSummaryStore(EcrDbContext db, IProjectWindowDefaults? windowDefaults = null) : ICampaignSummaryStore
{
    /// <summary>
    /// Лічильники етапів по проєктах; <c>/*projects*/</c> — підзапит ідентифікаторів проєктів.
    /// </summary>
    /// <remarks>
    /// ⛔ ОДИН текст для рядків і для підсумків: дві копії правила «найгірший
    /// стан аркуша» розійшлися б, і підсумок перестав би дорівнювати сумі рядків.
    ///
    /// ⚠ Аркуш складу БЕЗ рядка <c>wf.ApprovalState</c> — чернетка: рядок
    /// стану з'являється лише з першим поданням (<c>S-17</c>). Статуси —
    /// значення <c>DocumentStatus</c>: 0 Draft, 1 Submitted, 2 Approved,
    /// 3 Rejected. <c>PeriodKey</c> стоїть у предикаті партиційованої
    /// <c>wf.ApprovalState</c> (урок <c>WR-05</c>).
    ///
    /// ✎ B144 (B75): аркуш документа, чия версія шаблону за період — без подання й затвердження
    /// (<c>cfg.TemplateVersion.WorkflowMode = 1</c>, None), ФІНАЛЬНИЙ
    /// (B138): рахується затвердженим, а не чернеткою, і в
    /// <c>NotSubmittedSheets</c> не входить; старий стан (перенос версії) не враховується. Версія — за правилом
    /// <c>SheetEditGate</c>: без шаблону — <c>doc.fn_VersionOf</c>, із шаблоном — <c>doc.fn_TemplateVersionOf</c>.
    /// Приєднання <c>nv</c> — у тому самому запиті (щонайбільше один рядок на документ: <c>Id</c> — ключ).
    ///
    /// ✎ project-window (етап 7, §10.2): не поданий аркуш, знятий з очікування («не подається»,
    /// <see cref="SheetWaiverSql"/>), — не чернетка й не відхилений, а <c>WaivedSheets</c>; документ, усі аркуші якого
    /// погоджено або знято, рахується затвердженим (проєкт — «готово», а не «прострочено»).
    /// </remarks>
    private const string ProjectStagesTemplate = """
        SELECT x.ProjectId,
               COUNT(*) AS Documents,
               COALESCE(SUM(CASE WHEN x.Rejected = 0 AND (x.Draft > 0 OR x.Sheets = 0) THEN 1 ELSE 0 END), 0) AS Draft,
               COALESCE(SUM(CASE WHEN x.Rejected = 0 AND x.Draft = 0 AND x.Submitted > 0 THEN 1 ELSE 0 END), 0) AS Submitted,
               COALESCE(SUM(CASE WHEN x.Sheets > 0 AND x.Approved + x.Waived = x.Sheets THEN 1 ELSE 0 END), 0) AS Approved,
               COALESCE(SUM(CASE WHEN x.Rejected > 0 THEN 1 ELSE 0 END), 0) AS Rejected,
               COALESCE(SUM(x.Sheets), 0) AS Sheets,
               COALESCE(SUM(x.Draft + x.Rejected), 0) AS NotSubmittedSheets,
               COALESCE(SUM(x.Waived), 0) AS WaivedSheets
        FROM (
            SELECT d.Id, d.ProjectId,
                   COUNT(s.SheetDefId) AS Sheets,
                   COALESCE(SUM(CASE WHEN s.SheetDefId IS NOT NULL AND nv.Id IS NULL AND COALESCE(a.Status, 0) = 0 AND wv.Waived IS NULL THEN 1 ELSE 0 END), 0) AS Draft,
                   COALESCE(SUM(CASE WHEN nv.Id IS NULL AND a.Status = 1 THEN 1 ELSE 0 END), 0) AS Submitted,
                   COALESCE(SUM(CASE WHEN s.SheetDefId IS NOT NULL AND (nv.Id IS NOT NULL OR a.Status = 2) THEN 1 ELSE 0 END), 0) AS Approved,
                   COALESCE(SUM(CASE WHEN nv.Id IS NULL AND a.Status = 3 AND wv.Waived IS NULL THEN 1 ELSE 0 END), 0) AS Rejected,
                   COALESCE(SUM(CASE WHEN s.SheetDefId IS NOT NULL AND nv.Id IS NULL AND COALESCE(a.Status, 0) IN (0, 3) AND wv.Waived IS NOT NULL THEN 1 ELSE 0 END), 0) AS Waived
            FROM doc.Document d
            LEFT JOIN cfg.TemplateVersion nv   -- B144: версія документа за період без подання й затвердження (None) — аркуші фінальні
              ON nv.WorkflowMode = 1
             AND nv.Id = CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, @periodKey)
                              ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, @periodKey) END
            LEFT JOIN doc.DocumentSheet s
              ON s.DocumentId = d.Id AND s.IsIncluded = 1
             AND /*pss*/ IS NOT NULL   -- B2 L1: аркуш є у версії періоду (інакше рядок у періоді не рахується)
            LEFT JOIN wf.ApprovalState a
              ON a.DocumentId = s.DocumentId AND a.SheetDefId = /*pss*/ AND a.PeriodKey = @periodKey
             AND (a.SheetCopyId = s.Id OR (a.SheetCopyId IS NULL AND s.CopyOfId IS NULL))   -- RS: стан СВОГО рядка складу (копія — окремий аркуш)
            /*waiver*/   -- ✎ project-window §10.2: «не подається» — не чернетка й не відхилено, а окремий лічильник
            WHERE d.ProjectId IN (/*projects*/)
            GROUP BY d.Id, d.ProjectId
        ) x
        GROUP BY x.ProjectId
        """;

    /// <summary>
    /// <see cref="ProjectStagesTemplate"/> з правилом <see cref="PeriodSheetScope"/> (✎ B2 L1, знахідка 14): склад — у періоді
    /// <c>@periodKey</c> (аркуш, якого немає у версії періоду, не рахується), стан рядка — під аркушем версії ПЕРІОДУ: після
    /// переносу «з місяця» стани старих періодів лежать на аркушах старої версії, а рядок складу вже на чинній.
    /// </summary>
    private static readonly string ProjectStagesSql = ProjectStagesTemplate
        .Replace("/*pss*/", PeriodSheetScope.SqlStateSheetDefId("s", "d", "@periodKey"), StringComparison.Ordinal)
        .Replace("/*waiver*/", SheetWaiverSql.OuterApply("wv", "s", "d", "@periodKey"), StringComparison.Ordinal);

    /// <summary>
    /// Підсумки по ВСІХ проєктах періоду, згруповані за строком, поясом і готовністю.
    /// </summary>
    /// <remarks>
    /// ✎ P-1124-3 (D-NEW): лічильник зрізів звітності і умову «є зріз» прибрано разом зі зрізами —
    /// «готово» = усі документи затверджено.
    ///
    /// ⚠ Групи, а не одне число на кожен клас: «прострочено/під ризиком»
    /// залежить від поясу проєкту й поточного моменту, і рахує їх
    /// <c>CampaignProgressRule</c> у застосунку. Груп стільки, скільки різних
    /// строків і поясів, — одиниці, а не тисячі рядків.
    /// </remarks>
    private const string BucketsSql = """
        SELECT b.DeadlineUtc, b.TimeZoneId, b.AllApproved, b.ProjectStart, b.ProjectEnd, b.WindowOffsetDays,
               COUNT(*) AS Projects,
               SUM(b.Documents) AS Documents, SUM(b.Draft) AS Draft, SUM(b.Submitted) AS Submitted,
               SUM(b.Approved) AS Approved, SUM(b.Rejected) AS Rejected,
               SUM(b.Sheets) AS Sheets, SUM(b.NotSubmittedSheets) AS NotSubmittedSheets,
               SUM(b.WaivedSheets) AS WaivedSheets
        FROM (
            SELECT pe.ComputedGraceAt AS DeadlineUtc, pr.TimeZoneId,
                   pr.PeriodStart AS ProjectStart, pr.PeriodEnd AS ProjectEnd, pr.WindowOffsetDays,
                   COALESCE(st.Documents, 0) AS Documents, COALESCE(st.Draft, 0) AS Draft,
                   COALESCE(st.Submitted, 0) AS Submitted, COALESCE(st.Approved, 0) AS Approved,
                   COALESCE(st.Rejected, 0) AS Rejected,
                   COALESCE(st.Sheets, 0) AS Sheets, COALESCE(st.NotSubmittedSheets, 0) AS NotSubmittedSheets,
                   COALESCE(st.WaivedSheets, 0) AS WaivedSheets,
                   CAST(CASE WHEN st.Documents > 0 AND st.Approved = st.Documents THEN 1 ELSE 0 END AS bit) AS AllApproved
            FROM doc.Period pe
            JOIN doc.Project pr ON pr.Id = pe.ProjectId
            LEFT JOIN (/*stages*/) st ON st.ProjectId = pe.ProjectId
            WHERE pe.PeriodKey = @periodKey
        ) b
        GROUP BY b.DeadlineUtc, b.TimeZoneId, b.AllApproved, b.ProjectStart, b.ProjectEnd, b.WindowOffsetDays
        """;

    /// <summary>Етапи проєктів переліку (ідентифікатори — JSON-параметром).</summary>
    private static readonly string RowsSql = ProjectStagesSql.Replace(
        "/*projects*/", "SELECT CAST(j.value AS int) FROM OPENJSON(@projects) j", StringComparison.Ordinal);

    /// <summary>Підсумки: ті самі етапи, але по всіх проєктах періоду.</summary>
    private static readonly string TotalsSql = BucketsSql.Replace(
        "/*stages*/",
        ProjectStagesSql.Replace(
            "/*projects*/", "SELECT p.ProjectId FROM doc.Period p WHERE p.PeriodKey = @periodKey", StringComparison.Ordinal),
        StringComparison.Ordinal);

    /// <inheritdoc />
    public async Task<CampaignProjectPage> ListAsync(int periodKey, int limit, CancellationToken ct)
    {
        // ⛔ Кампанія — це проєкти, у яких цей період ВЗАГАЛІ Є. Перелік усіх
        // проєктів системи показав би торішні разом із наступними, і питання
        // «хто затримує» потонуло б у рядках, яких воно не стосується.
        var inCampaign = db.Periods
            .Where(p => p.PeriodKeyValue == periodKey)
            .Select(p => p.ProjectId)
            .Distinct();

        var total = await inCampaign.CountAsync(ct).ConfigureAwait(false);
        var systemOffset = await ProjectWindowResolution.SystemOffsetDaysAsync(windowDefaults, ct).ConfigureAwait(false);
        var buckets = await BucketsAsync(periodKey, systemOffset, ct).ConfigureAwait(false);

        var projects = await db.Projects
            .AsNoTracking()
            .Where(p => inCampaign.Contains(p.Id))
            .OrderBy(p => p.Code)
            .Take(limit)
            .Select(p => new
            {
                p.Id,
                p.Code,
                p.NameL10n,
                p.TimeZoneId,
                p.PeriodStart,
                p.PeriodEnd,
                p.WindowOffsetDays,
                Deadline = db.Periods
                    .Where(x => x.ProjectId == p.Id && x.PeriodKeyValue == periodKey)
                    .Select(x => x.ComputedGraceAt)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (projects.Count == 0)
        {
            return new CampaignProjectPage(total, [], buckets);
        }

        var ids = projects.ConvertAll(p => p.Id);
        var stages = await StagesAsync(periodKey, ids, ct).ConfigureAwait(false);

        var rows = projects.ConvertAll(p =>
        {
            // Проєкт без жодного документа не має рядка в агрегаті — і це не
            // те саме, що нулі «все в чернетках»: кампанія тут не починалася.
            var stage = stages.GetValueOrDefault(p.Id);

            return new CampaignProjectFacts(
                p.Id,
                p.Code,
                p.NameL10n,
                stage?.Documents ?? 0,
                stage?.Draft ?? 0,
                stage?.Submitted ?? 0,
                stage?.Approved ?? 0,
                stage?.Rejected ?? 0,
                Clip(Deadline(p.Deadline), new ProjectWindowFacts(p.PeriodStart, p.PeriodEnd, p.WindowOffsetDays, p.TimeZoneId), systemOffset),
                p.TimeZoneId,
                stage?.Sheets ?? 0,
                stage?.NotSubmittedSheets ?? 0,
                stage?.WaivedSheets ?? 0);
        });

        return new CampaignProjectPage(total, rows, buckets);
    }

    /// <summary>
    /// Строк із колонки; незаповнена межа (<c>0001-01-01</c>) — «ще не пораховано».
    /// </summary>
    /// <remarks>
    /// ⚠ Не «прострочено з першого року нашої ери»: межі пише
    /// <c>RecomputeBoundaries</c> при побудові календаря, і період, для якого
    /// цього ще не сталося, строку просто не має.
    /// </remarks>
    private static DateTime? Deadline(DateTime value)
        => value == default ? null : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>
    /// ✎ F-1 (рішення власника 17.12, «шаблон не може бути ширшим за проєкт»): строк подання — не пізніше кінця вікна
    /// проєкту, <c>min(політика, вікно)</c>; коротша політика — як є. Те саме, що стан періоду (<c>YearGraceWindow.Clip</c>).
    /// </summary>
    private static DateTime? Clip(DateTime? deadline, ProjectWindowFacts project, int systemOffset)
        => deadline is { } own ? ProjectWindowResolver.Instance.Resolve(project, systemOffset).Grace.Clip(own) : null;

    /// <summary>Лічильники етапів по кожному проєкту переліку.</summary>
    private async Task<Dictionary<int, StageRow>> StagesAsync(
        int periodKey, IReadOnlyList<int> projectIds, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<StageRow>(
                RowsSql,
                new SqlParameter("@periodKey", periodKey),
                new SqlParameter("@projects", JsonSerializer.Serialize(projectIds)))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.ProjectId);
    }

    /// <summary>Не подані аркуші проєкту по періодах — один агрегат (<c>UI-33</c>, D1).</summary>
    /// <remarks>
    /// ⚠ <c>PeriodKey</c> стоїть у предикаті приєднання партиційованої <c>wf.ApprovalState</c> (урок <c>WR-05</c>);
    /// «подано» — статуси 1 (Submitted) і 2 (Approved), решта (немає рядка, 0, 3) — не подано.
    /// ✎ B144 (B75): аркуш версії без подання й затвердження (None, версія — ЗА ЦЕЙ період) не подається взагалі,
    /// тож «не поданим» не є — те саме правило й те саме приєднання <c>nv</c>, що в <see cref="ProjectStagesSql"/>.
    /// ✎ fx-campaign-summary-perf: версія періоду — раз на (шаблон, період) проєкту в <c>@pssVerY</c>
    /// (<see cref="PeriodSheetScope.SqlProjectVersionTable"/>), правило аркуша стану — раз на рядок (<c>CROSS APPLY st</c>):
    /// доти SQL Server вбудовував <c>doc.fn_TemplateVersionOf</c> у п'ять місць, і на копії live (10 документів, 12 періодів)
    /// запит ішов ~64 с CPU. Правило й результат ті самі.
    /// </remarks>
    private const string NotSubmittedByPeriodTemplate = """
        SET NOCOUNT ON;
        /*ver*/
        SELECT p.PeriodKey AS PeriodKey,
               CAST(COUNT(s.SheetDefId) - COUNT(CASE WHEN nv.Id IS NOT NULL OR a.Status IN (1, 2) OR wv.Waived IS NOT NULL THEN 1 END) AS int) AS NotSubmitted
        FROM doc.Period p
        JOIN doc.Document d ON d.ProjectId = p.ProjectId
        LEFT JOIN cfg.TemplateVersion nv   -- B144: версія документа за період без подання й затвердження (None)
          ON nv.WorkflowMode = 1
         AND nv.Id = /*version*/
        JOIN doc.DocumentSheet s ON s.DocumentId = d.Id AND s.IsIncluded = 1
        CROSS APPLY (SELECT /*pss*/ AS SheetDefId) st
        LEFT JOIN wf.ApprovalState a
          ON a.DocumentId = s.DocumentId AND a.SheetDefId = st.SheetDefId AND a.PeriodKey = p.PeriodKey
         AND (a.SheetCopyId = s.Id OR (a.SheetCopyId IS NULL AND s.CopyOfId IS NULL))   -- RS: стан СВОГО рядка складу
        /*waiver*/   -- ✎ project-window §10.2: знятий з очікування — не «не подано»
        WHERE p.ProjectId = @projectId
          AND st.SheetDefId IS NOT NULL   -- B2 L1: аркуш є у версії ЦЬОГО періоду
        GROUP BY p.PeriodKey
        """;

    /// <summary>
    /// <see cref="NotSubmittedByPeriodTemplate"/> з правилом <see cref="PeriodSheetScope"/> (✎ B2 L1, знахідка 14) на кожен
    /// період <c>p.PeriodKey</c>: склад періоду й стан під аркушем версії цього періоду.
    /// </summary>
    private static readonly string NotSubmittedByPeriodSql = NotSubmittedByPeriodTemplate
        .Replace("/*ver*/", PeriodSheetScope.SqlProjectVersionTable("@projectId"), StringComparison.Ordinal)
        .Replace("/*version*/", PeriodSheetScope.SqlYearVersion("d", "p.PeriodKey"), StringComparison.Ordinal)
        .Replace("/*pss*/", PeriodSheetScope.SqlStateSheetDefIdYearTable("s", "d", "p.PeriodKey"), StringComparison.Ordinal)
        .Replace("/*waiver*/", SheetWaiverSql.OuterApply("wv", "s", "d", "p.PeriodKey"), StringComparison.Ordinal);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, int>> NotSubmittedSheetsByPeriodAsync(int projectId, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<PeriodSheetRow>(NotSubmittedByPeriodSql, new SqlParameter("@projectId", projectId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.PeriodKey, r => r.NotSubmitted);
    }

    /// <summary>Рядок агрегату не поданих аркушів; імена колонок — імена властивостей.</summary>
    public sealed record PeriodSheetRow(int PeriodKey, int NotSubmitted);

    /// <summary>Підсумкові групи по всіх проєктах періоду — один агрегатний запит без стелі.</summary>
    private async Task<IReadOnlyList<CampaignBucket>> BucketsAsync(int periodKey, int systemOffset, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<BucketRow>(TotalsSql, new SqlParameter("@periodKey", periodKey))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ✎ F-1: строк обрізано вікном проєкту (межі проєкту — у ключі групи SQL); групи з однаковим обрізаним строком
        // зливаються назад — класифікація залежить лише від строку, поясу й готовності.
        return rows
            .Select(r => (Row: r, Deadline: Clip(
                Deadline(r.DeadlineUtc),
                new ProjectWindowFacts(r.ProjectStart, r.ProjectEnd, r.WindowOffsetDays, r.TimeZoneId),
                systemOffset)))
            .GroupBy(x => (x.Deadline, x.Row.TimeZoneId, x.Row.AllApproved))
            .Select(g => new CampaignBucket(
                g.Key.Deadline, g.Key.TimeZoneId, g.Key.AllApproved, g.Sum(x => x.Row.Projects),
                g.Sum(x => x.Row.Documents), g.Sum(x => x.Row.Draft), g.Sum(x => x.Row.Submitted), g.Sum(x => x.Row.Approved),
                g.Sum(x => x.Row.Rejected), g.Sum(x => x.Row.Sheets), g.Sum(x => x.Row.NotSubmittedSheets),
                g.Sum(x => x.Row.WaivedSheets)))
            .ToList();
    }

    /// <summary>Рядок агрегату етапів; імена колонок — імена властивостей.</summary>
    public sealed record StageRow(
        int ProjectId, int Documents, int Draft, int Submitted, int Approved, int Rejected, int Sheets, int NotSubmittedSheets,
        int WaivedSheets);

    /// <summary>Рядок підсумкового агрегату; імена колонок — імена властивостей.</summary>
    public sealed record BucketRow(
        DateTime DeadlineUtc, string TimeZoneId, bool AllApproved, int Projects,
        int Documents, int Draft, int Submitted, int Approved, int Rejected, int Sheets, int NotSubmittedSheets,
        int WaivedSheets, DateOnly ProjectStart = default, DateOnly ProjectEnd = default, int? WindowOffsetDays = null);
}
