// src/Ecr.Application/Calculations/Sources/DocumentSourceHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Application.Calculations.Sources;

/// <summary>Джерело прямого посилання (<c>DOCVALUE</c>) для екрана адміністратора.</summary>
/// <param name="TemplateId">Шаблон-джерело.</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="SourceState"><c>any</c> або <c>approvedOnly</c>.</param>
/// <param name="Policy">Політика згоди на зміну джерела.</param>
/// <param name="RecalculateDependents">Ставити перерахунок залежних.</param>
/// <param name="ConsumerTemplateCodes">Шаблони-споживачі (з графа залежностей).</param>
/// <param name="StateChangedAt">Остання зміна стану, UTC.</param>
public sealed record DocumentSourceDto(
    int TemplateId,
    string TemplateCode,
    string SourceState,
    string Policy,
    bool RecalculateDependents,
    IReadOnlyList<string> ConsumerTemplateCodes,
    DateTime? StateChangedAt);

/// <summary>Перемикання стану-воріт.</summary>
/// <param name="SourceState"><c>any</c> або <c>approvedOnly</c>.</param>
public sealed record SwitchDocumentSourceStateRequest(string SourceState);

/// <summary>Наслідок перемикання стану.</summary>
/// <param name="Source">Джерело після зміни.</param>
/// <param name="Changed">Чи щось змінилося.</param>
/// <param name="QueuedYears">Роки, за які поставлено перерахунок залежних.</param>
/// <param name="FailedYears">Роки, за які задачу не поставлено.</param>
public sealed record SwitchDocumentSourceStateResponse(
    DocumentSourceDto Source, bool Changed, IReadOnlyList<int> QueuedYears, IReadOnlyList<int> FailedYears);

/// <summary>Аварійний вимикач перерахунку залежних.</summary>
/// <param name="RecalculateDependents">Ставити перерахунок залежних.</param>
public sealed record SwitchDocumentSourceFlagsRequest(bool? RecalculateDependents);

/// <summary>Наслідок перемикання вимикача.</summary>
/// <param name="Source">Джерело після зміни.</param>
/// <param name="Changed">Чи щось змінилося.</param>
public sealed record SwitchDocumentSourceFlagsResponse(DocumentSourceDto Source, bool Changed);

/// <summary>Спільне обробників джерел.</summary>
public static partial class DocumentSources
{
    /// <summary>Подія журналу безпеки.</summary>
    public const string ChangedEventType = "DocumentSourceChanged";

    /// <summary>Назва стану в контракті.</summary>
    /// <param name="state">Стан.</param>
    public static string StateName(DocumentSourceState state)
        => state == DocumentSourceState.ApprovedOnly ? "approvedOnly" : "any";

    /// <summary>Стан за назвою (без урахування регістру — як решта enum-значень API); <c>null</c> — невідома.</summary>
    /// <param name="value">Назва.</param>
    public static DocumentSourceState? ParseState(string? value)
        => string.Equals(value, "any", StringComparison.OrdinalIgnoreCase) ? DocumentSourceState.Any
            : string.Equals(value, "approvedOnly", StringComparison.OrdinalIgnoreCase) ? DocumentSourceState.ApprovedOnly
            : null;

    /// <summary>DTO джерела.</summary>
    /// <param name="view">Джерело.</param>
    public static DocumentSourceDto ToDto(DocumentSourceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new DocumentSourceDto(
            view.TemplateId, view.TemplateCode, StateName(view.SourceState), view.Policy.ToString(),
            view.RecalculateDependents, view.ConsumerTemplateCodes, view.StateChangedAt);
    }

