// src/Ecr.Infrastructure/Persistence/Deletion/SourceDeleteImpactProviders.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence.Deletion;

/// <summary>
/// ✎ integ-source-delete-cascade (DESIGN §4): збирачі наслідків — по одному на вид залежності, кожен за ключем сутності, потоку
/// чи коду. Жодних кодів джерел, транспортів чи методологій: нова залежність — новий збирач або новий FK (план підхопить сам).
/// </summary>
public static class SourceDeleteImpactProviders
{
    /// <summary>Усі збирачі (порядок — порядок груп у перегляді).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="clock">Годинник.</param>
    public static IReadOnlyList<ISourceDeleteImpactProvider> Create(EcrDbContext db, IClock clock) =>
    [
        new ScopeImpactProvider(db),
        new RowCountImpactProvider(db),
        new StreamImpactProvider(db),
        new DocumentImpactProvider(db),
        new ArchiveImpactProvider(db),
        new ArchiveTransferRunningProvider(db, clock),
        new StreamValueImpactProvider(db),
        new ShadowImpactProvider(db),
        new ConfigurationImpactProvider(db),
        new RunningImpactProvider(db, clock),
    ];

    internal static string Months(IEnumerable<int> periods)
    {
        var list = periods.Distinct().Order().ToList();
        return list.Count <= 6
            ? string.Join(", ", list.Select(p => p.ToString(CultureInfo.InvariantCulture)))
            : string.Create(CultureInfo.InvariantCulture, $"{list[0]}…{list[^1]} ({list.Count})");
    }
}

/// <summary>Що зникає саме: сутності й потоки (каскадно для з'єднання й сутності).</summary>
public sealed class ScopeImpactProvider(EcrDbContext db) : ISourceDeleteImpactProvider
{
    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        var entityIds = impact.Scope.EntityIds.ToList();
        var streamIds = impact.Scope.StreamIds.ToList();
        if (impact.Scope.Kind != SourceDeletionKind.CalcSubject)
        {
            var entities = await db.SourceEntities.AsNoTracking().Where(e => entityIds.Contains(e.Id)).OrderBy(e => e.Code)
                .Select(e => new SourceDeleteImpactItem(e.Code, e.DisplayName, e.IsActive ? "Active" : "Inactive", e.EntityPath))
                .ToListAsync(ct).ConfigureAwait(false);
            impact.AddGroup(SourceDeleteImpactKinds.Entities, entities);
        }

        var months = await db.CalcSubjectPeriods.AsNoTracking().Where(p => streamIds.Contains(p.CalcSubjectId))
            .GroupBy(p => p.CalcSubjectId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct).ConfigureAwait(false);
        var results = await db.CalculationResults.AsNoTracking().Where(r => r.CalcSubjectId != null && streamIds.Contains(r.CalcSubjectId.Value))
            .GroupBy(r => r.CalcSubjectId!.Value).Select(g => new { g.Key, Count = g.LongCount() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct).ConfigureAwait(false);
        var streams = await db.CalcSubjects.AsNoTracking().Where(s => streamIds.Contains(s.Id)).OrderBy(s => s.Code)
            .Select(s => new { s.Id, s.Code, s.Name, s.IsActive }).ToListAsync(ct).ConfigureAwait(false);

        // Detail — «місяців/результатів» (числа; підпис будує клієнт мовою людини).
        impact.AddGroup(
            SourceDeleteImpactKinds.Streams,
            [.. streams.Select(s => new SourceDeleteImpactItem(
                s.Code, s.Name, s.IsActive ? "Active" : "Inactive",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{months.GetValueOrDefault(s.Id)}/{results.GetValueOrDefault(s.Id)}")))]);
    }
}

/// <summary>Скільки рядків зникне — за кожною таблицею плану стирання (FK моделі EF).</summary>
public sealed class RowCountImpactProvider(EcrDbContext db) : ISourceDeleteImpactProvider
{
    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        foreach (var (table, count) in await new SourceDeletionStore(db).CountAsync(impact.Scope, ct).ConfigureAwait(false))
        {
            impact.AddCount(table, count);
        }
    }
}

/// <summary>Погоджені місяці потоків — блок (спершу Reopen): погоджене незмінне.</summary>
public sealed class StreamImpactProvider(EcrDbContext db) : ISourceDeleteBlockerProvider
{
    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        var streamIds = impact.Scope.StreamIds.ToList();
        var approved = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => streamIds.Contains(p.CalcSubjectId) && p.Status == CalcSubjectPeriodStatus.Approved)
            .Join(db.CalcSubjects.AsNoTracking(), p => p.CalcSubjectId, s => s.Id, (p, s) => new { s.Code, s.Name, p.PeriodKey })
            .ToListAsync(ct).ConfigureAwait(false);
        impact.Block(
            SourceDeleteKeys.Approved,
            [.. approved.GroupBy(a => (a.Code, a.Name)).OrderBy(g => g.Key.Code, StringComparer.Ordinal)
                .Select(g => new SourceDeleteImpactItem(g.Key.Code, g.Key.Name, "Approved", SourceDeleteImpactProviders.Months(g.Select(a => a.PeriodKey))))]);
    }
}

/// <summary>
/// Документи, яких торкається видалення (<see cref="SourceDeletionDocuments"/>: мапи сутностей і рядки, які стирання прибере, —
/// за всі періоди й версії шаблону), — за станом; погоджені аркуш×період, яких торкається видалення, і архів блокують.
/// Значення чернеток лишаються як є (мапи лише вимикаються).
/// </summary>
/// <remarks>
/// ✎ L-рев'ю #1300 MED-3: раніше документи бралися лише з поточних мап, а стирання прибирає рядки за сутністю в усіх
/// періодах — погоджений документ, у який писала стара мапа, не блокував. Тепер перелік = набір стирання.
/// </remarks>
public sealed class DocumentImpactProvider(EcrDbContext db) : ISourceDeleteBlockerProvider
{
    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        var touches = await SourceDeletionDocuments.TouchesAsync(db, impact.Scope, ct).ConfigureAwait(false);
        if (touches.Count == 0)
        {
            return;
        }

