using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ 25.11: видалення проєкту з усіма даними (<see cref="IProjectPurgeStore"/>, <c>PurgeProjectHandler</c>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Видалення йде НАЯВНИМИ сховищами, а не другою копією переліку таблиць: робочі дані документа —
/// <see cref="IDocumentDeletionStore.DeleteAsync"/> (той самий метод, що видаляє чернетку: комірки, рядки, екземпляри,
/// результати, прогони документа, чат, передачі, винятки місяців, блокування, дозволи, аркуші), рядок проєкту з
/// періодами, маршрутом, прив'язками шаблонів і грантами — <see cref="IProjectStore.DeleteAsync"/> (єдине дозволене
/// сторожем ФВ-1.15 місце). Тут — лише те, чого в чернетки бути не може: історія погодження (<c>wf.ApprovalEvent</c>,
/// <c>calc.SubmissionSnapshot</c>) і прогони рівня проєкту з їхніми кроками, входами, результатами, проблемами.
/// </para>
/// <para>
/// ✎ project-window (етап 4, §7.8; рішення 16-B): дані потоків розрахунку за місяці ЦЬОГО проєкту — рядки, запуски з
/// результатами, розбіжності й стани місяців НЕдовідкових потоків — видаляються разом із прив'язкою; місяці проєкту — ті,
/// чий власник (<c>StreamOwner</c>) цей проєкт. Довідкові потоки й місяці інших проєктів не чіпаються. Записи
/// <c>calc.CalcSubjectSourceProject</c> на проєкт видаляються, стара колонка <c>calc.CalcSubject.SourceProjectId</c> знімається.
/// </para>
/// <para>
/// ⚠ Журнали аудиту (<c>aud.*</c>) і архів (<c>arc.*</c>) НЕ видаляються: аудит незмінний, а проєкт з архівом сюди не
/// доходить (B69, відмова в обробнику).
/// </para>
/// </remarks>
public sealed class ProjectPurgeStore(
    EcrDbContext db,
    IDocumentDeletionStore documents,
    IProjectStore projects,
    IDependencyGraphProvider graph) : IProjectPurgeStore
{
    private sealed class ProjectRow
    {
        public string Code { get; set; } = null!;
        public int Status { get; set; }
        public bool IsArchiving { get; set; }
        public string? SettingsJson { get; set; }

        public bool ExcludeFromSources { get; set; }
    }

    /// <inheritdoc />
    public Task LockProjectAsync(int projectId, CancellationToken ct)
        => db.Database.SqlQuery<int>($"SELECT p.Id AS Value FROM doc.Project AS p WITH (UPDLOCK, ROWLOCK) WHERE p.Id = {projectId}").ToListAsync(ct);

    /// <inheritdoc />
    public async Task<ProjectPurgeFacts?> ReadFactsAsync(int projectId, bool lockForDelete, CancellationToken ct)
    {
        // ⚠ UPDLOCK у транзакції видалення: паралельна активація/архівація чи нова прив'язка чекають кінця видалення.
        var row = lockForDelete
            ? await db.Database.SqlQuery<ProjectRow>($"""
                SELECT p.Code AS Code, CAST(p.Status AS int) AS Status, p.IsArchiving AS IsArchiving, p.ExternalSettingsJson AS SettingsJson, p.ExcludeFromSources AS ExcludeFromSources
                  FROM doc.Project AS p WITH (UPDLOCK, ROWLOCK)
                 WHERE p.Id = {projectId}
                """).FirstOrDefaultAsync(ct).ConfigureAwait(false)
            : await db.Database.SqlQuery<ProjectRow>($"""
                SELECT p.Code AS Code, CAST(p.Status AS int) AS Status, p.IsArchiving AS IsArchiving, p.ExternalSettingsJson AS SettingsJson, p.ExcludeFromSources AS ExcludeFromSources
                  FROM doc.Project AS p
                 WHERE p.Id = {projectId}
                """).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var docs = await (
                from d in db.Documents.AsNoTracking()
                where d.ProjectId == projectId
                join t in db.Templates.AsNoTracking() on d.TemplateId equals (int?)t.Id into tj
                from t in tj.DefaultIfEmpty()
                orderby d.Id
                select new { d.Id, d.BusinessKey, TemplateCode = t == null ? null : t.Code })
            .ToListAsync(ct).ConfigureAwait(false);
        var docIds = docs.Select(d => d.Id).ToList();

        var documentRows = new List<ProjectPurgeDocument>(docs.Count);
        foreach (var doc in docs)
        {
            documentRows.Add(new ProjectPurgeDocument(doc.Id, doc.BusinessKey, doc.TemplateCode, await CellCountAsync(doc.Id, ct).ConfigureAwait(false)));
        }

        var runIds = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.ProjectId == projectId || (r.DocumentId != null && docIds.Contains(r.DocumentId.Value)))
            .Select(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var counts = new ProjectPurgeCounts(
            Cells: documentRows.Sum(d => d.Cells),
            CalculationResults: await db.CalculationResults.AsNoTracking()
                .LongCountAsync(r => (r.DocumentId != null && docIds.Contains(r.DocumentId.Value)) || runIds.Contains(r.CalculationRunId), ct).ConfigureAwait(false),
            CalculationRuns: runIds.Count,
            CalculationIssues: await db.CalculationIssues.AsNoTracking()
                .LongCountAsync(i => (i.DocumentId != null && docIds.Contains(i.DocumentId.Value)) || runIds.Contains(i.CalculationRunId), ct).ConfigureAwait(false),
            ApprovalEvents: await db.ApprovalEvents.AsNoTracking()
                .LongCountAsync(e => docIds.Contains(e.DocumentId), ct).ConfigureAwait(false),
            ApprovalStates: await db.ApprovalStates.AsNoTracking()
                .LongCountAsync(s => docIds.Contains(s.DocumentId), ct).ConfigureAwait(false),
            SubmissionSnapshots: await db.SubmissionSnapshots.AsNoTracking()
                .LongCountAsync(s => docIds.Contains(s.DocumentId), ct).ConfigureAwait(false),
            Periods: await db.Periods.AsNoTracking().LongCountAsync(p => p.ProjectId == projectId, ct).ConfigureAwait(false));

        var months = await db.TableInstances.AsNoTracking()
            .Where(i => docIds.Contains(i.DocumentId))
            .Select(i => i.PeriodKeyValue)
            .Distinct()
            .OrderBy(k => k)
            .ToListAsync(ct).ConfigureAwait(false);

        var archived = docIds.Count == 0
            ? []
            : await db.Database.SqlQuery<int>($"""
                SELECT DISTINCT a.PeriodKey AS Value
                  FROM arc.TableInstance AS a
                 WHERE a.DocumentId IN (SELECT CAST([value] AS bigint) FROM OPENJSON({JsonSerializer.Serialize(docIds)}))
                """).OrderBy(k => k).ToListAsync(ct).ConfigureAwait(false);

        // ✎ R3 C2-b: мапи подій на ВЛАСНІ документи — окремий перелік (інша причина й інший вихід: прибрати в Sources),
        // а не «залежні інших проєктів».
        var eventMaps = await EventMapDependantsAsync(db, row.Code, docIds, ct).ConfigureAwait(false);
        var dependants = await SourceDependantsAsync(db, graph, projectId, row.ExcludeFromSources, docIds, ct).ConfigureAwait(false);

        // ✎ R3 C2-f: місяці із затвердженими аркушами — видаляються без повернення; у перегляд і журнал.
        var approvedMonths = await db.ApprovalStates.AsNoTracking()
            .Where(s => docIds.Contains(s.DocumentId) && s.Status == Domain.Enums.DocumentStatus.Approved)
            .Select(s => s.PeriodKey)
            .Distinct()
            .OrderBy(k => k)
            .ToListAsync(ct).ConfigureAwait(false);

        // ✎ R3 C2-g: проєкт золотих тестів HSE400 — попередження (інструменти tools/hse400), не блок: вирішує людина.
        var warnings = ProjectPurgeWarnings.For(row.ExcludeFromSources);

        // ✎ integ-calc-pi-1 (review MED-3): потоки розрахунку, привʼязані до проєкту, — звʼязки підуть разом із ним.
        var streams = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.ProjectId == projectId
                join s in db.CalcSubjects.AsNoTracking() on l.CalcSubjectId equals s.Id
                orderby s.Code
                select s.Code)
            .ToListAsync(ct).ConfigureAwait(false);

        // ✎ project-window (§7.8): дані потоків за місяці цього проєкту — кількості до видалення.
        var streamData = await StreamCountsAsync(projectId, await OwnedStreamMonthsAsync(projectId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        return new ProjectPurgeFacts(
            row.Code,
            (Domain.Enums.ProjectStatus)row.Status,
            row.IsArchiving,
            // ⚠ Основна версія — лише для журналу змін; читає її ProjectStore (дозволене сторожем B74 місце).
            (await projects.GetDeletionFactsAsync(projectId, ct).ConfigureAwait(false))?.TemplateVersionId ?? 0,
            documentRows,
            counts,
            months,
            archived,
            dependants,
            eventMaps,
            approvedMonths,
            warnings,
            ProjectPurgeProgress.Parse(row.SettingsJson),
            streams)
        {
            CalcSubjectStreamData = streamData,
        };
    }

    /// <summary>
    /// ✎ project-window (§7.8): місяці НЕдовідкових потоків, якими володіє проєкт, — перший день місяця в датах проєкту
    /// (<c>PeriodStart…PeriodEnd</c>, без зміщень) і в датах жодного іншого проєкту прив'язок потоку (те саме, що
    /// <c>StreamOwner.OwnerOf</c> / <c>calc.fn_StreamOwner</c> = цей проєкт). Довідковий потік — без методології й без правил рядка.
    /// </summary>
    private async Task<List<(int SubjectId, List<int> Keys)>> OwnedStreamMonthsAsync(int projectId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.PeriodStart, p.PeriodEnd })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (project is null)
        {
            return [];
        }

        var subjects = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.ProjectId == projectId
                join s in db.CalcSubjects.AsNoTracking() on l.CalcSubjectId equals s.Id
                where s.MethodologyId != null || db.CalcSubjectMethodologyRules.Any(r => r.CalcSubjectId == s.Id)
                orderby s.Id
                select s.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        if (subjects.Count == 0)
        {
            return [];
        }

        var others = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where subjects.Contains(l.CalcSubjectId) && l.ProjectId != projectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                select new { l.CalcSubjectId, p.PeriodStart, p.PeriodEnd })
            .ToListAsync(ct).ConfigureAwait(false);

        var months = new List<DateOnly>();
        var first = new DateOnly(project.PeriodStart.Year, project.PeriodStart.Month, 1);
        for (var month = first < project.PeriodStart ? first.AddMonths(1) : first; month <= project.PeriodEnd; month = month.AddMonths(1))
        {
            months.Add(month);
        }

        var result = new List<(int, List<int>)>(subjects.Count);
        foreach (var subject in subjects)
        {
            var rivals = others.Where(o => o.CalcSubjectId == subject).ToList();
            var keys = months
                .Where(m => !rivals.Exists(o => m >= o.PeriodStart && m <= o.PeriodEnd))
                .Select(m => (m.Year * 100) + m.Month)
                .ToList();
            if (keys.Count > 0)
            {
                result.Add((subject, keys));
            }
        }

        return result;
    }

    private async Task<ProjectPurgeStreamCounts> StreamCountsAsync(int projectId, List<(int SubjectId, List<int> Keys)> owned, CancellationToken ct)
    {
        long rows = 0, runs = 0, results = 0, issues = 0, periods = 0, approved = 0;
        foreach (var (subject, keys) in owned)
        {
            rows += await db.CalcSubjectSourceRows.AsNoTracking().LongCountAsync(r => r.CalcSubjectId == subject && keys.Contains(r.PeriodKey), ct).ConfigureAwait(false);
            runs += await db.CalculationRuns.AsNoTracking()
                .LongCountAsync(r => r.CalcSubjectId == subject && r.PeriodKey != null && keys.Contains(r.PeriodKey.Value), ct).ConfigureAwait(false);
            results += await db.CalculationResults.AsNoTracking().LongCountAsync(r => r.CalcSubjectId == subject && keys.Contains(r.PeriodKey), ct).ConfigureAwait(false);
            issues += await db.CalcSubjectIssues.AsNoTracking().LongCountAsync(i => i.CalcSubjectId == subject && keys.Contains(i.PeriodKey), ct).ConfigureAwait(false);
            periods += await db.CalcSubjectPeriods.AsNoTracking().LongCountAsync(p => p.CalcSubjectId == subject && keys.Contains(p.PeriodKey), ct).ConfigureAwait(false);
            approved += await db.CalcSubjectPeriods.AsNoTracking()
                .LongCountAsync(p => p.CalcSubjectId == subject && keys.Contains(p.PeriodKey) && p.Status == CalcSubjectPeriodStatus.Approved, ct).ConfigureAwait(false);
        }

        var years = await db.CalcSubjectSourceProjects.AsNoTracking().CountAsync(x => x.ProjectId == projectId, ct).ConfigureAwait(false);
        return new ProjectPurgeStreamCounts(rows, runs, results, issues, periods, years, approved);
    }

    /// <summary>
    /// ✎ project-window (§7.8; рішення 16-B): видаляє дані потоків за місяці проєкту — до зняття прив'язок (власник місяця
    /// рахується з них). ⛔ Лише гарячі таблиці <c>calc.*</c>; <c>arc.*</c> не чіпається.
    /// </summary>
    private async Task PurgeStreamDataAsync(int projectId, CancellationToken ct)
    {
        foreach (var (subject, keys) in await OwnedStreamMonthsAsync(projectId, ct).ConfigureAwait(false))
        {
            var runIds = await db.CalculationRuns.AsNoTracking()
                .Where(r => r.CalcSubjectId == subject && r.PeriodKey != null && keys.Contains(r.PeriodKey.Value))
                .Select(r => r.Id)
                .ToListAsync(ct).ConfigureAwait(false);

            // ⛔ По одному ключу на DELETE (X1-03): рівність за PeriodKey — відсічка партицій.
            foreach (var key in keys)
            {
                if (runIds.Count > 0)
                {
                    await db.CalculationSteps.Where(s => s.PeriodKey == key && runIds.Contains(s.CalculationRunId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                    await db.CalculationInputs.Where(i => i.PeriodKey == key && runIds.Contains(i.CalculationRunId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                }

                await db.CalculationResults.Where(r => r.PeriodKey == key && r.CalcSubjectId == subject).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.CalcSubjectSourceRows.Where(r => r.CalcSubjectId == subject && r.PeriodKey == key).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.CalcSubjectIssues.Where(i => i.CalcSubjectId == subject && i.PeriodKey == key).ExecuteDeleteAsync(ct).ConfigureAwait(false);

                // Стан місяця (погодження, вказівник LastRunId на запуск, якого вже не буде) — разом із даними місяця.
                await db.CalcSubjectPeriods.Where(p => p.CalcSubjectId == subject && p.PeriodKey == key).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            if (runIds.Count > 0)
            {
                await CalculationIssueRunCleanup.DeleteForRunsAsync(db, runIds, ct).ConfigureAwait(false);
                foreach (var chunk in runIds.Chunk(1_000))
                {
                    await db.CalculationRuns.Where(r => chunk.Contains(r.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<ProjectPurgeResult> PurgeAsync(int projectId, IReadOnlyList<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        return await GuardConcurrentChangeAsync(projectId, () => PurgeCoreAsync(projectId, documentIds, ct)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ProjectPurgeResult> PurgeDocumentsAsync(int projectId, IReadOnlyList<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        return await GuardConcurrentChangeAsync(projectId, () => PurgeDocumentsCoreAsync(documentIds, ct)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task PurgeProjectRowsAsync(int projectId, CancellationToken ct)
        => await GuardConcurrentChangeAsync(projectId, async () =>
        {
            await PurgeProjectRowsCoreAsync(projectId, ct).ConfigureAwait(false);
            return 0;
        }).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task MarkPurgeIncompleteAsync(int projectId, ProjectPurgeProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        // ⛔ Маркер — у наявній колонці (без DDL), як `migratingTo`: інші властивості JSON (кількість періодів) не чіпаються.
        var marker = JsonSerializer.Serialize(new { deleted = progress.Deleted, total = progress.Total });
        var whole = JsonSerializer.Serialize(new Dictionary<string, object> { [ProjectPurgeProgress.MarkerProperty] = new { deleted = progress.Deleted, total = progress.Total } });
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.Project
               SET ExternalSettingsJson = CASE
                       WHEN ExternalSettingsJson IS NULL OR ISJSON(ExternalSettingsJson) <> 1
                           THEN {whole}
                       ELSE JSON_MODIFY(ExternalSettingsJson, '$.purgePending', JSON_QUERY({marker})) END
             WHERE Id = {projectId}
            """, ct).ConfigureAwait(false);
    }

    private static async Task<T> GuardConcurrentChangeAsync<T>(int projectId, Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 547)
        {
            // ✎ R3 C2-e: під час видалення в проєкті з'явився рядок, якого немає у фактах (новий документ, період, прогін):
            // DELETE падає на FK. Транзакція викликача відкочується — нічого не видалено; людині 409 з причиною, не 500.
            throw new Application.Errors.ConcurrencyConflictException(
                "ECR-PRD-0409",
                $"Проєкт {projectId} змінився під час видалення (FK: {ex.Message}). Нічого не видалено — повторіть.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.purgeConcurrentChange",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }
    }

    private async Task<ProjectPurgeResult> PurgeCoreAsync(int projectId, IReadOnlyList<long> documentIds, CancellationToken ct)
    {
        var result = await PurgeDocumentsCoreAsync(documentIds, ct).ConfigureAwait(false);
        await PurgeProjectRowsCoreAsync(projectId, ct).ConfigureAwait(false);
        return result;
    }

    private async Task<ProjectPurgeResult> PurgeDocumentsCoreAsync(IReadOnlyList<long> documentIds, CancellationToken ct)
    {
        // ✎ R3 C2-d: задачі документів проєкту — та сама семантика, що «Скасувати» в черзі (DbJobQueue.RequestCancelAsync):
        // у черзі — Cancelled одразу, виконувана — позначка CancelRequestedAt (робітник зупиниться на найближчій перевірці).
        // Рядки задач лишаються історією (itg.JobProgress без FK на документ).
        var cancelledJobs = documentIds.Count == 0
            ? 0
            : await db.Database.ExecuteSqlAsync($"""
                UPDATE itg.JobProgress
                   SET [State] = CASE WHEN [State] = 'Queued' THEN 'Cancelled' ELSE [State] END,
                       CancelRequestedAt = CASE WHEN [State] = 'Running'
                           THEN ISNULL(CancelRequestedAt, SYSUTCDATETIME()) ELSE CancelRequestedAt END,
                       UpdatedAt = SYSUTCDATETIME()
                 WHERE [State] IN ('Queued', 'Running')
                   AND DocumentId IN (SELECT CAST([value] AS bigint) FROM OPENJSON({JsonSerializer.Serialize(documentIds)}))
                """, ct).ConfigureAwait(false);

        long cells = 0;
        foreach (var documentId in documentIds)
        {
            // Історія погодження — FK на документ без каскаду; у чернетки її немає, тому DocumentDeletionStore її не чіпає.
            // ⚠ Рівність за PeriodKey (відсічка партицій): ключі — з самих рядків документа.
            foreach (var key in await db.ApprovalEvents.AsNoTracking().Where(e => e.DocumentId == documentId)
                         .Select(e => e.PeriodKey).Distinct().ToListAsync(ct).ConfigureAwait(false))
            {
                await db.ApprovalEvents.Where(e => e.PeriodKey == key && e.DocumentId == documentId)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            foreach (var key in await db.SubmissionSnapshots.AsNoTracking().Where(s => s.DocumentId == documentId)
                         .Select(s => s.PeriodKey).Distinct().ToListAsync(ct).ConfigureAwait(false))
            {
                await db.SubmissionSnapshots.Where(s => s.PeriodKey == key && s.DocumentId == documentId)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            cells += await documents.DeleteAsync(documentId, ct).ConfigureAwait(false);
        }

        return new ProjectPurgeResult(cells, cancelledJobs);
    }

    private async Task PurgeProjectRowsCoreAsync(int projectId, CancellationToken ct)
    {
        // Прогони рівня проєкту (DocumentId = NULL): кроки, входи, результати й проблеми — FK на прогін.
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .Select(r => new { r.Id, r.PeriodKey })
            .ToListAsync(ct).ConfigureAwait(false);
        if (runs.Count > 0)
        {
            var runIds = runs.Select(r => r.Id).ToList();
            var keys = runs.Where(r => r.PeriodKey is not null).Select(r => r.PeriodKey!.Value).ToHashSet();
            keys.Add(0);
            keys.UnionWith(await db.Periods.AsNoTracking().Where(p => p.ProjectId == projectId)
                .Select(p => p.PeriodKeyValue).ToListAsync(ct).ConfigureAwait(false));

            // ⛔ По одному ключу на DELETE (X1-03): рівність за PeriodKey — відсічка партицій найбільших таблиць.
            foreach (var key in keys.Order())
            {
                await db.CalculationSteps.Where(s => s.PeriodKey == key && runIds.Contains(s.CalculationRunId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.CalculationInputs.Where(i => i.PeriodKey == key && runIds.Contains(i.CalculationRunId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.CalculationResults.Where(r => r.PeriodKey == key && runIds.Contains(r.CalculationRunId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            await CalculationIssueRunCleanup.DeleteForRunsAsync(db, runIds, ct).ConfigureAwait(false);
            await db.CalculationRuns.Where(r => runIds.Contains(r.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        // ✎ project-window (§7.8): дані потоків за місяці проєкту — ДО зняття прив'язок.
        await PurgeStreamDataAsync(projectId, ct).ConfigureAwait(false);

        // Похідні рядки проєкту: погодження перерахунку, звʼязки потоків розрахунку (integ-calc-pi-1, MED-3: потік лишається;
        // ✎ §7.8: записи «рік → проєкт-джерело» на цей проєкт і стара колонка джерела), історія архівацій (даних в архіві
        // немає — B69 відмова раніше),
        // пари перейменувань проєкту (B127), скоупи стабільних вʼюх (B129, перебудовує rpt.usp_GenerateStableViews).
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM calc.RecalculationApproval WHERE ProjectId = {projectId};
            DELETE FROM calc.CalcSubjectProjectFilter WHERE ProjectId = {projectId};
            DELETE FROM calc.CalcSubjectProject WHERE ProjectId = {projectId};
            DELETE FROM calc.CalcSubjectSourceProject WHERE ProjectId = {projectId};
            UPDATE calc.CalcSubject SET SourceProjectId = NULL WHERE SourceProjectId = {projectId};
            DELETE FROM itg.ArchiveRun WHERE ProjectId = {projectId};
            DELETE FROM cfg.ColumnRenameProject WHERE ProjectId = {projectId};
            DELETE FROM doc.ProjectWindowChange WHERE ProjectId = {projectId};
            IF OBJECT_ID(N'rpt.ViewProjectScope', N'U') IS NOT NULL
                DELETE FROM rpt.ViewProjectScope WHERE ProjectId = {projectId};
            """, ct).ConfigureAwait(false);

        await projects.DeleteAsync(projectId, ct).ConfigureAwait(false);
    }

    private Task<long> CellCountAsync(long documentId, CancellationToken ct)
    {
        var instances = db.TableInstances.Where(i => i.DocumentId == documentId);
        var rows = db.TableRows.Where(r => instances.Any(i => i.Id == r.TableInstanceId && i.PeriodKeyValue == r.PeriodKeyValue));
        return db.CellValues.AsNoTracking()
            .LongCountAsync(c => rows.Any(r => r.Id == c.TableRowId && r.PeriodKeyValue == c.PeriodKeyValue), ct);
    }

    /// <summary>Мапа подій джерела на документ проєкту — налаштована інтеграція (L10-06): мовчки не видаляється.</summary>
    internal static async Task<List<ProjectPurgeDependant>> EventMapDependantsAsync(EcrDbContext db, string projectCode, List<long> docIds, CancellationToken ct)
    {
        var mapped = await db.SourceEventMaps.AsNoTracking()
            .Where(m => docIds.Contains(m.DocumentId))
            .Select(m => m.DocumentId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        if (mapped.Count == 0)
        {
            return [];
        }

        return await db.Documents.AsNoTracking()
            .Where(d => mapped.Contains(d.Id))
            .OrderBy(d => d.Id)
            .Select(d => new ProjectPurgeDependant(d.Id, d.BusinessKey, projectCode, "SourceEventMap"))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// B80: документ цього проєкту — ОБРАНЕ джерело зв'язки за рік (той самий вибір, що в завантажувачі:
    /// <see cref="DocumentSourceStore.ChosenSourceDocumentAsync(IReadOnlyCollection{int}, int, CancellationToken, int?)"/>),
    /// і за той рік є документи-споживачі в інших проєктах (шаблон-споживач — з графа залежностей).
    /// </summary>
    /// <remarks>
    /// ✎ hse400-direct-ref P2: ключ — шаблон-джерело; споживач лише прямого посилання (<c>DOCVALUE</c>) читає документ СВОГО
    /// проєкту — видалення ПРОЄКТУ прибирає його разом із джерелом, тож не блокує. ✎ AC-22: видалення ДОКУМЕНТА
    /// (<paramref name="excludeProjectId"/> = <c>null</c>) лишає такого споживача без джерела — залежні й документи ТОГО САМОГО
    /// проєкту з прямим посиланням (і коли зв'язка B80 теж є); документ-джерело обирається в межах цього проєкту.
    /// </remarks>
    /// <param name="db">Контекст.</param>
    /// <param name="graph">Граф залежностей.</param>
    /// <param name="excludeProjectId">
    /// Видалення проєкту: споживачі ЦЬОГО проєкту зникають разом із ним, тож не залежні. <c>null</c> — видалення документа
    /// (✎ 29.11, document-purge): залежний будь-який ІНШИЙ документ, зокрема того самого проєкту.
    /// </param>
    /// <param name="excludedFromSources">Проєкт документів-джерел позначено «не є джерелом даних» (<c>Project.ExcludeFromSources</c>).</param>
    /// <param name="docIds">Документи, що видаляються.</param>
    /// <param name="ct">Скасування.</param>
    internal static async Task<List<ProjectPurgeDependant>> SourceDependantsAsync(
        EcrDbContext db, IDependencyGraphProvider graph, int? excludeProjectId, bool excludedFromSources, List<long> docIds, CancellationToken ct)
    {
        // ⚠ Проєкт «не є джерелом даних» (золоті тести, синтетичний ввід) джерелом не обирається ніколи — залежних у нього немає.
        if (docIds.Count == 0 || excludedFromSources)
        {
            return [];
        }

        var bindings = (await SourceLinks.LoadAsync(db, ct).ConfigureAwait(false))
            .Select(l => new { Id = l.SourceTemplateId, l.EdgeKey, l.Code })
            .ToList();
        if (bindings.Count == 0)
        {
            return [];
        }

        var store = new DocumentSourceStore(db, graph);
        var dependencies = (await graph.GetAsync(ct).ConfigureAwait(false)).TemplateDependencies;
        var result = new List<ProjectPurgeDependant>();
        foreach (var binding in bindings)
        {
            // Пряме посилання залежить лише від документа СВОГО проєкту: видалення проєкту прибирає обох, видалення документа — ні.
            var consumers = excludeProjectId is not null
                ? []
                : dependencies.Where(d => d.EdgeKey == binding.EdgeKey).Select(d => d.ConsumerTemplateId).Distinct().ToList();
            if (consumers.Count == 0)
            {
                continue;
            }

            var tableIds = await SourceLinks.TableIdsAsync(db, binding.Id, ct).ConfigureAwait(false);
            if (tableIds.Count == 0)
            {
                continue;
            }

            var years = (await db.TableInstances.AsNoTracking()
                    .Where(i => docIds.Contains(i.DocumentId) && tableIds.Contains(i.TableDefId) && i.SheetCopyId == null)
                    .Select(i => i.PeriodKeyValue / 100)
                    .Distinct()
                    .ToListAsync(ct).ConfigureAwait(false))
                .Order();

            // Пряме посилання — обране джерело в проєкті документа, що видаляється.
            List<int?> projects = await db.Documents.AsNoTracking().Where(d => docIds.Contains(d.Id)).Select(d => (int?)d.ProjectId).Distinct()
                    .ToListAsync(ct).ConfigureAwait(false);
            foreach (var (year, sourceProject) in years.SelectMany(y => projects.Select(project => (y, project))))
            {
                var chosen = await store.ChosenSourceDocumentAsync(tableIds, year, ct, sourceProject).ConfigureAwait(false);
                if (chosen is null || !docIds.Contains(chosen.DocumentId))
                {
                    continue;
                }

                var yearStart = year * 100;
                var yearEnd = (year + 1) * 100;
                var candidates =
                    from i in db.TableInstances.AsNoTracking()
                    where i.PeriodKeyValue >= yearStart && i.PeriodKeyValue < yearEnd
                    join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                    where consumers.Contains(v.TemplateId)
                    join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                    join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                    select new { d.Id, d.ProjectId, d.BusinessKey, ProjectCode = p.Code };
                candidates = excludeProjectId is { } projectId
                    ? candidates.Where(c => c.ProjectId != projectId)
                    : candidates.Where(c => !docIds.Contains(c.Id) && (sourceProject == null || c.ProjectId == sourceProject));
                var found = await candidates
                    .Distinct()
                    .ToListAsync(ct).ConfigureAwait(false);

                result.AddRange(found
                    .OrderBy(f => f.Id)
                    .Select(f => new ProjectPurgeDependant(
                        f.Id, f.BusinessKey, f.ProjectCode, $"Source:{binding.Code}:{year.ToString(System.Globalization.CultureInfo.InvariantCulture)}")));
            }
        }

        return [.. result.DistinctBy(r => (r.DocumentId, r.Reason))];
    }
}
