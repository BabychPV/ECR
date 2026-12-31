// src/Ecr.Application/Permits/History/PermitHistoryHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Validity;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.History;

/// <summary>
/// Feature (j), human 08.11 («Користувач має сам поділити значення для місяця на 2 частини»; mockup approved 09.11): a
/// row's permit cell keeps its history — «KZ…A until 14.02 · KZ…B from 15.02» — in the same document and the same row.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Who may add: anyone who may edit the row's permit cell (human default 1: «anyone who can edit the sheet»; the
/// registry itself stays admin-only) — <see cref="IAccessDecisionService.CanEditCellAsync"/>, the same decision as a cell
/// write; otherwise <c>403 ECR-ACCS-0403 deniedCells</c>. An invisible document — <c>404</c>, as everywhere.
/// </para>
/// <para>
/// j4: a gap between the previous permit's validity and the new one is refused naming the days
/// (<c>422 ECR-CELL-4223 permitGap</c>). Every add/undo goes to <c>aud.StructureChange</c> (<c>PermitSegment</c>) with
/// the user, both permits and the date (j6).
/// </para>
/// </remarks>
public sealed class AddRowPermitHandler(
    IPermitHistoryStore store,
    IRowStore rows,
    ICellStore cells,
    IMetadataCache metadata,
    IRegistryStore registries,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    IDocumentDeletionStore workflowFacts,
    IPeriodStore periods,
    IDocumentStore documents,
    IPermitRegistryIndex? permitTargets = null,
    Groups.ILookupTargetResolver? groups = null,    // F13 p223 (1): the stored Issues of the change's year are re-run after the write. `null` (tests) — not re-run.
    ValidateDocumentHandler? revalidate = null,
    IValidationResultStore? validationResults = null,
    ISheetEditGate? sheetGate = null,    // ✎ B79 (Q9): повторна перевірка річного рішення під замками аркушів року.
    IColumnPathMapper? columnMapper = null,    // ✎ B2 (L5, дефект 2): колонка версії періоду → колонка версії сегментів.
    IMonthColumnRouter? monthRouter = null)    // Q-17: owner month of a column; `null` - tests.
{
    /// <summary>Adds the permit and returns the row's history.</summary>
    public async Task<RowPermitHistoryDto> HandleAsync(long documentId, AddRowPermitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var row = await PermitHistoryRow.ResolveAsync(
            documentId, request.TableInstanceId, request.RowKey, request.ColumnCode,
            rows, cells, metadata, access, currentUser, permitTargets, request.TemplateVersionId, ct, documents, columnMapper).ConfigureAwait(false);
        var target = row.SegmentTarget;

        var window = PermitHistoryRules.Window(row.Instance.PeriodKey);

        // ✎ B2 (L5, дефект 2): сегменти — на Id версії сегментів (`target`), не екземпляра: інакше в старому місяці після
        // переносу «з місяця» дата й розрив рахуються без наявної історії, а новий сегмент лягає на старі Id.
        var segments = await store
            .RowSegmentsAsync(documentId, target.TableDefId, row.Instance.SheetCopyId, row.RowKey, target.ColumnDefId, ct)
            .ConfigureAwait(false);
        PermitHistoryRules.EnsureDate(request.ValidFrom, window, segments);

        var previousId = segments.Count > 0 ? segments[^1].RegistryEntryId : row.BaseEntryId;
        var entries = (await registries.FindEntriesByIdsAsync([previousId, request.RegistryEntryId], ct).ConfigureAwait(false))
            .ToDictionary(e => e.Id);

        if (entries.TryGetValue(request.RegistryEntryId, out var candidate))
        {
            await Groups.LookupTargetMatcher
                .EnsureFreshOnMismatchAsync(groups, [(row.Column.LookupRegistryDefId, candidate.RegistryDefId)], ct)
                .ConfigureAwait(false);
        }

        if (candidate is not { } next || next.IsDeleted || !next.IsActive
            || !Groups.LookupTargetMatcher.Belongs(groups, access.ForChoosingIn(row.Profile, documentId), row.Column.LookupRegistryDefId, next.RegistryDefId, row.ProjectId))
        {
            throw new BusinessRuleException(
                ErrorCodes.CellRegistryEntryMissing,
                $"Запис {request.RegistryEntryId} не можна обрати для колонки дозволу.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-4223.missingEntry",
                    ["cellCount"] = "1",
                });
        }

        if (previousId == next.Id)
        {
            throw PermitHistoryRules.TargetInvalid("Новий дозвіл той самий, що й чинний.");
        }

        var previous = entries.GetValueOrDefault(previousId);
        var gaps = PermitTimeline.GapDays(previous?.ValidTo, request.ValidFrom, next.ValidFrom, next.ValidTo, window.PeriodEnd);
        if (gaps.Count > 0)
        {
            var gap = PermitHistoryRules.Gap(previous, next, gaps, request.ValidFrom, window.PeriodEnd, currentUser.Language);
            throw new BusinessRuleException(
                ErrorCodes.CellRegistryEntryMissing,
                $"Між дозволами немає чинного дозволу: {gap.Days}.",
                new Dictionary<string, object?>
                {
                    // F13 p220 re-check: no start date closes the gap — the «add a permit» text, never a raw {suggestedFrom}.
                    ["messageKey"] = gap.SuggestedFrom is null ? "err.ECR-CELL-4223.permitGapNoMove" : "err.ECR-CELL-4223.permitGap",
                    ["permit"] = gap.Permit,
                    ["validity"] = gap.Validity,
                    ["next"] = gap.Next,
                    ["nextValidity"] = gap.NextValidity,
                    ["days"] = gap.Days,
                    ["dayCount"] = gap.DayCount,
                    ["suggestedFrom"] = gap.SuggestedFrom,
                    ["rowKey"] = row.RowKey,
                });
        }

        var now = clock.UtcNow;
        var segment = PermitSegment.ForRow(
            documentId, target.TableDefId, row.Instance.SheetCopyId, row.RowKey, target.ColumnDefId,
            request.ValidFrom, next.Id, row.Profile.UserId, now);

        await uow.WriteDocumentAsync(access, row.Profile, documentId, async innerCt =>
        {
            // ✎ B79 (Q9): річне рішення про комірку дозволу — повторно під замками аркушів року, до будь-якого запису.
            await row.EnsureStillEditableAsync(sheetGate, documentId, innerCt).ConfigureAwait(false);
            await row.EnsureNoApprovedMonthAsync(documentId, request.ValidFrom, workflowFacts, periods, access, documents, metadata, undo: false, innerCt)
                .ConfigureAwait(false);

            // ⛔ D-1: та сама шкала, на якій рахувались дата й розрив, — під UPDLOCK+HOLDLOCK до коміту.
            PermitHistoryRules.EnsureUnchanged(
                segments.Select(s => s.Id),
                await store.LockRowSegmentsAsync(
                        documentId, target.TableDefId, row.Instance.SheetCopyId, row.RowKey, target.ColumnDefId, innerCt)
                    .ConfigureAwait(false));
            store.Add(segment);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            await audit.WriteStructureChangeAsync(
                PermitHistoryRules.AuditRecord(
                    segment, "Add", row.Instance.TemplateVersionId, previous, next, row.Table.Code, row.Column.Code,
                    row.Profile.UserId, currentUser.CorrelationId, now),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await PermitHistoryRevalidation.RunAsync(revalidate, validationResults, documentId, request.ValidFrom.Year, ct).ConfigureAwait(false);
        var bounds = await periods.FindPeriodBoundsAsync(documentId, row.Instance.PeriodKey, ct).ConfigureAwait(false);
        var readable = await MonthOwnerReadScope.InPeriodAsync(
                monthRouter, metadata, documentId, new PeriodKey(row.Instance.PeriodKey),
                await access.ReadScopeAsync(row.Profile, documentId, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        var ofAnotherMonth = await row.IsOfAnotherMonthAsync(periods, bounds, ct).ConfigureAwait(false);
        return await PermitHistoryReader.RowAsync(store, registries, row, currentUser.Language, readable, ct, bounds, ofAnotherMonth)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Undoes the latest permit added to a row's permit cell (the same right as adding it). Refused while a split of that
/// permit's months is entered (the parts depend on it) and when there is nothing to undo.
/// </summary>
public sealed class UndoRowPermitHandler(
    IPermitHistoryStore store,
    IRowStore rows,
    ICellStore cells,
    IMetadataCache metadata,
    IRegistryStore registries,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    IDocumentDeletionStore workflowFacts,
    IPeriodStore periods,
    IDocumentStore documents,
    IPermitRegistryIndex? permitTargets = null,    // F13 p223 (1): the stored Issues of the change's year are re-run after the write. `null` (tests) — not re-run.
    ValidateDocumentHandler? revalidate = null,
    IValidationResultStore? validationResults = null,
    ISheetEditGate? sheetGate = null,    // ✎ B79 (Q9): див. AddRowPermitHandler.
    IColumnPathMapper? columnMapper = null,
    IMonthColumnRouter? monthRouter = null)    // Q-17: see AddRowPermitHandler.
{
    /// <summary>Removes the latest permit and returns the row's history.</summary>
    public async Task<RowPermitHistoryDto> HandleAsync(long documentId, UndoRowPermitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var row = await PermitHistoryRow.ResolveAsync(
            documentId, request.TableInstanceId, request.RowKey, request.ColumnCode,
            rows, cells, metadata, access, currentUser, permitTargets, request.TemplateVersionId, ct, documents, columnMapper).ConfigureAwait(false);
        var target = row.SegmentTarget;

        // ✎ B2 (L5, дефект 2): сегменти — на Id версії сегментів (див. AddRowPermitHandler).
        var segments = await store
            .RowSegmentsAsync(documentId, target.TableDefId, row.Instance.SheetCopyId, row.RowKey, target.ColumnDefId, ct)
            .ConfigureAwait(false);
        if (segments.Count == 0)
        {
            throw PermitHistoryRules.NothingToUndo();
        }

        var last = segments[^1];
        if (await HasPartsOfAsync(store, documentId, row, last.RegistryEntryId, ct).ConfigureAwait(false))
        {
            throw PermitHistoryRules.NothingToUndo();
        }

        var previousId = segments.Count > 1 ? segments[^2].RegistryEntryId : row.BaseEntryId;
        var entries = (await registries.FindEntriesByIdsAsync([previousId, last.RegistryEntryId], ct).ConfigureAwait(false))
            .ToDictionary(e => e.Id);

        var now = clock.UtcNow;
        await uow.WriteDocumentAsync(access, row.Profile, documentId, async innerCt =>
        {
            // ✎ B79 (Q9): річне рішення — повторно під замками аркушів року.
            await row.EnsureStillEditableAsync(sheetGate, documentId, innerCt).ConfigureAwait(false);
            await row.EnsureNoApprovedMonthAsync(documentId, last.ValidFrom, workflowFacts, periods, access, documents, metadata, undo: true, innerCt)
                .ConfigureAwait(false);

            PermitHistoryRules.EnsureUnchanged(
                segments.Select(s => s.Id),
                await store.LockRowSegmentsAsync(
                        documentId, target.TableDefId, row.Instance.SheetCopyId, row.RowKey, target.ColumnDefId, innerCt)
                    .ConfigureAwait(false));

            // ⛔ D-1: частини місяця — повторно ПІД замком (поділ бере той самий замок, див. SaveCellSplitsHandler).
            if (await HasPartsOfAsync(store, documentId, row, last.RegistryEntryId, innerCt).ConfigureAwait(false))
            {
                throw PermitHistoryRules.NothingToUndo();
            }

            store.Remove(last);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            await audit.WriteStructureChangeAsync(
                PermitHistoryRules.AuditRecord(
                    last, "Remove", row.Instance.TemplateVersionId, entries.GetValueOrDefault(previousId),
                    entries.GetValueOrDefault(last.RegistryEntryId), row.Table.Code, row.Column.Code,
                    row.Profile.UserId, currentUser.CorrelationId, now),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await PermitHistoryRevalidation.RunAsync(revalidate, validationResults, documentId, last.ValidFrom.Year, ct).ConfigureAwait(false);
        var bounds = await periods.FindPeriodBoundsAsync(documentId, row.Instance.PeriodKey, ct).ConfigureAwait(false);
        var readable = await MonthOwnerReadScope.InPeriodAsync(
                monthRouter, metadata, documentId, new PeriodKey(row.Instance.PeriodKey),
                await access.ReadScopeAsync(row.Profile, documentId, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        var ofAnotherMonth = await row.IsOfAnotherMonthAsync(periods, bounds, ct).ConfigureAwait(false);
        return await PermitHistoryReader.RowAsync(store, registries, row, currentUser.Language, readable, ct, bounds, ofAnotherMonth)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ B2 (L5, дефект 2): частини місяця партиціоновані й після переносу «з місяця» лежать на Id версії СВОГО місяця
    /// (до X — стара, з X — чинна), тож дозвіл перевіряється під обома Id таблиці рядка; без переносу — один запит, як досі.
    /// </summary>
    private static async Task<bool> HasPartsOfAsync(
        IPermitHistoryStore store, long documentId, PermitHistoryRow row, long registryEntryId, CancellationToken ct)
        => await store.RowHasPartsOfAsync(documentId, row.Table.Id, row.Instance.SheetCopyId, row.RowKey, registryEntryId, ct)
               .ConfigureAwait(false)
           || (row.SegmentTarget.TableDefId != row.Table.Id
               && await store.RowHasPartsOfAsync(
                       documentId, row.SegmentTarget.TableDefId, row.Instance.SheetCopyId, row.RowKey, registryEntryId, ct)
                   .ConfigureAwait(false));
}

/// <summary>
/// jh1: a header permit «from date». Ship 1 (coordinator 09.11): only a change on the 1st is accepted (no month is
/// shared, nothing to split). A change mid-month is refused with «add the permit per row», NAMING the rows that rely on
/// the header permit and hold data in that month (<c>422 ECR-HDR-4223 permitChangeMidMonth</c>).
/// </summary>
/// <remarks>
/// ⛔ The same rights as a header write (project Write grant + <see cref="EditRules"/> on the document state).
/// An approved month from the month of the date on refuses (<see cref="HeaderApprovalRule"/>), under the same locks as a header write.
/// A submitted month doesn't: it is not approved yet, and its checks run again at the approval.
/// </remarks>
public sealed class AddHeaderPermitHandler(
    IPermitHistoryStore store,
    IDocumentStore documents,
    IDocumentHeaderStore headers,
    IMetadataCache metadata,
    IPeriodStore periods,
    IRegistryStore registries,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    ISheetEditGate documentGate,
    IDocumentDeletionStore workflowFacts,
    IPermitRegistryIndex? permitTargets = null,
    Groups.ILookupTargetResolver? groups = null,    // F13 p223 (1): the stored Issues of the change's year are re-run after the write. `null` (tests) — not re-run.
    ValidateDocumentHandler? revalidate = null,
    IValidationResultStore? validationResults = null)
{
    /// <summary>How many rows a mid-month refusal named (Ship 1); kept for the client contract of earlier refusals.</summary>
    public const int NamedRowsLimit = 10;

    /// <summary>Adds the permit and returns the field's history.</summary>
    public async Task<HeaderPermitHistoryDto> HandleAsync(long documentId, AddHeaderPermitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var header = await PermitHistoryHeader.ResolveAsync(
            documentId, request.FieldCode, documents, headers, metadata, periods, access, currentUser, permitTargets, request.TemplateVersionId, ct)
            .ConfigureAwait(false);

        var window = PermitHistoryRules.Window(request.PeriodKey);
        var segments = await store.HeaderSegmentsAsync(documentId, header.Field.Id, ct).ConfigureAwait(false);
        PermitHistoryRules.EnsureDate(request.ValidFrom, window, segments);

        // ✎ Ship 2 (jh1–jh3): a mid-month header change is allowed; the rows relying on the header permit with data in that
        // month become «Split needed», exactly like a row's own permit change (PERMIT-SPLIT, 4225, the split dialog).
        var previousId = segments.Count > 0 ? segments[^1].RegistryEntryId : header.BaseEntryId;
        var entries = (await registries.FindEntriesByIdsAsync([previousId, request.RegistryEntryId], ct).ConfigureAwait(false))
            .ToDictionary(e => e.Id);
        if (entries.TryGetValue(request.RegistryEntryId, out var candidate))
        {
            await Groups.LookupTargetMatcher
                .EnsureFreshOnMismatchAsync(groups, [(header.Field.LookupRegistryDefId, candidate.RegistryDefId)], ct)
                .ConfigureAwait(false);
        }

        if (candidate is not { } next
            || !Groups.LookupTargetMatcher.Belongs(groups, access.ForChoosingIn(header.Profile, documentId), header.Field.LookupRegistryDefId, next.RegistryDefId, header.ProjectId))
        {
            throw HeaderEntry(EntryProblem.ForeignRegistry, header.Field.Code);
        }

        if (next.IsDeleted)
        {
            throw HeaderEntry(EntryProblem.Deleted, header.Field.Code);
        }

        if (!next.IsActive)
        {
            throw HeaderEntry(EntryProblem.Inactive, header.Field.Code);
        }

        if (previousId == next.Id)
        {
            throw PermitHistoryRules.TargetInvalid("Новий дозвіл той самий, що й чинний.");
        }

        var previous = entries.GetValueOrDefault(previousId);
        var gaps = PermitTimeline.GapDays(previous?.ValidTo, request.ValidFrom, next.ValidFrom, next.ValidTo, window.PeriodEnd);
        if (gaps.Count > 0)
        {
            var gap = PermitHistoryRules.Gap(previous, next, gaps, request.ValidFrom, window.PeriodEnd, currentUser.Language);
            throw new BusinessRuleException(
                ErrorCodes.HeaderEntryNotUsable,
                $"Між дозволами шапки немає чинного дозволу: {gap.Days}.",
                new Dictionary<string, object?>
                {
                    // F13 p220 re-check: no start date closes the gap — the «add a permit» text, never a raw {suggestedFrom}.
                    ["messageKey"] = gap.SuggestedFrom is null ? "err.ECR-HDR-4223.permitGapNoMove" : "err.ECR-HDR-4223.permitGap",
                    ["permit"] = gap.Permit,
                    ["validity"] = gap.Validity,
                    ["next"] = gap.Next,
                    ["nextValidity"] = gap.NextValidity,
                    ["days"] = gap.Days,
                    ["dayCount"] = gap.DayCount,
                    ["suggestedFrom"] = gap.SuggestedFrom,
                    ["headerFieldCode"] = header.Field.Code,
                });
        }

        var now = clock.UtcNow;
        var segment = PermitSegment.ForHeader(documentId, header.Field.Id, request.ValidFrom, next.Id, header.Profile.UserId, now);
        await uow.WriteDocumentAsync(access, header.Profile, documentId, async innerCt =>
        {
            await header.EnterWriteAsync(documentId, request.ValidFrom, documentGate, workflowFacts, access, documents, metadata, periods, innerCt)
                .ConfigureAwait(false);

            // ⛔ D-1: та сама шкала шапки, на якій рахувались дата й розрив, — під UPDLOCK+HOLDLOCK до коміту.
            PermitHistoryRules.EnsureUnchanged(
                segments.Select(s => s.Id),
                await store.LockHeaderSegmentsAsync(documentId, header.Field.Id, innerCt).ConfigureAwait(false));
            store.Add(segment);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            await audit.WriteStructureChangeAsync(
                PermitHistoryRules.AuditRecord(
                    segment, "Add", header.TemplateVersionId, previous, next, tableCode: null, header.Field.Code,
                    header.Profile.UserId, currentUser.CorrelationId, now),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await PermitHistoryRevalidation.RunAsync(revalidate, validationResults, documentId, request.ValidFrom.Year, ct).ConfigureAwait(false);
        return await PermitHistoryReader.HeaderAsync(store, registries, documentId, header.Field, header.BaseEntryId, currentUser.Language, ct)
            .ConfigureAwait(false);
    }

    private enum EntryProblem
    {
        ForeignRegistry,
        Deleted,
        Inactive,
    }

    private static BusinessRuleException HeaderEntry(EntryProblem problem, string fieldCode)
        => new(
            ErrorCodes.HeaderEntryNotUsable,
            $"Запис не можна обрати для поля дозволу шапки ({problem}).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = problem switch
                {
                    EntryProblem.Deleted => "err.ECR-HDR-4223.deletedEntry",
                    EntryProblem.Inactive => "err.ECR-HDR-4223.inactiveEntry",
                    _ => "err.ECR-HDR-4223.foreignRegistry",
                },
                ["headerFieldCode"] = fieldCode,
            });
}

/// <summary>Undoes the latest permit added to a header field.</summary>
public sealed class UndoHeaderPermitHandler(
    IPermitHistoryStore store,
    IDocumentStore documents,
    IDocumentHeaderStore headers,
    IMetadataCache metadata,
    IPeriodStore periods,
    IRegistryStore registries,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    ISheetEditGate documentGate,
    IDocumentDeletionStore workflowFacts,
    IPermitRegistryIndex? permitTargets = null,    // F13 p223 (1): the stored Issues of the change's year are re-run after the write. `null` (tests) — not re-run.
    ValidateDocumentHandler? revalidate = null,
    IValidationResultStore? validationResults = null)
{
    /// <summary>Removes the latest permit and returns the field's history.</summary>
    public async Task<HeaderPermitHistoryDto> HandleAsync(long documentId, UndoHeaderPermitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var header = await PermitHistoryHeader.ResolveAsync(
            documentId, request.FieldCode, documents, headers, metadata, periods, access, currentUser, permitTargets, request.TemplateVersionId, ct)
            .ConfigureAwait(false);

        var segments = await store.HeaderSegmentsAsync(documentId, header.Field.Id, ct).ConfigureAwait(false);
        if (segments.Count == 0)
        {
            throw PermitHistoryRules.NothingToUndo();
        }

        var last = segments[^1];

        // ⛔ C-9: як для рядка (`RowHasPartsOfAsync`) — місяць, уже поділений із цим дозволом, не скасовується мовчки:
        // частини лишилися б і зарахувалися б як поділ для наступного дозволу того самого місяця.
        var monthKey = (last.ValidFrom.Year * 100) + last.ValidFrom.Month;
        if (await HasPartsOfAsync(store, documentId, monthKey, last.RegistryEntryId, ct).ConfigureAwait(false))
        {
            throw PermitHistoryRules.NothingToUndo();
        }

        var previousId = segments.Count > 1 ? segments[^2].RegistryEntryId : header.BaseEntryId;
        var entries = (await registries.FindEntriesByIdsAsync([previousId, last.RegistryEntryId], ct).ConfigureAwait(false))
            .ToDictionary(e => e.Id);

        var now = clock.UtcNow;
        await uow.WriteDocumentAsync(access, header.Profile, documentId, async innerCt =>
        {
            await header.EnterWriteAsync(documentId, last.ValidFrom, documentGate, workflowFacts, access, documents, metadata, periods, innerCt)
                .ConfigureAwait(false);

            PermitHistoryRules.EnsureUnchanged(
                segments.Select(s => s.Id),
                await store.LockHeaderSegmentsAsync(documentId, header.Field.Id, innerCt).ConfigureAwait(false));

            // C-9 + D-1: частини — повторно ПІД замком шапки (поділ бере той самий замок, див. SaveCellSplitsHandler).
            if (await HasPartsOfAsync(store, documentId, monthKey, last.RegistryEntryId, innerCt).ConfigureAwait(false))
            {
                throw PermitHistoryRules.NothingToUndo();
            }

            store.Remove(last);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            await audit.WriteStructureChangeAsync(
                PermitHistoryRules.AuditRecord(
                    last, "Remove", header.TemplateVersionId, entries.GetValueOrDefault(previousId),
                    entries.GetValueOrDefault(last.RegistryEntryId), tableCode: null, header.Field.Code,
                    header.Profile.UserId, currentUser.CorrelationId, now),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await PermitHistoryRevalidation.RunAsync(revalidate, validationResults, documentId, last.ValidFrom.Year, ct).ConfigureAwait(false);
        return await PermitHistoryReader.HeaderAsync(store, registries, documentId, header.Field, header.BaseEntryId, currentUser.Language, ct)
            .ConfigureAwait(false);
    }

    private static async Task<bool> HasPartsOfAsync(
        IPermitHistoryStore store, long documentId, int monthKey, long registryEntryId, CancellationToken ct)
        => (await store.PartsAsync(documentId, [monthKey], ct).ConfigureAwait(false))
            .Any(p => p.RegistryEntryId == registryEntryId);
}

/// <summary>
/// The permit history of a document (header fields and rows the reader can see) and the cells that still need a split
/// (j2/jh2 counts). Rows are read in <c>periodKey</c> (their month cells as the grid shows them).
/// </summary>
public sealed class GetPermitHistoryHandler(
    IPermitHistoryStore store,
    IRowStore rows,
    ICellStore cells,
    IDocumentStore documents,
    IDocumentHeaderStore headers,
    IMetadataCache metadata,
    IRegistryStore registries,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IPermitRegistryIndex? permitTargets = null,
    IPeriodStore? periods = null,    // ✎ C-10: межі періоду для одиниці поділу (квартал/рік).
    IColumnPathMapper? columnMapper = null,    // ✎ B2 L2 (знахідка 6): Id сегментів (чинна версія) → колонки версії періоду.
    IMonthColumnRouter? monthRouter = null,    // Q-17: owner month of a column; `null` - tests.
    Calculations.ShownResults? shownResults = null)    // F200: numbers of methodologies; `null` - tests.
{
    /// <summary>The history.</summary>
    public async Task<DocumentPermitHistoryDto> HandleAsync(long documentId, int periodKey, CancellationToken ct)
    {
        var profile = await Periods.OpenDocumentPeriodReopenHandler.ProfileAsync(access, currentUser, ct).ConfigureAwait(false);

        // PT-8 (class sweep): the permit history reads document content (rows, values, permits) — the same entry as the
        // slice read: visibility (404) AND Document.View in the document's project (403).
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);

        var segments = await store.ListAsync(documentId, ct).ConfigureAwait(false);
        if (segments.Count == 0)
        {
            return new DocumentPermitHistoryDto([], [], 0);
        }

        var language = currentUser.Language;
        var period = new PeriodKey(periodKey);
        var bounds = periods is null
            ? null
            : await periods.FindPeriodBoundsAsync(documentId, periodKey, ct).ConfigureAwait(false);

        // ✎ B2 L2 (знахідка 6): структура й шапка — за версією ПЕРІОДУ (її бачить екземпляр і сітка), а не чинною. Сегменти ж
        // після переносу «з місяця» лежать на Id ЧИННОЇ версії для всіх періодів (`PermitSegment` переписано), тож їхні Id
        // перекладаються у версію періоду: колонка — за шляхом (`IColumnPathMapper`), поле шапки — за кодом.
        var periodVersionId = await DocumentPeriodVersion.GetAsync(documents, documentId, periodKey, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(periodVersionId, ct).ConfigureAwait(false);
        var currentVersionId = await documents.GetTemplateVersionIdAsync(documentId, ct).ConfigureAwait(false);
        var translate = periodVersionId != currentVersionId && columnMapper is not null
            ? await SegmentTranslation.BuildAsync(
                segments, snapshot, await metadata.GetAsync(currentVersionId, ct).ConfigureAwait(false), columnMapper, ct).ConfigureAwait(false)
            : SegmentTranslation.Identity;
        var readable = await MonthOwnerReadScope.InPeriodAsync(
                monthRouter, metadata, documentId, period, await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

        // Header fields with history.
        var headerValues = await headers.GetValuesForVersionAsync(documentId, periodVersionId, ct).ConfigureAwait(false);
        var headerItems = new List<(HeaderFieldDef Field, long BaseId, List<PermitSegmentRecord> Segments)>();
        foreach (var group in segments
                     .Where(s => translate.HeaderField(s.Segment) is not null)
                     .GroupBy(s => translate.HeaderField(s.Segment)!.Value))
        {
            var field = snapshot.HeaderFields.FirstOrDefault(f => f.Id == group.Key && !f.IsDeleted);
            if (field is not null && headerValues.TryGetValue(field.Id, out var value) && value.ValueRegistryEntryId is { } baseId)
            {
                headerItems.Add((field, baseId, group.ToList()));
            }
        }

        // Rows with history, visible to the reader, present in the period.
        var tables = snapshot.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id);
        var inTables = segments
            .Where(s => translate.Table(s.Segment) is { } t && tables.ContainsKey(t) && readable.CanReadTable(t)
                        && readable.MayShowTable(s.Segment.TableDefId!.Value))
            .ToList();

        // The column a change lies under, of another version than that of the period, has limits of its own.
        bool CanRead(PermitSegment s) => readable.CanReadColumn(translate.Column(s)!.Value) && readable.MayShowColumn(s.ColumnDefId!.Value);
        var hasHidden = inTables.Exists(s => !CanRead(s.Segment));
        var rowGroups = inTables
            .Where(s => CanRead(s.Segment))
            .GroupBy(s => (translate.Table(s.Segment)!.Value, s.Segment.SheetCopyId, s.Segment.RowKey!, translate.Column(s.Segment)!.Value))
            .ToList();

        var instances = rowGroups.Count == 0
            ? []
            : (await rows.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false))
                .Where(i => rowGroups.Any(g => g.Key.Item1 == i.TableDefId && g.Key.SheetCopyId == i.SheetCopyId))
                .ToList();
        var ids = instances.ConvertAll(i => i.TableInstanceId);
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> slices = ids.Count == 0 ? new Dictionary<long, IReadOnlyList<CellRecord>>() : await cells.ReadSlicesAsync(ids, period, ct).ConfigureAwait(false);
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> keys = ids.Count == 0
            ? new Dictionary<long, IReadOnlyDictionary<string, long>>()
            : await rows.GetRowIdsBatchAsync(ids, period, ct).ConfigureAwait(false);
        (keys, slices) = await Security.LateRows
            .LeaveOutAsync(rows, Security.LateRowsOf.Page, period, keys, slices, ct).ConfigureAwait(false);

        var yearNumbers = await YearNumbers.ReadAsync(periods, snapshot, documentId, period, bounds, ct).ConfigureAwait(false);
        var rowTargets = new List<PermitHistoryReader.RowTarget>();
        foreach (var group in rowGroups)
        {
            var (tableDefId, sheetCopyId, rowKey, columnDefId) = group.Key;
            var instance = instances.FirstOrDefault(i => i.TableDefId == tableDefId && i.SheetCopyId == sheetCopyId);
            if (instance is null || !keys.TryGetValue(instance.TableInstanceId, out var map) || !map.TryGetValue(rowKey, out var rowId))
            {
                continue;
            }

            var rowCells = (slices.GetValueOrDefault(instance.TableInstanceId) ?? [])
                .Where(c => c.Address.TableRowId == rowId)
                .ToDictionary(c => c.Address.ColumnDefId, c => c.Value);
            if (rowCells.GetValueOrDefault(columnDefId)?.ValueRegistryEntryId is not { } baseId)
            {
                continue;
            }

            var table = tables[tableDefId];
            var column = table.Columns.First(c => c.Id == columnDefId);
            rowTargets.Add(new PermitHistoryReader.RowTarget(
                table, column, sheetCopyId, rowKey, period, baseId, rowCells, [.. group.Select(g => g.Segment)],
                group.ToDictionary(g => g.Segment.Id, g => g.AddedBy), Bounds: bounds,
                OfAnotherMonth: yearNumbers.AreOfAnotherMonth(table, sheetCopyId, rowKey), Instance: instance, RowId: rowId));
        }

        // ✎ Ship 2 (jh2): rows of tables WITHOUT their own permit column rely on the header permit — those with entered data
        // in a month the header history shares are listed with the header's history (PermitSource «header»).
        if (headerItems.FirstOrDefault() is { Field: not null } headerItem && permitTargets is not null)
        {
            var isPermitTarget = await PermitTargets.LoadAsync(permitTargets, ct).ConfigureAwait(false);
            var headerSpans = PermitHistoryCoverage.SpansOf(headerItem.BaseId, headerItem.Segments.Select(s => s.Segment));
            var shared = PermitTimeline.SharedMonths(headerSpans);
            var relying = tables.Values
                .Where(t => readable.CanReadTable(t.Id)
                            && !t.Columns.Any(c => !c.IsDeleted && c.LookupRegistryDefId is { } target && isPermitTarget(target)))
                .ToDictionary(t => t.Id);
            if ((shared.Count > 0 || bounds is not null) && relying.Count > 0)
            {
                var headerInstances = (await rows.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false))
                    .Where(i => relying.ContainsKey(i.TableDefId))
                    .ToList();
                var headerIds = headerInstances.ConvertAll(i => i.TableInstanceId);
                IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> headerSlices = headerIds.Count == 0
                    ? new Dictionary<long, IReadOnlyList<CellRecord>>()
                    : await cells.ReadSlicesAsync(headerIds, period, ct).ConfigureAwait(false);
                IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> headerKeys = headerIds.Count == 0
                    ? new Dictionary<long, IReadOnlyDictionary<string, long>>()
                    : await rows.GetRowIdsBatchAsync(headerIds, period, ct).ConfigureAwait(false);
                (headerKeys, headerSlices) = await Security.LateRows
                    .LeaveOutAsync(rows, Security.LateRowsOf.Page, period, headerKeys, headerSlices, ct).ConfigureAwait(false);
                var segmentsOfHeader = headerItem.Segments.Select(s => s.Segment).ToList();
                var addedBy = headerItem.Segments.ToDictionary(s => s.Segment.Id, s => s.AddedBy);
                foreach (var instance in headerInstances)
                {
                    var table = relying[instance.TableDefId];
                    var units = PermitHistoryReader.SplitUnits(table, period, bounds, headerSpans);
                    var cellsOf = (headerSlices.GetValueOrDefault(instance.TableInstanceId) ?? []).ToLookup(c => c.Address.TableRowId);
                    foreach (var (rowKey, rowId) in headerKeys.GetValueOrDefault(instance.TableInstanceId) ?? new Dictionary<string, long>())
                    {
                        // A number of a methodology is no stored cell: whether the row has one is known only when they are read, below.
                        var byColumn = cellsOf[rowId].ToDictionary(c => c.Address.ColumnDefId, c => c.Value);
                        if (yearNumbers.AreOfAnotherMonth(table, instance.SheetCopyId, rowKey)
                            || !units.Any(u => PermitHistoryReader.DataCellsInUnit(table, period, byColumn, new HashSet<int>(), u).Count > 0
                                            || PermitHistoryReader.NumericColumnsInUnit(table, period, u)
                                                .Any(c => c.DataType == CellDataType.Calculated
                                                          || (byColumn.ContainsKey(c.Id) && PermitHistoryReader.IsCalculated(c, byColumn)))))
                        {
                            continue;
                        }

                        rowTargets.Add(new PermitHistoryReader.RowTarget(
                            table, null, instance.SheetCopyId, rowKey, period, headerItem.BaseId, byColumn, segmentsOfHeader, addedBy,
                            headerItem.Field.Code, bounds, Instance: instance, RowId: rowId));
                    }
                }
            }
        }

        await AddNumbersAsync(documentId, period, rowTargets, ct).ConfigureAwait(false);

        var entryIds = headerItems.SelectMany(h => h.Segments.Select(s => s.Segment.RegistryEntryId).Append(h.BaseId))
            .Concat(rowTargets.SelectMany(r => r.Segments.Select(s => s.RegistryEntryId).Append(r.BaseEntryId)))
            .Distinct()
            .ToList();
        var entries = (await registries.FindEntriesByIdsAsync(entryIds, ct).ConfigureAwait(false)).ToDictionary(e => e.Id);

        var months = rowTargets.SelectMany(r => r.Units)
            .Select(u => u.PartKey)
            .Distinct()
            .ToList();
        var parts = await store.PartsAsync(documentId, months, ct).ConfigureAwait(false);

        // F200: a row that relies on the header is listed for what it can divide: a number, or parts of an earlier one (a zero alone is neither).
        var withParts = parts.Select(p => (p.TableDefId, p.SheetCopyId, p.RowKey, p.PeriodKeyValue)).ToHashSet();
        rowTargets.RemoveAll(r => r.Column is null && !r.Units
            .Any(u => PermitHistoryReader.DataCellsInUnit(r.Table, r.Period, r.Cells, new HashSet<int>(), u).Count > 0
                      || PermitHistoryReader.CalculatedCellsInUnit(r.Table, r.Period, r.Cells, u).Count > 0
                      || withParts.Contains((r.Table.Id, r.SheetCopyId, r.RowKey, u.PartKey))));

        var headerDtos = headerItems
            .OrderBy(h => h.Field.Code, StringComparer.Ordinal)
            .Select(h => new HeaderPermitHistoryDto(
                h.Field.Code,
                PermitHistoryReader.Items(
                    PermitTimeline.Spans(h.BaseId, h.Segments.Select(s => (s.Segment.ValidFrom, s.Segment.RegistryEntryId))),
                    [.. h.Segments.Select(s => s.Segment)], h.Segments.ToDictionary(s => s.Segment.Id, s => s.AddedBy), entries, language)))
            .ToList();

        var built = rowTargets
            .OrderBy(r => r.Table.Code, StringComparer.Ordinal).ThenBy(r => r.RowKey, StringComparer.Ordinal)
            .Select(r => PermitHistoryReader.RowDto(r, entries, parts, readable, language))
            .ToList();

        // A row is listed under the header permit only because of its month cells: with none of them to show it is left out.
        var rowDtos = built
            .Where(r => !r.Hidden || r.Dto.PermitSource != "header" || r.Dto.SplitMonths.Any(m => m.Cells.Count > 0))
            .Select(r => r.Dto)
            .ToList();

        return new DocumentPermitHistoryDto(headerDtos, rowDtos, built.Sum(r => r.Pending), hasHidden || built.Exists(r => r.Hidden));
    }

    /// <summary>
    /// F200: the numbers methodologies give in the shared months. One reading for all rows and tables; none when no shared month has such a column.
    /// </summary>
    private async Task AddNumbersAsync(long documentId, PeriodKey period, List<PermitHistoryReader.RowTarget> targets, CancellationToken ct)
    {
        if (shownResults is null)
        {
            return;
        }

        var columnsOf = new Dictionary<int, HashSet<int>>();
        var asked = new List<PermitHistoryReader.RowTarget>();
        foreach (var target in targets)
        {
            var columns = target.Units
                .SelectMany(u => PermitHistoryReader.NumericColumnsInUnit(target.Table, target.Period, u))
                .Where(c => c.DataType == CellDataType.Calculated)
                .Select(c => c.Id)
                .ToHashSet();
            if (columns.Count == 0 || target.Instance is null)
            {
                continue;
            }

            asked.Add(target);
            if (!columnsOf.TryAdd(target.Table.Id, columns))
            {
                columnsOf[target.Table.Id].UnionWith(columns);
            }
        }

        if (asked.Count == 0)
        {
            return;
        }

        var tables = asked
            .GroupBy(t => t.Instance!.TableInstanceId)
            .Select(g => (First: g.First(), Rows: g.DistinctBy(t => t.RowId).ToList()))
            .Select(g => new Calculations.ShownTable(
                g.First.Instance!, g.First.Table, g.Rows.ToDictionary(t => t.RowKey, t => t.RowId, StringComparer.Ordinal),
                [.. g.Rows.SelectMany(t => t.Cells.Select(c => new CellRecord(new CellAddress(period, t.RowId, c.Key), t.Table.Id, c.Value)))]))
            .ToList();
        var numbers = await shownResults
            .NumbersAsync(documentId, period.Value, tables, t => columnsOf[t.Id], ct).ConfigureAwait(false);

        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            if (target.Instance is null || !columnsOf.TryGetValue(target.Table.Id, out var columns))
            {
                continue;
            }

            var cells = new Dictionary<int, CellValueData>(target.Cells);
            var origins = new Dictionary<int, Calculations.ResultOrigin>();
            foreach (var column in columns)
            {
                cells.Remove(column);
                if (numbers.Find(target.Instance.TableInstanceId, target.RowId, column) is { } number)
                {
                    cells[column] = number.Value;
                    origins[column] = number.Origin;
                }
            }

            targets[i] = target with { Cells = cells, Origins = origins };
        }
    }
}
