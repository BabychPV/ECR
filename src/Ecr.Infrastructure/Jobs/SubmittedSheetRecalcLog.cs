using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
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
    /// <summary>Стеля скоупів (аркуш × копія) одного документа за місяць — межа вибірок нижче.</summary>
    private const int MaxSheetScopes = 2000;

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
    /// <param name="changedTableDefIds">Таблиці, у яких прогін змінив збережені числа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки записів зроблено.</returns>
    /// <remarks>Два короткі запити — і лише коли каскад справді змінив числа закритого для вводу місяця.</remarks>
    public static async Task<int> WriteInputClosedAsync(
        EcrDbContext db, IAuditWriter? audit, IClock? clock, long documentId, int periodKey,
        IReadOnlyCollection<int> changedTableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(changedTableDefIds);

        if (audit is null || clock is null || changedTableDefIds.Count == 0)
        {
            return 0;
        }

        var scopes = await db.TableInstances
            .AsNoTracking()
            .Where(i => i.DocumentId == documentId && i.PeriodKeyValue == periodKey && changedTableDefIds.Contains(i.TableDefId))
            .Join(db.TableDefs, i => i.TableDefId, td => td.Id, (i, td) => new { td.SheetDefId, i.SheetCopyId })
            .Distinct()
            .OrderBy(s => s.SheetDefId).ThenBy(s => s.SheetCopyId)
            .Take(MaxSheetScopes)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var decided = (await db.ApprovalStates
                .AsNoTracking()
                .ExceptWorkflowNone(db)
                .Where(a => a.DocumentId == documentId && a.PeriodKey == periodKey
                            && (a.Status == Domain.Enums.DocumentStatus.Approved
                                || a.Status == Domain.Enums.DocumentStatus.Submitted))
                .Select(a => new { a.SheetDefId, a.SheetCopyId })
                .OrderBy(s => s.SheetDefId).ThenBy(s => s.SheetCopyId)
                .Take(MaxSheetScopes)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(a => (a.SheetDefId, a.SheetCopyId))
            .ToHashSet();

        return await WriteAsync(
                db, audit, clock, documentId, periodKey,
                [.. scopes.Select(s => (s.SheetDefId, CopyId: s.SheetCopyId)).Where(s => !decided.Contains(s))], ct,
                inputClosed: true)
            .ConfigureAwait(false);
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
    /// <returns>Скільки записів зроблено.</returns>
    public static async Task<int> WriteAsync(
        EcrDbContext db, IAuditWriter? audit, IClock? clock, long documentId, int periodKey,
        IReadOnlyCollection<(int SheetDefId, long? CopyId)> sheets, CancellationToken ct,
        int changedByUserId = 0, string source = "cascade", bool inputClosed = false)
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

            entries.Add(new StructureChangeRecord(
                now,
                TemplateVersionId: def.TemplateVersionId,
                EntityType: RecalculationSkips.AuditEntityType,
                EntityId: sheetDefId,
                ChangeClass: Domain.Enums.ChangeClass.Safe,
                Operation: inputClosed
                    ? RecalculationSkips.AuditRecalculatedAfterInputClosed
                    : RecalculationSkips.AuditRecalculatedAfterSubmission,
                OldJson: null,
                NewJson: JsonSerializer.Serialize(new
                {
                    documentId,
                    sheetDefId,
                    sheetCopyId = copyId,
                    sheetCode = def.Code,
                    periodKey,
                    state = inputClosed ? nameof(Domain.Enums.DocumentStatus.Draft) : nameof(Domain.Enums.DocumentStatus.Submitted),
                    reason = inputClosed ? "recalculatedAfterInputClosed" : "recalculatedAfterSubmission",
                    source,
                }),
                ChangeReason: inputClosed ? "recalc-after-input-closed" : "recalc-after-submission",
                ChangedByUserId: changedByUserId,
                CorrelationId: RecalculationSkips.AuditCorrelation(documentId, sheetDefId, periodKey, copyId)));
        }

        await audit.WriteStructureChangesAsync(entries, ct).ConfigureAwait(false);

        return entries.Count;
    }
}
