using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICampaignSummaryStore"/> (<c>BE-22</c>).</summary>
/// <remarks>
/// ⚠ The list of projects is given precisely by LINQ, but "the document state
/// is the worst of the states of its sheets" remains an aggregate over an aggregate, which
/// SQL Server does not accept without a derived table (the same reason for raw SQL as
/// in <see cref="DocumentListSummaryStore"/>). Rows go for at most
/// <c>limit</c> projects; totals - one aggregate over all projects of the period.
/// </remarks>
public sealed class CampaignSummaryStore(EcrDbContext db, IProjectWindowDefaults? windowDefaults = null) : ICampaignSummaryStore
{
    /// <summary>
    /// Stage counters per project; <c>/*projects*/</c> is a subquery of project identifiers.
    /// </summary>
    /// <remarks>
    /// ⛔ ONE text for the rows and for the totals: two copies of the "worst
    /// sheet state" rule would diverge, and the total would stop equalling the sum of the rows.
    ///
    /// ⚠ A sheet of the composition WITHOUT a <c>wf.ApprovalState</c> row is a draft: the state
    /// row appears only with the first submission (<c>S-17</c>). Statuses are
    /// <c>DocumentStatus</c> values: 0 Draft, 1 Submitted, 2 Approved,
    /// 3 Rejected. <c>PeriodKey</c> is in the predicate of the partitioned
    /// <c>wf.ApprovalState</c> (lesson <c>WR-05</c>).
    ///
    /// ✎ B144 (B75): a document sheet whose template version for the period is without submission and approval
    /// (<c>cfg.TemplateVersion.WorkflowMode = 1</c>, None), FINAL
    /// (B138): is counted as approved, not as a draft, and is not included in
    /// <c>NotSubmittedSheets</c>; the old state (version transfer) is not taken into account. The version follows the
    /// <c>SheetEditGate</c> rule: without a template - <c>doc.fn_VersionOf</c>, with a template - <c>doc.fn_TemplateVersionOf</c>.
    /// The <c>nv</c> join is in the same query (at most one row per document: <c>Id</c> is the key).
    ///
    /// ✎ project-window (stage 7, §10.2): a not-submitted sheet waived from expectation ("not submitted",
    /// <see cref="SheetWaiverSql"/>) is neither a draft nor rejected, but <c>WaivedSheets</c>; a document all of whose sheets
    /// are approved or waived is counted as approved (the project is "done", not "overdue").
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
    /// <see cref="ProjectStagesTemplate"/> with the <see cref="PeriodSheetScope"/> rule (✎ B2 L1, finding 14): the composition is in the period
    /// <c>@periodKey</c> (a sheet that is not in the period's version is not counted), the row state is under the sheet of the PERIOD's version: after
    /// a "from month" transfer the states of old periods lie on sheets of the old version, while the composition row is already on the current one.
    /// </summary>
    private static readonly string ProjectStagesSql = ProjectStagesTemplate
        .Replace("/*pss*/", PeriodSheetScope.SqlStateSheetDefId("s", "d", "@periodKey"), StringComparison.Ordinal)
        .Replace("/*waiver*/", SheetWaiverSql.OuterApply("wv", "s", "d", "@periodKey"), StringComparison.Ordinal);

    /// <summary>
    /// Totals over ALL projects of the period, grouped by term, time zone and readiness.
    /// </summary>
    /// <remarks>
    /// ✎ P-1124-3 (D-NEW): the reporting slice counter and the "slice exists" condition were removed together with the slices -
    /// "done" = all documents approved.
    ///
    /// ⚠ Groups, not one number per class: "overdue/at risk"
    /// depends on the project's time zone and the current moment, and is computed
    /// by <c>CampaignProgressRule</c> in the application. There are as many groups as there are different
    /// terms and time zones - a handful, not thousands of rows.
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

    /// <summary>Stages of the projects in the list (identifiers - as a JSON parameter).</summary>
    private static readonly string RowsSql = ProjectStagesSql.Replace(
        "/*projects*/", "SELECT CAST(j.value AS int) FROM OPENJSON(@projects) j", StringComparison.Ordinal);

    /// <summary>Totals: the same stages, but over all projects of the period.</summary>
    private static readonly string TotalsSql = BucketsSql.Replace(
        "/*stages*/",
        ProjectStagesSql.Replace(
            "/*projects*/", "SELECT p.ProjectId FROM doc.Period p WHERE p.PeriodKey = @periodKey", StringComparison.Ordinal),
        StringComparison.Ordinal);

