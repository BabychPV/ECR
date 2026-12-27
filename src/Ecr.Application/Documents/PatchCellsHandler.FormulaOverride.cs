using Ecr.Application.Documents.CellSources;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Documents.FormulaOverride;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ D-461: «ручне значення замість формули» на шляху запису — і поштучному (<c>PATCH …/cells</c>), і книжковому
/// (імпорт Excel). Рішення людини 30.10.
/// </summary>
/// <remarks>
/// ⚠ Що вирішує ДОСТУП (<c>EditRules.CanEdit</c>, <see cref="EditDecision.ViaFormulaOverride"/>): комірку формули можна
/// писати лише з правом <c>Document.OverrideFormula</c> і коли формула дозволяє (або комірка вже ручна); решта правил
/// (період, стан аркуша, гранти, Deny, архів, симуляція) — без змін. Що вирішує ЦЕЙ файл:
/// <list type="bullet">
/// <item>нове ручне значення — лише коли формула ЗАРАЗ дозволяє (вимкнений прапорець лишає наявні значення, але нових
/// не пускає) і з причиною (обрізана, ≤ <see cref="CellFormulaOverride.MaxReasonLength"/>, без керівних символів,
/// окрім переносу рядка) — інакше <c>422 ECR-CELL-0422</c> (<c>overrideReasonRequired</c>);</item>
/// <item>видалення значення (чи «явна порожнеча») в ручній комірці — ПОВЕРНЕННЯ формули: значення й позначка
/// знімаються, перерахунок рахує комірку знову. Окремого стану «ручна порожнеча» немає. Видалення в комірці формули
/// без ручного значення — нічого (обчислене не стирається);</item>
/// <item>позначки <c>doc.CellFormulaOverride</c> пишуться в ТІЙ САМІЙ транзакції, що значення й журнал
/// (<c>Origin = FormulaOverride</c> + <c>Reason</c> / <c>FormulaRestored</c>).</item>
/// </list>
/// ⛔ Причина — лише в журналі й позначці; у тексти відмов вона не потрапляє (нерозкриття, <c>DenyLeakGuardTests</c>).
/// <para>
/// ✎ D-603 (крок 5): комірка, прив'язана до PI (<c>ext.CellSourceBinding</c>), — ТОЙ САМИЙ механізм: ручне значення
/// (причина обов'язкова, право те саме) ставить позначку з <c>SourceKind = Pi</c> і <c>BindingId</c>, журнал —
/// <c>SourceOverride</c>; дозвіл — прапорець ПРИВ'ЯЗКИ, перечитаний під спільним замком її рядка в команді позначок.
/// Видалення = повернення до PI: позначка знімається, і в тій самій транзакції в комірку лягає останнє значення PI
/// (<c>ext.CellSourceValue</c>, рядок значення — під <c>UPDLOCK</c> до коміту); значення ще немає — комірка порожня.
/// Журнал — <c>SourceRestored</c> (НЕ людина: наступна згортка має право оновити число).
/// </para>
/// </remarks>
public sealed partial class PatchCellsHandler
{
    /// <summary>Причина, з якою імпорт Excel ставить ручне значення замість формули (D-461, без запиту людини).</summary>
    public const string ExcelImportOverrideReason = "Excel import";

    /// <summary>План ручних значень батчу (ключ — <c>(RowKey, ColumnDefId)</c>, стабільний і для нових рядків).</summary>
    private sealed class FormulaOverridePlan
    {
        /// <summary>Нові/змінені ручні значення → причина.</summary>
        public Dictionary<(string RowKey, int ColumnDefId), string> Reasons { get; } = [];

        /// <summary>Комірки, що повертаються до формули (позначка є, значення знімається).</summary>
        public HashSet<(string RowKey, int ColumnDefId)> Restores { get; } = [];

        /// <summary>P61: cells of <see cref="Restores"/> whose formula is gone: nothing comes in the place of the number, so the journal has an ordinary entry.</summary>
        public HashSet<(string RowKey, int ColumnDefId)> Cleared { get; } = [];

