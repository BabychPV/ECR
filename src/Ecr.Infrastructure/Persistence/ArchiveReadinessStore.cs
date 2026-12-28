using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Implementation of <see cref="IArchiveReadinessStore"/> and <see cref="IArchivedYearCheck"/> (✎ project-window, stage 7,
/// §10.1–10.2, §10.6 item 1).
/// </summary>
/// <remarks>
/// ⛔ Only reading of <c>doc.*</c>/<c>wf.*</c>/<c>itg.*</c>/<c>calc.*</c> and writing of <c>doc.SheetPeriodWaiver</c>; <c>arc.*</c> is not
/// touched. The "expected sheet" rule is the same as in <see cref="CampaignSummaryStore"/>: the period composition
/// (<see cref="PeriodSheetScope"/>), the <c>nv</c> join (a version without submission — a final sheet), the state of its own composition row.
/// </remarks>
public sealed class ArchiveReadinessStore(EcrDbContext db) : IArchiveReadinessStore, IArchivedYearCheck
{
    /// <summary>
    /// Project sheets × periods: state, "no submission" and "waived". <c>/*filter*/</c> — an extra condition from the caller.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>PeriodKey</c> — in the join predicate of the partitioned <c>wf.ApprovalState</c> (lesson <c>WR-05</c>). The sheet name is
    /// the copy's own name, otherwise the name of the period-version sheet.
    /// ✎ fx-archive-readiness-perf: the period version — once per (template, period) of the project in <c>@pssVerY</c>
    /// (<see cref="PeriodSheetScope.SqlProjectVersionTable"/>), and the state sheet rule — once per row (<c>CROSS APPLY st</c>):
    /// until then SQL Server inlined <c>doc.fn_TemplateVersionOf</c> into seven places of the query, and on the live copy (10 documents,
    /// 12 periods) the query took ~82 s CPU. The rule and the result are the same.
    /// </remarks>
    private const string SheetsTemplate = """
        SET NOCOUNT ON;
        /*ver*/
        SELECT d.Id AS DocumentId, d.BusinessKey AS DocumentName, s.Id AS DocumentSheetId,
               sd.Code AS SheetCode, COALESCE(s.NameOverrideL10n, sd.NameL10n) AS SheetNameJson,
               s.CopyOrdinal AS CopyOrdinal, p.PeriodKey AS PeriodKey,
               CAST(CASE WHEN nv.Id IS NOT NULL THEN 2 ELSE COALESCE(a.Status, 0) END AS int) AS Status,
               CAST(CASE WHEN nv.Id IS NOT NULL THEN 1 ELSE 0 END AS bit) AS NoWorkflow,
               CAST(CASE WHEN nv.Id IS NULL AND COALESCE(a.Status, 0) IN (0, 3) AND wv.Waived IS NOT NULL THEN 1 ELSE 0 END AS bit) AS Waived,
               CAST(CASE WHEN a.SubmittedAt IS NOT NULL THEN 1 ELSE 0 END AS bit) AS EverSubmitted
        FROM doc.Period p
        JOIN doc.Document d ON d.ProjectId = p.ProjectId
        LEFT JOIN cfg.TemplateVersion nv
          ON nv.WorkflowMode = 1
         AND nv.Id = /*version*/
        JOIN doc.DocumentSheet s ON s.DocumentId = d.Id AND s.IsIncluded = 1
        CROSS APPLY (SELECT /*pss*/ AS SheetDefId) st
        JOIN cfg.SheetDef sd ON sd.Id = st.SheetDefId
        LEFT JOIN wf.ApprovalState a
          ON a.DocumentId = s.DocumentId AND a.SheetDefId = st.SheetDefId AND a.PeriodKey = p.PeriodKey
         AND (a.SheetCopyId = s.Id OR (a.SheetCopyId IS NULL AND s.CopyOfId IS NULL))
        /*waiver*/
        WHERE p.ProjectId = @projectId /*filter*/
        """;

    private static readonly string SheetsSql = SheetsTemplate
        .Replace("/*ver*/", PeriodSheetScope.SqlProjectVersionTable("@projectId"), StringComparison.Ordinal)
        .Replace("/*version*/", PeriodSheetScope.SqlYearVersion("d", "p.PeriodKey"), StringComparison.Ordinal)
        .Replace("/*pss*/", PeriodSheetScope.SqlStateSheetDefIdYearTable("s", "d", "p.PeriodKey"), StringComparison.Ordinal)
        .Replace("/*waiver*/", SheetWaiverSql.OuterApply("wv", "s", "d", "p.PeriodKey"), StringComparison.Ordinal);

    /// <summary>Unapproved sheets (approved and final ones are not needed for readiness).</summary>
    private static readonly string PendingSheetsSql = SheetsSql.Replace(
        "/*filter*/", "AND nv.Id IS NULL AND COALESCE(a.Status, 0) <> 2", StringComparison.Ordinal);

    /// <summary>All sheets of one document.</summary>
    private static readonly string DocumentSheetsSql = SheetsSql.Replace(
        "/*filter*/", "AND d.Id = @documentId", StringComparison.Ordinal);

    /// <summary>
    /// Recalculations and syncs of the project queued or running — one aggregate.
    /// </summary>
    /// <remarks>
    /// ⚠ A recalculation — the <c>JobCode</c> of the recalculation marker with the project's document or with the project target/identifier
    /// (<see cref="JobListKinds.ProjectTargetPrefix"/>), or the job that will queue such recalculations for many documents of the
    /// project (<see cref="IProjectMonthsRecalculationJob"/>). A stream sync — the queue target
    /// <c>ICalcSubjectSyncJob~calc-subject-sync:{id}</c> for streams bound to the project (<c>calc.CalcSubjectProject</c>).
    /// Recurring Quartz syncs (a key by fingerprint) are not bound to a project — a limitation documented in the
    /// release notes.
    /// </remarks>
    private const string JobsSql = """
        SELECT
          (SELECT COUNT(*) FROM itg.JobProgress j
           WHERE j.State IN ('Queued', 'Running')
             AND ((j.JobCode = @recalcCode
                   AND (j.DocumentId IN (SELECT d.Id FROM doc.Document d WHERE d.ProjectId = @projectId)
                        OR j.TargetKey LIKE @projectPrefix ESCAPE '\'
                        OR j.JobId LIKE @projectPrefix ESCAPE '\'))
                  OR (j.JobCode = @monthsCode AND j.TargetKey LIKE @monthsPrefix))) AS Recalculations,
          (SELECT COUNT(*) FROM itg.JobProgress j
           WHERE j.State IN ('Queued', 'Running')
             AND j.TargetKey IN (SELECT CONCAT(N'ICalcSubjectSyncJob~calc-subject-sync:', c.CalcSubjectId)
                                 FROM calc.CalcSubjectProject c WHERE c.ProjectId = @projectId)) AS StreamSyncs
        """;

    /// <inheritdoc />
    public async Task<ArchiveReadinessData> ReadAsync(int projectId, DateTime utcNow, CancellationToken ct)
    {
        var sheets = await SheetsAsync(PendingSheetsSql, projectId, null, ct).ConfigureAwait(false);

        var reopens = await (from x in db.DocumentPeriodReopens.AsNoTracking()
                             where x.ClosedAt == null && x.OpenUntil > utcNow
                             join d in db.Documents.AsNoTracking() on x.DocumentId equals d.Id
                             where d.ProjectId == projectId
                             select x.PeriodKeyValue)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var prefix = JobListKinds.ProjectTargetPrefix(projectId)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal) + "%";
        var jobs = await db.Database
            .SqlQueryRaw<JobsRow>(
                JobsSql,
                new SqlParameter("@projectId", projectId),
                new SqlParameter("@recalcCode", JobListKinds.RecalculationJobCode),
                new SqlParameter("@projectPrefix", prefix),
                new SqlParameter("@monthsCode", ProjectMonthsJobs.Code),
                new SqlParameter("@monthsPrefix", ProjectMonthsJobs.TargetPrefixOf(projectId) + "%"))
            .SingleAsync(ct)
            .ConfigureAwait(false);

        return new ArchiveReadinessData(sheets, reopens, jobs.Recalculations, jobs.StreamSyncs);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SheetPeriodStatus>> DocumentSheetStatesAsync(
        int projectId, long documentId, CancellationToken ct)
        => SheetsAsync(DocumentSheetsSql, projectId, documentId, ct);

    /// <inheritdoc />
    public async Task<SheetWaiverTarget?> FindTargetAsync(long documentId, long? documentSheetId, CancellationToken ct)
    {
        var doc = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.ProjectId, d.BusinessKey })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return null;
        }

        if (documentSheetId is not { } sheetId)
        {
            return new SheetWaiverTarget(doc.Id, doc.ProjectId, doc.BusinessKey, SheetIncluded: true);
        }

        var sheet = await (from s in db.Set<DocumentSheet>().AsNoTracking()
                           where s.Id == sheetId && s.DocumentId == documentId
                           join sd in db.Set<Domain.Entities.Configuration.SheetDef>().AsNoTracking() on s.SheetDefId equals sd.Id
                           select new { s.IsIncluded, sd.Code })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return new SheetWaiverTarget(doc.Id, doc.ProjectId, doc.BusinessKey, sheet?.IsIncluded == true, sheet?.Code);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SheetPeriodWaiverView>> ListActiveWaiversAsync(int projectId, CancellationToken ct)
    {
        var rows = await (from w in db.SheetPeriodWaivers.AsNoTracking()
                          where w.RevokedAt == null
                          join d in db.Documents.AsNoTracking() on w.DocumentId equals d.Id
                          where d.ProjectId == projectId
                          join s in db.Set<DocumentSheet>().AsNoTracking() on w.DocumentSheetId equals (long?)s.Id into sheets
                          from s in sheets.DefaultIfEmpty()
                          join sd in db.Set<Domain.Entities.Configuration.SheetDef>().AsNoTracking()
                              on (s == null ? (int?)null : s.SheetDefId) equals (int?)sd.Id into defs
                          from sd in defs.DefaultIfEmpty()
                          join u in db.Users.AsNoTracking() on w.CreatedByUserId equals u.Id into users
                          from u in users.DefaultIfEmpty()
                          orderby d.BusinessKey, w.PeriodKeyValue, w.Id
                          select new
                          {
                              w.Id,
                              w.DocumentId,
                              d.BusinessKey,
                              w.DocumentSheetId,
                              SheetCode = sd == null ? null : sd.Code,
                              SheetName = sd == null ? null : sd.NameL10n,
                              NameOverride = s == null ? null : s.NameOverrideL10n,
                              CopyOrdinal = s == null ? (short)1 : s.CopyOrdinal,
                              w.PeriodKeyValue,
                              w.Reason,
                              CreatedBy = u == null ? null : u.DisplayName,
                              w.CreatedAt,
                          })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ConvertAll(r => new SheetPeriodWaiverView(
            r.Id,
            r.DocumentId,
            r.BusinessKey,
            r.DocumentSheetId,
            r.SheetCode,
            (r.NameOverride ?? r.SheetName)?.Values ?? new Dictionary<string, string>(),
            r.CopyOrdinal,
            r.PeriodKeyValue,
            r.Reason,
            r.CreatedBy,
            DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)));
    }

    /// <inheritdoc />
    public Task<SheetPeriodWaiver?> FindWaiverAsync(int waiverId, CancellationToken ct)
        => db.SheetPeriodWaivers.FirstOrDefaultAsync(w => w.Id == waiverId, ct);

    /// <inheritdoc />
    public Task<bool> ActiveWaiverExistsAsync(long documentId, long? documentSheetId, int? periodKey, CancellationToken ct)
        => db.SheetPeriodWaivers.AsNoTracking().AnyAsync(
            w => w.DocumentId == documentId
                 && w.RevokedAt == null
                 && w.DocumentSheetId == documentSheetId
                 && w.PeriodKeyValue == periodKey,
            ct);

    /// <inheritdoc />
    public void Add(SheetPeriodWaiver waiver) => db.SheetPeriodWaivers.Add(waiver);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListAutoArchiveCandidatesAsync(DateOnly periodEndBefore, CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.Status == ProjectStatus.Active && !p.IsArchiving && p.PeriodEnd < periodEndBefore)
            .OrderBy(p => p.Id)
            .Select(p => p.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public void DiscardChanges() => db.ChangeTracker.Clear();

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ArchivedPeriodKeysAsync(int fromPeriodKey, int toPeriodKey, CancellationToken ct)
    {
        // ⚠ The partition is shared by all projects: a run of ANY project that covered the period moved its data too. The decision is
        // by the direction of the LAST completed run that covered the period (a restore from the archive cancels the move).
        var runs = await db.ArchiveRuns.AsNoTracking()
            .Where(r => r.Status == "Completed" && r.FromPeriodKey <= toPeriodKey && r.ToPeriodKey >= fromPeriodKey)
            .Select(r => new { r.FromPeriodKey, r.ToPeriodKey, r.Direction, r.StartedAt, r.Id })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (runs.Count == 0)
        {
            return [];
        }

        var result = new List<int>();
        for (var key = fromPeriodKey; key <= toPeriodKey; key = key % 100 >= 12 ? ((key / 100) + 1) * 100 + 1 : key + 1)
        {
            var last = runs
                .Where(r => r.FromPeriodKey <= key && r.ToPeriodKey >= key)
                .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id)
                .FirstOrDefault();
            if (last is not null && last.Direction == ArchiveRun.ToArchive)
            {
                result.Add(key);
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<SheetPeriodStatus>> SheetsAsync(
        string sql, int projectId, long? documentId, CancellationToken ct)
    {
        var parameters = new List<object> { new SqlParameter("@projectId", projectId) };
        if (documentId is { } id)
        {
            parameters.Add(new SqlParameter("@documentId", id));
        }

        var rows = await db.Database
            .SqlQueryRaw<SheetRow>(sql, [.. parameters])
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ConvertAll(r => new SheetPeriodStatus(
            r.DocumentId,
            r.DocumentName,
            r.DocumentSheetId,
            r.SheetCode,
            LocalizedText.FromJson(r.SheetNameJson),
            r.CopyOrdinal,
            r.PeriodKey,
            r.Status,
            r.NoWorkflow,
            r.Waived,
            r.EverSubmitted));
    }

    /// <summary>A sheet × period row; column names are property names.</summary>
    public sealed record SheetRow(
        long DocumentId,
        string DocumentName,
        long DocumentSheetId,
        string SheetCode,
        string? SheetNameJson,
        short CopyOrdinal,
        int PeriodKey,
        int Status,
        bool NoWorkflow,
        bool Waived,
        bool EverSubmitted);

    /// <summary>A row of job counters.</summary>
    public sealed record JobsRow(int Recalculations, int StreamSyncs);
}