        var docIds = touches.Select(t => t.DocumentId).Distinct().ToList();
        var keys = await db.Documents.AsNoTracking().Where(d => docIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, d => d.BusinessKey, ct).ConfigureAwait(false);
        var states = await db.ApprovalStates.AsNoTracking()
            .Where(a => docIds.Contains(a.DocumentId))
            .Select(a => new { a.DocumentId, a.SheetDefId, a.PeriodKey, a.Status }).ToListAsync(ct).ConfigureAwait(false);
        var archived = await ArchivedAsync(docIds, ct).ConfigureAwait(false);

        var items = docIds.Where(keys.ContainsKey).OrderBy(id => keys[id], StringComparer.Ordinal).Select(id =>
        {
            var own = touches.Where(t => t.DocumentId == id).ToList();
            var touched = states.Where(s => s.DocumentId == id
                                            && own.Any(t => SourceDeletionDocuments.Matches(t, s.DocumentId, s.SheetDefId, s.PeriodKey))).ToList();
            var approvedMonths = touched.Where(s => s.Status == DocumentStatus.Approved).Select(s => s.PeriodKey).ToList();
            var status = archived.Contains(id) ? "Archived"
                : approvedMonths.Count > 0 ? "Approved"
                : touched.Any(s => s.Status == DocumentStatus.Submitted) ? "Submitted" : "Draft";
            return new SourceDeleteImpactItem(
                keys[id], null, status, approvedMonths.Count > 0 ? SourceDeleteImpactProviders.Months(approvedMonths) : null);
        }).ToList();

        impact.AddGroup(SourceDeleteImpactKinds.Documents, items);
        impact.Block(SourceDeleteKeys.Archived, [.. items.Where(i => i.Status == "Archived")]);
        impact.Block(SourceDeleteKeys.Approved, [.. items.Where(i => i.Status == "Approved")]);
    }

    private async Task<HashSet<long>> ArchivedAsync(List<long> docIds, CancellationToken ct)
    {
        // arc.TableInstance — лише в SQL-скриптах архіву (не в моделі EF); немає таблиці — немає архіву.
        var rows = await db.Database.SqlQueryRaw<long>(
                "IF OBJECT_ID(N'arc.TableInstance') IS NULL SELECT CAST(NULL AS bigint) AS [Value] WHERE 1 = 0 "
                + "ELSE EXEC sp_executesql N'SELECT DISTINCT DocumentId AS [Value] FROM arc.TableInstance "
                + "WHERE DocumentId IN (SELECT CAST([value] AS bigint) FROM OPENJSON(@ids))', N'@ids nvarchar(max)', @ids = @ids",
                new SqlParameter("@ids", JsonSerializer.Serialize(docIds)))
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows];
    }
}

/// <summary>Архівні результати потоків (<c>arc.CalculationResult</c>) — блок: архів незмінний.</summary>
public sealed class ArchiveImpactProvider(EcrDbContext db) : ISourceDeleteBlockerProvider
{
    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        if (impact.Scope.StreamIds.Count == 0)
        {
            return;
        }