        /// <summary>✎ D-603: нові/змінені ручні значення замість PI → прив'язка (позначка з <c>SourceKind = Pi</c>).</summary>
        public Dictionary<(string RowKey, int ColumnDefId), int> SourceBindings { get; } = [];

        /// <summary>
        /// ✎ D-603: комірки з <see cref="Restores"/>, що повертаються до PI → прив'язка. Значення PI лягає в комірку
        /// (upsert) або, коли його ще немає, комірка видаляється.
        /// </summary>
        public Dictionary<(string RowKey, int ColumnDefId), int> SourceRestores { get; } = [];

        /// <summary>Bindings of <see cref="SourceRestores"/> and the period that keeps their cell: their value of PI lies there too.</summary>
        public Dictionary<int, int> RestorePeriods { get; } = [];

        public bool IsEmpty => Reasons.Count == 0 && Restores.Count == 0;
    }

    /// <summary>Позначає комірку батчу, писати яку дозволено саме як ручне значення замість формули.</summary>
    private static void NoteFormulaOverride(RequestContext context, EditDecision decision, string rowKey, int columnDefId)
    {
        if (decision.IsAllowed && decision.ViaFormulaOverride)
        {
            context.OverrideCells.Add((rowKey, columnDefId));
        }
    }

    /// <summary>
    /// Розкладає комірки формул батчу на «ручне значення» і «повернути формулу»; повертає зміни без no-op видалень.
    /// </summary>
    /// <remarks>
    /// ⚠ Один запит позначок на батч і лише коли в батчі Є видалення в комірках формул (решта — нуль звернень).
    /// </remarks>
    private async Task<CellChangeLists> PlanFormulaOverridesAsync(
        PatchCellsRequest request, RequestContext context, CellChangeLists planned, CancellationToken ct)
    {
        context.OverridePlan = null;
        if (context.OverrideCells.Count == 0)
        {
            return planned;
        }

        var policy = FormulaOverridePolicy.For(context.Table);
        var plan = new FormulaOverridePlan();
        var reasons = RequestedReasons(request, context);

        // ✎ D-603: прив'язки таблиці до PI — з кешу похідних версії (зазвичай нуль звернень).
        var sources = await SourceBindingsAsync(context, ct).ConfigureAwait(false);

        var routedTable = monthRouter is { Enabled: true } && monthRouter.AppliesToTable(context.Table);

        var upserts = new List<CellRecord>(planned.Upserts.Count);
        var deletes = new List<CellAddress>(planned.Deletes.Count);
        var restoreCandidates = new List<(CellAddress Address, (string RowKey, int ColumnDefId) Key)>();

        foreach (var upsert in planned.Upserts)
        {
            var key = KeyOf(planned, upsert.Address);
            if (key is not { } cell || !context.OverrideCells.Contains(cell))
            {
                upserts.Add(upsert);
                continue;
            }

            var column = context.Snapshot.ColumnsById[upsert.Address.ColumnDefId];
            RefuseRoutedInput(routedTable, column, sources.ContainsKey(cell));

            if (upsert.Value.IsEmpty)
            {
                // Окремого стану «ручна порожнеча» немає (рішення людини): порожнеча = повернути формулу.
                restoreCandidates.Add((upsert.Address, cell));
                continue;
            }

            // ⛔ Вимкнений прапорець: наявне ручне значення лишається (його можна повернути), нового — не можна.
            // ✎ D-603: для комірки, прив'язаної до PI, — прапорець прив'язки.
            var binding = sources.GetValueOrDefault(cell);
            if (!(binding is null ? policy.TakesTyped(cell.RowKey, column) : binding.AllowManualOverride))
            {
                throw CalculatedCellRefusal();
            }

            if (binding is not null)
            {
                plan.SourceBindings[cell] = binding.Id;
            }

            try
            {
                plan.Reasons[cell] = ValidReason(reasons.GetValueOrDefault(cell), cell.RowKey, column.Code, column.HeaderL10n);
            }
            catch (BusinessRuleException refusal)
            {
                // ✎ integ-row-label-messages: рядок названо номером і підписом, не службовим ключем.
                var named = NameRows(refusal, context.RowIds, context.Table.Rows, currentUser.Language);
                if (ReferenceEquals(named, refusal))
                {
                    throw;
                }

                throw named;
            }
            upserts.Add(upsert with { Value = upsert.Value with { IsCalculated = false } });
        }

        foreach (var delete in planned.Deletes)
        {
            var key = KeyOf(planned, delete);
            if (key is { } cell && context.OverrideCells.Contains(cell))
            {
                RefuseRoutedInput(routedTable, context.Snapshot.ColumnsById[delete.ColumnDefId], sources.ContainsKey(cell));
                restoreCandidates.Add((delete, cell));
                continue;
            }

            deletes.Add(delete);
        }

        if (restoreCandidates.Count > 0)
        {
            // The mark lies where the value does: a cell of another month at its owner's address. New rows (temporary
            // addresses) have no marks of their own, but the owner of their column may have one.
            var markAt = await MarkAddressesAsync(context, planned, restoreCandidates.ConvertAll(c => c.Address), ct)
                .ConfigureAwait(false);
            var existing = formulaOverrides is null || markAt.Count == 0
                ? new Dictionary<CellAddress, CellFormulaOverride>()
                : await formulaOverrides.ReadAsync([.. markAt.Values.Distinct()], ct).ConfigureAwait(false);

            List<(CellAddress Address, int BindingId)>? piRestores = null;
            foreach (var (address, cell) in restoreCandidates)
            {
                if (markAt.TryGetValue(address, out var at) && existing.TryGetValue(at, out var mark))
                {
                    plan.Restores.Add(cell);
                    if (!sources.ContainsKey(cell) && policy.HasLostFormula(cell.RowKey, context.Snapshot.ColumnsById[address.ColumnDefId]))
                    {
                        plan.Cleared.Add(cell);
                        deletes.Add(address);
                        continue;
                    }

                    if (mark.SourceKind == CellOverrideSourceKind.Pi && mark.BindingId is { } bindingId)
                    {
                        // ✎ D-603: повернення до PI — значення PI, а не перерахунок (нижче).
                        plan.SourceRestores[cell] = bindingId;
                        plan.RestorePeriods[bindingId] = at.PeriodKey.Value;
                        (piRestores ??= []).Add((address, bindingId));
                        continue;
                    }

                    deletes.Add(address);
                }

                // Інакше — no-op: обчислене значення не стирається.
            }

            if (piRestores is not null)
            {
                await PlanSourceRestoresAsync(context, plan, piRestores, upserts, deletes, ct).ConfigureAwait(false);
            }
        }

        context.OverridePlan = plan.IsEmpty ? null : plan;
        return planned with { Upserts = upserts, Deletes = deletes };
    }