    internal static async Task<(List<int> Queued, List<int> Failed)> EnqueueAfterCommitAsync(
        IReadOnlyList<(int Year, ChangeRecalculation Recalculation)> pending,
        string templateCode,
        ILogger logger,
        CancellationToken ct)
    {
        var queued = new List<int>();
        var failed = new List<int>();
        foreach (var (year, recalculation) in pending)
        {
            try
            {
                await recalculation.AfterCommitAsync(ct).ConfigureAwait(false);
                queued.Add(year);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed.Add(year);
                LogEnqueueFailed(logger, ex, templateCode, year);
            }
        }

        return (queued, failed);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Джерело {TemplateCode}: стан змінено й закомічено, але задачу перерахунку залежних за {Year} рік не поставлено; її ще раз поставить диспетчер, до того залежні місяці не подати й не затвердити.")]
    private static partial void LogEnqueueFailed(ILogger logger, Exception exception, string templateCode, int year);

    internal static async Task<DocumentSourceDto> ViewAsync(IDocumentSourceStore store, int templateId, CancellationToken ct)
        => ToDto((await store.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(v => v.TemplateId == templateId)
                 ?? throw NotFound(templateId));

    internal static NotFoundException NotFound(int templateId)
        => new(
            ErrorCodes.MethodologyVersionNotFound,
            $"Джерела (шаблону) {templateId} немає.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0404.sourceBinding",
                ["templateId"] = templateId.ToString(CultureInfo.InvariantCulture),
            });
}

/// <summary>Перелік джерел прямого посилання.</summary>
public sealed class ListDocumentSourcesHandler(
    IDocumentSourceStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право.</summary>
    public const string Permission = "Calculation.ManageSourceBinding";

    /// <summary>Читає перелік.</summary>
    /// <param name="ct">Токен скасування.</param>
    public async Task<IReadOnlyList<DocumentSourceDto>> HandleAsync(CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        return [.. (await store.ListAsync(ct).ConfigureAwait(false)).Select(DocumentSources.ToDto)];
    }
}

/// <summary>
/// B80 → P4 (direct-ref-2 AC-1): перемикає стан-ворота джерела (<c>cfg.Template.SourceState</c>) і БУДИТЬ споживачів
/// <c>DOCVALUE</c> — задача впливу шаблону-джерела за кожен рік, усі проєкти.
/// </summary>
public sealed class SwitchDocumentSourceStateHandler(
    IDocumentSourceStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IBackgroundJobScheduler jobs,
    IClock clock,
    // B179 L2 perf: скидання кешу воріт хука джерела цього процесу (інші — за TTL); без нього (ручна збірка) — нічого.
    ISourceBindingGateInvalidation? gate = null,
    ILogger<SwitchDocumentSourceStateHandler>? logger = null,

    // fx-memory-queue-pending: with the queue in memory the change stores what it makes old (`ChangeRecalculation`). `null` - only
    // handlers built by hand in tests.
    IRecalcOutbox? outbox = null)
{
    /// <summary>Право.</summary>
    public const string Permission = "Calculation.ManageSourceBinding";

    /// <summary>Перемикає.</summary>
    /// <param name="id">Шаблон-джерело.</param>
    /// <param name="request">Запит.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<SwitchDocumentSourceStateResponse> HandleAsync(
        int id, SwitchDocumentSourceStateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         ErrorCodes.Unauthorized, "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var target = DocumentSources.ParseState(request.SourceState)
                     ?? throw new BusinessRuleException(
                         ErrorCodes.RequestInvalid,
                         "sourceState: очікується any або approvedOnly.",
                         new Dictionary<string, object?>
                         {
                             ["messageKey"] = "err.ECR-REQ-0422.sourceStateInvalid",
                             ["field"] = "sourceState",
                         });

        var changed = false;
        var queued = new List<int>();
        var enlist = jobs.EnlistsInCallerTransaction;
        var templateCode = id.ToString(CultureInfo.InvariantCulture);
        var pending = new List<(int Year, ChangeRecalculation Recalculation)>();
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            pending.Clear();
            var requests = new List<(int Year, string Target, RegistryImpactRecalculationRequest Request)>();
            queued.Clear();
            var source = await store.LockAsync(id, innerCt).ConfigureAwait(false)
                          ?? throw DocumentSources.NotFound(id);
            templateCode = source.Code;

            if (target == DocumentSourceState.ApprovedOnly && source.SourceState != target)
            {
                var year = clock.UtcNow.Year;
                var chosen = await store.ChosenSourceDocumentsAsync(id, year, innerCt).ConfigureAwait(false);
                if (chosen.Count == 0)
                {
                    throw Refusal(id, "err.ECR-CALC-0409.sourceBindingNoDocument", year, null);
                }

                // Кожен проєкт читає свій документ — відмовляє перший непридатний.
                if (chosen.FirstOrDefault(c => c.PeriodKind != PeriodKind.Monthly) is { } notMonthly)
                {
                    throw Refusal(id, "err.ECR-CALC-0409.sourceBindingNotMonthly", year, notMonthly.DocumentId);
                }

                if (chosen.FirstOrDefault(c => c.WorkflowMode == WorkflowMode.None) is { } noWorkflow)
                {
                    throw Refusal(id, "err.ECR-CALC-0409.sourceBindingWorkflowNone", year, noWorkflow.DocumentId);
                }
            }

            var old = source.SourceState;
            changed = source.SwitchSourceState(target, clock.UtcNow);
            if (!changed)
            {
                return;
            }

            await store.SaveAsync(innerCt).ConfigureAwait(false);

            foreach (var year in await store.SourceYearsAsync(id, innerCt).ConfigureAwait(false))
            {
                // Споживачі — з графа залежностей (пряме посилання), увесь рік, усі проєкти.
                requests.Add((
                    year,
                    RegistryImpactRecalculationTarget.ForDirectSourceChange(id, year, month: null, sourceProjectId: null),
                    new RegistryImpactRecalculationRequest(
                        0,
                        [],
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{source.Code}: source state {DocumentSources.StateName(old)} -> {DocumentSources.StateName(target)}"),
                        year,
                        SourceTemplateId: id,
                        SettingsChanged: true)));
                queued.Add(year);
            }

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    DocumentSources.ChangedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        templateId = id,
                        code = source.Code,
                        oldState = DocumentSources.StateName(old),
                        newState = DocumentSources.StateName(target),
                        queuedYears = queued,
                    }),
                    userId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            // ✎ D-557: черга в базі приєднується до транзакції; Quartz — ні (див. нижче, після коміту). A year on its own: one that is
            // not queued stays stored, the others are closed.
            foreach (var (year, jobTarget, jobRequest) in requests)
            {
                var recalculation = new ChangeRecalculation(jobs, outbox);
                await recalculation
                    .BeforeCommitAsync(
                        RecalcIntents.ForSourceState(jobTarget, jobRequest, userId),
                        token => jobs.EnqueueCoalescedAsync<IRegistryImpactRecalculationJob>(
                            jobTarget, jobRequest, token, createdByUserId: userId),
                        innerCt)
                    .ConfigureAwait(false);
                pending.Add((year, recalculation));
            }
        }, ct).ConfigureAwait(false);

        // ⛔ D-557 (D-3 стенда Land): задача Quartz стартує негайно, а її запис прогресу (`itg.JobProgress`, Queued) лежить
        // у ще не завершеній транзакції — за RCSI задача його не бачила, її `StartAsync` вставляв дубль ключа й падав;
        // рядок лишався `Queued` навіки, а залежні не перераховувались. Поза базою ставимо ПІСЛЯ коміту.
        // ⛔ Збій постановки не скасовує вже закомічений стан: рік іде у `FailedYears`, решта років, скидання кешу й хук — далі.
        IReadOnlyList<int> queuedYears = queued;
        IReadOnlyList<int> failedYears = [];
        if (!enlist)
        {
            var enqueued = await DocumentSources.EnqueueAfterCommitAsync(
                    pending, templateCode, logger ?? (ILogger)NullLogger.Instance, ct)
                .ConfigureAwait(false);
            queuedYears = enqueued.Queued;
            failedYears = enqueued.Failed;
        }

        // Після коміту: хук джерела бачить новий стан одразу (за ApprovedOnly мовчить, назад на Any — знову ставить).
        if (changed)
        {
            gate?.Invalidate();
        }

        return new SwitchDocumentSourceStateResponse(
            await DocumentSources.ViewAsync(store, id, ct).ConfigureAwait(false), changed, queuedYears, failedYears);
    }

    private static DomainException Refusal(int id, string messageKey, int year, long? documentId)
    {
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = messageKey,
            ["templateId"] = id.ToString(CultureInfo.InvariantCulture),
            ["year"] = year.ToString(CultureInfo.InvariantCulture),
        };
        if (documentId is { } doc)
        {
            details["documentId"] = doc.ToString(CultureInfo.InvariantCulture);
        }

        return new DomainException(
            ErrorCodes.MethodologyConflict,
            $"Джерело {id}: «лише затверджене» не вмикається ({messageKey}, рік {year}).",
            details);
    }
}