        var rows = await db.Database.SqlQueryRaw<ArchivedStream>(
                "IF OBJECT_ID(N'arc.CalculationResult') IS NULL SELECT CAST(NULL AS int) AS CalcSubjectId, CAST(NULL AS bigint) AS Rows WHERE 1 = 0 "
                + "ELSE EXEC sp_executesql N'SELECT r.CalcSubjectId, COUNT_BIG(*) AS Rows FROM arc.CalculationResult a "
                + "JOIN calc.CalculationRun r ON r.Id = a.CalculationRunId "
                + "WHERE r.CalcSubjectId IN (SELECT CAST([value] AS int) FROM OPENJSON(@s)) GROUP BY r.CalcSubjectId', "
                + "N'@s nvarchar(max)', @s = @s",
                new SqlParameter("@s", JsonSerializer.Serialize(impact.Scope.StreamIds)))
            .ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return;
        }

        var ids = rows.Select(r => r.CalcSubjectId).ToList();
        var codes = await db.CalcSubjects.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Code, ct)
            .ConfigureAwait(false);
        impact.Block(
            SourceDeleteKeys.Archived,
            [.. rows.Select(r => new SourceDeleteImpactItem(codes[r.CalcSubjectId], null, "Archived", r.Rows.ToString(CultureInfo.InvariantCulture)))]);
    }

    /// <summary>Рядок запиту.</summary>
    /// <param name="CalcSubjectId">Потік.</param>
    /// <param name="Rows">Архівних результатів.</param>
    public sealed record ArchivedStream(int CalcSubjectId, long Rows);
}

/// <summary>
/// ✎ fx-source-delete-followups AC-3 (огляд L #1300): поки йде перенесення року в архів чи з архіву (<c>itg.ArchiveRun</c>
/// у стані <c>Running</c>), стирання з кошика не йде — блок «архів» із діапазоном прогону; прогін скінчився — наступний
/// щогодинний прохід продовжує (або стає під звичайний блок «архів», якщо дані вже там).
/// </summary>
/// <remarks>
/// ⛔ Архів НЕ вимагає погодження (проєкт архівують і з чернетками), тож без цієї пари він «заморожував» би напівстерте:
/// запит бере <c>UPDLOCK, HOLDLOCK</c> на рядки <c>Running</c> — у транзакції порції стирання (і видалення) вставка рядка
/// журналу <c>arc.usp_ArchiveYear</c> чекає коміту порції, а сама процедура (ЗАПОБІЖНИК 4) відмовляє 50021, поки є
/// стирання, що почалося. Поза транзакцією (перегляд) замок знімається одразу. Рядок <c>Running</c>, старший за
/// <see cref="StaleAfter"/>, — слід обірваного прогону, не блок.
/// </remarks>
public sealed class ArchiveTransferRunningProvider(EcrDbContext db, IClock clock) : ISourceDeleteBlockerProvider
{
    /// <summary>Скільки рядок <c>Running</c> вважається живим прогоном.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        var since = new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = clock.UtcNow - StaleAfter };
        var running = new SqlParameter("@running", System.Data.SqlDbType.NVarChar, 20) { Value = "Running" };
        var runs = await db.Database.SqlQueryRaw<RunningTransfer>(
                "SELECT [Direction], [FromPeriodKey], [ToPeriodKey] FROM [itg].[ArchiveRun] WITH (UPDLOCK, HOLDLOCK) "
                + "WHERE [Status] = @running AND [StartedAt] > @since",
                running, since)
            .ToListAsync(ct).ConfigureAwait(false);
        impact.Block(
            SourceDeleteKeys.Archived,
            [.. runs.Select(r => (r.Direction, r.FromPeriodKey, r.ToPeriodKey)).Distinct().OrderBy(r => r.FromPeriodKey)
                .Select(r => new SourceDeleteImpactItem(
                    string.Create(CultureInfo.InvariantCulture, $"{r.FromPeriodKey}..{r.ToPeriodKey}"), null, "Running", r.Direction))]);
    }

    /// <summary>Рядок запиту.</summary>
    /// <param name="Direction">Напрям прогону.</param>
    /// <param name="FromPeriodKey">Перший період.</param>
    /// <param name="ToPeriodKey">Останній період.</param>
    public sealed record RunningTransfer(string Direction, int FromPeriodKey, int ToPeriodKey);
}

/// <summary>
/// Опубліковані скриптові версії активних методологій, що читають потік через <c>STREAMVALUE</c> (ребра
/// <see cref="CalcSubjectInputEdges"/>), — блок: без потоку методологія зламається.
/// </summary>
public sealed class StreamValueImpactProvider(EcrDbContext db) : ISourceDeleteBlockerProvider
{
    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        var streamIds = impact.Scope.StreamIds.ToList();
        if (streamIds.Count == 0)
        {
            return;
        }