    /// <summary>
    /// Where the marks of the given cells lie: at the owner's address for a cell of another month (one read of the year's
    /// instances and one per owner month, only when such a cell is there), at the cell itself otherwise. A cell that has no
    /// row to be kept in is left out: it has no mark.
    /// </summary>
    private async Task<Dictionary<CellAddress, CellAddress>> MarkAddressesAsync(
        RequestContext context, CellChangeLists planned, List<CellAddress> cells, CancellationToken ct)
    {
        var plan = await PlanOwnerBaselineAsync(
                [(context, planned, [.. cells.Select(c => c.ColumnDefId).Distinct()])], ct)
            .ConfigureAwait(false);
        var ownerOf = plan?.OwnerToLogical.ToDictionary(p => p.Value, p => p.Key) ?? [];

        var result = new Dictionary<CellAddress, CellAddress>();
        foreach (var cell in cells.Distinct())
        {
            if (ownerOf.TryGetValue(cell, out var owner))
            {
                result[cell] = owner;
            }
            else if (plan?.Shadowed.Contains(cell) != true && !IsPlaceholder(cell.TableRowId))
            {
                result[cell] = cell;
            }
        }

        return result;
    }

    /// <summary>✎ D-603: діючі прив'язки таблиці батчу до PI; порожньо — немає (чи сховища немає в тестах).</summary>
    private async Task<IReadOnlyDictionary<(string RowKey, int ColumnDefId), CellSourceBindingFact>> SourceBindingsAsync(
        RequestContext context, CancellationToken ct)
    {
        if (cellSources is null)
        {
            return new Dictionary<(string, int), CellSourceBindingFact>();
        }

        var set = await cellSources.ForVersionAsync(context.Snapshot.TemplateVersionId, ct).ConfigureAwait(false);
        return set.ForTable(context.Table.Id);
    }

