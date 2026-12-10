using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ integ-calc-subject: сховище суб'єктів розрахунку без документа (DESIGN-pi-composition-methodology §4).
/// </summary>
/// <remarks>
/// ⛔ Запис прогону — одна транзакція під стратегією повторів EF: блокування рядка періоду (<c>UPDLOCK, HOLDLOCK</c>) →
/// перевірка «не погоджено» → результати (<see cref="ICalculationResultStore.WriteResultsAsync"/> — той самий запис, що в
/// документного прогону; власника бере з прогону) → зняття актуальності з попереднього прогону суб'єкта × періоду →
/// актуальний новий → стан періоду. Погодження (<see cref="ApproveAsync"/>) змінює той самий рядок і тому серіалізується з
/// записом: між перевіркою й записом погодити не можна.
/// </remarks>
public sealed class CalcSubjectStore(EcrDbContext db, ICalculationResultStore results) : ICalcSubjectStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectInfo>> ListAsync(CancellationToken ct)
        => await Query().ToListAsync(ct).ConfigureAwait(false) is var rows ? [.. rows.Select(Info)] : [];

    /// <inheritdoc />
    public async Task<CalcSubjectInfo?> FindAsync(int id, CancellationToken ct)
        => await Query(id).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } row ? Info(row) : null;

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectPeriodInfo>> ListPeriodsAsync(int subjectId, CancellationToken ct)
    {
        var rows = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == subjectId)
            .OrderByDescending(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(Info)];
    }

    /// <inheritdoc />
    public async Task<CalcSubjectPeriodInfo?> FindPeriodAsync(int subjectId, int periodKey, CancellationToken ct)
        => await db.CalcSubjectPeriods.AsNoTracking()
            .FirstOrDefaultAsync(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey, ct)
            .ConfigureAwait(false) is { } period ? Info(period) : null;

    /// <inheritdoc />
    public async Task<long> StartRunAsync(int subjectId, int periodKey, int? userId, DateTime utcNow, CancellationToken ct)
    {
        var run = CalculationRun.ForSubject(subjectId, periodKey, userId, utcNow);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return run.Id;
    }

    /// <inheritdoc />
    public Task<CalcSubjectCompleteOutcome> CompleteRunAsync(
        long runId, int subjectId, int periodKey, IReadOnlyList<CalculationOutput> outputs, int sourceRows,
        IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, string? compositionStamp, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(rejections);

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // ⛔ AC-3: стан періоду — під блокуванням до кінця транзакції; погодження чекає на нас або ми — на нього.
            var status = await db.Database
                .SqlQuery<byte>($"""
                    SELECT Status AS Value
                      FROM calc.CalcSubjectPeriod WITH (UPDLOCK, HOLDLOCK)
                     WHERE CalcSubjectId = {subjectId} AND PeriodKey = {periodKey}
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var run = await db.CalculationRuns.FirstAsync(r => r.Id == runId, ct).ConfigureAwait(false);

            // ✎ fx-calc-subject-followups AC-1: стратегія повторів EF повторює ВСЮ дію, якщо зв'язок упав на COMMIT, що вже
            // пройшов. Прогін тоді вже завершено — повертаємо зафіксоване, а не пишемо результати й проблеми вдруге.
            if (run.FinishedAt is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return run.Status is CalculationRun.CurrentStatus or CalculationRun.SupersededStatus
                    ? CalcSubjectCompleteOutcome.Written
                    : status.Count > 0 && status[0] == (byte)CalcSubjectPeriodStatus.Approved
                        ? CalcSubjectCompleteOutcome.PeriodApproved
                        : CalcSubjectCompleteOutcome.NewerRunCurrent;
            }

            if (status.Count > 0 && status[0] == (byte)CalcSubjectPeriodStatus.Approved)
            {
                run.Complete("Failed", utcNow, summaryJson, $"Період {periodKey} погоджено: результати незмінні.");
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectCompleteOutcome.PeriodApproved;
            }

            // ✎ AC-3: порядок — за стартом прогону (Id — identity рядка, вставленого на старті), а не за тим, хто першим узяв
            // блокування: старіший прогін, що дописався пізніше, не перезаписує чисел новішого.
            var newer = await db.CalculationRuns.AsNoTracking()
                .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey
                            && r.Status == CalculationRun.CurrentStatus && r.Id > runId)
                .Select(r => (long?)r.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (newer is { } newerId)
            {
                run.Complete("Failed", utcNow, summaryJson, $"Актуальний уже новіший прогін {newerId}: результати цього не записано.");
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectCompleteOutcome.NewerRunCurrent;
            }

            await results.WriteResultsAsync(runId, outputs, ct).ConfigureAwait(false);
            await AddIssuesAsync(run, rejections, utcNow, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // Спершу зняти актуальність зі старого (UX_CalculationRun_Current), потім зробити актуальним новий.
            await db.CalculationRuns
                .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey
                            && r.Status == CalculationRun.CurrentStatus && r.Id != runId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, CalculationRun.SupersededStatus), ct)
                .ConfigureAwait(false);

            run.Complete("Succeeded", utcNow, summaryJson, null);
            run.MakeCurrent();

            var period = await db.CalcSubjectPeriods
                .FirstOrDefaultAsync(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey, ct)
                .ConfigureAwait(false);
            if (period is null)
            {
                period = new CalcSubjectPeriod(subjectId, periodKey);
                db.CalcSubjectPeriods.Add(period);
            }

            period.RecordRun(runId, sourceRows, outputs.Sum(o => o.Values.Count), compositionStamp, utcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return CalcSubjectCompleteOutcome.Written;
        });
    }

    /// <inheritdoc />
    public Task FailRunAsync(
        long runId, string message, IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, DateTime utcNow,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rejections);

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var run = await db.CalculationRuns.FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
            if (run is null || run.FinishedAt is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return;
            }

            run.Complete("Failed", utcNow, summaryJson, message);
            await AddIssuesAsync(run, rejections, utcNow, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-7: відхилені рядки — рядки <c>calc.CalculationIssue</c> прогону (вид
    /// <c>CategoryRuleRejected</c>, ключ, номер, причина; перші <see cref="ICalcSubjectStore.MaxIssues"/>).
    /// </summary>
    private async Task AddIssuesAsync(CalculationRun run, IReadOnlyList<CalcSubjectRejection> rejections, DateTime utcNow, CancellationToken ct)
    {
        if (rejections.Count == 0 || run.CalcSubjectId is not { } subjectId || run.PeriodKey is not { } periodKey)
        {
            return;
        }

        var methodologyId = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => s.MethodologyId)
            .FirstAsync(ct)
            .ConfigureAwait(false);
        db.CalculationIssues.AddRange(rejections.Take(ICalcSubjectStore.MaxIssues).Select(r => CalculationIssue.ForSubject(
            subjectId, periodKey, r.RowKey.Length > 0 ? r.RowKey : "-", r.RowNumber, methodologyId, run.Id, utcNow,
            CalculationIssue.CategoryRuleRejectedKind, r.Reason)));
    }

    /// <inheritdoc />
    public async Task<CalcSubjectApproveOutcome> ApproveAsync(
        int subjectId, int periodKey, int userId, DateTime utcNow, CancellationToken ct)
    {
        var approved = await db.CalcSubjectPeriods
            .Where(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey
                        && p.Status == CalcSubjectPeriodStatus.Open && p.LastRunId != null)
            .ExecuteUpdateAsync(
                s => s.SetProperty(p => p.Status, CalcSubjectPeriodStatus.Approved)
                      .SetProperty(p => p.ApprovedAt, utcNow)
                      .SetProperty(p => p.ApprovedByUserId, userId),
                ct)
            .ConfigureAwait(false);
        if (approved == 1)
        {
            return CalcSubjectApproveOutcome.Approved;
        }

        var existing = await FindPeriodAsync(subjectId, periodKey, ct).ConfigureAwait(false);
        return existing?.Status == CalcSubjectPeriodStatus.Approved
            ? CalcSubjectApproveOutcome.AlreadyApproved
            : CalcSubjectApproveOutcome.NotCalculated;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectResultRow>> ReadResultsAsync(
        int subjectId, int periodKey, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);

        var rows = await (
                from r in db.CalculationResults.AsNoTracking()
                join run in db.CalculationRuns.AsNoTracking() on r.CalculationRunId equals run.Id
                join u in db.Units.AsNoTracking() on r.UnitId equals u.Id
                where r.PeriodKey == periodKey && r.CalcSubjectId == subjectId
                      && run.Status == CalculationRun.CurrentStatus && run.CalcSubjectId == subjectId
                      && r.Kind == Domain.Enums.CalculationResultKind.Output
                orderby r.SourceRowKey, r.OutputCode
                select new CalcSubjectResultRow(r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.MethodologyVersionId, u.Code))
            .Take(maxRows)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows;
    }

    /// <inheritdoc />
    public async Task<string> CompositionStampAsync(int subjectId, CancellationToken ct)
    {
        var methodologyId = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => (int?)s.MethodologyId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var versions = db.MethodologyVersions.AsNoTracking().Where(v => v.MethodologyId == methodologyId).Select(v => v.Id);
        var registries = await db.RegistryDefs.AsNoTracking()
            .Where(rd => db.RegistryUses.Any(u => u.SourceKind == Domain.Entities.Configuration.RegistryUse.MethodologyVersionSource
                                                  && u.RegistryDefId == rd.Id
                                                  && versions.Contains(u.SourceId)))
            .OrderBy(rd => rd.Id)
            .Select(rd => new { rd.Id, rd.DataRevision })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return Stamp(registries.Select(r => (r.Id, r.DataRevision)));
    }

    /// <summary>Штамп складу: SHA-256 тексту <c>r{Id}:{DataRevision};…</c> (порядок — за Id), 64 шістнадцяткові символи.</summary>
    /// <param name="registries">Довідники й ревізії їхніх даних.</param>
    public static string Stamp(IEnumerable<(int Id, int DataRevision)> registries)
    {
        ArgumentNullException.ThrowIfNull(registries);
        var text = string.Concat(registries
            .OrderBy(r => r.Id)
            .Select(r => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"r{r.Id}:{r.DataRevision};")));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    /// <inheritdoc />
    public async Task<bool> BackfillCompositionStampAsync(int subjectId, int periodKey, string stamp, CancellationToken ct)
        => await db.CalcSubjectPeriods
            .Where(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey && p.CompositionStamp == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CompositionStamp, stamp), ct)
            .ConfigureAwait(false) == 1;

    /// <inheritdoc />
    public Task RecordAttemptStampAsync(long runId, string stamp, CancellationToken ct)
    {
        var json = AttemptJson(stamp);
        return db.CalculationRuns
            .Where(r => r.Id == runId && r.CalcSubjectId != null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.SourceStateJson, json), ct);
    }

    /// <inheritdoc />
    public async Task<string?> FailedAttemptStampAsync(int subjectId, int periodKey, CancellationToken ct)
    {
        var last = await db.CalculationRuns
            .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey)
            .OrderByDescending(r => r.Id)
            .Select(r => new { r.Status, r.SourceStateJson })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (last is null || last.Status != "Failed" || last.SourceStateJson is null)
        {
            return null;
        }

        using var doc = System.Text.Json.JsonDocument.Parse(last.SourceStateJson);
        return doc.RootElement.TryGetProperty(AttemptStampProperty, out var value) ? value.GetString() : null;
    }

    private const string AttemptStampProperty = "compositionStamp";

    private static string AttemptJson(string stamp)
        => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { [AttemptStampProperty] = stamp });

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectExportRow>> ReadExportAsync(
        int periodKey, int? subjectId, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);

        // Вид звітів, а не власний запит: експорт екрана й звіт SSRS бачать ті самі рядки (лише актуальні прогони).
        var rows = await db.Database
            .SqlQuery<ExportRow>($"""
                SELECT CalcSubjectId, SubjectCode, SubjectName, PeriodKey, PeriodStatus, SourceRowKey, OutputCode, [Value],
                       UnitCode, MethodologyCode, MethodologyVersion
                  FROM rpt.v_FlaringResults
                """)
            .Where(r => r.PeriodKey == periodKey && (subjectId == null || r.CalcSubjectId == subjectId))
            .OrderBy(r => r.SubjectCode).ThenBy(r => r.SourceRowKey).ThenBy(r => r.OutputCode)
            .Take(maxRows)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => new CalcSubjectExportRow(
            r.SubjectCode, r.SubjectName, r.PeriodKey, r.PeriodStatus, r.SourceRowKey, r.OutputCode, r.Value, r.UnitCode,
            r.MethodologyCode, r.MethodologyVersion))];
    }

    /// <summary>Рядок <c>rpt.v_FlaringResults</c> для <c>SqlQuery</c> (властивості — за іменами колонок).</summary>
    private sealed class ExportRow
    {
        public int CalcSubjectId { get; init; }

        public string SubjectCode { get; init; } = string.Empty;

        public string SubjectName { get; init; } = string.Empty;

        public int PeriodKey { get; init; }

        public string PeriodStatus { get; init; } = string.Empty;

        public string? SourceRowKey { get; init; }

        public string OutputCode { get; init; } = string.Empty;

        public decimal Value { get; init; }

        public string UnitCode { get; init; } = string.Empty;

        public string MethodologyCode { get; init; } = string.Empty;

        public string MethodologyVersion { get; init; } = string.Empty;
    }

    /// <summary>Суб'єкти з кодами джерела й методології; фільтр за Id — до проєкції (record EF не транслює).</summary>
    private IQueryable<SubjectRow> Query(int? id = null)
        => from s in db.CalcSubjects.AsNoTracking()
           where id == null || s.Id == id
           join d in db.DataSources.AsNoTracking() on s.DataSourceId equals d.Id
           join m in db.Methodologies.AsNoTracking() on s.MethodologyId equals m.Id
           select new SubjectRow(s, d.Code, d.Transport, m.Code);

    private static CalcSubjectInfo Info(SubjectRow row)
        => new(
            row.Subject.Id,
            row.Subject.Code,
            row.Subject.Name,
            row.Subject.DataSourceId,
            row.DataSourceCode,
            row.Transport,
            row.Subject.SourceQuery,
            row.Subject.KeyColumns(),
            row.Subject.DateColumn,
            row.Subject.MethodologyId,
            row.MethodologyCode,
            row.Subject.Grain,
            row.Subject.SourceProjectId,
            row.Subject.IsActive)
        {
            SourceEntityId = row.Subject.SourceEntityId,
        };

    private static CalcSubjectPeriodInfo Info(CalcSubjectPeriod p)
        => new(p.PeriodKey, p.Status, p.LastRunId, p.SourceRows, p.ResultRows, p.CalculatedAt, p.ApprovedAt, p.ApprovedByUserId,
            p.CompositionStamp);

    private sealed record SubjectRow(
        CalcSubject Subject, string DataSourceCode, Domain.Enums.ExternalTransport Transport, string MethodologyCode);
}