        var codes = (await db.CalcSubjects.AsNoTracking().Where(s => streamIds.Contains(s.Id)).Select(s => s.Code).ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var versions = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.Status == TemplateVersionStatus.Published && v.Engine == MethodologyEngine.Script && v.ScriptText != null)
            .Join(db.Methodologies.AsNoTracking().Where(m => m.IsActive), v => v.MethodologyId, m => m.Id,
                (v, m) => new { m.Code, m.Kind, v.Version, v.Level, v.NumericMode, v.ScriptText })
            .ToListAsync(ct).ConfigureAwait(false);

        var items = new List<SourceDeleteImpactItem>();
        foreach (var v in versions)
        {
            if (!v.ScriptText!.Contains("STREAMVALUE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var used = CalcSubjectInputEdges.FromScript(
                    v.ScriptText, v.NumericMode, v.Kind == MethodologyKind.Library, v.Level == CalculationLevel.Module)
                .Where(e => e.Kind == CalcSubjectEdgeKind.ReferenceStream && codes.Contains(e.Code))
                .Select(e => e.Code)
                .ToList();
            if (used.Count > 0)
            {
                items.Add(new SourceDeleteImpactItem(v.Code, v.Version, "STREAMVALUE", string.Join(", ", used)));
            }
        }

        impact.AddGroup(SourceDeleteImpactKinds.Methodologies, items);
        impact.Block(SourceDeleteKeys.StreamValue, items);
    }
}

/// <summary>
/// F198: streams that are a shadow of one that goes away, and do not go away with it. The purge clears the reference of a row to its own table
/// (<see cref="SourceDeletionPlan"/>), so such a shadow, one that is switched off too, would lose its mark and get into the reports.
/// </summary>
/// <remarks>A shadow in the trash is no obstacle to a deletion; the purge waits for it, because until then it can be restored.</remarks>
public sealed class ShadowImpactProvider(EcrDbContext db) : ISourceDeleteBlockerProvider
{
    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        var streamIds = impact.Scope.StreamIds.ToList();
        if (streamIds.Count == 0)
        {
            return;
        }

        var purge = impact.Scope.DeletedAt is not null;
        var shadows = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.ShadowOfId != null && streamIds.Contains(s.ShadowOfId.Value) && !streamIds.Contains(s.Id)
                        && (purge || s.DeletedAt == null))
            .Join(db.CalcSubjects.AsNoTracking(), s => s.ShadowOfId, b => b.Id, (s, b) => new { s.Code, s.Name, s.IsActive, Base = b.Code })
            .OrderBy(s => s.Code)
            .ToListAsync(ct).ConfigureAwait(false);
        impact.Block(
            SourceDeleteKeys.ShadowExists,
            [.. shadows.Select(s => new SourceDeleteImpactItem(s.Code, s.Name, s.IsActive ? "Active" : "Inactive", s.Base))]);
    }
}

/// <summary>
/// Конфігурація, що посилається на об'єкти: проєкти потоків, методології потоків, розклади (і чужі залежні розклади), довідники,
/// набори звітів і <c>rpt</c>-вʼюхи потоків. Не блок — показ.
/// </summary>
public sealed class ConfigurationImpactProvider(EcrDbContext db) : ISourceDeleteImpactProvider
{
    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        var entityIds = impact.Scope.EntityIds.ToList();
        var streamIds = impact.Scope.StreamIds.ToList();

        var projects = await db.CalcSubjectProjects.AsNoTracking().Where(p => streamIds.Contains(p.CalcSubjectId))
            .Join(db.Projects.AsNoTracking(), p => p.ProjectId, p => p.Id, (_, p) => new { p.Code, p.Year })
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        impact.AddGroup(
            SourceDeleteImpactKinds.Projects,
            [.. projects.OrderBy(p => p.Code, StringComparer.Ordinal)
                .Select(p => new SourceDeleteImpactItem(p.Code, null, null, p.Year?.ToString(CultureInfo.InvariantCulture)))]);

        var streams = await db.CalcSubjects.AsNoTracking().Where(s => streamIds.Contains(s.Id))
            .Select(s => new { s.Code, s.MethodologyId }).ToListAsync(ct).ConfigureAwait(false);
        var methodologyIds = streams.Where(s => s.MethodologyId != null).Select(s => s.MethodologyId!.Value).Distinct().ToList();
        var methodologies = await db.Methodologies.AsNoTracking().Where(m => methodologyIds.Contains(m.Id)).Select(m => m.Code)
            .OrderBy(c => c).ToListAsync(ct).ConfigureAwait(false);
        impact.AddGroup(SourceDeleteImpactKinds.Methodologies, [.. methodologies.Select(c => new SourceDeleteImpactItem(c, null, "Binding"))]);