    /// <summary>
    /// ✎ D-603: повернення до PI в плані — останнє значення PI (один запит на батч) стає записом комірки, а якщо значення
    /// ще немає — видаленням. Під замком транзакції значення перечитується (<see cref="ReconcileSourceRestoresAsync"/>).
    /// </summary>
    private async Task PlanSourceRestoresAsync(
        RequestContext context,
        FormulaOverridePlan plan,
        List<(CellAddress Address, int BindingId)> restores,
        List<CellRecord> upserts,
        List<CellAddress> deletes,
        CancellationToken ct)
    {
        var values = cellSources is null
            ? new Dictionary<int, CellSourceValueFact>()
            : OfAnotherMonth(context, plan)
                ? await cellSources
                    .ReadRoutedValuesAsync(context.Instance.DocumentId, context.Table.Id, plan.RestorePeriods, ct)
                    .ConfigureAwait(false)
                : await cellSources
                    .ReadValuesAsync(context.Instance.TableInstanceId, context.PeriodKey.Value, ct)
                    .ConfigureAwait(false);

        foreach (var (address, bindingId) in restores)
        {
            if (values.TryGetValue(bindingId, out var stored) && stored.Value is { } value)
            {
                upserts.Add(new CellRecord(address, context.Table.Id, SourceValue(value)));
            }
            else
            {
                deletes.Add(address);
            }
        }
    }

    /// <summary>A cell that goes back to PI is kept in another month (never in a copy of a sheet: a copy is not routed).</summary>
    private static bool OfAnotherMonth(RequestContext context, FormulaOverridePlan plan)
        => plan.RestorePeriods.Values.Any(p => p != context.PeriodKey.Value);

    /// <summary>Значення PI як введене значення комірки (не обчислене формулою).</summary>
    /// <remarks>
    /// ⛔ <c>ext.CellSourceValue.Value</c> is <c>decimal(34,16)</c>: the stored value carries 16 digits of scale (650 →
    /// 650.0000000000000000, 19 digits), and the column precision check (<c>ColumnDef.FitsPrecision</c>, 18 digits) rejected
    /// "Restore value from PI" with 422 validationBlocked (e2e AC-3, CI 50485335235). Trailing zeros are not significant:
    /// the value is normalized without loss (the number stays the same).
    /// </remarks>
    internal static CellValueData SourceValue(decimal value)
        => new() { ValueNumeric = value / 1.000000000000000000000000000000000m, IsCalculated = false };

    /// <summary>
    /// ✎ D-603: у ПОТОЧНІЙ транзакції — значення PI повернених комірок перечитуються під <c>UPDLOCK, HOLDLOCK</c> і
    /// звіряються з планом НА МІСЦІ (ті самі списки йдуть у запис комірок і журнал): згортка, що встигла оновити
    /// значення між планом і замком, не лишає в комірці старого числа, а пізніша — чекає на коміт і пише сама.
    /// </summary>
    private async Task ReconcileSourceRestoresAsync(RequestContext context, CellChangeLists applied, CancellationToken ct)
    {
        if (context.OverridePlan is not { SourceRestores.Count: > 0 } plan || cellSources is null)
        {
            return;
        }

        var locked = OfAnotherMonth(context, plan)
            ? await cellSources
                .LockRoutedValuesAsync(context.Instance.DocumentId, context.Table.Id, plan.RestorePeriods, ct)
                .ConfigureAwait(false)
            : await cellSources
                .LockValuesAsync(
                    context.Instance.TableInstanceId, context.PeriodKey.Value, [.. plan.SourceRestores.Values.Distinct()], ct)
                .ConfigureAwait(false);

        for (var i = applied.Upserts.Count - 1; i >= 0; i--)
        {
            var upsert = applied.Upserts[i];
            if (KeyOf(applied, upsert.Address) is not { } key || !plan.SourceRestores.TryGetValue(key, out var bindingId))
            {
                continue;
            }

            if (locked.GetValueOrDefault(bindingId) is { } value)
            {
                applied.Upserts[i] = upsert with { Value = SourceValue(value) };
            }
            else
            {
                applied.Upserts.RemoveAt(i);
                applied.Deletes.Add(upsert.Address);
            }
        }

        for (var i = applied.Deletes.Count - 1; i >= 0; i--)
        {
            var delete = applied.Deletes[i];
            if (KeyOf(applied, delete) is { } key
                && plan.SourceRestores.TryGetValue(key, out var bindingId)
                && locked.GetValueOrDefault(bindingId) is { } value
                && !applied.Upserts.Any(u => u.Address == delete))
            {
                applied.Deletes.RemoveAt(i);
                applied.Upserts.Add(new CellRecord(delete, context.Table.Id, SourceValue(value)));
            }
        }
    }

