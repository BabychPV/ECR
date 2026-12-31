// src/Ecr.Infrastructure/Jobs/SourceApprovalChangeTrigger.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// B80 (N2a, RW.2) → ✎ B179 L2: за зв'язкою джерела в стані <see cref="DocumentSourceState.ApprovedOnly"/> — та сама
/// злита задача <see cref="IRegistryImpactRecalculationJob"/>, що й у хука завершення (<see cref="SourceDocumentChangeHook"/>),
/// але від остаточного Approve, Reopen із затвердженого і видалення документа-джерела (перерахунок затвердженого аркуша
/// чисел не міняє).
/// </summary>
/// <remarks>
/// <para>
/// ✎ B179 L2: будь-яке джерело (шаблон-джерело, без коду HSE400; ✎ P4: зв'язки знято), споживачі — з графа залежностей
/// у задачі (без ручного <c>cfg.DocumentSourceBindingConsumer</c> і без «є результат»). Затвердження/повернення місяця —
/// ціль «зв'язка × рік × місяць» (місяць затвердженого періоду місячного проєкту), видалення — «зв'язка × рік».
/// </para>
/// <para>
/// Ворота: стан <c>ApprovedOnly</c>, біт <c>RecalculateDependents</c> (ключа-перекриття більше немає, P-0118-34) і
/// читання з документа (біт зв'язки <c>ReadFromDocument</c>; ключ конфігурації виведено, P-0118-31/33). Затверджені
/// аркуші споживачів задача пропускає, подані позначає лише за справжньою зміною чисел (B63/B79) — тут не змінюється.
/// </para>
/// </remarks>
public sealed partial class SourceApprovalChangeTrigger(
    EcrDbContext db,
    IBackgroundJobScheduler jobs,
    ILogger<SourceApprovalChangeTrigger>? logger = null,

    // The readers of a document that is going to be deleted; without them (a direct constructor) - none.
    IDependencyGraphProvider? graph = null,
    IRegistryImpactStore? impact = null) : ISourceApprovalChangeTrigger
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <inheritdoc />
    public Task OnSourceSheetApprovalChangedAsync(
        long documentId, int sheetDefId, int periodKey, SourceApprovalChange change, int? userId, CancellationToken ct)
        => OnSourceSheetApprovalChangedAsync(documentId, sheetDefId, periodKey, change, userId, approvedOverride: null, ct);

    /// <inheritdoc />
    public async Task OnSourceSheetApprovalChangedAsync(
        long documentId, int sheetDefId, int periodKey, SourceApprovalChange change, int? userId,
        ApprovedRecalculationOverride? approvedOverride, CancellationToken ct)
    {
        try
        {
            await ApplyApprovalChangeAsync(documentId, sheetDefId, periodKey, change, userId, approvedOverride, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogEnqueueFailed(_logger, documentId, ex);
        }
    }

    /// <summary>
    /// The same as <see cref="OnSourceSheetApprovalChangedAsync(long, int, int, SourceApprovalChange, int?, ApprovedRecalculationOverride?, CancellationToken)"/>,
    /// but a failure throws: the <c>SourceApproval</c> recalculation intent (integ-recalc-self-heal, A4) is then retried by the
    /// outbox dispatcher instead of being lost.
    /// </summary>
    /// <param name="documentId">Source document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="change">Approved or reopened.</param>
    /// <param name="userId">Who acted.</param>
    /// <param name="approvedOverride">Admin override; <c>null</c> — none.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="approvedDropped">The override was asked for and no longer holds: the job tells the person.</param>
    public async Task ApplyApprovalChangeAsync(
        long documentId, int sheetDefId, int periodKey, SourceApprovalChange change, int? userId,
        ApprovedRecalculationOverride? approvedOverride, CancellationToken ct, bool approvedDropped = false)
    {
        var all = await SourceLinks.LoadAsync(db, ct).ConfigureAwait(false);
        if (all.Count == 0)
        {
            return;
        }

        // Аркуш шаблону-джерела — і проєкт документа (місяць лише в місячного).
        var sheet = await (
                from s in db.SheetDefs.AsNoTracking()
                where s.Id == sheetDefId
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                select new { v.TemplateId })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        // ✎ fx-calc-subject-approve-trigger (AC-2): затвердження/повернення документа-джерела — у штампі періодів
        // розрахунків-суб'єктів за БУДЬ-ЯКОГО стану й біта перерахунку (не лише ApprovedOnly), тож прохід штампів ставиться
        // одразу; які періоди застаріли, вирішує штамп (погоджені — лише позначка, повтор без змін — нічого).
        if (sheet is not null && all.Any(l => l.SourceTemplateId == sheet.TemplateId))
        {
            await EnqueueSubjectSweepAsync(documentId, ct).ConfigureAwait(false);
        }

        var bindings = all.Where(l => l.State == DocumentSourceState.ApprovedOnly && l.RecalculateDependents).ToList();
        var matching = bindings.Where(b => b.SourceTemplateId == sheet?.TemplateId).ToList();
        if (sheet is null || matching.Count == 0)
        {
            return;
        }

        var (monthly, projectId) = await DocumentFactsAsync(documentId, ct).ConfigureAwait(false);

        var verb = change == SourceApprovalChange.Approved ? "approved" : "reopened";
        IReadOnlyList<int?> months = monthly ? await PageMonthsAsync(documentId, periodKey, given: null, ct).ConfigureAwait(false) : [null];
        foreach (var binding in matching)
        {
            foreach (var month in months)
            {
                await EnqueueAsync(
                        binding, periodKey / 100, month,
                        string.Create(CultureInfo.InvariantCulture, $"{binding.Describe}: {periodKey} {verb}"),
                        userId, ct, approvedOverride, projectId, approvedDropped)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// F217: the months whose readers a page of a monthly source is for: its own, those it holds numbers of, and the given ones. All twelve are
    /// one job for the year (<c>null</c>).
    /// </summary>
    private async Task<IReadOnlyList<int?>> PageMonthsAsync(
        long documentId, int periodKey, IReadOnlyList<int>? given, CancellationToken ct)
    {
        var months = new SortedSet<int>(given ?? []) { periodKey % 100 };
        if (await SourceDocumentChangeHook.HoldsOtherMonthsAsync(db, documentId, periodKey, ct).ConfigureAwait(false))
        {
            months.UnionWith(
                (await SourceDocumentChangeHook.HeldMonthsAsync(db, [(documentId, periodKey)], ct).ConfigureAwait(false))[(documentId, periodKey)]);
        }

        return months.Count >= 12 ? [null] : [.. months.Select(m => (int?)m)];
    }

    /// <inheritdoc />
    public Task<int> RequestApprovedDependentsRecalculationAsync(
        long documentId, int sheetDefId, int periodKey, ApprovedRecalculationOverride approvedOverride, CancellationToken ct)
        => RequestApprovedDependentsRecalculationAsync(documentId, sheetDefId, periodKey, null, approvedOverride, ct);

    /// <inheritdoc />
    public async Task<int> RequestApprovedDependentsRecalculationAsync(
        long documentId, int sheetDefId, int periodKey, IReadOnlyList<int>? cascadeMonths,
        ApprovedRecalculationOverride approvedOverride, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(approvedOverride);
        var bindings = await ActiveBindingsAsync(ct, anyState: true).ConfigureAwait(false);
        var sheet = await (
                from s in db.SheetDefs.AsNoTracking()
                where s.Id == sheetDefId
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                select new { v.TemplateId })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var matching = bindings.Where(b => b.SourceTemplateId == sheet?.TemplateId).ToList();
        if (sheet is null || matching.Count == 0)
        {
            return 0;
        }

        var (monthly, projectId) = await DocumentFactsAsync(documentId, ct).ConfigureAwait(false);

        // D-581: a yearly or quarterly source is asked for the whole year, whatever months the dialog has shown: the person may have edited more of
        // them since, and the approved later months that read an earlier one have to get the new numbers too.
        IReadOnlyList<int?> months = monthly ? await PageMonthsAsync(documentId, periodKey, cascadeMonths, ct).ConfigureAwait(false) : [null];
        foreach (var binding in matching)
        {
            foreach (var month in months)
            {
                await EnqueueAsync(
                        binding, periodKey / 100, month,
                        string.Create(CultureInfo.InvariantCulture, $"{binding.Describe}: {periodKey} approved dependents (admin)"),
                        approvedOverride.UserId, ct, approvedOverride, projectId)
                    .ConfigureAwait(false);
            }
        }

        return matching.Count * months.Count;
    }

    /// <inheritdoc />
    public async Task<SourceDocumentDeletion?> PrepareDocumentDeletionAsync(long documentId, CancellationToken ct)
    {
        try
        {
            var bindings = await ActiveBindingsAsync(ct).ConfigureAwait(false);
            if (bindings.Count == 0)
            {
                return null;
            }

            var found = await SourcePeriodsAsync(documentId, bindings, ct).ConfigureAwait(false);

            var sources = bindings.Where(b => found.Any(f => f.TemplateId == b.SourceTemplateId)).ToList();
            var years = found.Select(f => f.PeriodKey / 100).Distinct().Order().ToList();
            if (sources.Count == 0 || years.Count == 0)
            {
                return null;
            }

            var (_, projectId) = await DocumentFactsAsync(documentId, ct).ConfigureAwait(false);
            return new SourceDocumentDeletion(
                documentId,
                years,
                projectId,
                [.. sources.Select(s => s.SourceTemplateId).Order()]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogEnqueueFailed(_logger, documentId, ex);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(int ProjectId, CalculationTarget Target)>> ListReadersInAnyStateAsync(
        long documentId, int projectId, CancellationToken ct)
    {
        var bindings = (await ActiveBindingsAsync(ct, anyState: true).ConfigureAwait(false))
            .Where(b => b.State != DocumentSourceState.ApprovedOnly).ToList();
        if (bindings.Count == 0 || graph is null || impact is null)
        {
            return [];
        }

        var found = await SourcePeriodsAsync(documentId, bindings, ct).ConfigureAwait(false);
        if (found.Count == 0)
        {
            return [];
        }

        // The mapping of the job itself (SourceCascadeRouting): one read per consumer template of a source and year.
        var snapshot = await graph.GetAsync(ct).ConfigureAwait(false);
        var readers = new HashSet<(int, CalculationTarget)>();
        foreach (var (template, year) in found.Select(f => (f.TemplateId, f.PeriodKey / 100)).Distinct())
        {
            var routed = await SourceCascadeRouting
                .ConsumersAsync(snapshot, impact, -template, year, month: null, onCycle: null, ct, projectId).ConfigureAwait(false);
            readers.UnionWith(routed.SelectMany(c => c.Rows)
                .Where(r => r.DocumentId != documentId)
                .Select(r => (r.ProjectId, new CalculationTarget(r.DocumentId, new PeriodKey(r.PeriodKey)))));
        }

        return [.. readers];
    }

    /// <summary>Periods of the original tables of the document, with the source templates they belong to.</summary>
    private async Task<List<(int TemplateId, int PeriodKey)>> SourcePeriodsAsync(
        long documentId, List<SourceLink> bindings, CancellationToken ct)
    {
        var templates = bindings.Select(b => b.SourceTemplateId).Distinct().ToList();
        var found = await (
                from i in db.TableInstances.AsNoTracking()
                where i.DocumentId == documentId && i.SheetCopyId == null
                join d in db.TableDefs.AsNoTracking() on i.TableDefId equals d.Id
                join s in db.SheetDefs.AsNoTracking() on d.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                where templates.Contains(v.TemplateId)
                select new { v.TemplateId, i.PeriodKeyValue })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. found.Select(f => (f.TemplateId, f.PeriodKeyValue))];
    }

    /// <inheritdoc />
    public async Task OnSourceDocumentDeletedAsync(SourceDocumentDeletion deletion, int? userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(deletion);
        try
        {
            var bindings = (await ActiveBindingsAsync(ct).ConfigureAwait(false))
                .Where(b => deletion.SourceTemplateIds.Contains(b.SourceTemplateId))
                .ToList();
            foreach (var binding in bindings)
            {
                foreach (var year in deletion.Years)
                {
                    await EnqueueAsync(
                            binding, year, null,
                            string.Create(CultureInfo.InvariantCulture, $"{binding.Describe}: document deleted"),
                            userId, ct, sourceProjectId: deletion.ProjectId)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogEnqueueFailed(_logger, deletion.DocumentId, ex);
        }
    }

    /// <summary>
    /// Джерела в стані <c>ApprovedOnly</c> з бітом перерахунку й читанням з документа. ✎ hse400-direct-ref P2: джерело —
    /// шаблон (зв'язка B80 до P4 і пряме посилання <c>DOCVALUE</c>, <see cref="SourceLinks"/>).
    /// </summary>
    private async Task<List<SourceLink>> ActiveBindingsAsync(CancellationToken ct, bool anyState = false)
        => [.. (await SourceLinks.LoadAsync(db, ct).ConfigureAwait(false))
            .Where(l => (anyState || l.State == DocumentSourceState.ApprovedOnly) && l.RecalculateDependents)];

    /// <summary>Чи проєкт документа місячний і сам проєкт (споживачі прямого посилання — лише його).</summary>
    private async Task<(bool Monthly, int? ProjectId)> DocumentFactsAsync(long documentId, CancellationToken ct)
    {
        var facts = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new { Monthly = p.PeriodKind == PeriodKind.Monthly, d.ProjectId })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return (facts?.Monthly ?? false, facts?.ProjectId);
    }

    private Task<string> EnqueueAsync(
        SourceLink binding, int year, int? month, string reason, int? userId, CancellationToken ct,
        ApprovedRecalculationOverride? approvedOverride = null, int? sourceProjectId = null, bool approvedDropped = false)
    {
        var queued = jobs.EnqueueCoalescedAsync<IRegistryImpactRecalculationJob>(
            binding.Target(year, month, includeApproved: approvedOverride is not null, sourceProjectId, approvedDropped),
            binding.Request(reason, year, month, hop: 0, sourceProjectId, approvedOverride, approvedDropped),
            ct,
            createdByUserId: userId);

        // The recalculation of approved months is a decision of a person; without it the job follows a change.
        return approvedOverride is null ? queued : queued.AskedByAsync(jobs, approvedOverride.UserId, ct);
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger: злита задача проходу штампів розрахунків-суб'єктів (та сама ціль, що в розкладу й у
    /// задачі впливу джерела). Збій — лише журнал: розклад підбере зміну, а перерахунок документів-споживачів нижче однаково йде.
    /// </summary>
    private async Task EnqueueSubjectSweepAsync(long documentId, CancellationToken ct)
    {
        try
        {
            await jobs.EnqueueCoalescedAsync<Application.Calculations.Subjects.ICalcSubjectCompositionJob>(
                    Application.Calculations.Subjects.CalcSubjectCompositionSweep.Target, null, ct, createdByUserId: null)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSubjectSweepFailed(_logger, documentId, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Документ-джерело {DocumentId} затверджено чи повернуто, але прохід розрахунків-суб'єктів не поставлено; його підбере розклад.")]
    private static partial void LogSubjectSweepFailed(ILogger logger, long documentId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "B179: не вдалось поставити перерахунок залежних після дії з документом-джерелом {DocumentId}.")]
    private static partial void LogEnqueueFailed(ILogger logger, long documentId, Exception exception);
}