/// <summary>Аварійний вимикач автоматичного перерахунку залежних (<c>cfg.Template.SourceRecalculateDependents</c>).</summary>
public sealed class SwitchDocumentSourceFlagsHandler(
    IDocumentSourceStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    ISourceBindingGateInvalidation? gate = null)
{
    /// <summary>Право.</summary>
    public const string Permission = "Calculation.ManageSourceBinding";

    /// <summary>Перемикає вимикач.</summary>
    /// <param name="id">Шаблон-джерело.</param>
    /// <param name="request">Нове значення.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<SwitchDocumentSourceFlagsResponse> HandleAsync(
        int id, SwitchDocumentSourceFlagsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         ErrorCodes.Unauthorized, "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        if (request.RecalculateDependents is not { } wanted)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "recalculateDependents: потрібне значення.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.sourceFlagsInvalid",
                    ["field"] = "recalculateDependents",
                });
        }

        var changed = false;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var source = await store.LockAsync(id, innerCt).ConfigureAwait(false) ?? throw DocumentSources.NotFound(id);
            var old = source.SourceRecalculateDependents;
            changed = source.SetSourceSettings(source.SourceState, source.SourcePolicy, wanted);
            if (!changed)
            {
                return;
            }

            await store.SaveAsync(innerCt).ConfigureAwait(false);
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    DocumentSources.ChangedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        kind = "flags",
                        templateId = id,
                        code = source.Code,
                        oldRecalculateDependents = old,
                        newRecalculateDependents = wanted,
                    }),
                    userId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        if (changed)
        {
            gate?.Invalidate();
        }

        return new SwitchDocumentSourceFlagsResponse(await DocumentSources.ViewAsync(store, id, ct).ConfigureAwait(false), changed);
    }
}