    /// <summary>Причини з тіла запиту: <c>(RowKey, ColumnDefId)</c> → сира причина.</summary>
    private static Dictionary<(string RowKey, int ColumnDefId), string?> RequestedReasons(
        PatchCellsRequest request, RequestContext context)
    {
        var result = new Dictionary<(string, int), string?>();
        foreach (var row in request.Rows)
        {
            foreach (var cell in row.Cells)
            {
                if (cell.OverrideReason is not null && context.Columns.TryGetValue(cell.ColumnCode, out var columnId))
                {
                    result[(row.RowKey, columnId)] = cell.OverrideReason;
                }
            }
        }

        return result;
    }

    private static (string RowKey, int ColumnDefId)? KeyOf(CellChangeLists changes, CellAddress address)
        => changes.RowKeyById.TryGetValue(address.TableRowId, out var rowKey) ? (rowKey, address.ColumnDefId) : null;

    /// <summary>
    /// Q-17: комірочна формула в колонці вводу з іншим власником (місяць/якір) — ручне значення не підтримується:
    /// значення жило б в екземплярі власника, а позначка — в екземплярі перегляду.
    /// A cell bound to PI is allowed: its mark and its value of PI lie with the number, in the month that owns the cell.
    /// </summary>
    private static void RefuseRoutedInput(bool routedTable, ColumnDef column, bool boundToPi)
    {
        if (routedTable && !column.IsComputed && !boundToPi)
        {
            throw CalculatedCellRefusal();
        }
    }

