// src/Ecr.Application/Permits/History/SaveCellSplitsHandler.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Validity;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.History;

/// <summary>
/// Feature (j) j2/jh3, human 08.11 («Користувач має сам поділити значення для місяця на 2 частини»): saves the parts of
/// month cells shared by two (or more) permits of the row. The user types every part — ECR never divides by days.
/// </summary>
/// <remarks>
/// <para>
/// A cell whose parts are ALL entered gets the month total = the sum of the parts, written through the ordinary cell write
/// (<see cref="PatchCellsHandler"/>: rights, sheet state, validity rule, audit of the value, recalculation, row version) in
/// <see cref="PermitSplitWrite"/> scope, so the j3 refusal (<c>ECR-CELL-4225</c>) does not refuse the split itself. Then
/// the parts are stored (<c>doc.CellPermitPart</c>) and audited (<c>CellPermitPart/Split</c>: who, every part, its permit
/// and days — j6). Partial save (jh3): parts without a total — the old single value stays «unsplit» and keeps blocking
/// Submit.
/// </para>
/// <para>
/// F200: a CALCULATED number may be divided too. Nothing is written into its cell and nothing is calculated: only its parts are stored, when they
/// give the number of this moment exactly (it is read under the lock of the sheet), or removed, when none is entered. If the number changes later,
/// the parts are out of date by themselves (<see cref="PermitHistoryReader.IsDivided"/>).
/// </para>
/// <para>
/// ⛔ Rights: the same edit decision as the month cell (<see cref="IAccessDecisionService.CanEditCellAsync"/>), checked for
/// every item before anything is written.
/// </para>
/// </remarks>
public sealed class SaveCellSplitsHandler(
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
    PatchCellsHandler patchCells,
    GetPermitHistoryHandler history,
    IDocumentHeaderStore headers,
    IPermitRegistryIndex? permitTargets = null,

    // F13 p223 (1): the stored Issues of the year are re-run after the split. `null` (tests) — not re-run.
    ValidateDocumentHandler? revalidate = null,
    IValidationResultStore? validationResults = null,
    IPeriodStore? periods = null,    // ✎ C-10: межі періоду комірки для одиниці поділу (квартал/рік). `null` (тести) — як для місячного.
    ISheetEditGate? sheetGate = null,    // ✎ B79 (Q9): повторна перевірка річного рішення під замками аркушів року.
    IColumnPathMapper? columnMapper = null,    // ✎ B2 (L5): Id сегментів (чинна версія) → колонки версії періоду. `null` (тести) — як є.
    Calculations.ShownResults? shownResults = null)    // F200: numbers of methodologies; `null` - tests.
{
    /// <summary>Entity type of the split audit records (<c>aud.StructureChange</c>).</summary>
    public const string AuditEntityType = "CellPermitPart";

    /// <summary>Most cells in one request (the bulk split of jh3 lists one row per cell).</summary>
    public const int MaxItems = 500;

    /// <summary>Decimals a part is stored with (<c>decimal(34, 16)</c>).</summary>
    private const int StoredDecimals = 16;

    /// <summary>Saves the parts and returns the document's permit history in <c>PeriodKey</c>.</summary>
    public async Task<DocumentPermitHistoryDto> HandleAsync(long documentId, SaveCellSplitsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Items is not { Count: > 0 } items || items.Count > MaxItems)
        {
            throw PartsInvalid("Порожній запит або забагато комірок.");
        }

        var profile = await Periods.OpenDocumentPeriodReopenHandler.ProfileAsync(access, currentUser, ct).ConfigureAwait(false);
        // PT-8: the same entry as the slice read — visibility (404) AND Document.View in the document's project (403).
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);
        var segments = (await store.ListAsync(documentId, ct).ConfigureAwait(false)).Select(r => r.Segment).ToList();
        var isPermitTarget = permitTargets is null
            ? (_ => false)
            : await PermitTargets.LoadAsync(permitTargets, ct).ConfigureAwait(false);

        // 1. Resolve and check every item before anything is written.
        // ✎ B2 (L5): переклад сегментів у версію періоду — один на версію знімка, а не на комірку (до 500 у пакеті).
        var translations = new Dictionary<int, SegmentTranslation>();

        // The days of the period and the months of the year: one answer for all cells of a period and version.
        var ofPeriods = new Dictionary<(int PeriodKey, int TemplateVersionId), (PeriodBounds? Bounds, YearNumbers YearNumbers)>();
        var plans = new List<Plan>(items.Count);
        foreach (var item in items)
        {
            plans.Add(await PlanAsync(documentId, profile, item, segments, translations, ofPeriods, isPermitTarget, ct).ConfigureAwait(false));
        }

        // 2 + 3. ONE transaction (coordinator 09.11, no debt): the totals — the ordinary cell write, whose own
        // ExecuteInTransactionAsync JOINS the current transaction — and the parts with their audit. A failure of either
        // leaves neither: never a new total without its parts.
        var now = clock.UtcNow;
        await uow.WriteDocumentAsync(access, profile, documentId, async innerCt =>
        {
            // ✎ b28 (огляд R3, MED): усі замки аркушів пакета — наперед, одним проходом (аркуш ↑, копія ↑, період ↑).
            // Перевірки й PATCH нижче перезапитують уже взяті спільні замки; без цього змішаний пакет (вересень без суми +
            // січень із сумою) брав їх навхрест до власника місяців року за зростанням — дедлок (`SplitBatchLocks`).
            await SplitBatchLocks
                .EnterAsync(
                    sheetGate, documentId,
                    [.. plans.Select(p => new SplitBatchLocks.Item(
                        p.Table.SheetDefId, p.Instance.SheetCopyId, p.Instance.PeriodKey, p.Decision, p.WritesTotal))],
                    innerCt)
                .ConfigureAwait(false);

            // ✎ B79 (Q9): річні рішення (не-місячна числова колонка річної таблиці) — повторно під замками аркушів року,
            // до будь-якого запису. Частини без суми (jh3) не йдуть через PATCH, тож без цього місяць, затверджений між
            // рішенням і комітом, їх би не зупинив. Порядок — за аркушем і копією: замки двох поділів не беруться навхрест.
            // ✎ b27 (P-1201-SUBMIT-LOCK): місячна комірка (рішення не річне) без суми теж не йде через PATCH — її місяць
            // перечитується під замком власного періоду: подання між рішенням і комітом запис відхиляє. Комірки з сумою
            // перевіряє сам PATCH нижче.
            // ✎ b27 (огляд R3): місячна колонка таблиці «місяці в колонках» (Land) підлягає періоду КОЛОНКИ
            // (`EditDecision.ColumnPeriod`), не якоря — замикається й читається він; порядок — за ним же, як у PATCH.
            foreach (var (plan, own) in plans
                         .Where(p => p.Decision.AnnualPeriods is { Count: > 0 } || !p.WritesTotal)
                         .Select(p => (Plan: p, Own: AnnualDecisionRecheck.GoverningPeriod(p.Decision, p.Instance.PeriodKey)))
                         .OrderBy(x => x.Plan.Table.SheetDefId).ThenBy(x => x.Plan.Instance.SheetCopyId ?? 0)
                         .ThenBy(x => x.Own.Value))
            {
                await AnnualDecisionRecheck
                    .EnsureAsync(
                        sheetGate, documentId, plan.Table.SheetDefId, plan.Instance.SheetCopyId, plan.Decision, plans.Count,
                        innerCt, own)
                    .ConfigureAwait(false);
            }

            using (PermitSplitWrite.Begin())
            {
                foreach (var group in plans.Where(p => p.WritesTotal).GroupBy(p => p.Instance.TableInstanceId))
                {
                    var first = group.First();
                    var patch = new PatchCellsRequest(
                        first.Instance.TableInstanceId,
                        first.Instance.PeriodKey,
                        CellChangeOrigins.UserEdit,
                        [.. group.GroupBy(p => p.RowKey, StringComparer.Ordinal).Select(r => new PatchRow(
                            r.Key,
                            r.First().BaseVersion,
                            [.. r.Select(p => new PatchCell(p.Column.Code, p.Total, Expected: p.Expected))]))],
                        TemplateVersionId: first.Instance.TemplateVersionId);
                    await patchCells.HandleAsync(patch, innerCt, first.Instance).ConfigureAwait(false);
                }
            }

            // ⛔ D-1: шкала кожного плану — під UPDLOCK+HOLDLOCK і та сама, на якій план рахувався; undo/add чекають на нас
            // або ми на них. Порядок — за ключем, щоб два поділи з різним порядком комірок не взяли замки навхрест.
            foreach (var plan in plans
                         .OrderBy(p => p.Table.Id).ThenBy(p => p.Instance.SheetCopyId ?? 0)
                         .ThenBy(p => p.RowKey, StringComparer.Ordinal).ThenBy(p => p.PermitColumnId ?? p.HeaderFieldId))
            {
                // ✎ B2 (L5): замок — за Id, під якими сегменти лежать (версія сегментів), а не версії періоду.
                var locked = plan.SegmentTarget is { } target
                    ? await store.LockRowSegmentsAsync(
                        documentId, target.TableDefId, plan.Instance.SheetCopyId, plan.RowKey, target.ColumnDefId, innerCt).ConfigureAwait(false)
                    : await store.LockHeaderSegmentsAsync(documentId, plan.HeaderFieldId!.Value, innerCt).ConfigureAwait(false);
                PermitHistoryRules.EnsureUnchanged(plan.SegmentIds, locked);
            }

            // The parts replace each other as a whole, so they are compared with the ones the dialog showed. A partial save
            // writes no total: neither the row version nor `Expected` would notice somebody else's parts. Every cell is
            // compared before the first one is written, so that one answer names them all.
            var byCell = new Dictionary<(int TableId, long? CopyId, int PartKey, string RowKey, int ColumnId), IReadOnlyList<CellPermitPart>>();
            foreach (var table in plans.GroupBy(p => (p.Table.Id, p.Instance.SheetCopyId)).OrderBy(g => g.Key.Id).ThenBy(g => g.Key.SheetCopyId ?? 0))
            {
                var found = await store.LockCellPartsAsync(
                        documentId, table.Key.Id, table.Key.SheetCopyId, [.. table.Select(p => p.Unit.PartKey).Distinct()],
                        [.. table.Select(p => p.RowKey).Distinct(StringComparer.Ordinal)], [.. table.Select(p => p.Column.Id).Distinct()], innerCt)
                    .ConfigureAwait(false);
                foreach (var cell in found.GroupBy(p => (p.PeriodKeyValue, p.RowKey, p.ColumnDefId)))
                {
                    byCell[(table.Key.Id, table.Key.SheetCopyId, cell.Key.PeriodKeyValue, cell.Key.RowKey, cell.Key.ColumnDefId)] = [.. cell];
                }
            }

            var storedParts = plans
                .Select(p => byCell.GetValueOrDefault((p.Table.Id, p.Instance.SheetCopyId, p.Unit.PartKey, p.RowKey, p.Column.Id)) ?? [])
                .ToList();
            EnsurePartsAsSeen(plans, storedParts);
            var origins = await EnsurePartsGiveTheNumbersAsync(documentId, plans, innerCt).ConfigureAwait(false);

            foreach (var (plan, stored) in plans.Zip(storedParts))
            {
                var monthKey = plan.Unit.PartKey;
                foreach (var old in stored)
                {
                    store.RemovePart(old);
                }

                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

                // F200: a calculated number without parts is whole again: nothing is kept of the division.
                for (var i = 0; i < (plan.IsCalculated && plan.Total is null ? 0 : plan.Spans.Count); i++)
                {
                    var span = plan.Spans[i];
                    var part = new CellPermitPart(
                        monthKey, documentId, plan.Table.Id, plan.Instance.SheetCopyId, plan.RowKey, plan.Column.Id,
                        (byte)(i + 1), span.EntryId, span.DayFrom, span.DayTo, plan.Parts[i]);
                    store.AddPart(origins.TryGetValue((plan.Instance.TableInstanceId, plan.RowId, plan.Column.Id), out var origin)
                        ? part.OfResult(origin.MethodologyId, origin.OutputCode, origin.SubstanceEntryId)
                        : part);
                }

                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
                await audit.WriteStructureChangeAsync(
                    new StructureChangeRecord(
                        now,
                        TemplateVersionId: plan.Instance.TemplateVersionId,
                        EntityType: AuditEntityType,
                        EntityId: plan.Column.Id,
                        ChangeClass: ChangeClass.Safe,
                        Operation: "Split",
                        OldJson: stored.Count == 0
                            ? null
                            : JsonSerializer.Serialize(new { parts = stored.Select(p => new { p.PartNo, p.RegistryEntryId, value = p.ValueNumeric }) }),
                        NewJson: JsonSerializer.Serialize(new
                        {
                            documentId,
                            table = plan.Table.Code,
                            sheetCopyId = plan.Instance.SheetCopyId,
                            rowKey = plan.RowKey,
                            column = plan.Column.Code,
                            month = plan.Unit.IsSingleMonth
                                ? plan.Unit.First.ToString("yyyy-MM", CultureInfo.InvariantCulture)
                                : $"{plan.Unit.First.ToString("yyyy-MM", CultureInfo.InvariantCulture)}..{plan.Unit.Last.ToString("yyyy-MM", CultureInfo.InvariantCulture)}",
                            total = plan.Total,
                            parts = plan.Spans.Select((s, i) => new
                            {
                                part = i + 1,
                                permit = s.PermitCode,
                                permitId = s.EntryId,
                                from = s.DayFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                to = s.DayTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                value = plan.Parts[i],
                            }),
                        }),
                        ChangeReason: null,
                        ChangedByUserId: profile.UserId,
                        CorrelationId: currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        await PermitHistoryRevalidation.RunAsync(revalidate, validationResults, documentId, request.PeriodKey / 100, ct).ConfigureAwait(false);
        return await history.HandleAsync(documentId, request.PeriodKey, ct).ConfigureAwait(false);
    }

    private async Task<Plan> PlanAsync(
        long documentId, AccessProfile profile, CellSplitItem item, IReadOnlyList<PermitSegment> segments,
        Dictionary<int, SegmentTranslation> translations,
        Dictionary<(int PeriodKey, int TemplateVersionId), (PeriodBounds? Bounds, YearNumbers YearNumbers)> ofPeriods,
        Func<int, bool> isPermitTarget, CancellationToken ct)
    {
        var instance = await DocumentVisibility.ResolveInDocumentAsync(rows, documentId, item.TableInstanceId, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireTableVisibleAsync(
            access, profile, documentId, instance.TableInstanceId, instance.TableDefId, instance.PeriodKey, ct).ConfigureAwait(false);
        DocumentStructure.EnsureShown(item.TemplateVersionId, instance.TemplateVersionId, documentId);
        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).First(t => t.Id == instance.TableDefId);
        var column = table.Columns.FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, item.ColumnCode, StringComparison.Ordinal)
                                                      && c.DataType is CellDataType.Decimal or CellDataType.Int or CellDataType.Formula or CellDataType.Calculated)
                     ?? throw PartsInvalid("Колонка не числова або її немає.");

        var period = new PeriodKey(instance.PeriodKey);
        var keys = await rows.GetRowIdsBatchAsync([instance.TableInstanceId], period, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(item.RowKey) || string.IsNullOrWhiteSpace(item.BaseVersion)
            || !keys.TryGetValue(instance.TableInstanceId, out var map) || !map.TryGetValue(item.RowKey, out var rowId))
        {
            throw PartsInvalid("Рядка немає або немає baseVersion.");
        }

        var (decision, isCalculated) = await DecideAsync(profile, documentId, instance.TableInstanceId, column, new CellAddress(period, rowId, column.Id), ct)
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

        // The row's permit column WITH history (the one whose permits share the month).
        // ✎ B2 (L5): сегменти після переносу «з місяця» лежать на Id ЧИННОЇ версії для всіх періодів, а таблиця й колонка —
        // версії періоду: зіставлення — за Id, перекладеними у версію періоду (як у читанні історії й перевірці покриття).
        if (!translations.TryGetValue(snapshot.TemplateVersionId, out var translate))
        {
            translate = await SegmentTranslation
                .ForRowsAsync(segments.Where(s => s.TableDefId is not null), snapshot, columnMapper, ct)
                .ConfigureAwait(false);
            translations[snapshot.TemplateVersionId] = translate;
        }

        var rowSegments = segments
            .Where(s => s.TableDefId is not null && translate.Table(s) == table.Id && translate.Column(s) is not null
                        && s.SheetCopyId == instance.SheetCopyId
                        && string.Equals(s.RowKey, item.RowKey, StringComparison.Ordinal))
            .GroupBy(s => translate.Column(s)!.Value)
            .Where(g => table.Columns.Any(c => c.Id == g.Key && c.LookupRegistryDefId is { } t && isPermitTarget(t)))
            .ToList();
        IReadOnlyList<PermitSpan> spans;
        IReadOnlyList<int> segmentIds;
        int? permitColumnId = null;
        int? headerFieldId = null;
        RowSegmentTarget? segmentTarget = null;
        if (rowSegments.Count == 1)
        {
            var used = rowSegments[0];
            segmentIds = [.. used.OrderBy(s => s.ValidFrom).Select(s => s.Id)];
            permitColumnId = used.Key;
            var stored = used.First();
            segmentTarget = new RowSegmentTarget(stored.TableDefId!.Value, stored.ColumnDefId!.Value);
            var slice = await cells.ReadSliceAsync(instance.TableInstanceId, period, ct).ConfigureAwait(false);
            var baseId = slice.FirstOrDefault(c => c.Address.TableRowId == rowId && c.Address.ColumnDefId == rowSegments[0].Key)
                ?.Value.ValueRegistryEntryId ?? throw PartsInvalid("У рядку ще не обрано дозвіл.");
            spans = PermitHistoryCoverage.SpansOf(baseId, rowSegments[0]);
        }
        else if (rowSegments.Count == 0
                 && !table.Columns.Any(c => !c.IsDeleted && c.LookupRegistryDefId is { } t && isPermitTarget(t))
                 && segments.Where(s => s.HeaderFieldDefId is not null).GroupBy(s => s.HeaderFieldDefId!.Value).OrderBy(g => g.Key)
                     .FirstOrDefault() is { } header)
        {
            // ✎ Ship 2 (jh3): a table without its own permit column relies on the header permit and its history.
            var values = await headers.GetValuesAsync(documentId, ct).ConfigureAwait(false);
            var baseId = values.TryGetValue(header.Key, out var value) && value.ValueRegistryEntryId is { } id
                ? id
                : throw PartsInvalid("У шапці ще не обрано дозвіл.");
            spans = PermitHistoryCoverage.SpansOf(baseId, header);
            segmentIds = [.. header.OrderBy(s => s.ValidFrom).Select(s => s.Id)];
            headerFieldId = header.Key;
        }
        else
        {
            throw PartsInvalid("У рядка немає історії дозволу.");
        }

        // ✎ C-10 (рішення PO 11.11): місячна колонка — свій місяць; колонка без місяця — період комірки (квартал/рік).
        PeriodBounds? bounds = null;
        YearNumbers? yearNumbers = null;
        if (column.MonthNumber is null && periods is not null)
        {
            if (!ofPeriods.TryGetValue((instance.PeriodKey, snapshot.TemplateVersionId), out var known))
            {
                known.Bounds = await periods.FindPeriodBoundsAsync(documentId, instance.PeriodKey, ct).ConfigureAwait(false);
                known.YearNumbers = await YearNumbers.ReadAsync(periods, snapshot, documentId, period, known.Bounds, ct).ConfigureAwait(false);
                ofPeriods[(instance.PeriodKey, snapshot.TemplateVersionId)] = known;
            }

            (bounds, yearNumbers) = known;
        }

        var unit = column.MonthNumber is { } m
            ? PermitSplitUnit.Month(new DateOnly(period.Year, m, 1))
            : bounds is not null
                ? PermitSplitUnit.OfPeriod(period, bounds)
                : PermitSplitUnit.Month(new DateOnly(period.Year, period.Sequence, 1));
        var inMonth = PermitTimeline.InUnit(spans, unit);

        // F05: a number is divided in the month of its row, not in another one that shows or keeps it.
        if (inMonth.Count < 2 || yearNumbers?.AreOfAnotherMonth(table, instance.SheetCopyId, item.RowKey) == true)
        {
            throw PartsInvalid("Цей місяць не ділиться між дозволами.");
        }

        if (item.Parts is null || item.Parts.Count != inMonth.Count)
        {
            throw PartsInvalid($"Очікується частин: {inMonth.Count}.");
        }

        var entries = (await registries.FindEntriesByIdsAsync([.. inMonth.Select(s => s.EntryId).Distinct()], ct).ConfigureAwait(false))
            .ToDictionary(e => e.Id);
        var parts = inMonth
            .Select(s => new PartSpan(
                s.EntryId,
                entries.TryGetValue(s.EntryId, out var e) ? PatchCellsHandler.PermitName(e, null) : string.Empty,
                s.From is { } f && f > unit.First ? f : unit.First,
                s.Until is { } u && u < unit.Last ? u : unit.Last))
            .ToList();

        // No pro rata, ever: the total exists only when the user typed every part.
        // F200: the parts of a calculated number are compared with it, so they are taken as they will be stored.
        IReadOnlyList<decimal?> entered = isCalculated ? [.. item.Parts.Select(p => p is { } v ? decimal.Round(v, StoredDecimals) : p)] : item.Parts;
        decimal? total = entered.All(p => p is not null) ? entered.Sum(p => p!.Value) : null;
        if (isCalculated && total is null && entered.Any(p => p is not null))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "A part of a calculated number is missing.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.permitPartsIncomplete",
                    ["month"] = unit.Label,
                    ["count"] = inMonth.Count.ToString(CultureInfo.InvariantCulture),
                });
        }

        return new Plan(
            instance, table, column, item.RowKey, item.BaseVersion, unit, parts, entered, total,
            segmentIds, permitColumnId, headerFieldId)
        {
            Decision = decision,
            IsCalculated = isCalculated,
            RowId = rowId,
            SegmentTarget = segmentTarget,
            Expected = item.Expected,
            ExpectedParts = item.ExpectedParts,
        };
    }

    /// <summary>
    /// Whether the cell may be changed, and whether its number is calculated (F200). Such a number is not entered, so for its parts the cell is asked
    /// about without that reason (<see cref="IAccessDecisionService.CanClearCellsAsync"/>): the grant, the period, the approval and the locks stay.
    /// </summary>
    private async Task<(EditDecision Decision, bool IsCalculated)> DecideAsync(
        AccessProfile profile, long documentId, long tableInstanceId, Domain.Entities.Configuration.ColumnDef column, CellAddress address,
        CancellationToken ct)
    {
        if (column.DataType is not (CellDataType.Formula or CellDataType.Calculated))
        {
            var typed = await access.CanEditCellAsync(profile, documentId, address, ct).ConfigureAwait(false);

            // Who may put a number in place of a formula divides the number that stands there: the calculated one, or the entered one.
            var isCalculated = typed.Reason == EditDenyReason.CalculatedCell
                               || (typed.ViaFormulaOverride && await IsCalculatedNowAsync(tableInstanceId, address, ct).ConfigureAwait(false));
            if (!isCalculated)
            {
                return (typed, false);
            }
        }

        var decisions = await access.CanClearCellsAsync(profile, tableInstanceId, address.PeriodKey, [address], ct).ConfigureAwait(false);
        var decision = decisions.TryGetValue(address, out var found) ? found : EditDecision.Deny(EditDenyReason.NoGrant);

        // A number of the whole year stands in every month: one approved month of the sheet refuses it, as it refuses a shared value.
        return (decision.AnnualPeriods is { Count: > 0 } ? decision with { DependentInput = true } : decision, true);
    }

    private async Task<bool> IsCalculatedNowAsync(long tableInstanceId, CellAddress address, CancellationToken ct)
        => (await cells.ReadSliceOfRowsAsync(tableInstanceId, address.PeriodKey, new HashSet<long> { address.TableRowId }, ct).ConfigureAwait(false))
            .Any(c => c.Address.ColumnDefId == address.ColumnDefId && c.Value.IsCalculated);

    /// <summary>
    /// F200: 422 with the numbers when the parts of a calculated number do not give the one of this moment. One reading for a table, whatever the number
    /// of its cells; none for typed cells. Numbers of methodologies are read as the page shows them, and only when the request has one.
    /// </summary>
    /// <returns>The result each divided number of a methodology is.</returns>
    private async Task<Dictionary<(long InstanceId, long RowId, int ColumnId), Calculations.ResultOrigin>> EnsurePartsGiveTheNumbersAsync(
        long documentId, List<Plan> plans, CancellationToken ct)
    {
        var origins = new Dictionary<(long InstanceId, long RowId, int ColumnId), Calculations.ResultOrigin>();
        foreach (var table in plans.Where(p => p.IsCalculated && p.Total is not null).GroupBy(p => p.Instance.TableInstanceId).OrderBy(g => g.Key))
        {
            var stored = await cells
                .ReadSliceOfRowsAsync(table.Key, new PeriodKey(table.First().Instance.PeriodKey), table.Select(p => p.RowId).ToHashSet(), ct)
                .ConfigureAwait(false);
            var now = stored.ToDictionary(c => (c.Address.TableRowId, c.Address.ColumnDefId), c => c.Value);
            foreach (var (plan, value, origin) in await ResultsOfAsync(documentId, [.. table], stored, ct).ConfigureAwait(false))
            {
                if (origin.Whole != Calculations.ResultWhole.Nothing)
                {
                    throw new BusinessRuleException(
                        ErrorCodes.RequestInvalid,
                        "The number is not one result of a methodology.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = origin.Whole == Calculations.ResultWhole.SeveralResults
                                ? "err.ECR-REQ-0422.permitPartsSeveralResults"
                                : "err.ECR-REQ-0422.permitPartsPlaceUnknown",
                            ["month"] = plan.Unit.Label,
                        });
                }

                now[(plan.RowId, plan.Column.Id)] = value;
                origins[(table.Key, plan.RowId, plan.Column.Id)] = origin;
            }

            foreach (var plan in table)
            {
                if (now.GetValueOrDefault((plan.RowId, plan.Column.Id)) is not { IsEmpty: false, ValueNumeric: { } number } value
                    || (!value.IsCalculated && plan.Column.DataType != CellDataType.Formula))
                {
                    throw PartsInvalid("The cell holds no number to divide.");
                }

                if (plan.Total != number)
                {
                    throw new BusinessRuleException(
                        ErrorCodes.RequestInvalid,
                        "The parts do not give the calculated number.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-REQ-0422.permitPartsSum",
                            ["month"] = plan.Unit.Label,
                            ["entered"] = PermitHistoryReader.Shown(plan.Total),
                            ["calculated"] = PermitHistoryReader.Shown(number),
                            ["difference"] = PermitHistoryReader.Shown(number - plan.Total),
                        });
                }
            }
        }

        return origins;
    }

    /// <summary>The numbers methodologies give to the cells of one table; a cell without one is left out.</summary>
    private async Task<IReadOnlyList<(Plan Plan, CellValueData Value, Calculations.ResultOrigin Origin)>> ResultsOfAsync(
        long documentId, List<Plan> plans, IReadOnlyList<CellRecord> stored, CancellationToken ct)
    {
        var asked = plans.FindAll(p => p.Column.DataType == CellDataType.Calculated);
        if (asked.Count == 0 || shownResults is null)
        {
            return [];
        }

        var first = asked[0];
        var columns = asked.Select(p => p.Column.Id).ToHashSet();
        var numbers = await shownResults.NumbersAsync(
            documentId, first.Instance.PeriodKey,
            [new Calculations.ShownTable(
                first.Instance, first.Table, asked.DistinctBy(p => p.RowId).ToDictionary(p => p.RowKey, p => p.RowId, StringComparer.Ordinal), stored)],
            _ => columns, ct).ConfigureAwait(false);
        return [.. asked
            .Select(p => (Plan: p, Number: numbers.Find(p.Instance.TableInstanceId, p.RowId, p.Column.Id)))
            .Where(x => x.Number is not null)
            .Select(x => (x.Plan, x.Number!.Value.Value, x.Number.Value.Origin))];
    }

    /// <summary>
    /// 409 when somebody stored other parts than the ones the user saw; it names every such cell. The rule is the one of a
    /// cell of another month (<c>PatchCellsHandler.EnsureOwnersHoldSeenValuesAsync</c>): parts that are stored already are
    /// no conflict, and a request that does not say what it showed is refused, or a page left open would go on overwriting.
    /// </summary>
    private static void EnsurePartsAsSeen(List<Plan> plans, List<IReadOnlyList<CellPermitPart>> storedParts)
    {
        var differing = plans.Zip(storedParts).Where(x => !CellPartsSeen.Same(x.First.Parts, x.Second)).ToList();
        var unseen = differing.Count(x => x.First.ExpectedParts is null);
        if (unseen > 0)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.CellConflict,
                $"Month parts without the values the user saw: {unseen}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0409.reloadPage",
                    ["count"] = unseen.ToString(CultureInfo.InvariantCulture),
                });
        }

        var changed = differing.Where(x => !CellPartsSeen.Same(x.First.ExpectedParts!, x.Second)).ToList();
        if (changed.Count > 0)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.CellConflict,
                $"Month parts changed since the user saw them: {changed.Count}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0409.batchStale",
                    ["rowCount"] = changed.Select(x => (x.First.Instance.TableInstanceId, x.First.RowKey)).Distinct().Count()
                        .ToString(CultureInfo.InvariantCulture),
                    // Two sets of parts are not one value: the conflict names the cell and its parts.
                    ["conflicts"] = changed
                        .Select(x => new CellConflictDto(
                            x.First.RowKey, x.First.Column.Code, null, null, null, null, null, x.First.BaseVersion, CellPartsSeen.Values(x.Second)))
                        .ToList(),
                });
        }
    }

    /// <summary>A part that is not stored equals a part without a value: the dialog shows both as an empty field.</summary>
    private static BusinessRuleException PartsInvalid(string why)
        => new(
            ErrorCodes.RequestInvalid,
            why,
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.permitSplitInvalid" });

    private sealed record PartSpan(long EntryId, string PermitCode, DateOnly DayFrom, DateOnly DayTo);

    private sealed record Plan(
        TableInstanceRef Instance, Domain.Entities.Configuration.TableDef Table, Domain.Entities.Configuration.ColumnDef Column,
        string RowKey, string BaseVersion, PermitSplitUnit Unit, IReadOnlyList<PartSpan> Spans, IReadOnlyList<decimal?> Parts,
        decimal? Total, IReadOnlyList<int> SegmentIds, int? PermitColumnId, int? HeaderFieldId)
    {
        /// <summary>✎ B79 (Q9): дозволене рішення про комірку — річне повторюється під замками аркушів року.</summary>
        public EditDecision Decision { get; init; }

        /// <summary>F200: the number is calculated: only its parts are stored.</summary>
        public bool IsCalculated { get; init; }

        /// <summary>The row in the table instance.</summary>
        public long RowId { get; init; }

        /// <summary>The sum of the parts replaces the value of the cell: never that of a calculated number.</summary>
        public bool WritesTotal => Total is not null && !IsCalculated;

        /// <summary>
        /// ✎ B2 (L5): Id таблиці й колонки дозволу, під якими лежать сегменти рядка (версія сегментів); <c>null</c> — поділ
        /// за історією шапки.
        /// </summary>
        public RowSegmentTarget? SegmentTarget { get; init; }

        /// <summary>The month value the user saw; it goes on with the total.</summary>
        public ExpectedCellValue? Expected { get; init; }

        /// <summary>The parts the user saw; <c>null</c> — the client did not say.</summary>
        public IReadOnlyList<decimal?>? ExpectedParts { get; init; }
    }
}
