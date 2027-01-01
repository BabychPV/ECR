// src/Ecr.Infrastructure/Jobs/MaterializationScheduler.cs
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Постановка матеріалізації з місця переходу періоду
/// (<see cref="PeriodMaterializationTrigger"/>).
/// </summary>
/// <remarks>
/// ⚠ Адресатів добирає той самий <see cref="MaterializationTargets"/>, що й
/// збір: різниця лише у фільтрі — «ці періоди проєкту» замість «ця сутність і
/// вікно збору».
/// <para>
/// No limit on the targets, here or in <see cref="CollectionJob"/>: a target left out keeps its values raw.
/// </para>
/// </remarks>
public sealed partial class MaterializationScheduler(
    EcrDbContext db,
    IBackgroundJobScheduler jobs,
    IRowStore? rowStore = null,

    // Whether the installation keeps the values of ALL tables with months in columns once a year (the old flag).
    IMonthColumnRouter? monthRouter = null,
    IPermitBindingService? permits = null,
    ILogger<MaterializationScheduler>? logger = null,
    IClock? clock = null) : IMaterializationScheduler
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private DateTime Now => (clock ?? new SystemClock()).UtcNow;

    /// <inheritdoc />
    public bool EnlistsInCallerTransaction => jobs.EnlistsInCallerTransaction;

    /// <inheritdoc />
    public async Task EnqueueAfterTransitionAsync(
        int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);

        if (periodKeys.Count == 0)
        {
            return;
        }

        // ⛔ Лише ПІСЛЯ коміту переходу (див. порт). Відкрита транзакція тут —
        // помилка викликача, і мовчки поставити задачу означало б віддати
        // воркеру стан, якого ще немає, або який відкотиться. Черга в базі —
        // виняток: рядок черги комітиться разом із переходом або ніяк.
        if (db.Database.CurrentTransaction is not null && !EnlistsInCallerTransaction)
        {
            throw new InvalidOperationException(
                "Materialization from a period transition is enqueued only after the transition commits: the transaction is still open.");
        }

        // ⛔ RC14B P3-2: екземпляри свіжого документа ще не створені (ліниві) - заводимо, інакше
        // добір нижче не знайде адресата.
        await MaterializationTargets
            .EnsureInstancesAsync(db, rowStore, sourceEntityId: null, projectId, periodKeys, null, null, ct)
            .ConfigureAwait(false);

        var targets = await MaterializationTargets
            .FindAsync(db, sourceEntityId: null, projectId, periodKeys, null, null, ct)
            .ConfigureAwait(false);

        // ⚠ Закритий період без сирих точок задачі не отримує: вона лише
        // записала б `SkippedPeriodClosed` — шум, а не пропуск. Open/Grace — без
        // змін: там задача пише значення.
        targets = await MaterializationTargets
            .KeepClosedWithRawPointsAsync(db, targets, ct)
            .ConfigureAwait(false);

        // D-464: мапінги подій документів проєкту — негайний синк (правило — SourceEventSyncTrigger).
        // The events come first, as after the return of a sheet: both hold the locks of the job targets to the end of their transactions.
        await SourceEventSyncTrigger.EnqueueForPeriodsAsync(db, jobs, projectId, periodKeys, ct).ConfigureAwait(false);
        await EnqueueWindowsOfOpenedAsync(projectId, periodKeys, documentId: null, ct).ConfigureAwait(false);
        await MaterializationTargets.EnqueueAsync(jobs, targets, range: null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Запитів для аркуша без мапінгів збору — два легкі (проєкт документа, пошук мапінгів проєкту за період);
    /// екземпляри аркуша читаються, лише якщо мапінги є. Діапазон — увесь період (<c>range: null</c>): для річного
    /// періоду це весь рік, тож комірки наздоганяють поточний сирий шар повністю.
    /// </remarks>
    public async Task EnqueueAfterSheetReturnAsync(long documentId, int sheetDefId, int periodKey, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null && !EnlistsInCallerTransaction)
        {
            throw new InvalidOperationException(
                "Materialization after a sheet return is enqueued only after the transition commits: the transaction is still open.");
        }

        var yearSheets = await YearSheetsHeldBackByAsync(sheetDefId, ct).ConfigureAwait(false);

        // D-464: the event mappings of the sheets are synchronised at once (the rule is in SourceEventSyncTrigger). A sync reads
        // all open periods of the document, so it needs no list of months.
        await SourceEventSyncTrigger
            .EnqueueForSheetsAsync(db, jobs, documentId, [.. yearSheets.Append(sheetDefId).Distinct()], ct)
            .ConfigureAwait(false);

        var projectId = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (projectId is null)
        {
            return;
        }

        // The other months of the year: only the open ones, nothing can be written into the rest.
        var yearFirst = (periodKey / 100 * 100) + 1;
        var yearLast = (periodKey / 100 * 100) + 12;
        var open = db.OpenForDocument(Now).Where(x => x.DocumentId == documentId);
        var otherMonths = yearSheets.Count == 0
            ? []
            : await db.Periods
                .AsNoTracking()
                .Where(p => p.ProjectId == projectId && p.PeriodKeyValue != periodKey
                            && p.PeriodKeyValue >= yearFirst && p.PeriodKeyValue <= yearLast
                            && (p.State == PeriodState.Open || p.State == PeriodState.Grace
                                || open.Any(x => x.PeriodKeyValue == p.PeriodKeyValue)))
                .Select(p => p.PeriodKeyValue)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        List<int> months = [periodKey, .. otherMonths];

        // RS (Q5): the original sheet only; the targets of a collection hold no copies (MaterializationTargets).
        var instances = (await db.TableInstances
                .AsNoTracking()
                .OriginalOnly()
                .Where(i => i.DocumentId == documentId && months.Contains(i.PeriodKeyValue)
                            && db.TableDefs.Any(t => t.Id == i.TableDefId
                                                     && ((i.PeriodKeyValue == periodKey && t.SheetDefId == sheetDefId)
                                                         || yearSheets.Contains(t.SheetDefId))))
                .Select(i => i.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToHashSet();

        await EnqueueRefusedWindowsAsync(projectId.Value, documentId, months, instances, ct).ConfigureAwait(false);

        var targets = await MaterializationTargets
            .FindAsync(db, sourceEntityId: null, projectId, months, null, null, ct)
            .ConfigureAwait(false);
        if (targets.Any(t => t.HasBindings && t.DocumentId != documentId))
        {
            // ✎ D-603: the target of the cell bindings is one per table and month (the smallest instance, maybe of another
            // document): its job writes the bindings of all documents, so it is wanted for this document too.
            var bound = targets.Where(t => t.HasBindings && t.DocumentId != documentId).Select(t => t.TableDefId).Distinct().ToList();
            var boundSheets = await db.TableDefs
                .AsNoTracking()
                .Where(t => bound.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.SheetDefId, ct)
                .ConfigureAwait(false);
            instances.UnionWith(targets
                .Where(t => t.HasBindings && boundSheets.TryGetValue(t.TableDefId, out var sheet)
                            && ((t.PeriodKey == periodKey && sheet == sheetDefId) || yearSheets.Contains(sheet)))
                .Select(t => t.TableInstanceId));
        }

        targets = targets.Where(t => instances.Contains(t.TableInstanceId)).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        targets = await MaterializationTargets.KeepClosedWithRawPointsAsync(db, targets, ct).ConfigureAwait(false);

        await MaterializationTargets.EnqueueOfInstancesAsync(jobs, targets, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnqueueAfterDocumentOpenedAsync(long documentId, int periodKey, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null && !EnlistsInCallerTransaction)
        {
            throw new InvalidOperationException(
                "Materialization after the opening of a month for a document is enqueued only after the opening commits: the transaction is still open.");
        }

        var projectId = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (projectId is not { } project)
        {
            return;
        }

        // The steps and their order are those of a month opened for all (EnqueueAfterTransitionAsync).
        int[] months = [periodKey];
        await MaterializationTargets
            .EnsureInstancesAsync(db, rowStore, sourceEntityId: null, project, months, null, null, ct, openedForDocumentId: documentId)
            .ConfigureAwait(false);
        var targets = await MaterializationTargets
            .FindAsync(db, sourceEntityId: null, project, months, null, null, ct, documentId)
            .ConfigureAwait(false);
        targets = await MaterializationTargets.KeepClosedWithRawPointsAsync(db, targets, ct).ConfigureAwait(false);

        await SourceEventSyncTrigger.EnqueueForDocumentAsync(db, jobs, documentId, ct).ConfigureAwait(false);
        await EnqueueWindowsOfOpenedAsync(project, months, documentId, ct).ConfigureAwait(false);
        await MaterializationTargets.EnqueueAsync(jobs, targets, range: null, ct).ConfigureAwait(false);
        await EnqueueNewestValuesAsync(project, documentId, periodKey, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnqueueNewestValuesAsync(long documentId, int periodKey, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null && !EnlistsInCallerTransaction)
        {
            throw new InvalidOperationException(
                "The newest values of the sources are asked for only after the change commits: the transaction is still open.");
        }

        var projectId = await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => (int?)d.ProjectId).FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (projectId is { } project)
        {
            await EnqueueNewestValuesAsync(project, documentId, periodKey, ct).ConfigureAwait(false);
        }
    }

    private async Task EnqueueNewestValuesAsync(int projectId, long documentId, int periodKey, CancellationToken ct)
    {
        if ((await SourceFeeds.OfAsync(db, projectId, documentId, periodKey, ct).ConfigureAwait(false)).Any)
        {
            await jobs
                .EnqueueCoalescedAsync<ISourceRefreshJob>(
                    SourceRefreshTarget.Of(documentId, periodKey), new SourceRefreshRequest(documentId, periodKey, Now), ct)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// One job per project and month, as after a collection. A month whose document has no instance of the table shows no number yet, so
    /// nothing old can stay there. An approved sheet keeps its number: the job records the refusal.
    /// </remarks>
    public async Task EnqueueAfterBindingChangeAsync(IReadOnlyCollection<int> bindingIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindingIds);

        if (db.Database.CurrentTransaction is not null && !EnlistsInCallerTransaction)
        {
            throw new InvalidOperationException(
                "Materialization after a change of a cell binding is enqueued only after the change commits: the transaction is still open.");
        }

        if (bindingIds.Count == 0)
        {
            return;
        }

        var targets = await MaterializationTargets.FindOpenOfBindingsAsync(db, bindingIds, Now, ct).ConfigureAwait(false);
        await MaterializationTargets.EnqueueAsync(jobs, targets, range: null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnqueueAfterUnitDeclaredAsync(int fieldMapId, bool collectedInItOnly, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null && !EnlistsInCallerTransaction)
        {
            throw new InvalidOperationException(
                "Materialization after a declared unit is enqueued only after the change commits: the transaction is still open.");
        }

        var targets = await MaterializationTargets.FindOpenOfFieldMapAsync(db, fieldMapId, collectedInItOnly, Now, ct).ConfigureAwait(false);
        await MaterializationTargets.EnqueueAsync(jobs, targets, range: null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The year sheets into which a write may have been held back because of a month of <paramref name="sheetDefId"/>: the sheet
    /// itself and the sheets whose columns its formulas read.
    /// </summary>
    /// <remarks>
    /// fx-integration-approved-month: a shared value of a year sheet is written from ANY month, and an approved month of the sheet,
    /// or of a sheet that reads the value, holds it back. The held-back value belongs to the month that brought it, so the return
    /// asks again for the whole year. A sheet with a copy per month has no shared values: only the returned month is asked for.
    /// </remarks>
    private async Task<List<int>> YearSheetsHeldBackByAsync(int sheetDefId, CancellationToken ct)
    {
        var allMonthTables = monthRouter?.AllVersions == true;

        // Two statements: "this sheet OR a sheet its formulas read" in one of them made the server read the whole
        // dependency table again for every sheet of the database (11.7 million pages, 50 seconds).
        var sheets = await YearSharedTables.SheetsReadByAsync(db, sheetDefId, ct).ConfigureAwait(false);
        sheets.Add(sheetDefId);

        return await YearSharedTables.Of(db, allMonthTables)
            .Where(t => sheets.Contains(t.SheetDefId))
            .Select(t => t.SheetDefId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