    /// <summary>Та сама відмова, що й на комірку формули без права (<c>deniedCells</c>, <c>CalculatedCell</c>).</summary>
    private static AccessDeniedException CalculatedCellRefusal()
        => new(
            "ECR-ACCS-0403",
            $"Заборонених комірок у батчі: 1. Причина першої: {EditDenyReason.CalculatedCell}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.deniedCells",
                ["deniedCount"] = "1",
                ["reason"] = EditDenyReason.CalculatedCell.ToString(),
            });

    /// <summary>
    /// Причина ручного значення: обрізана, непорожня, ≤ <see cref="CellFormulaOverride.MaxReasonLength"/>, без
    /// керівних символів, крім переносу рядка (<c>\r\n</c> зводиться до <c>\n</c>).
    /// </summary>
    /// <exception cref="BusinessRuleException"><c>422 ECR-CELL-0422</c> (<c>overrideReasonRequired</c>).</exception>
    internal static string ValidReason(string? raw, string rowKey, string columnCode, LocalizedText? columnName = null)
    {
        var reason = raw?.Replace("\r\n", "\n", StringComparison.Ordinal).Trim() ?? string.Empty;

        if (reason.Length == 0
            || reason.Length > CellFormulaOverride.MaxReasonLength
            || reason.Any(c => char.IsControl(c) && c != '\n'))
        {
            // ⛔ Саму причину в текст відмови не повертаємо — лише межу й адресу.
            throw new BusinessRuleException(
                "ECR-CELL-0422",
                $"Ручне значення замість формули потребує причини до {CellFormulaOverride.MaxReasonLength} символів.",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["messageKey"] = "err.ECR-CELL-0422.overrideReasonRequired",
                    ["max"] = CellFormulaOverride.MaxReasonLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["columnCode"] = columnCode,
                    ["columnName"] = columnName,
                    ["rowKey"] = rowKey,
                });
        }

        return reason;
    }

    /// <summary>
    /// ✎ D-461 (P1 06.11): текстове ручне значення — лише замість ТЕКСТОВОГО результату; текст замість числового —
    /// та сама відмова «очікує число», що й без ручного значення.
    /// </summary>
    /// <remarks>
    /// ✎ P3 06.11 (Аудит-2): тип — з ВИРАЗУ формули (<see cref="FormulaResultKinds"/>), а не з наявного значення: порожня
    /// комірка числової формули типу не казала, і текст приймався. Наявне значення лишається запасним шляхом лише тоді,
    /// коли тип статично невідомий (посилання на іншу формулу). Розбір — раз на формулу батчу, лише для текстових
    /// ручних значень (число — нуль роботи).
    /// </remarks>
    private async Task EnsureManualTextMatchesFormulaAsync(
        RequestContext context, CellChangeLists changes, IReadOnlyDictionary<CellAddress, CellValueData> previous,
        CancellationToken ct)
    {
        if (context.OverridePlan is null)
        {
            return;
        }

        var policy = FormulaOverridePolicy.For(context.Table);
        var kinds = new Dictionary<int, FormulaResultKind>();

        foreach (var upsert in changes.Upserts)
        {
            if (upsert.Value.ValueString is not { } text
                || !IsManualOverride(context, changes, upsert.Address)
                || KeyOf(changes, upsert.Address) is not { } key)
            {
                continue;
            }

            var column = context.Snapshot.ColumnsById[upsert.Address.ColumnDefId];
            var kind = FormulaResultKind.Unknown;
            if (policy.FormulaOf(key.RowKey, column) is { } formula)
            {
                if (!kinds.TryGetValue(formula.Id, out kind))
                {
                    kind = await FormulaResultKinds.OfAsync(formula, context.Table, registries, ct).ConfigureAwait(false);
                    kinds[formula.Id] = kind;
                }
            }

            var numeric = kind switch
            {
                FormulaResultKind.Number => true,
                FormulaResultKind.Text => false,
                _ => previous.TryGetValue(upsert.Address, out var stored) && stored.ValueNumeric is not null,
            };

            if (numeric)
            {
                throw CellValueReader.ExpectsNumber(column, text);
            }
        }
    }

    /// <summary>Чи комірка — нове ручне значення цього батчу (для структурної перевірки значення).</summary>
    private static bool IsManualOverride(RequestContext context, CellChangeLists changes, CellAddress address)
        => context.OverridePlan is { } plan
           && KeyOf(changes, address) is { } key
           && plan.Reasons.ContainsKey(key);

    /// <summary>
    /// Sets and clears the marks (<c>doc.CellFormulaOverride</c>) in the current transaction, at the addresses the VALUES are
    /// written to.
    /// </summary>
    /// <remarks>
    /// ⛔ After the routing (<see cref="RouteForeignOwnersAsync"/>), never before it: the value of a cell of another month goes
    /// to the instance of that month, and so must its mark. The recalculation of the owner's month looks for marks in its own
    /// instance; a mark left at the opened month is not found, and the job wrote the computed number over the manual one.
    /// </remarks>
    private async Task ApplyFormulaOverrideMarksAsync(
        RequestContext context, CellChangeLists written, RoutedWrite? routed, DateTime now, CancellationToken ct)
    {
        if (context.OverridePlan is not { } plan || formulaOverrides is null)
        {
            return;
        }

        var applied = routed?.Physical ?? written;
        long InstanceOf(CellAddress address)
            => routed is not null && address.PeriodKey != context.PeriodKey
                ? routed.OwnerInstances[address.PeriodKey.Value]
                : context.Instance.TableInstanceId;

        var marks = new List<CellFormulaOverride>();
        foreach (var upsert in applied.Upserts)
        {
            if (KeyOf(applied, upsert.Address) is { } key && plan.Reasons.TryGetValue(key, out var reason))
            {
                // ✎ D-603: ручне значення замість PI — позначка з видом джерела й прив'язкою; дозвіл прив'язки сховище
                // перечитує під спільним замком її рядка в команді постановки.
                marks.Add(plan.SourceBindings.TryGetValue(key, out var bindingId)
                    ? CellFormulaOverride.ReplacingPi(
                        upsert.Address, InstanceOf(upsert.Address), bindingId, reason, context.UserId, now)
                    : new CellFormulaOverride(
                        upsert.Address, InstanceOf(upsert.Address), reason, context.UserId, now));
            }
        }

        // ✎ D-603: повернення до PI в плані — запис значення PI (upsert), а не видалення.
        var removals = applied.Deletes
            .Concat(applied.Upserts.Select(u => u.Address))
            .Where(a => KeyOf(applied, a) is { } key && plan.Restores.Contains(key))
            .Distinct()
            .ToList();

        // ✎ Аудит 31.10 (F3): прапорець формули — з БАЗИ під спільним замком рядка формули в ТІЙ САМІЙ команді, що
        // ставить позначки, а не лише за знімком із кешу процесу (до 5 с застарілим): вимкнення, що закомітилось після
        // знімка цієї правки, або дочекається її коміту, або відмовить їй — нова позначка після «вимкнено» не ляже.
        IReadOnlyCollection<int>? allowing = null;
        if (marks.Count > 0)
        {
            var policy = FormulaOverridePolicy.For(context.Table);
            var ids = new HashSet<int>();
            foreach (var mark in marks.Where(m => m.SourceKind == CellOverrideSourceKind.Formula))
            {
                if (KeyOf(applied, mark.Address) is { } key
                    && policy.FormulaOf(key.RowKey, context.Snapshot.ColumnsById[key.ColumnDefId]) is { } formula)
                {
                    ids.Add(formula.Id);
                }
            }

            allowing = ids;
        }

        if (!await formulaOverrides.ApplyAsync(marks, removals, ct, allowing).ConfigureAwait(false))
        {
            throw CalculatedCellRefusal();
        }

        // With cells of other months the lists were corrected before they were laid out by months (`RouteForeignOwnersAsync`).
        if (routed is null)
        {
            await ReconcileSourceRestoresAsync(context, written, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Причини ручних значень за адресами застосованих змін — для журналу.</summary>
    /// <remarks>
    /// ✎ D-603: <c>Sourced</c> — адреси, де обчислене значення — з PI (ручне значення замість PI чи повернення до PI):
    /// журнал пише <c>SourceOverride</c>/<c>SourceRestored</c> замість <c>FormulaOverride</c>/<c>FormulaRestored</c>.
    /// </remarks>
    private static (Dictionary<CellAddress, string>? Reasons, HashSet<CellAddress>? Restored, HashSet<CellAddress>? Sourced)
        AuditOverrides(RequestContext context, CellChangeLists applied)
    {
        if (context.OverridePlan is not { } plan)
        {
            return (null, null, null);
        }

        var reasons = new Dictionary<CellAddress, string>();
        foreach (var upsert in applied.Upserts)
        {
            if (KeyOf(applied, upsert.Address) is { } key && plan.Reasons.TryGetValue(key, out var reason))
            {
                reasons[upsert.Address] = reason;
            }
        }

        var restored = applied.Deletes
            .Concat(applied.Upserts.Select(u => u.Address))
            .Where(a => KeyOf(applied, a) is { } key && plan.Restores.Contains(key) && !plan.Cleared.Contains(key))
            .ToHashSet();

        HashSet<CellAddress>? sourced = null;
        if (plan.SourceBindings.Count > 0 || plan.SourceRestores.Count > 0)
        {
            sourced = applied.Deletes
                .Concat(applied.Upserts.Select(u => u.Address))
                .Where(a => KeyOf(applied, a) is { } key
                            && (plan.SourceBindings.ContainsKey(key) || plan.SourceRestores.ContainsKey(key)))
                .ToHashSet();
        }

        return (reasons, restored, sourced);
    }
}
