using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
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
    /// <remarks>Два короткі запити — і лише коли каскад справді змінив числа закритого для вводу місяця.</remarks>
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

        var scopes = await InputClosedScopesAsync(db, documentId, periodKey, changed, ct).ConfigureAwait(false);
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
                [.. scopes.Select(s => (s.SheetDefId, CopyId: s.SheetCopyId)).Where(s => !decided.Contains(s))], ct,
                inputClosed: true,
                onlyYearTotal: scopes.Where(s => s.OnlyYearTotal).Select(s => (s.SheetDefId, s.SheetCopyId)).ToHashSet(),
                causePeriodKey: causePeriodKey)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sheets (with copies) whose numbers changed in a month closed for input, and what changed: a number of the month itself, or only a number of
    /// the year that is kept in this month (a template of a year with columns of months). One command, as before.
    /// </summary>
    /// <remarks>
    /// "Only of the year" is said when it is proven. The changed columns come without their rows, so a table that holds its months in rows may have
    /// changed in the row of this very month; a copy of a sheet keeps a table of its own in every month, so its column without a month is a number of
    /// that month. Both count as the month itself.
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
        var found = await db.TableInstances
            .AsNoTracking()
            .Where(i => i.DocumentId == documentId && i.PeriodKeyValue == periodKey && tableIds.Contains(i.TableDefId))
            .Join(db.TableDefs, i => i.TableDefId, td => td.Id, (i, td) => new { i.TableDefId, td.LayoutKind, td.SheetDefId, i.SheetCopyId })
            .Join(db.SheetDefs, t => t.SheetDefId, sd => sd.Id, (t, sd) => new { t.TableDefId, t.LayoutKind, t.SheetDefId, t.SheetCopyId, sd.TemplateVersionId })
            .Join(db.TemplateVersions, t => t.TemplateVersionId, v => v.Id, (t, v) => new { t.TableDefId, t.LayoutKind, t.SheetDefId, t.SheetCopyId, v.Layout })
            .Select(t => new { t.SheetDefId, t.SheetCopyId, OfMonth = t.Layout != Domain.Enums.TemplateLayout.YearWithMonthColumns || t.SheetCopyId != null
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
    /// <returns>Скільки записів зроблено.</returns>
    public static async Task<int> WriteAsync(
        EcrDbContext db, IAuditWriter? audit, IClock? clock, long documentId, int periodKey,
        IReadOnlyCollection<(int SheetDefId, long? CopyId)> sheets, CancellationToken ct,
        int changedByUserId = 0, string source = "cascade", bool inputClosed = false,
        IReadOnlySet<(int SheetDefId, long? CopyId)>? onlyYearTotal = null, int? causePeriodKey = null)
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

        await audit.WriteStructureChangesAsync(entries, ct).ConfigureAwait(false);

        return entries.Count;
    }
}
