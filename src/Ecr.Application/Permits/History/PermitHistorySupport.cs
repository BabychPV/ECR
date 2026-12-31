// src/Ecr.Application/Permits/History/PermitHistorySupport.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Validity;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.History;

/// <summary>A row's permit cell resolved for a history write: who, which row, which column, the base permit.</summary>
internal sealed record PermitHistoryRow(
    AccessProfile Profile, int? ProjectId, TableInstanceRef Instance, TableDef Table, ColumnDef Column, string RowKey,
    long RowId, long BaseEntryId, IReadOnlyDictionary<int, CellValueData> Cells)
{
    /// <summary>
    /// Visibility (404), the permit column (Lookup to a permit type), the row, the right to edit its permit cell (403) and
    /// its base permit (the cell must hold one).
    /// </summary>
    public static async Task<PermitHistoryRow> ResolveAsync(
        long documentId, long tableInstanceId, string rowKey, string columnCode,
        IRowStore rows, ICellStore cells, IMetadataCache metadata, IAccessDecisionService access, ICurrentUser currentUser,
        IPermitRegistryIndex? permitTargets, int? shownVersionId, CancellationToken ct,
        IDocumentStore? documents = null, IColumnPathMapper? columnMapper = null)
    {
        var profile = await Periods.OpenDocumentPeriodReopenHandler.ProfileAsync(access, currentUser, ct).ConfigureAwait(false);

        // PT-8: a history write is a document write — the same entry as the slice read: visibility (404) AND
        // Document.View in the document's project (403).
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);
        var instance = await DocumentVisibility.ResolveInDocumentAsync(rows, documentId, tableInstanceId, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireTableVisibleAsync(
            access, profile, documentId, instance.TableInstanceId, instance.TableDefId, instance.PeriodKey, ct).ConfigureAwait(false);
        DocumentStructure.EnsureShown(shownVersionId, instance.TemplateVersionId, documentId);

        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == instance.TableDefId)
                    ?? throw PermitHistoryRules.TargetInvalid($"Таблиці {instance.TableDefId} немає у версії.");
        var column = table.Columns.FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, columnCode, StringComparison.Ordinal));
        var isPermitTarget = permitTargets is null
            ? (_ => false)
            : await PermitTargets.LoadAsync(permitTargets, ct).ConfigureAwait(false);
        if (column is not { DataType: CellDataType.Lookup, LookupRegistryDefId: { } target } || !isPermitTarget(target))
        {
            throw PermitHistoryRules.TargetInvalid($"Колонка «{columnCode}» не є колонкою дозволу.");
        }

        var period = new PeriodKey(instance.PeriodKey);
        var keys = await rows.GetRowIdsBatchAsync([instance.TableInstanceId], period, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(rowKey)
            || !keys.TryGetValue(instance.TableInstanceId, out var map) || !map.TryGetValue(rowKey, out var rowId))
        {
            throw PermitHistoryRules.TargetInvalid($"Рядка «{rowKey}» немає.");
        }

        // ⛔ The same decision as a write of the permit cell (rights, sheet state, closed period, assignments).
        var decision = await access.CanEditCellAsync(profile, documentId, new CellAddress(period, rowId, column.Id), ct)
            .ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            throw new AccessDeniedException(
                "ECR-ACCS-0403",
                $"Заборонених комірок у запиті: 1. Причина першої: {decision.Reason}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-ACCS-0403.deniedCells",
                    ["deniedCount"] = "1",
                    ["reason"] = decision.Reason.ToString(),
                });
        }

        var slice = await cells.ReadSliceAsync(instance.TableInstanceId, period, ct).ConfigureAwait(false);
        var rowCells = slice.Where(c => c.Address.TableRowId == rowId).ToDictionary(c => c.Address.ColumnDefId, c => c.Value);
        if (rowCells.GetValueOrDefault(column.Id)?.ValueRegistryEntryId is not { } baseId)
        {
            throw PermitHistoryRules.TargetInvalid("У рядку ще не обрано дозвіл.");
        }

        var projectId = await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false);
        var segmentTarget = await RowSegmentTarget
            .ResolveAsync(documentId, snapshot, table, column, documents, columnMapper, metadata, ct)
            .ConfigureAwait(false);
        return new PermitHistoryRow(profile, projectId, instance, table, column, rowKey, rowId, baseId, rowCells)
        {
            Decision = decision,
            SegmentTarget = segmentTarget,
            Snapshot = snapshot,
        };
    }

    /// <summary>Version of the month.</summary>
    public required TemplateVersionSnapshot Snapshot { get; init; }

    /// <summary>Whether the numbers of the row belong to another month (<see cref="YearNumbers"/>).</summary>
    /// <param name="periods">Periods.</param>
    /// <param name="bounds">Days of the month of the instance.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> IsOfAnotherMonthAsync(IPeriodStore periods, PeriodBounds? bounds, CancellationToken ct)
        => (await YearNumbers.ReadAsync(periods, Snapshot, Instance.DocumentId, new PeriodKey(Instance.PeriodKey), bounds, ct).ConfigureAwait(false))
            .AreOfAnotherMonth(Table, Instance.SheetCopyId, RowKey);

    /// <summary>
    /// ✎ B2 (L5, дефект 2): Id таблиці й колонки, під якими лежать сегменти історії рядка (версія сегментів — ЧИННА). У
    /// старому місяці після переносу «з місяця» вони відрізняються від <see cref="Table"/>/<see cref="Column"/> (версія
    /// екземпляра). Читання, замок і запис сегментів — лише за ними; комірки й частини місяця — за версією екземпляра.
    /// </summary>
    public RowSegmentTarget SegmentTarget { get; init; }

    /// <summary>
    /// ✎ B79 (Q9): дозволене рішення про комірку дозволу, прийняте поза транзакцією. Річне рішення запис повторює під
    /// замками аркушів року (<see cref="EnsureStillEditableAsync"/>).
    /// </summary>
    public EditDecision Decision { get; init; }

    /// <summary>
    /// ✎ B79 (Q9): повторна перевірка річного рішення в транзакції запису історії дозволу — місяць, затверджений між
    /// рішенням і комітом, запис відхиляє тією самою відмовою, що й PATCH комірки.
    /// </summary>
    /// <param name="gate">Замок аркуша.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування транзакції.</param>
    public Task EnsureStillEditableAsync(ISheetEditGate? gate, long documentId, CancellationToken ct)
        => AnnualDecisionRecheck.EnsureAsync(
            gate, documentId, Table.SheetDefId, Instance.SheetCopyId, Decision, 1, ct,
            AnnualDecisionRecheck.GoverningPeriod(Decision, Instance.PeriodKey));

    /// <summary>
    /// In the transaction of a history write, before the segments are locked: the decision above asked only the opened month, but the
    /// history is one for all months. A change from <paramref name="validFrom"/> on is refused when an approved month of the row's sheet
    /// ends on or after that day.
    /// </summary>
    public async Task EnsureNoApprovedMonthAsync(
        long documentId, DateOnly validFrom, IDocumentDeletionStore workflowFacts, IPeriodStore periods, IAccessDecisionService access,
        IDocumentStore documents, IMetadataCache metadata, bool undo, CancellationToken ct)
    {
        var facts = await workflowFacts.LockWorkflowFactsAsync(documentId, ct).ConfigureAwait(false);
        if (!facts.SheetStates.Any(s => s.Status == DocumentStatus.Approved && s.SheetCopyId == Instance.SheetCopyId))
        {
            return;
        }

        var project = ProjectId is { } id ? await periods.FindProjectAsync(id, ct).ConfigureAwait(false) : null;
        var ends = (project?.Periods ?? []).ToDictionary(p => p.PeriodKeyValue, p => p.PeriodEnd);
        var version = await metadata.GetAsync(Instance.TemplateVersionId, ct).ConfigureAwait(false);
        await HeaderApprovalRule.EnsureNoApprovedMonthOfRowAsync(
            access, documents, metadata, Profile, documentId, facts.SheetStates,
            period => !ends.TryGetValue(period, out var end) || end >= validFrom,
            version.Sheets.First(s => s.Id == Table.SheetDefId).Code, Instance.SheetCopyId, undo, periods, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// ✎ B2 (L5, дефект 2): ціль сегментів історії рядка у версії СЕГМЕНТІВ. Перенос «з місяця» переписує
/// <c>doc.PermitSegment</c> на Id чинної версії для ВСІХ періодів, а екземпляр старого місяця лишається на старій версії:
/// без перекладу запис історії в старому місяці не бачить наявних сегментів (дата й розрив без них) і кладе новий сегмент на
/// старі Id, яких читання вже не шукає.
/// </summary>
/// <param name="TableDefId">Таблиця сегментів.</param>
/// <param name="ColumnDefId">Колонка дозволу сегментів.</param>
internal readonly record struct RowSegmentTarget(int TableDefId, int ColumnDefId)
{
    /// <summary>
    /// Колонка дозволу версії екземпляра → її відповідник у версії документа (<see cref="PermitColumnTwins"/>, як
    /// переклад читання <see cref="SegmentTranslation"/>, лише у зворотний бік). Версії збігаються, немає відповідника або
    /// немає залежностей (тести) — Id як є.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="period">Знімок версії екземпляра (періоду).</param>
    /// <param name="table">Таблиця версії періоду.</param>
    /// <param name="column">Колонка дозволу версії періоду.</param>
    /// <param name="documents">Сховище документів; <c>null</c> — без перекладу.</param>
    /// <param name="mapper">Відображення колонок за шляхом; <c>null</c> — без перекладу.</param>
    /// <param name="metadata">Кеш метаданих.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<RowSegmentTarget> ResolveAsync(
        long documentId, TemplateVersionSnapshot period, TableDef table, ColumnDef column, IDocumentStore? documents,
        IColumnPathMapper? mapper, IMetadataCache metadata, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(period);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(metadata);
        var own = new RowSegmentTarget(table.Id, column.Id);
        if (documents is null || mapper is null)
        {
            return own;
        }

        // Сегменти лежать на Id версії документа (чинної) — джерело перекладу, як у читанні історії (B2 L2).
        var segmentsVersionId = await documents.GetTemplateVersionIdAsync(documentId, ct).ConfigureAwait(false);
        if (segmentsVersionId == period.TemplateVersionId)
        {
            return own;
        }

        // Колонки в чинній версії немає: перенос прибрав і її історію — пишемо, як до B2, на Id екземпляра.
        var current = await metadata.GetAsync(segmentsVersionId, ct).ConfigureAwait(false);
        var map = await PermitColumnTwins.InVersionAsync([column.Id], documentId, current, mapper, ct).ConfigureAwait(false);
        return map.TryGetValue(column.Id, out var mapped) ? new RowSegmentTarget(current.ColumnsById[mapped].TableDefId, mapped) : own;
    }
}

/// <summary>A header permit field resolved for a history write.</summary>
internal sealed record PermitHistoryHeader(
    AccessProfile Profile, int ProjectId, int TemplateVersionId, TemplateVersionSnapshot Snapshot, HeaderFieldDef Field,
    long BaseEntryId, IReadOnlyList<Domain.Entities.Documents.Period> ProjectPeriods)
{
    /// <summary>
    /// First in the transaction of a history write, in the order of a header write: the structure, the header, the states of the
    /// sheets. A change from <paramref name="validFrom"/> on is refused when an approved month ends on or after that day; an earlier
    /// approved month keeps its permit and doesn't matter.
    /// </summary>
    public async Task EnterWriteAsync(
        long documentId, DateOnly validFrom, ISheetEditGate gate, IDocumentDeletionStore workflowFacts, IAccessDecisionService access,
        IDocumentStore documents, IMetadataCache metadata, IPeriodStore periods, CancellationToken ct)
    {
        DocumentStructure.EnsureUnchanged(
            await gate.EnterStructureAsync(documentId, exclusive: false, ct).ConfigureAwait(false), TemplateVersionId, documentId);
        await gate.EnterHeaderAsync(documentId, exclusive: true, ct).ConfigureAwait(false);
        var facts = await workflowFacts.LockWorkflowFactsAsync(documentId, ct).ConfigureAwait(false);
        var ends = ProjectPeriods.ToDictionary(p => p.PeriodKeyValue, p => p.PeriodEnd);
        await HeaderApprovalRule.EnsureNoApprovedMonthAsync(
            access, documents, metadata, Profile, documentId, facts.SheetStates,
            period => !ends.TryGetValue(period, out var end) || end >= validFrom, periods, ct).ConfigureAwait(false);
    }

    /// <summary>Visibility (404), the header write right (403), the permit field and its base permit.</summary>
    public static async Task<PermitHistoryHeader> ResolveAsync(
        long documentId, string fieldCode, IDocumentStore documents, IDocumentHeaderStore headers, IMetadataCache metadata,
        IPeriodStore periods, IAccessDecisionService access, ICurrentUser currentUser, IPermitRegistryIndex? permitTargets,
        int? shownVersionId, CancellationToken ct)
    {
        var profile = await Periods.OpenDocumentPeriodReopenHandler.ProfileAsync(access, currentUser, ct).ConfigureAwait(false);
        var document = await documents.FindAsync(documentId, new PeriodKeyFilter(null), ct).ConfigureAwait(false);
        if (document is null || !profile.SeesDocument(document.ProjectId, document.OwnerUserId, documentId))
        {
            throw DocumentVisibility.NotFound(documentId);
        }

        // PT-8: a header history write needs Document.View in the document's project too (403), like the slice read.
        await DocumentVisibility.RequireInDocumentAsync(access, profile, documentId, document.ProjectId, "Document.View", ct)
            .ConfigureAwait(false);

        if (profile.FillLevelForDocument(document.ProjectId, document.OwnerUserId, documentId) < GrantLevel.Write)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No write grant on project {document.ProjectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectWriteGrant",
                    ["projectId"] = document.ProjectId.ToString(CultureInfo.InvariantCulture),
                });
        }

        var project = await periods.FindProjectAsync(document.ProjectId, ct).ConfigureAwait(false)
                      ?? throw DocumentVisibility.NotFound(documentId);
        PatchDocumentHeaderHandler.EnsureEditable(profile, project, DocumentStatus.Draft, document.OwnerUserId, documentId);

        var templateVersionId = await documents.GetTemplateVersionIdAsync(documentId, ct).ConfigureAwait(false);
        DocumentStructure.EnsureShown(shownVersionId, templateVersionId, documentId);
        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var field = snapshot.HeaderFields.FirstOrDefault(f => !f.IsDeleted && string.Equals(f.Code, fieldCode, StringComparison.Ordinal));
        var isPermitTarget = permitTargets is null
            ? (_ => false)
            : await PermitTargets.LoadAsync(permitTargets, ct).ConfigureAwait(false);
        if (field is not { LookupRegistryDefId: { } target } || !isPermitTarget(target))
        {
            throw PermitHistoryRules.TargetInvalid($"Поле шапки «{fieldCode}» не є полем дозволу.");
        }

        var values = await headers.GetValuesAsync(documentId, ct).ConfigureAwait(false);
        if (!values.TryGetValue(field.Id, out var value) || value.ValueRegistryEntryId is not { } baseId)
        {
            throw PermitHistoryRules.TargetInvalid("У полі шапки ще не обрано дозвіл.");
        }

        return new PermitHistoryHeader(profile, document.ProjectId, templateVersionId, snapshot, field, baseId, [.. project.Periods]);
    }
}

