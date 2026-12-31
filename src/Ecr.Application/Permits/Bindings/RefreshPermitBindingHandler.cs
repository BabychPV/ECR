// src/Ecr.Application/Permits/Bindings/RefreshPermitBindingHandler.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.Bindings;

/// <summary>Підсумок оновлення таблиці документа з дозволу.</summary>
/// <param name="Added">Скільки рядків додано.</param>
/// <param name="Updated">У скількох наявних рядках оновлено ліміти чи довідкові значення.</param>
/// <param name="RemovedFromPermit">Ключі рядків документа, яких у дозволі більше немає (рядки НЕ видалено).</param>
/// <param name="Warnings">Попередження.</param>
public sealed record PermitRefreshResultDto(
    int Added, int Updated, IReadOnlyList<string> RemovedFromPermit, IReadOnlyList<PermitPreviewWarningDto> Warnings);

/// <summary>
/// «Оновити з дозволу» (Permits, PM-10): додає в таблицю документа нові рядки дозволу й оновлює заблоковані значення.
/// </summary>
/// <remarks>
/// <para>
/// Право - те саме, що на додавання рядка в цю таблицю (<c>CanCreateRowsAsync</c>): закритий період, поданий і
/// затверджений аркуш відхиляються тією самою відмовою <c>ECR-ACCS-0403 addRowDenied</c>, що й <c>CreateRowHandler</c>.
/// Нових кодів помилок немає.
/// </para>
/// <para>
/// ⛔ Крім права на аркуш потрібне право читати реєстри дозволу (<see cref="PermitRegistryReadGuard"/>): відповідь несе
/// дані дозволу. Типові ролі введення даних мають <c>Registry.View</c>, тож це нічого не звужує на практиці.
/// </para>
/// <para>
/// ⛔ Рядків НЕ видаляє: у них можуть бути введені факти. Зниклі з дозволу ключі повертаються в
/// <see cref="PermitRefreshResultDto.RemovedFromPermit"/>.
/// </para>
/// </remarks>
public sealed class RefreshPermitBindingHandler(
    IRowStore rows,
    IDocumentStore documents,
    IPermitBindingStore bindings,
    IPeriodStore periods,
    IPermitBindingService service,
    IPermitTypeStore types,
    IMetadataCache metadata,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IClock clock,
    ISheetEditGate sheetGate,
    IBackgroundJobScheduler jobs,
    IEditAssignmentStore? assignments = null,

    // ✎ B75: блокування рядків — повторно під замком аркуша (`RowLockRecheck`). `null` — прямі конструктори тестів.
    IRowLockStore? rowLocks = null,

    // fx-submitted-sheet-source-data: the refresh of a submitted sheet is a row in its history with the name of the person.
    IWorkflowStore? workflow = null,

    // fx-memory-queue-pending: with the queue in memory the change stores what it makes old (`ChangeRecalculation`). `null` - only
    // handlers built by hand in tests.
    IRecalcOutbox? outbox = null)
{
    /// <summary>Оновлює таблицю документа з дозволу.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="code">Код прив'язки.</param>
    /// <param name="periodKeyValue">Період документа (<c>РРРРММ</c>).</param>
    /// <param name="profile">Профіль того, хто оновлює.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<PermitRefreshResultDto> HandleAsync(
        long documentId, string code, int periodKeyValue, AccessProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // Нерозкриття: невидимий документ - 404, як в усіх обробниках рядків.
        var read = await access.CanReadDocumentAsync(profile, documentId, ct).ConfigureAwait(false);
        if (!read.IsAllowed)
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // ⛔ PT-8 (огляд класу): оновлення з дозволу додає й змінює рядки — запис у документ, тож той самий вхід, що й
        // читання зрізу: видимий без права Document.View — 403. Системний записувач збору прав ролей не має — як доти.
        if (!profile.IsIntegrationWriter)
        {
            await DocumentVisibility.RequirePermissionAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);
        }

        var periodKey = PeriodKey.Parse(periodKeyValue);
        var bounds = await periods.FindPeriodBoundsAsync(documentId, periodKey.Value, ct).ConfigureAwait(false)
            ?? throw PermitBindingErrors.PreviewPeriodUnknown(documentId, periodKey.Value);

        // ✎ B2 L2 (знахідка 4): версія ПЕРІОДУ, а не чинна — інакше після переносу «з місяця» прив'язка старого періоду не
        // знаходилась (404), бо екземпляр таблиці живе на старій версії.
        var versionId = await DocumentPeriodVersion.GetAsync(documents, documentId, periodKey.Value, ct).ConfigureAwait(false);
        var view = await bindings.GetAsync(versionId, code, ct).ConfigureAwait(false)
            ?? throw PermitBindingErrors.NotFound(code, versionId);

        if (!view.Binding.IsActive || view.Binding.Mode != PermitBindingMode.Rows)
        {
            return new PermitRefreshResultDto(
                0, 0, [], [new PermitPreviewWarningDto("notRowsBinding", "Прив'язка вимкнена або працює формулами: рядків із дозволу немає.")]);
        }

        // ⛔ C4: відповідь несе дані дозволу (номер у попередженнях, ключі зниклих рядків), а запис змінює ліміти в
        // комірках, - тож потрібне те саме право читати реєстри дозволу, що й у перегляді. ДО створення екземпляра.
        var type = await types.FindByCodeAsync(view.PermitTypeCode, ct).ConfigureAwait(false)
            ?? throw PermitBindingErrors.NotFound(code, versionId);
        var permitTable = (await types.ListTablesAsync(type.Id, ct).ConfigureAwait(false))
            .FirstOrDefault(t => t.Id == view.Binding.PermitTypeTableId)
            ?? throw PermitBindingErrors.NotFound(code, versionId);
        PermitRegistryReadGuard.Require(
            access.ForChoosingIn(profile, documentId), type, permitTable, () => PermitBindingErrors.NotFound(code, versionId));

        // Екземпляр створюється (разом із рядками дозволу) тим самим шляхом, що й під час відкриття документа.
        await rows.EnsureTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false);
        var instance = (await rows.GetTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false))
            .FirstOrDefault(i => i.TableDefId == view.Binding.SheetTableDefId && i.SheetCopyId is null)   // RS: лише оригінал (Q5)
            ?? throw DocumentVisibility.DocumentNotFound(documentId);

        await DocumentVisibility
            .RequireTableVisibleAsync(
                access, profile, documentId, instance.TableInstanceId, instance.TableDefId, instance.PeriodKey, ct)
            .ConfigureAwait(false);

        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == instance.TableDefId)
            ?? throw DocumentVisibility.DocumentNotFound(documentId);
        var sheetCode = snapshot.Sheets.FirstOrDefault(s => s.Id == table.SheetDefId)?.Code;

        var plan = await service.PlanAsync(view, documentId, bounds.PeriodEnd, ct).ConfigureAwait(false);

        // Права - ДО транзакції: на ключі, що з'являться, і на наявні рядки дозволу; порожній набір питається про
        // службовий ключ, щоб стан періоду й аркуша перевірився все одно.
        var existing = await rows.GetRowIdsAsync(instance.TableInstanceId, periodKey, ct).ConfigureAwait(false);
        var keys = plan.Rows.Rows.Select(r => r.RowKey)
            .Concat(existing.Keys.Where(IsPermitKey))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (keys.Count == 0)
        {
            keys.Add(PermitRowPlanner.RowKeyFor(0));
        }

        var decisions = await access
            .CanCreateRowsAsync(profile.ForSourceValues(), instance.TableInstanceId, keys, ct)
            .ConfigureAwait(false);
        var assignmentsPresent = false;

        // ✎ B75 (F13): оновлення з дозволу — одна дія над таблицею (усе або нічого, як і доти). Заблоковані іншою людиною
        // рядки не пропускаються мовчки: відмова називає їх усіх (`rowKeys`), щоб власник блокування знав, що зняти.
        var lockedKeys = keys
            .Where(k => decisions.TryGetValue(k, out var d) && d.Row.Reason == EditDenyReason.RowLocked)
            .ToList();
        if (lockedKeys.Count > 0)
        {
            throw RowsLockedDenied(lockedKeys);
        }

        foreach (var key in keys)
        {
            var decision = decisions.TryGetValue(key, out var found)
                ? found.Row
                : EditDecision.Deny(EditDenyReason.NoGrant, "Рішення про доступ не отримано.");
            if (!decision.IsAllowed)
            {
                throw AddRowDenied(decision.Reason);
            }

            assignmentsPresent |= decision.AssignmentsPresent;
        }

        PermitRefreshResult? result = null;
        var recalculation = new ChangeRecalculation(jobs, outbox);

        await uow.WriteDocumentAsync(access, profile, documentId,
            async innerCt =>
            {
                result = await RefreshUnderLockAsync(
                        documentId, periodKey, instance, table, view, plan, profile, assignmentsPresent, sheetCode, keys,
                        decisions, innerCt)
                    .ConfigureAwait(false);

                // ⛔ MI-02 (в): постановка перерахунку - останнім оператором транзакції (черга в базі) або після коміту.
                var refreshed = result;
                await recalculation
                    .BeforeCommitAsync(
                        [.. refreshed.ChangedCells.Select(c => c.PeriodKey).Distinct().Order()
                            .Select(p => new CalculationTarget(documentId, new PeriodKey(p)))],
                        token => EnqueueRecalculationAsync(instance, refreshed, profile.UserId, token), innerCt)
                    .ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        await recalculation.AfterCommitAsync(ct).ConfigureAwait(false);

        var final = result!;
        return new PermitRefreshResultDto(
            final.Added,
            final.Updated,
            final.RemovedFromPermit,
            [.. final.Warnings.DistinctBy(w => w.MessageKey + w.Text).Select(w => new PermitPreviewWarningDto(w.Case, w.Text, w.Args.Count == 0 ? null : w.Args))]);
    }

    private async Task<PermitRefreshResult> RefreshUnderLockAsync(
        long documentId,
        PeriodKey periodKey,
        TableInstanceRef instance,
        Domain.Entities.Configuration.TableDef table,
        PermitBindingView view,
        PermitBindingPlan plan,
        AccessProfile profile,
        bool assignmentsPresent,
        string? sheetCode,
        IReadOnlyList<string> keys,
        IReadOnlyDictionary<string, NewRowAccess> decisions,
        CancellationToken ct)
    {
        // ⛔ L6-02: структура документа - першою, до блокування аркуша (як у створенні рядка).
        DocumentStructure.EnsureUnchanged(
            await sheetGate.EnterStructureForPeriodAsync(instance.DocumentId, exclusive: false, instance.PeriodKey, ct).ConfigureAwait(false),
            instance.TemplateVersionId,
            instance.DocumentId);

        var (states, protectedBy) = await EnterSheetsAsync(instance, table.SheetDefId, sheetCode ?? string.Empty, decisions, ct).ConfigureAwait(false);

        var status = states[instance.PeriodKey];

        // An approved sheet is not refreshed. A submitted one is: the values are the permit's, not the person's.
        if (SourceMonthRule.Keeps(status))
        {
            throw AddRowDenied(EditDenyReason.DocumentApproved);
        }

        await EnsureAssignmentsHoldAsync(instance, table, profile, assignmentsPresent, sheetCode, ct).ConfigureAwait(false);

        // ✎ B75 (F13): блокування, створене між рішенням і цим замком, — та сама відмова з переліком рядків.
        var locked = await Documents.RowLocks.RowLockRecheck
            .LockedAsync(sheetGate, rowLocks, profile, instance.DocumentId, instance.PeriodKey, clock.UtcNow, ct)
            .ConfigureAwait(false);
        var lockedKeys = keys
            .Where(k => Documents.RowLocks.RowLockRecheck.AnyLocked(locked, instance.SheetCopyId, sheetCode, table.Code, [k]))
            .ToList();
        if (lockedKeys.Count > 0)
        {
            throw RowsLockedDenied(lockedKeys);
        }

        // The months that kept cells as they were: the warning about them names the sheets by their names (AC-6).
        var kept = new HashSet<(string Sheet, int Period)>();
        Func<string, int, IReadOnlyList<(string Sheet, int Period)>>? recording = protectedBy is null
            ? null
            : (rowKey, columnDefId) =>
            {
                var months = protectedBy(rowKey, columnDefId);
                kept.UnionWith(months);
                return months;
            };

        var result = await service
            .RefreshAsync(
                documentId, periodKey, instance.TableInstanceId, view, plan, ct, profile.UserId, recording,
                keepRows: SourceMonthRule.KeepsRows(status))
            .ConfigureAwait(false);
        result = await NamedWarningsAsync(result, kept, instance, documentId, profile, ct).ConfigureAwait(false);

        if (result.Added > 0 || result.Updated > 0)
        {
            await documents.TouchAsync(instance.DocumentId, profile.UserId, clock.UtcNow, ct).ConfigureAwait(false);
        }

        // The first month of the year gets the shared values: if it waits for a decision, its approver learns of them too.
        foreach (var month in result.ChangedCells.GroupBy(c => c.PeriodKey).OrderBy(g => g.Key))
        {
            if (workflow is not null && states.GetValueOrDefault(month.Key) == DocumentStatus.Submitted)
            {
                await workflow
                    .AddEventAsync(
                        ApprovalEvent.SourceRefreshed(
                            instance.DocumentId, table.SheetDefId, month.Key, instance.SheetCopyId,
                            SourceRefreshWords.PermitCells, month.Count(), profile.UserId, clock.UtcNow),
                        ct)
                    .ConfigureAwait(false);
            }
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Takes the sheet under the lock: the month of the table and, for a sheet of the year, every month of it and of the sheets
    /// that read the columns. Returns the states of the months and the approved months that protect a cell of an existing row
    /// (<c>null</c> — none): the same rule and the same lock order as an edit (<see cref="AnnualDecisionRecheck"/>).
    /// </summary>
    private async Task<(IReadOnlyDictionary<int, DocumentStatus> States, Func<string, int, IReadOnlyList<(string Sheet, int Period)>>? ProtectedBy)> EnterSheetsAsync(
        TableInstanceRef instance, int sheetDefId, string sheetCode, IReadOnlyDictionary<string, NewRowAccess> decisions, CancellationToken ct)
    {
        var shared = decisions.Values
            .SelectMany(d => d.Columns.Values)
            .Where(d => d.AnnualPeriods is { Count: > 0 })
            .ToList();
        if (shared.Count == 0)
        {
            await RowWriteLock
                .EnterAsync(sheetGate, instance.DocumentId, sheetDefId, new PeriodKey(instance.PeriodKey), ct)
                .ConfigureAwait(false);
            return (new Dictionary<int, DocumentStatus>
            {
                [instance.PeriodKey] = await sheetGate
                    .EnterEditAsync(instance.DocumentId, sheetDefId, new PeriodKey(instance.PeriodKey), ct)
                    .ConfigureAwait(false),
            }, null);
        }

        var year = shared[0].AnnualPeriods!;
        var readers = shared.SelectMany(d => d.DependentReaderSheets ?? []).DistinctBy(r => r.SheetDefId).ToList();
        var own = new Dictionary<int, DocumentStatus>(year.Count);
        var statuses = await DependentReaderLocks
            .EnterAsync(
                sheetGate, instance.DocumentId,
                DependentReaderLocks.Plan(sheetDefId, null, year.Append(instance.PeriodKey), readers, year),
                async period =>
                {
                    // ⛔ The exclusive lock of the month the rows go to is taken in its place among the months: taken first,
                    // it would let a refresh of March and «Add row» (January and up) wait for each other.
                    if (period == instance.PeriodKey)
                    {
                        await RowWriteLock
                            .EnterAsync(sheetGate, instance.DocumentId, sheetDefId, new PeriodKey(period), ct)
                            .ConfigureAwait(false);
                    }

                    own[period] = await sheetGate
                        .EnterEditAsync(instance.DocumentId, sheetDefId, new PeriodKey(period), ct)
                        .ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);

        IReadOnlyList<(string Sheet, int Period)> ProtectedBy(string rowKey, int columnDefId)
        {
            if (!decisions.TryGetValue(rowKey, out var row)
                || !row.Columns.TryGetValue(columnDefId, out var decision)
                || decision.AnnualPeriods is not { } months)
            {
                return [];
            }

            var older = decision.ApprovedBeforeRow;
            var readerIds = (decision.DependentReaderSheets ?? []).DistinctBy(r => r.SheetDefId).ToDictionary(r => r.SheetDefId, r => r.SheetCode);
            return
            [
                .. months.Where(p => DependentMonthsRule.Blocks(own[p]) && older?.Contains((sheetDefId, p)) != true)
                    .Select(p => (sheetCode, p))
                    .Concat(statuses
                        .Where(s => readerIds.ContainsKey(s.Key.SheetDefId)
                                    && DependentMonthsRule.Blocks(s.Value)
                                    && older?.Contains((s.Key.SheetDefId, s.Key.Period)) != true)
                        .Select(s => (readerIds[s.Key.SheetDefId], s.Key.Period)))
                    .Distinct(),
            ];
        }

        return (own, ProtectedBy);
    }

    /// <summary>Writes the sheets of the warning about approved months by their names; a sheet the person may not see stays by its code.</summary>
    private async Task<PermitRefreshResult> NamedWarningsAsync(
        PermitRefreshResult result, HashSet<(string Sheet, int Period)> kept, TableInstanceRef instance, long documentId, AccessProfile profile,
        CancellationToken ct)
    {
        if (kept.Count == 0 || !result.Warnings.Any(w => w.MessageKey == PermitWarningNames.ApprovedMonthsKey))
        {
            return result;
        }

        var (seen, _) = await Documents.NamedMonths.SeenSheetsAsync(access, profile, documentId, kept, ct).ConfigureAwait(false);
        var visible = seen.Select(m => m.SheetCode).ToHashSet(StringComparer.Ordinal);
        var names = (await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false)).Sheets
            .Where(s => visible.Contains(s.Code))
            .DistinctBy(s => s.Code)
            .ToDictionary(s => s.Code, s => s.NameL10n, StringComparer.Ordinal);

        var kind = await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false);

        return result with { Warnings = [.. result.Warnings.Select(w => PermitWarningNames.Named(w, kept, names, kind))] };
    }

    private async Task EnsureAssignmentsHoldAsync(
        TableInstanceRef instance, Domain.Entities.Configuration.TableDef table, AccessProfile profile,
        bool assignmentsPresent, string? sheetCode, CancellationToken ct)
    {
        if (!assignmentsPresent || profile.IsSimulation || profile.IsIntegrationWriter)
        {
            return;
        }

        if (assignments is null)
        {
            throw new InvalidOperationException(
                "Передачі зрізу діють, але сховища для повторної перевірки під блокуванням немає.");
        }

        var gate = await assignments.ReadFactsForGateAsync(instance.DocumentId, profile.UserId, ct).ConfigureAwait(false);
        var facts = EditAssignmentGuard.Evaluate(
            profile.UserId,
            gate.OwnerUserId,
            isIntegrationWriter: false,
            gate.Facts,
            new EditSliceFacts(
                sheetCode, table.Code, new PeriodKey(instance.PeriodKey), ColumnIsMonth: false, ColumnMonthNumber: null,
                IsRowLevel: true),
            clock.UtcNow, instance.ProjectId is { } projectId && profile.PassesExclusiveAt(
                new((projectId, instance.DocumentId, gate.OwnerUserId), table.SheetDefId, table.Id, ColumnDefId: 0), sheetCode, new PeriodKey(instance.PeriodKey)));

        if (facts.Lock != EditDenyReason.None)
        {
            throw AddRowDenied(facts.Lock);
        }
    }

    private static bool IsPermitKey(string key)
        => key.Length > 1 && key[0] == 'P' && key.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    // Та сама відмова, що й у `CreateRowHandler`: для людини це та сама дія - додати рядок у таблицю.
    private static AccessDeniedException AddRowDenied(EditDenyReason reason)
        => new(
            "ECR-ACCS-0403",
            $"Рядок у цю таблицю додати не можна: {reason}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.addRowDenied",
                ["reason"] = reason.ToString(),
            });

    /// <summary>✎ B75: оновлення відхилено — рядки заблоковано іншою людиною (перелік у <c>rowKeys</c>, до 20).</summary>
    private static AccessDeniedException RowsLockedDenied(List<string> rowKeys)
        => new(
            "ECR-ACCS-0403",
            $"Рядок у цю таблицю додати не можна: {EditDenyReason.RowLocked} ({string.Join(", ", rowKeys.Take(20))}).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.addRowDenied",
                ["reason"] = nameof(EditDenyReason.RowLocked),
                ["rowKeys"] = string.Join(", ", rowKeys.Take(20)),
                ["deniedCount"] = rowKeys.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    private Task<string> EnqueueRecalculationAsync(
        TableInstanceRef instance, PermitRefreshResult result, int editorUserId, CancellationToken ct)
        => jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
            FormulaRecalculationTarget.Of(instance.DocumentId, instance.PeriodKey, editorUserId),
            new
            {
                DocumentId = instance.DocumentId,
                TableInstanceId = instance.TableInstanceId,
                PeriodKey = instance.PeriodKey,
                Cells = RecalculationSeed.Stamp(
                    result.ChangedCells.Select(c => new RecalculationSeed(c.RowId, c.ColumnId, c.PeriodKey, c.TableInstanceId)),
                    instance.PeriodKey, instance.TableInstanceId),
            },
            ct,
            createdByUserId: editorUserId)
            .AskedByAsync(jobs, editorUserId, ct);
}
