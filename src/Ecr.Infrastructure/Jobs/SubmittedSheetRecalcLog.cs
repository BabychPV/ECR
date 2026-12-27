using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ B79: запис журналу «поданий аркуш перераховано після подання» для каскаду формул — та сама позначка, що її
/// ставить повний перерахунок (<c>RecalculationJob.SheetLogAsync</c>, B63/B83): <c>aud.StructureChange</c>,
/// <c>SheetRecalc / RecalculatedAfterSubmission</c>, кореляція <see cref="RecalculationSkips.AuditCorrelation"/>.
/// Картка документа читає її за аркушем і періодом (<c>DocumentStore.MarkRecalculatedAfterSubmissionAsync</c>).
/// </summary>
/// <remarks>
/// ⚠ Запис — на аркуш × копію × період, у який каскад СПРАВДІ записав (набір дає <c>RecalculationService</c> після
/// коміту). Автора немає: каскад — системна задача (<c>ChangedByUserId = 0</c>, як у B63). Затверджені аркуші каскад не
/// пише й не журналює: на відміну від повного перерахунку, він не має «області», з якої щось пропущено.
/// </remarks>
internal static class SubmittedSheetRecalcLog
{
    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 4): позначка «перераховано після закриття вводу»
    /// для каскаду формул — аркуші (з копіями) змінених таблиць місяця, закритого для вводу, крім поданих (своя
    /// позначка, B79) і затверджених (не перераховуються).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="audit">Журнал; <c>null</c> — запису немає.</param>
    /// <param name="clock">Годинник; <c>null</c> — так само.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць, закритий для вводу.</param>
    /// <param name="changed">Колонки (таблиця × колонка), у яких прогін змінив збережені числа.</param>
    /// <param name="causePeriodKey">The one month whose change was read; <c>null</c>: several months, or not known.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки записів зроблено.</returns>
    /// <remarks>Short queries, and only when the cascade really changed numbers of a month closed for input.</remarks>
    public static async Task<int> WriteInputClosedAsync(
        EcrDbContext db, IAuditWriter? audit, IClock? clock, long documentId, int periodKey,
        IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed, int? causePeriodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(changed);

        if (audit is null || clock is null || changed.Count == 0)
        {
            return 0;
        }

        return await WriteInputClosedSheetsAsync(
                db, audit, clock, documentId, periodKey,
                await InputClosedScopesAsync(db, documentId, periodKey, changed, ct).ConfigureAwait(false), ct,
                causePeriodKey: causePeriodKey)
            .ConfigureAwait(false);
    }

    /// <summary>The entries "recalculated after input closed" of these sheets, but for those submitted or approved by now: they have an entry of their own.</summary>
    /// <param name="db">Context.</param>
    /// <param name="audit">Journal.</param>
    /// <param name="clock">Clock.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month closed for input.</param>
    /// <param name="sheets">Its sheets with changed numbers.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="changedByUserId">Who asked for the calculation; 0 - the system.</param>
    /// <param name="source">What writes the entry.</param>
    /// <param name="causePeriodKey">The one other month whose change caused it.</param>
    /// <param name="stored">See <see cref="WriteEntriesAsync"/>.</param>
    /// <returns>How many entries were due.</returns>
    public static async Task<int> WriteInputClosedSheetsAsync(
        EcrDbContext db, IAuditWriter audit, IClock clock, long documentId, int periodKey,
        IReadOnlyCollection<(int SheetDefId, long? SheetCopyId, bool OnlyYearTotal)> sheets, CancellationToken ct,
        int changedByUserId = 0, string source = "cascade", int? causePeriodKey = null, IReadOnlyDictionary<string, DateTime>? stored = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(sheets);

        var decided = (await db.ApprovalStates
                .AsNoTracking()
                .ExceptWorkflowNone(db)
                .Where(a => a.DocumentId == documentId && a.PeriodKey == periodKey
                            && (a.Status == Domain.Enums.DocumentStatus.Approved
                                || a.Status == Domain.Enums.DocumentStatus.Submitted))
                .Select(a => new { a.SheetDefId, a.SheetCopyId })
                .OrderBy(s => s.SheetDefId).ThenBy(s => s.SheetCopyId)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(a => (a.SheetDefId, a.SheetCopyId))
            .ToHashSet();

        return await WriteAsync(
                db, audit, clock, documentId, periodKey,
                [.. sheets.Select(s => (s.SheetDefId, CopyId: s.SheetCopyId)).Where(s => !decided.Contains(s))], ct,
                changedByUserId: changedByUserId,
                source: source,
                inputClosed: true,
                onlyYearTotal: sheets.Where(s => s.OnlyYearTotal).Select(s => (s.SheetDefId, s.SheetCopyId)).ToHashSet(),
                causePeriodKey: causePeriodKey,
                stored: stored)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sheets (with copies) whose numbers changed in a month closed for input, and what changed: a number of the month itself, or only a number of
    /// the year that is kept in this month (a template of a year with columns of months). One command, as before.
    /// </summary>
    /// <remarks>
    /// "Only of the year" is said when it is proven. The changed columns come without their rows, so a table that holds its months in rows may have
    /// changed in the row of this very month; a copy of a sheet keeps a table of its own in every month, so its column without a month is a number of
    /// that month. Both count as the month itself. A project of quarters or of its own periods keeps a copy of the document for every period, whatever
    /// the layout, so all its numbers are of the period itself.
    /// </remarks>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month closed for input.</param>
    /// <param name="changed">Changed columns.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<(int SheetDefId, long? SheetCopyId, bool OnlyYearTotal)>> InputClosedScopesAsync(
        EcrDbContext db, long documentId, int periodKey, IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(changed);

        var tableIds = changed.Select(c => c.TableDefId).Distinct().ToList();
        var columnIds = changed.Select(c => c.ColumnDefId).Distinct().ToList();
        var month = new PeriodKey(periodKey).Sequence; // a copy of a sheet keeps the columns of all months in every month
        var keptForYear = db.Documents.Where(d => d.Id == documentId
            && db.Projects.Any(p => p.Id == d.ProjectId && p.PeriodKind == Domain.Enums.PeriodKind.Monthly));
        var found = await db.TableInstances
            .AsNoTracking()
            .Where(i => i.DocumentId == documentId && i.PeriodKeyValue == periodKey && tableIds.Contains(i.TableDefId))
            .Join(db.TableDefs, i => i.TableDefId, td => td.Id, (i, td) => new { i.TableDefId, td.LayoutKind, td.SheetDefId, i.SheetCopyId })
            .Join(db.SheetDefs, t => t.SheetDefId, sd => sd.Id, (t, sd) => new { t.TableDefId, t.LayoutKind, t.SheetDefId, t.SheetCopyId, sd.TemplateVersionId })
            .Join(db.TemplateVersions, t => t.TemplateVersionId, v => v.Id, (t, v) => new { t.TableDefId, t.LayoutKind, t.SheetDefId, t.SheetCopyId, v.Layout })
            .Select(t => new { t.SheetDefId, t.SheetCopyId, OfMonth = t.Layout != Domain.Enums.TemplateLayout.YearWithMonthColumns || t.SheetCopyId != null || !keptForYear.Any()
                || t.LayoutKind == Domain.Enums.TableLayoutKind.MonthsInRows || db.RowDefs.Any(r => r.TableDefId == t.TableDefId && !r.IsDeleted && r.MonthNumber != null)
                || db.ColumnDefs.Any(c => c.TableDefId == t.TableDefId && c.IsMonthColumn && (c.MonthNumber == null || c.MonthNumber == month) && columnIds.Contains(c.Id)) })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. found
            .GroupBy(s => (s.SheetDefId, s.SheetCopyId))
            .OrderBy(g => g.Key.SheetDefId).ThenBy(g => g.Key.SheetCopyId)
            .Select(g => (g.Key.SheetDefId, g.Key.SheetCopyId, g.All(s => !s.OfMonth)))];
    }

    /// <summary>Пише по запису на кожен поданий аркуш (і копію), перерахований каскадом за період.</summary>
    /// <param name="db">Контекст — для коду аркуша й версії шаблону.</param>
    /// <param name="audit">Журнал; <c>null</c> — задачу зібрано вручну (тести), запису немає.</param>
    /// <param name="clock">Годинник; <c>null</c> — так само.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період прогону.</param>
    /// <param name="sheets">Подані аркуші (аркуш × копія), у які записано.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="changedByUserId">Автор запису: 0 — каскад (системна задача); прогін <c>RecalculationJob</c> — хто його поставив.</param>
    /// <param name="source">Хто записав: <c>cascade</c> — каскад формул; <c>interruptedRun</c> — перерваний повний прогін.</param>
    /// <param name="inputClosed">
    /// ✎ recalc-window (план §6 п. 4): той самий запис, інший вид причини — «перераховано після закриття вводу»
    /// (<see cref="RecalculationSkips.AuditRecalculatedAfterInputClosed"/>) для чернетки місяця, закритого для вводу.
    /// </param>
    /// <param name="onlyYearTotal">Sheets of <paramref name="sheets"/> in which only figures of the year kept in this month (its total, for example) changed.</param>
    /// <param name="causePeriodKey">The one other month whose change caused it; <c>null</c>: not one, or not known (a run started for a month, a year or by night).</param>
    /// <param name="stored">See <see cref="WriteEntriesAsync"/>.</param>
    /// <returns>Скільки записів зроблено.</returns>
    public static async Task<int> WriteAsync(
        EcrDbContext db, IAuditWriter? audit, IClock? clock, long documentId, int periodKey,
        IReadOnlyCollection<(int SheetDefId, long? CopyId)> sheets, CancellationToken ct,
        int changedByUserId = 0, string source = "cascade", bool inputClosed = false,
        IReadOnlySet<(int SheetDefId, long? CopyId)>? onlyYearTotal = null, int? causePeriodKey = null,
        IReadOnlyDictionary<string, DateTime>? stored = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(sheets);

        if (audit is null || clock is null || sheets.Count == 0)
        {
            return 0;
        }

        var sheetIds = sheets.Select(s => s.SheetDefId).Distinct().ToList();
        var defs = await db.SheetDefs
            .AsNoTracking()
            .Where(s => sheetIds.Contains(s.Id))
            .Select(s => new { s.Id, s.TemplateVersionId, s.Code })
            .ToDictionaryAsync(s => s.Id, ct)
            .ConfigureAwait(false);

        var now = clock.UtcNow;
        var entries = new List<StructureChangeRecord>(sheets.Count);
        foreach (var (sheetDefId, copyId) in sheets.OrderBy(s => s.SheetDefId).ThenBy(s => s.CopyId ?? 0))
        {
            // Аркуш, у який прогін щойно записав, існує за побудовою (екземпляр таблиці → таблиця → аркуш, FK): гілки
            // «аркуша немає» тут немає — її неможливо було б покрити тестом (мутація 37).
            var def = defs[sheetDefId];

            if (!inputClosed)
            {
                entries.Add(RecalculatedAfterSubmissionEntry.Of(
                    now, def.TemplateVersionId, sheetDefId, def.Code, copyId, documentId, periodKey, changedByUserId, source));
                continue;
            }

            var kind = onlyYearTotal?.Contains((sheetDefId, copyId)) == true ? InputClosedMark.YearTotalKind : InputClosedMark.MonthKind;
            entries.Add(new StructureChangeRecord(
                now,
                TemplateVersionId: def.TemplateVersionId,
                EntityType: RecalculationSkips.AuditEntityType,
                EntityId: sheetDefId,
                ChangeClass: Domain.Enums.ChangeClass.Safe,
                Operation: RecalculationSkips.AuditRecalculatedAfterInputClosed,
                OldJson: null,
                NewJson: JsonSerializer.Serialize(new
                {
                    documentId,
                    sheetDefId,
                    sheetCopyId = copyId,
                    sheetCode = def.Code,
                    periodKey,
                    state = nameof(Domain.Enums.DocumentStatus.Draft),
                    reason = "recalculatedAfterInputClosed",
                    source,
                    kind,
                    causePeriodKey = kind == InputClosedMark.YearTotalKind ? causePeriodKey : null,
                }),
                ChangeReason: "recalc-after-input-closed",
                ChangedByUserId: changedByUserId,
                CorrelationId: RecalculationSkips.AuditCorrelation(documentId, sheetDefId, periodKey, copyId)));
        }

        if (inputClosed)
        {
            await RemoveRepeatedAsync(db, documentId, periodKey, sheets, entries, ct).ConfigureAwait(false);
        }

        await WriteEntriesAsync(db, audit, documentId, entries, stored, ct).ConfigureAwait(false);
        return entries.Count;
    }

    /// <summary>
    /// Which of the entries the journal has since the switch that caused them, by their number. First the lock of the entries of the document, held to
    /// the end of the transaction: who comes second sees what the first one has written.
    /// </summary>
    /// <remarks>Without the lock after ten seconds: one entry too many, never one that is missing.</remarks>
    private const string ToldSql = """
        EXEC sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
        SELECT e.O AS [Value]
          FROM OPENJSON(@entries) WITH (O int, X nvarchar(64), P nvarchar(32), A datetime2(3)) AS e
         WHERE EXISTS (SELECT 1 FROM aud.StructureChange AS c
                        WHERE c.EntityType = @entityType AND c.Operation = e.P AND c.CorrelationId = e.X AND c.ChangedAt >= e.A);
        """;

    /// <summary>
    /// Writes the entries. A sheet whose entry is stored for the dispatcher too (<see cref="RecalcIntents.MonthSwitched"/>) can get it from two sides, the
    /// job when it is slow and the dispatcher after its minute: it gets one, from whoever comes first.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="audit">Journal.</param>
    /// <param name="documentId">Document, of which the entries are.</param>
    /// <param name="entries">Entries.</param>
    /// <param name="stored">Moment of the last switch that has stored the entry of a sheet, by the correlation of the sheet and its month; others are just written.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task WriteEntriesAsync(
        EcrDbContext db, IAuditWriter audit, long documentId, IReadOnlyList<StructureChangeRecord> entries,
        IReadOnlyDictionary<string, DateTime>? stored, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Count == 0)
        {
            return;
        }

        var twoSides = entries
            .Select((e, i) => new { O = i, X = e.CorrelationId, P = e.Operation, A = SwitchedAt(e) })
            .Where(e => e.A is not null)
            .ToList();
        if (twoSides.Count == 0)
        {
            await audit.WriteStructureChangesAsync(entries, ct).ConfigureAwait(false);
            return;
        }

        string? SwitchedAt(StructureChangeRecord entry)
            => entry.Operation is RecalculationSkips.AuditRecalculatedAfterSubmission or RecalculationSkips.AuditRecalculatedAfterInputClosed
               && entry.CorrelationId is { } sheet && stored is not null && stored.TryGetValue(sheet, out var at)
                ? at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture)
                : null;

        async Task WriteMissingAsync(CancellationToken token)
        {
            var told = (await db.Database
                    .SqlQueryRaw<int>(
                        ToldSql,
                        new SqlParameter("@resource", FormattableString.Invariant($"ecr:sheet-recalc-entries:{documentId}")),
                        new SqlParameter("@entries", JsonSerializer.Serialize(twoSides)),
                        new SqlParameter("@entityType", System.Data.SqlDbType.NVarChar, 64) { Value = RecalculationSkips.AuditEntityType })
                    .ToListAsync(token)
                    .ConfigureAwait(false))
                .ToHashSet();
            List<StructureChangeRecord> missing = [.. entries.Where((_, i) => !told.Contains(i))];
            if (missing.Count > 0)
            {
                await audit.WriteStructureChangesAsync(missing, token).ConfigureAwait(false);
            }
        }

        if (db.Database.CurrentTransaction is not null)
        {
            await WriteMissingAsync(ct).ConfigureAwait(false);
            return;
        }

        await db.Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async token =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
                    await WriteMissingAsync(token).ConfigureAwait(false);
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The sheets whose last entry of this month of the calendar says the same, by their number in <c>@entries</c>. The state of a sheet is read under
    /// the lock that a submission holds before it takes its moment, so the moment of a submission is either seen here or later than this statement.
    /// </summary>
    private const string RepeatedSql = """
        SET XACT_ABORT, NOCOUNT ON;
        DECLARE @same TABLE (Ord int NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, SheetCopyId bigint NULL, Resource nvarchar(255) NOT NULL,
                             LastAt datetime2(3) NOT NULL);
        INSERT INTO @same (Ord, SheetDefId, SheetCopyId, Resource, LastAt)
        SELECT e.O, e.S, e.C, e.R, l.ChangedAt
          FROM OPENJSON(@entries) WITH (O int, S int, C bigint, R nvarchar(255), X nvarchar(64), U int, J nvarchar(max)) AS e
         CROSS APPLY (SELECT TOP (1) c.ChangedAt, c.NewJson, c.ChangedByUserId
                        FROM aud.StructureChange AS c
                       WHERE c.EntityType = @entityType AND c.Operation = @operation AND c.CorrelationId = e.X
                         AND c.ChangedAt >= @from AND c.ChangedAt < @to
                       ORDER BY c.ChangedAt DESC, c.Id DESC) AS l
         WHERE l.ChangedByUserId = e.U AND l.NewJson = e.J COLLATE Latin1_General_BIN2;

        BEGIN TRANSACTION;
        DECLARE @ord int = (SELECT MIN(Ord) FROM @same), @resource nvarchar(255), @code int;
        WHILE @ord IS NOT NULL
        BEGIN
            SELECT @resource = Resource FROM @same WHERE Ord = @ord;
            EXEC @code = sp_getapplock @Resource = @resource, @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = 0;
            IF @code < 0
                DELETE FROM @same WHERE Ord = @ord;
            SET @ord = (SELECT MIN(Ord) FROM @same WHERE Ord > @ord);
        END;

        DELETE s
          FROM @same AS s
         WHERE EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                        WHERE a.DocumentId = @documentId AND a.PeriodKey = @periodKey AND a.SheetDefId = s.SheetDefId
                          AND (a.SheetCopyId = s.SheetCopyId OR (a.SheetCopyId IS NULL AND s.SheetCopyId IS NULL))
                          AND (a.Status IN (1, 2) OR a.SubmittedAt >= s.LastAt));
        COMMIT TRANSACTION;

        SELECT Ord AS [Value] FROM @same;
        """;

    /// <summary>
    /// Leaves out the entries that repeat the last one of the same sheet (copy) and month: the same text by the same person, since the last
    /// submission. The mark of the card is made of the different things the entries say, so one more of the same changes nothing in it.
    /// </summary>
    /// <remarks>
    /// Only within a month of the calendar: the journal is archived by its months, and an entry must not go earlier than the ones it stands for.
    /// Two runs at once may both write: one entry too many, never one that is missing. A sheet that is being submitted gets its entry without
    /// waiting, and so does everything written within a transaction of the caller, which would keep the locks.
    /// </remarks>
    private static async Task RemoveRepeatedAsync(
        EcrDbContext db, long documentId, int periodKey, IReadOnlyCollection<(int SheetDefId, long? CopyId)> sheets,
        List<StructureChangeRecord> entries, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            return;
        }

        var copies = sheets.OrderBy(s => s.SheetDefId).ThenBy(s => s.CopyId ?? 0).Select(s => s.CopyId).ToList(); // The order of the entries.
        var from = new DateTime(entries[0].ChangedAt.Year, entries[0].ChangedAt.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var repeated = await db.Database
            .SqlQueryRaw<int>(
                RepeatedSql,
                new SqlParameter("@entries", JsonSerializer.Serialize(entries.Select((e, i) => new
                {
                    O = i,
                    S = e.EntityId,
                    C = copies[i],
                    R = SheetEditGate.ResourceOf(documentId, e.EntityId, periodKey, copies[i]),
                    X = e.CorrelationId,
                    U = e.ChangedByUserId,
                    J = e.NewJson,
                }))),
                new SqlParameter("@entityType", System.Data.SqlDbType.NVarChar, 64) { Value = RecalculationSkips.AuditEntityType },
                new SqlParameter("@operation", System.Data.SqlDbType.NVarChar, 32) { Value = RecalculationSkips.AuditRecalculatedAfterInputClosed },
                new SqlParameter("@from", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = from },
                new SqlParameter("@to", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = from.AddMonths(1) },
                new SqlParameter("@documentId", documentId),
                new SqlParameter("@periodKey", periodKey))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var index in repeated.OrderDescending())
        {
            entries.RemoveAt(index);
        }
    }
}