/// <summary>Rules and refusals shared by the history writes.</summary>
internal static class PermitHistoryRules
{
    /// <summary>Entity type of the audit records (<c>aud.StructureChange</c>).</summary>
    public const string AuditEntityType = "PermitSegment";

    /// <summary>
    /// The dates a permit change may take: the calendar year of the period — the year the month columns of the grid show
    /// (a monthly period's own bounds are one month, but the row's months run Jan–Dec).
    /// </summary>
    public static PeriodBounds Window(int periodKey)
    {
        var year = new PeriodKey(periodKey).Year;
        return new PeriodBounds(new DateOnly(year, 1, 1), new DateOnly(year, 12, 31));
    }

    /// <summary>The date must lie inside the window, after its first day, and after the latest change.</summary>
    public static void EnsureDate(DateOnly validFrom, PeriodBounds window, IReadOnlyList<PermitSegment> segments)
    {
        var after = segments.Count > 0 && segments[^1].ValidFrom >= window.PeriodStart ? segments[^1].ValidFrom : window.PeriodStart;
        if (validFrom > after && validFrom <= window.PeriodEnd)
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.RequestInvalid,
            $"Дата {validFrom:dd.MM.yyyy} має бути після {after:dd.MM.yyyy} і не пізніше {window.PeriodEnd:dd.MM.yyyy}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REQ-0422.permitHistoryDate",
                ["date"] = validFrom.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
                ["after"] = after.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
                ["until"] = window.PeriodEnd.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
            });
    }

    /// <summary>The target cannot take a permit history (not a permit column/field, no row, no base permit, same permit).</summary>
    public static BusinessRuleException TargetInvalid(string why)
        => new(
            ErrorCodes.RequestInvalid,
            why,
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.permitHistoryTarget" });

    /// <summary>Nothing to undo (no later permit, or its months are already split).</summary>
    public static BusinessRuleException NothingToUndo()
        => new(
            ErrorCodes.RequestInvalid,
            "Немає доданого дозволу, який можна скасувати (або його місяці вже поділено).",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.permitHistoryNothingToUndo" });

    /// <summary>
    /// D-1: шкала, на якій перевіряли (поза транзакцією), мусить збігтися з шкалою під замком. Інакше між перевіркою й
    /// записом шкалу змінив хтось інший — 409, клієнт перечитує історію.
    /// </summary>
    public static void EnsureUnchanged(IEnumerable<int> checkedOn, IReadOnlyList<PermitSegment> locked)
    {
        if (!checkedOn.SequenceEqual(locked.Select(s => s.Id)))
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.CellConflict,
                "Історію дозволу щойно змінив хтось інший: оновіть її й повторіть.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-CELL-0409.concurrentChange" });
        }
    }

    /// <summary>j4 refusal parameters: both permits, the uncovered days, the date that would close the first gap.</summary>
    public static GapText Gap(
        RegistryEntry? previous, RegistryEntry next, IReadOnlyList<DayRange> gaps, DateOnly changeFrom, DateOnly horizon, string? language)
        => new(
            Permit: previous is null ? "…" : PatchCellsHandler.PermitName(previous, language),
            Validity: previous is null ? "…" : PermitMonthCoverage.DescribeValidity(previous.ValidFrom, previous.ValidTo),
            Next: PatchCellsHandler.PermitName(next, language),
            NextValidity: PermitMonthCoverage.DescribeValidity(next.ValidFrom, next.ValidTo),
            Days: string.Join(", ", gaps.Select(g => g.ToString())),
            DayCount: gaps.Sum(g => g.Last.DayNumber - g.First.DayNumber + 1).ToString(CultureInfo.InvariantCulture),
            SuggestedFrom: PermitTimeline.SuggestedFrom(gaps, changeFrom, next.ValidFrom, next.ValidTo, horizon)?.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture));

    /// <summary>Parameters of a j4 refusal (language-neutral strings).</summary>
    internal sealed record GapText(
        string Permit, string Validity, string Next, string NextValidity, string Days, string DayCount, string? SuggestedFrom);

    /// <summary>j6: the audit record of an add/undo — who (record author), both permits, the date, the target.</summary>
    public static StructureChangeRecord AuditRecord(
        PermitSegment segment, string operation, int templateVersionId, RegistryEntry? previous, RegistryEntry? next,
        string? tableCode, string columnOrFieldCode, int userId, string? correlationId, DateTime utcNow)
    {
        var state = JsonSerializer.Serialize(new
        {
            documentId = segment.DocumentId,
            table = tableCode,
            rowKey = segment.RowKey,
            sheetCopyId = segment.SheetCopyId,
            column = tableCode is null ? null : columnOrFieldCode,
            headerField = tableCode is null ? columnOrFieldCode : null,
            validFrom = segment.ValidFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            permit = next is null ? null : PatchCellsHandler.PermitName(next, null),
            permitId = segment.RegistryEntryId,
            previousPermit = previous is null ? null : PatchCellsHandler.PermitName(previous, null),
            previousPermitId = previous?.Id,
        });

        return new StructureChangeRecord(
            utcNow,
            TemplateVersionId: templateVersionId,
            EntityType: AuditEntityType,
            EntityId: segment.Id,
            ChangeClass: ChangeClass.Safe,
            Operation: operation,
            OldJson: operation == "Add" ? null : state,
            NewJson: operation == "Add" ? state : null,
            ChangeReason: null,
            ChangedByUserId: userId,
            CorrelationId: correlationId);
    }
}