        var config = new List<SourceDeleteImpactItem>();
        var schedules = await db.CollectionSchedules.AsNoTracking().Where(s => entityIds.Contains(s.SourceEntityId))
            .Select(s => new { s.Id, s.CronExpression, s.IsEnabled }).ToListAsync(ct).ConfigureAwait(false);
        config.AddRange(schedules.Select(s => new SourceDeleteImpactItem(
            "schedule:" + s.Id.ToString(CultureInfo.InvariantCulture), null, s.IsEnabled ? "Enabled" : "Disabled", s.CronExpression)));
        var scheduleIds = schedules.Select(s => s.Id).ToList();
        var dependents = await db.CollectionSchedules.AsNoTracking()
            .Where(s => s.DependsOnScheduleId != null && scheduleIds.Contains(s.DependsOnScheduleId.Value) && !entityIds.Contains(s.SourceEntityId))
            .Join(db.SourceEntities.AsNoTracking(), s => s.SourceEntityId, e => e.Id, (s, e) => e.Code)
            .ToListAsync(ct).ConfigureAwait(false);
        config.AddRange(dependents.Select(c => new SourceDeleteImpactItem(c, null, "DependsOn")));

        var registries = await db.SourceEntities.AsNoTracking()
            .Where(e => entityIds.Contains(e.Id) && e.RegistryDefId != null)
            .Join(db.RegistryDefs.AsNoTracking(), e => e.RegistryDefId, r => r.Id, (e, r) => r.Code)
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        config.AddRange(registries.Select(c => new SourceDeleteImpactItem(c, null, "Registry")));

        var codes = streams.Select(s => s.Code).ToList();
        var datasets = await db.Set<ReportDatasetSource>().AsNoTracking()
            .Where(s => s.CalcSubjectCode != null && codes.Contains(s.CalcSubjectCode))
            .Join(db.Set<ReportDatasetRevision>().AsNoTracking(), s => s.RevisionId, r => r.Id, (s, r) => r.DatasetId)
            .Join(db.Set<ReportDataset>().AsNoTracking(), id => id, d => d.Id, (_, d) => d.Code)
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        config.AddRange(datasets.Select(c => new SourceDeleteImpactItem(c, null, "ReportDataset")));
        config.AddRange(codes.Select(c => new SourceDeleteImpactItem("rpt.cs_" + c, null, "View")));

        impact.AddGroup(SourceDeleteImpactKinds.Configuration, config);
    }
}

/// <summary>Що йде зараз: збір сутності, синк чи розрахунок потоку (409 <c>deleteBusy</c>).</summary>
public sealed class RunningImpactProvider(EcrDbContext db, IClock clock) : ISourceDeleteBusyProvider
{
    /// <summary>Незавершений збір старший за це — завислий, не «іде».</summary>
    public static readonly TimeSpan StaleRun = TimeSpan.FromHours(6);

    /// <inheritdoc />
    public async Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(impact);
        var entityIds = impact.Scope.EntityIds.ToList();
        var since = clock.UtcNow - StaleRun;
        var runs = await db.CollectionRuns.AsNoTracking()
            .Where(r => entityIds.Contains(r.SourceEntityId) && r.FinishedAt == null && r.StartedAt >= since)
            .Join(db.SourceEntities.AsNoTracking(), r => r.SourceEntityId, e => e.Id, (r, e) => e.Code)
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        foreach (var code in runs)
        {
            impact.Busy(new SourceDeleteImpactItem(code, null, "Collecting"));
        }

        foreach (var streamId in impact.Scope.StreamIds)
        {
            var sync = string.Create(CultureInfo.InvariantCulture, $"calc-subject-sync:{streamId}");
            var calc = string.Create(CultureInfo.InvariantCulture, $"calc-subject:{streamId}:");
            var active = await db.JobProgresses.AsNoTracking()
                .Where(p => (p.State == "Queued" || p.State == "Running") && p.TargetKey != null
                            && (p.TargetKey.EndsWith(sync) || p.TargetKey.Contains(calc)))
                .Select(p => p.JobCode).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (active is not null)
            {
                var code = await db.CalcSubjects.AsNoTracking().Where(s => s.Id == streamId).Select(s => s.Code).SingleAsync(ct)
                    .ConfigureAwait(false);
                impact.Busy(new SourceDeleteImpactItem(code, null, "Running", active));
            }
        }
    }
}