    /// <inheritdoc />
    public async Task<CampaignProjectPage> ListAsync(int periodKey, int limit, CancellationToken ct)
    {
        // ⛔ The campaign is the projects in which this period EXISTS AT ALL. A list of all
        // projects of the system would show last year's ones together with the upcoming ones, and the question
        // "who is holding things up" would drown in rows it does not concern.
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
            // A project without a single document has no row in the aggregate - and this is not
            // the same as zeros "everything in drafts": the campaign has not started here.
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
    /// A term from the column; an unfilled bound (<c>0001-01-01</c>) means "not computed yet".
    /// </summary>
    /// <remarks>
    /// ⚠ Not "overdue since the first year AD": the bounds are written by
    /// <c>RecomputeBoundaries</c> when the calendar is built, and a period for which
    /// that has not happened yet simply has no term.
    /// </remarks>
    private static DateTime? Deadline(DateTime value)
        => value == default ? null : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>
    /// ✎ F-1 (owner decision 17.12, "a template cannot be wider than the project"): the submission term is no later than the end of the project
    /// window, <c>min(policy, window)</c>; a shorter policy stays as is. The same as the period state (<c>YearGraceWindow.Clip</c>).
    /// </summary>
    private static DateTime? Clip(DateTime? deadline, ProjectWindowFacts project, int systemOffset)
        => deadline is { } own ? ProjectWindowResolver.Instance.Resolve(project, systemOffset).Grace.Clip(own) : null;

    /// <summary>Stage counters per each project in the list.</summary>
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

    /// <summary>Not-submitted sheets of the project by period - one aggregate (<c>UI-33</c>, D1).</summary>
    /// <remarks>
    /// ⚠ <c>PeriodKey</c> is in the join predicate of the partitioned <c>wf.ApprovalState</c> (lesson <c>WR-05</c>);
    /// "submitted" - statuses 1 (Submitted) and 2 (Approved), the rest (no row, 0, 3) - not submitted.
    /// ✎ B144 (B75): a version sheet without submission and approval (None, the version is FOR THIS period) is not submitted at all,
    /// so it is not "not submitted" - the same rule and the same <c>nv</c> join as in <see cref="ProjectStagesSql"/>.
    /// ✎ fx-campaign-summary-perf: the period version - once per (template, period) of the project in <c>@pssVerY</c>
    /// (<see cref="PeriodSheetScope.SqlProjectVersionTable"/>), the state sheet rule - once per row (<c>CROSS APPLY st</c>):
    /// before that SQL Server inlined <c>doc.fn_TemplateVersionOf</c> in five places, and on a live copy (10 documents, 12 periods)
    /// the query ran ~64 s of CPU. The rule and the result are the same.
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
    /// <see cref="NotSubmittedByPeriodTemplate"/> with the <see cref="PeriodSheetScope"/> rule (✎ B2 L1, finding 14) for each
    /// period <c>p.PeriodKey</c>: the period composition and the state under the sheet of this period's version.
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

    /// <summary>Row of the not-submitted sheets aggregate; column names are property names.</summary>
    public sealed record PeriodSheetRow(int PeriodKey, int NotSubmitted);

    /// <summary>Totals groups over all projects of the period - one aggregate query without a ceiling.</summary>
    private async Task<IReadOnlyList<CampaignBucket>> BucketsAsync(int periodKey, int systemOffset, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<BucketRow>(TotalsSql, new SqlParameter("@periodKey", periodKey))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ✎ F-1: the term is clipped by the project window (project bounds are in the SQL group key); groups with the same clipped term
        // are merged back - the classification depends only on the term, time zone and readiness.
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

    /// <summary>Row of the stages aggregate; column names are property names.</summary>
    public sealed record StageRow(
        int ProjectId, int Documents, int Draft, int Submitted, int Approved, int Rejected, int Sheets, int NotSubmittedSheets,
        int WaivedSheets);

    /// <summary>Row of the totals aggregate; column names are property names.</summary>
    public sealed record BucketRow(
        DateTime DeadlineUtc, string TimeZoneId, bool AllApproved, int Projects,
        int Documents, int Draft, int Submitted, int Approved, int Rejected, int Sheets, int NotSubmittedSheets,
        int WaivedSheets, DateOnly ProjectStart = default, DateOnly ProjectEnd = default, int? WindowOffsetDays = null);
}