/// <summary>Builds the history DTOs.</summary>
internal static class PermitHistoryReader
{
    /// <summary>One row with history, as read for the DTO.</summary>
    internal sealed record RowTarget(
        TableDef Table, ColumnDef? Column, long? SheetCopyId, string RowKey, PeriodKey Period, long BaseEntryId,
        IReadOnlyDictionary<int, CellValueData> Cells, IReadOnlyList<PermitSegment> Segments,
        IReadOnlyDictionary<int, string?> AddedBy, string? HeaderFieldCode = null, PeriodBounds? Bounds = null,
        bool OfAnotherMonth = false, TableInstanceRef? Instance = null, long RowId = 0)
    {
        /// <summary>F200: the results the numbers of <c>Calculated</c> columns are, by column.</summary>
        public IReadOnlyDictionary<int, ResultOrigin>? Origins { get; init; }

        /// <summary>The permit column's id (0 — the row relies on the header permit, Ship 2).</summary>
        public int PermitColumnId => Column?.Id ?? 0;

        /// <summary>The permit column's code, or the header field's code for a row relying on the header permit.</summary>
        public string PermitCode => Column?.Code ?? HeaderFieldCode ?? string.Empty;

        /// <summary>The spans of the history.</summary>
        public IReadOnlyList<PermitSpan> Spans { get; } =
            PermitTimeline.Spans(BaseEntryId, Segments.Select(s => (s.ValidFrom, s.RegistryEntryId)));

        /// <summary>What the row has to divide in this period; nothing if its numbers belong to another month (<see cref="YearNumbers"/>).</summary>
        public IReadOnlyList<PermitSplitUnit> Units => OfAnotherMonth ? [] : SplitUnits(Table, Period, Bounds, Spans);
    }

    /// <summary>The history of the row just written.</summary>
    public static async Task<RowPermitHistoryDto> RowAsync(
        IPermitHistoryStore store, IRegistryStore registries, PermitHistoryRow row, string? language, DocumentReadScope readable,
        CancellationToken ct, PeriodBounds? bounds = null, bool ofAnotherMonth = false)
    {
        // ✎ B2 (L5, дефект 2): сегменти — за Id версії сегментів (`SegmentTarget`), частини місяця — за версією екземпляра.
        var segments = await store
            .RowSegmentsAsync(
                row.Instance.DocumentId, row.SegmentTarget.TableDefId, row.Instance.SheetCopyId, row.RowKey,
                row.SegmentTarget.ColumnDefId, ct)
            .ConfigureAwait(false);
        var target = new RowTarget(
            row.Table, row.Column, row.Instance.SheetCopyId, row.RowKey, new PeriodKey(row.Instance.PeriodKey), row.BaseEntryId,
            row.Cells, segments, segments.ToDictionary(s => s.Id, _ => (string?)null), Bounds: bounds, OfAnotherMonth: ofAnotherMonth);
        var entries = (await registries
                .FindEntriesByIdsAsync([.. segments.Select(s => s.RegistryEntryId).Append(row.BaseEntryId).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(e => e.Id);
        var months = target.Units.Select(u => u.PartKey).ToList();
        var parts = await store.PartsAsync(row.Instance.DocumentId, months, ct).ConfigureAwait(false);
        return RowDto(target, entries, parts, readable, language).Dto;
    }

    /// <summary>The history of the header field just written.</summary>
    public static async Task<HeaderPermitHistoryDto> HeaderAsync(
        IPermitHistoryStore store, IRegistryStore registries, long documentId, HeaderFieldDef field, long baseEntryId,
        string? language, CancellationToken ct)
    {
        var segments = await store.HeaderSegmentsAsync(documentId, field.Id, ct).ConfigureAwait(false);
        var entries = (await registries
                .FindEntriesByIdsAsync([.. segments.Select(s => s.RegistryEntryId).Append(baseEntryId).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(e => e.Id);
        var spans = PermitTimeline.Spans(baseEntryId, segments.Select(s => (s.ValidFrom, s.RegistryEntryId)));
        return new HeaderPermitHistoryDto(
            field.Code, Items(spans, segments, segments.ToDictionary(s => s.Id, _ => (string?)null), entries, language));
    }

    /// <summary>A row's DTO: the history and the months still to split, with the cells of the columns the reader sees.</summary>
    /// <returns>The DTO; the cells still to split, hidden ones included; whether a cell of the row was left out.</returns>
    public static (RowPermitHistoryDto Dto, int Pending, bool Hidden) RowDto(
        RowTarget row, IReadOnlyDictionary<long, RegistryEntry> entries, IReadOnlyList<CellPermitPart> parts, DocumentReadScope readable,
        string? language)
    {
        var split = new List<SplitMonthDto>();
        var pendingCount = 0;
        var anyHidden = false;
        var numbers = row.Table.Columns.ToDictionary(c => c.Id, c => (Value: row.Cells.GetValueOrDefault(c.Id), IsCalculated: IsCalculated(c, row.Cells)));
        foreach (var unit in row.Units)
        {
            var monthKey = unit.PartKey;
            var inMonth = PermitTimeline.InUnit(row.Spans, unit);
            var spans = inMonth.Select((s, i) => new PermitPartSpanDto(
                    i + 1, s.EntryId, Name(entries, s.EntryId, language),
                    s.From is { } f && f > unit.First ? f : unit.First,
                    s.Until is { } u && u < unit.Last ? u : unit.Last))
                .ToList();

            // A cell is split when every part of it holds a value.
            var rowParts = parts
                .Where(p => p.PeriodKeyValue == monthKey && p.TableDefId == row.Table.Id && p.SheetCopyId == row.SheetCopyId
                            && string.Equals(p.RowKey, row.RowKey, StringComparison.Ordinal))
                .GroupBy(p => p.ColumnDefId)
                .ToDictionary(g => g.Key, g => g.ToList());
            var done = rowParts
                .Where(g => numbers.TryGetValue(g.Key, out var n)
                            && (n.IsCalculated
                                ? IsDivided(g.Value, spans.Count, n.Value) && AreOf(g.Value, row.Table.Columns.First(c => c.Id == g.Key), row.Origins?.GetValueOrDefault(g.Key))
                                : IsSplit(g.Value, spans.Count)))
                .Select(g => g.Key)
                .ToHashSet();
            var pending = DataCellsInUnit(row.Table, row.Period, row.Cells, new HashSet<int> { row.PermitColumnId }, unit)
                .Where(c => !done.Contains(c.Id))
                .ToList();
            pendingCount += pending.Count;

            // The cells of the month: the month column of a month table, or the numeric cells holding data or parts.
            var monthColumns = PermitMonthCoverage.MonthColumns(row.Table);
            List<ColumnDef> cellColumns = monthColumns.Count > 0
                ? [.. monthColumns.Where(c => row.Period.Year == unit.First.Year && c.MonthNumber == unit.First.Month)]
                : row.Table.Columns
                    .Where(c => !c.IsDeleted && c.DataType is CellDataType.Decimal or CellDataType.Int or CellDataType.Formula or CellDataType.Calculated && c.Id != row.PermitColumnId
                                && (rowParts.ContainsKey(c.Id)
                                    || DataCellsInUnit(row.Table, row.Period, row.Cells, new HashSet<int>(), unit).Any(d => d.Id == c.Id)
                                    || CalculatedCellsInUnit(row.Table, row.Period, row.Cells, unit).Any(d => d.Id == c.Id)))
                    .ToList();
            anyHidden |= pending.Concat(cellColumns).Any(c => !readable.CanReadColumn(c.Id));
            var cellValues = cellColumns
                .Where(c => readable.CanReadColumn(c.Id))
                .Select(c => new CellSplitValueDto(
                    c.Code,
                    row.Cells.TryGetValue(c.Id, out var v) && !v.IsEmpty ? v.ValueNumeric : null,
                    [.. Enumerable.Range(1, spans.Count).Select(n => rowParts.TryGetValue(c.Id, out var ps)
                        ? ps.FirstOrDefault(p => p.PartNo == n)?.ValueNumeric
                        : null)],
                    done.Contains(c.Id),
                    numbers[c.Id].IsCalculated,
                    row.Origins?.GetValueOrDefault(c.Id)?.Whole switch
                    {
                        ResultWhole.SeveralResults => CellSplitValueDto.SeveralResults,
                        ResultWhole.PlaceUnknown => CellSplitValueDto.PlaceUnknown,
                        _ => null,
                    }))
                .ToList();
            List<string> pendingCodes = [.. pending.Where(c => readable.CanReadColumn(c.Id)).Select(c => c.Code)];
            split.Add(new SplitMonthDto(unit.First, pendingCodes, spans, cellValues, unit.IsSingleMonth ? null : unit.Last));
        }

        var dto = new RowPermitHistoryDto(
            row.Table.Id, row.Table.Code, row.SheetCopyId, row.RowKey, row.PermitCode,
            Items(row.Spans, row.Segments, row.AddedBy, entries, language), split,
            row.Column is null ? "header" : "row");
        return (dto, pendingCount, anyHidden);
    }

    /// <summary>History items: the base permit, then each segment with who added it.</summary>
    public static IReadOnlyList<PermitHistoryItemDto> Items(
        IReadOnlyList<PermitSpan> spans, IReadOnlyList<PermitSegment> segments, IReadOnlyDictionary<int, string?> addedBy,
        IReadOnlyDictionary<long, RegistryEntry> entries, string? language)
    {
        var ordered = segments.OrderBy(s => s.ValidFrom).ToList();
        return [.. spans.Select((span, i) =>
        {
            var segment = i == 0 ? null : ordered[i - 1];
            return new PermitHistoryItemDto(
                segment?.Id, span.EntryId, Name(entries, span.EntryId, language), span.From, span.Until,
                segment is null ? null : addedBy.GetValueOrDefault(segment.Id), segment?.CreatedAt);
        })];
    }

    /// <summary>
    /// ✎ C-10 (рішення PO 11.11): одиниці, які рядок має поділити в цьому періоді. Місячні колонки — спільні місяці
    /// (як досі). Колонки без місяця: квартальний/річний період — сам період, якщо зміна історії всередині нього;
    /// місячний період або межі невідомі — побайтно як досі (усі спільні місяці історії).
    /// </summary>
    /// <param name="table">Таблиця.</param>
    /// <param name="period">Період комірки.</param>
    /// <param name="bounds">Межі періоду; <c>null</c> — невідомі.</param>
    /// <param name="spans">Історія дозволів.</param>
    public static IReadOnlyList<PermitSplitUnit> SplitUnits(
        TableDef table, PeriodKey period, PeriodBounds? bounds, IReadOnlyList<PermitSpan> spans)
    {
        var months = PermitTimeline.SharedMonths(spans).Select(PermitSplitUnit.Month).ToList();
        if (PermitMonthCoverage.MonthColumns(table).Count > 0 || bounds is null)
        {
            return months;
        }

        var unit = PermitSplitUnit.OfPeriod(period, bounds);
        if (unit.IsSingleMonth)
        {
            return months;
        }

        return PermitTimeline.IsShared(spans, unit) ? [unit] : [];
    }

    /// <summary>✎ C-10: введені числові комірки рядка, що належать одиниці (для колонки без місяця — одиниця = період комірки).</summary>
    /// <param name="table">Таблиця.</param>
    /// <param name="period">Період комірки.</param>
    /// <param name="cells">Комірки рядка.</param>
    /// <param name="skip">Колонки, які пропустити.</param>
    /// <param name="unit">Одиниця поділу.</param>
    /// <remarks>A number a person put in place of the one of a formula is entered too, as in a table with month columns.</remarks>
    public static IReadOnlyList<ColumnDef> DataCellsInUnit(
        TableDef table, PeriodKey period, IReadOnlyDictionary<int, CellValueData> cells, IReadOnlySet<int> skip, PermitSplitUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        var monthColumns = PermitMonthCoverage.MonthColumns(table);
        IEnumerable<ColumnDef> candidates = monthColumns.Count > 0
            ? monthColumns.Where(c => period.Year == unit.First.Year && c.MonthNumber == unit.First.Month)
            : unit.PartKey == period.Value   // місячний проєкт: Month(m).PartKey = YYYYMM = PeriodKey лише для свого місяця
                ? table.Columns.Where(c => !c.IsDeleted && c.DataType is CellDataType.Decimal or CellDataType.Int or CellDataType.Formula)
                : [];
        return [.. candidates.Where(c => !skip.Contains(c.Id)
                                         && cells.TryGetValue(c.Id, out var v) && PermitMonthCoverage.HasData(v) && v.ValueNumeric is not null)];
    }

    /// <summary>F200: the calculated numbers of the row in the unit; a zero is nothing to divide (formulas over empty cells give it in every month).</summary>
    /// <param name="table">Table.</param>
    /// <param name="period">Period of the cells.</param>
    /// <param name="cells">Cells of the row.</param>
    /// <param name="unit">The shared unit.</param>
    public static IReadOnlyList<ColumnDef> CalculatedCellsInUnit(
        TableDef table, PeriodKey period, IReadOnlyDictionary<int, CellValueData> cells, PermitSplitUnit unit)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(unit);
        return [.. NumericColumnsInUnit(table, period, unit).Where(c => cells.TryGetValue(c.Id, out var v)
                                                                        && IsCalculated(c, cells) && v is { IsEmpty: false, ValueNumeric: not null and not 0m })];
    }

    /// <summary>F200: the columns a calculated number of the unit may stand in, whether it stands there now or not.</summary>
    /// <param name="table">Table.</param>
    /// <param name="period">Period of the cells.</param>
    /// <param name="unit">The shared unit.</param>
    public static IEnumerable<ColumnDef> NumericColumnsInUnit(TableDef table, PeriodKey period, PermitSplitUnit unit)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(unit);
        var monthColumns = PermitMonthCoverage.MonthColumns(table);
        return monthColumns.Count > 0
            ? monthColumns.Where(c => period.Year == unit.First.Year && c.MonthNumber == unit.First.Month)
            : unit.PartKey == period.Value
                ? table.Columns.Where(c => !c.IsDeleted && c.DataType is CellDataType.Decimal or CellDataType.Int or CellDataType.Formula or CellDataType.Calculated)
                : [];
    }

    /// <summary>F200: the number of a formula column, also a manual one in its place, that of a methodology, or a calculated number in any other column.</summary>
    /// <param name="column">Column.</param>
    /// <param name="cells">Cells of the row.</param>
    public static bool IsCalculated(ColumnDef column, IReadOnlyDictionary<int, CellValueData> cells)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(cells);
        return column.DataType is CellDataType.Formula or CellDataType.Calculated || (cells.TryGetValue(column.Id, out var v) && v is { IsEmpty: false, IsCalculated: true });
    }

    /// <summary>
    /// F200: a calculated number is divided while every part is entered and they give it exactly, as <c>rpt.v_DocumentNumbersByPermit</c> has it. The
    /// state is not stored: when the number changes the parts are out of date, when it returns they hold again.
    /// </summary>
    /// <param name="parts">Stored parts of the cell.</param>
    /// <param name="partCount">Permits of the unit.</param>
    /// <param name="value">The number as it is now.</param>
    public static bool IsDivided(IReadOnlyCollection<CellPermitPart> parts, int partCount, CellValueData? value)
        => value is { IsEmpty: false, ValueNumeric: { } number } && IsSplit(parts, partCount)
           && parts.Where(p => p.PartNo <= partCount).Sum(p => p.ValueNumeric ?? 0m) == number;

    /// <summary>
    /// F200: the parts of a number of a methodology name the result they divide, as <c>rpt.v_CalculationResultByPermit</c> reads them: parts of
    /// another methodology, output or substance are not parts of this number, even with the same sum. Any other number has nothing to name.
    /// </summary>
    /// <param name="parts">Stored parts of the cell.</param>
    /// <param name="column">Column.</param>
    /// <param name="origin">The result the number is; <c>null</c> - there is none.</param>
    public static bool AreOf(IReadOnlyCollection<CellPermitPart> parts, ColumnDef column, ResultOrigin? origin)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(column);
        return column.DataType != CellDataType.Calculated
               || (origin is { Whole: ResultWhole.Nothing }
                   && parts.All(p => p.MethodologyId == origin.MethodologyId && p.SubstanceEntryId == origin.SubstanceEntryId
                                     && string.Equals(p.OutputCode, origin.OutputCode, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>A cell is split when every one of its <paramref name="partCount"/> parts holds a value.</summary>
    public static bool IsSplit(IReadOnlyCollection<CellPermitPart> parts, int partCount)
        => parts.Count >= partCount && parts.Where(p => p.PartNo <= partCount).All(p => p.ValueNumeric is not null)
           && parts.Count(p => p.PartNo <= partCount) == partCount;

    /// <summary>A number for a text: without the zeros the store adds.</summary>
    /// <param name="number">Number; <c>null</c> - none.</param>
    public static string Shown(decimal? number) => number?.ToString("0.################", CultureInfo.InvariantCulture) ?? "—";

    private static string Name(IReadOnlyDictionary<long, RegistryEntry> entries, long id, string? language)
        => entries.TryGetValue(id, out var e) ? PatchCellsHandler.PermitName(e, language) : id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// F10, B12: the permit column in another version of the document. A move may give the column or its table another code and takes the permit changes along,
/// so the same code is not enough: the renames the moves of the document's project kept come first (<see cref="IColumnPathMapper.LineageAsync"/>). The
/// report views do the same in <c>rpt.fn_PermitColumnsNow</c>.
/// </summary>
internal static class PermitColumnTwins
{
    /// <summary>The columns as they stand in <paramref name="target"/>; a column that version does not have is absent.</summary>
    /// <remarks>Nothing is asked when all of them are of that version; else one command, and one more in a project with renames.</remarks>
    /// <param name="columnIds">Permit columns of any version.</param>
    /// <param name="documentId">Document: only the renames of its project count.</param>
    /// <param name="target">Snapshot of the wanted version.</param>
    /// <param name="mapper">Columns of the other versions.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Column → column of <paramref name="target"/>.</returns>
    public static async Task<Dictionary<int, int>> InVersionAsync(
        IReadOnlyCollection<int> columnIds, long documentId, TemplateVersionSnapshot target, IColumnPathMapper mapper, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnIds);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(mapper);
        var twins = columnIds.Where(target.ColumnsById.ContainsKey).Distinct().ToDictionary(id => id, id => id);
        var others = columnIds.Where(id => !twins.ContainsKey(id)).Distinct().ToList();
        if (others.Count == 0)
        {
            return twins;
        }

        var lineage = await mapper.LineageAsync(others, documentId, ct).ConfigureAwait(false);
        var several = new Dictionary<int, List<int>>();
        foreach (var id in others)
        {
            List<int> there = lineage.TryGetValue(id, out var linked)
                ? [.. linked.Where(c => target.ColumnsById.TryGetValue(c, out var column) && !column.IsDeleted)]
                : [];
            if (there.Count == 1)
            {
                twins[id] = there[0];
            }
            else if (there.Count > 1)
            {
                several[id] = there;
            }
        }

        if (several.Count > 0)
        {
            // Several columns of that version lead to this one: only the one under the same codes is certain.
            var sameCodes = await mapper.MapToVersionAsync([.. several.Keys], target.TemplateVersionId, ct).ConfigureAwait(false);
            foreach (var (id, there) in several)
            {
                if (sameCodes.TryGetValue(id, out var same) && there.Contains(same))
                {
                    twins[id] = same;
                }
            }
        }

        return twins;
    }
}

/// <summary>
/// ✎ B2 L2 (знахідка 6): переклад Id цілей сегментів історії дозволу у версію ПЕРІОДУ. Сегменти (<c>doc.PermitSegment</c>) після
/// переносу «з місяця» лежать на Id ЧИННОЇ версії для всіх періодів, а екземпляри таблиць, комірки й знімок старого періоду —
/// на старій; без перекладу історія дозволу старого місяця порожня.
/// </summary>
internal sealed class SegmentTranslation
{
    private readonly IReadOnlyDictionary<int, int>? columns;
    private readonly IReadOnlyDictionary<int, int>? tables;
    private readonly IReadOnlyDictionary<int, int>? headerFields;

    private SegmentTranslation(
        IReadOnlyDictionary<int, int>? columns, IReadOnlyDictionary<int, int>? tables, IReadOnlyDictionary<int, int>? headerFields)
    {
        this.columns = columns;
        this.tables = tables;
        this.headerFields = headerFields;
    }

    /// <summary>Версія періоду збігається з версією сегментів: Id як є.</summary>
    public static SegmentTranslation Identity { get; } = new(null, null, null);

    /// <summary>Будує переклад для сегментів документа у версію знімка <paramref name="period"/>.</summary>
    /// <param name="segments">Усі сегменти документа.</param>
    /// <param name="period">Знімок версії періоду.</param>
    /// <param name="current">Знімок чинної версії (її Id лежать у сегментах).</param>
    /// <param name="mapper">Відображення колонок за шляхом.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<SegmentTranslation> BuildAsync(
        IReadOnlyList<PermitSegmentRecord> segments,
        TemplateVersionSnapshot period,
        TemplateVersionSnapshot current,
        IColumnPathMapper mapper,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(period);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(mapper);

        var columnIds = segments.Select(s => s.Segment.ColumnDefId).OfType<int>().Distinct().ToList();
        var columnMap = columnIds.Count == 0
            ? new Dictionary<int, int>()
            : await PermitColumnTwins.InVersionAsync(columnIds, segments[0].Segment.DocumentId, period, mapper, ct).ConfigureAwait(false);
        var tableMap = TablesOf(columnMap, period);

        var fieldByCode = period.HeaderFields.Where(f => !f.IsDeleted).GroupBy(f => f.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        var fieldMap = new Dictionary<int, int>();
        foreach (var field in current.HeaderFields.Where(f => !f.IsDeleted))
        {
            if (fieldByCode.TryGetValue(field.Code, out var target))
            {
                fieldMap[field.Id] = target;
            }
        }

        // Ключ tables — Id КОЛОНКИ сегмента (а не таблиці): так таблиця береться з її відображеної колонки.
        return new SegmentTranslation(columnMap, tableMap, fieldMap);
    }

    /// <summary>
    /// ✎ B2 (L5, дефекти 2–3): переклад лише РЯДКОВИХ сегментів у версію знімка <paramref name="period"/> — без знімка чинної
    /// версії (перевірка покриття, поділ місяця). Усі колонки сегментів уже є у версії періоду (переносу не було або період ≥ X)
    /// чи немає відображувача (тести) — <see cref="Identity"/> без жодного звернення до бази. Поля шапки не перекладаються:
    /// для них — <see cref="BuildAsync"/>.
    /// </summary>
    /// <param name="segments">Сегменти документа (рядкові; сегменти шапки пропускаються).</param>
    /// <param name="period">Знімок версії періоду.</param>
    /// <param name="mapper">Відображення колонок за шляхом; <c>null</c> — Id як є.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<SegmentTranslation> ForRowsAsync(
        IEnumerable<PermitSegment> segments, TemplateVersionSnapshot period, IColumnPathMapper? mapper, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(period);
        var rows = segments.Where(s => s.ColumnDefId is not null).ToList();
        var columnIds = rows.Select(s => s.ColumnDefId!.Value).Distinct().ToList();
        if (mapper is null || columnIds.TrueForAll(period.ColumnsById.ContainsKey))
        {
            return Identity;
        }

        var columnMap = await PermitColumnTwins.InVersionAsync(columnIds, rows[0].DocumentId, period, mapper, ct).ConfigureAwait(false);
        return new SegmentTranslation(columnMap, TablesOf(columnMap, period), null);
    }

    /// <summary>Колонка сегмента (джерело) → таблиця її відповідника у версії періоду.</summary>
    private static Dictionary<int, int> TablesOf(Dictionary<int, int> columnMap, TemplateVersionSnapshot period)
    {
        var tableMap = new Dictionary<int, int>();
        foreach (var (source, target) in columnMap)
        {
            if (period.ColumnsById.TryGetValue(target, out var column))
            {
                // Таблиця сегмента — таблиця ВІДОБРАЖЕНОЇ колонки (одна на колонку; сегмент зберігає її поруч з колонкою).
                tableMap[source] = column.TableDefId;
            }
        }

        return tableMap;
    }

    /// <summary>Поле шапки сегмента у версії періоду; <c>null</c> — не поле шапки або поля у версії немає.</summary>
    public int? HeaderField(PermitSegment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        return segment.HeaderFieldDefId is not { } id
            ? null
            : headerFields is null ? id : headerFields.TryGetValue(id, out var mapped) ? mapped : null;
    }

    /// <summary>Колонка сегмента у версії періоду; <c>null</c> — не рядковий сегмент або колонки у версії немає.</summary>
    public int? Column(PermitSegment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        return segment.ColumnDefId is not { } id
            ? null
            : columns is null ? id : columns.TryGetValue(id, out var mapped) ? mapped : null;
    }

    /// <summary>Таблиця сегмента у версії періоду; <c>null</c> — не рядковий сегмент або таблиці у версії немає.</summary>
    public int? Table(PermitSegment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (segment.TableDefId is not { } id)
        {
            return null;
        }

        if (tables is null || segment.ColumnDefId is not { } columnId)
        {
            return id;
        }

        return tables.TryGetValue(columnId, out var mapped) ? mapped : null;
    }
}
