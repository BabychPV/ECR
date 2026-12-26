// src/Ecr.Application/Documents/RequiredInputs/RequiredInputsScanner.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.RequiredInputs;

/// <summary>
/// ✎ D-577 (L6, Q6): незаповнені обов'язкові входи методологій по ВСІХ рядках екземпляра таблиці — той самий обчислювач,
/// що ворота запису (<see cref="MethodologyRequiredInputs"/>), над уже прочитаним зрізом.
/// </summary>
/// <remarks>
/// ⛔ BUG-9 (UX-огляд): вимогу перевіряв лише PATCH і лише для рядка, який правили. Рядок, якого не торкались, проходив
/// подання мовчки, а позначка «!» зникала після перезавантаження. Тепер перелік є одразу при відкритті
/// (<c>GET …/tables/{id}/required-inputs</c>), а подання (Q6, рішення людини 26.11) блокується порожнім входом рівня Block.
/// <para>
/// ⚠ Ціна (Land — до 174 тис. рядків документа): план (методології таблиці) — ≤ 6 звернень на ТАБЛИЦЮ незалежно від рядків
/// і жодного, якщо до таблиці не прив'язано методології з вимогами; оцінка — у пам'яті, лінійно від комірок зрізу (один
/// прохід групування). Зріз читає викликач ОДНИМ запитом (як сітка й подання).
/// </para>
/// <para>
/// ⚠ Які рядки (Q4, рішення людини 26.11): рядок, де введено хоч одне значення, або наперед заданий рядок шаблону
/// (<see cref="TableDef.Rows"/>); порожні «запасні» динамічні рядки — без позначок і не блокують подання.
/// </para>
/// </remarks>
public sealed class RequiredInputsScanner(
    IMethodologyStore methodologies,
    IPeriodStore periods,
    IColumnPathMapper? columnMapper = null,
    IRowExclusion? rowExclusion = null)
{
    /// <summary>Чинні методології таблиці з вимогами на період документа; <c>null</c> — перевіряти нічого (зріз не потрібен).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період екземпляра.</param>
    /// <param name="templateVersionId">Версія шаблону екземпляра.</param>
    /// <param name="table">Таблиця версії екземпляра (виведені вимоги — за кодами її колонок, D-578).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="snapshot">✎ A6b: знімок версії (псевдоніми місячних входів річної розкладки); <c>null</c> — лише суфікс <c>_Mnn</c>.</param>
    /// <param name="sheetCopyId">Sheet copy of the instance: it has an approval of its own (R4).</param>
    public async Task<RequiredInputPlan?> PlanAsync(
        long documentId, int periodKey, int templateVersionId, TableDef table, CancellationToken ct,
        TemplateVersionSnapshot? snapshot = null, long? sheetCopyId = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        var ofMonth = await ResultBindings
            .ReadWithoutVersionsAsync(methodologies, documentId, [periodKey], [table.Id], ct).ConfigureAwait(false);
        var methodologyIds = ofMonth is null
            ? await methodologies.GetMethodologyIdsBoundToTableAsync(table.Id, ct).ConfigureAwait(false)
            : ofMonth.MethodologiesOf(periodKey, sheetCopyId, table.Id);
        if (methodologyIds.Count == 0)
        {
            return null;
        }

        var bounds = await periods.FindPeriodBoundsAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (bounds is null)
        {
            return null;
        }

        var applicable = await new MethodologyRequiredInputs(methodologies, columnMapper, rowExclusion)
            .ResolveAsync(methodologyIds, bounds.PeriodEnd, templateVersionId, table.Id, ct, derivedFor: table, derivedMonth: MonthOf(periodKey), snapshot: snapshot)
            .ConfigureAwait(false);
        var plan = new RequiredInputPlan(
            applicable, MethodologyRequiredInputs.ColumnIds(applicable), await StatusRuleAsync(templateVersionId, table.Id, ct).ConfigureAwait(false));
        return plan.IsEmpty ? null : plan;
    }

    /// <summary>✎ R3 F2 (AC-6): правило таблиці, лише якщо статус обов'язковий (інакше плану воно не потрібне).</summary>
    private async Task<TableRowExclusionRule?> StatusRuleAsync(int templateVersionId, int tableDefId, CancellationToken ct)
        => rowExclusion is null
            ? null
            : await rowExclusion.TableRuleAsync(templateVersionId, tableDefId, ct).ConfigureAwait(false) is { StatusRequired: true } rule
                ? rule
                : null;

    /// <summary>
    /// ✎ Огляд M1: плани для КІЛЬКОХ таблиць (аркуш на поданні, документ на «Перевірити») — прив'язки одним зверненням, межі
    /// періоду один раз, читання методологій спільні для таблиць з тими самими методологіями (пам'ять на це звернення).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="templateVersionId">Версія шаблону екземплярів.</param>
    /// <param name="tables">Tables with their sheet copy (<c>null</c> - the original): each has an approval of its own (R4).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>План за таблицею й копією аркуша лише там, де є що перевіряти.</returns>
    /// <param name="snapshot">✎ A6b: знімок версії (псевдоніми місячних входів); <c>null</c> — лише суфікс <c>_Mnn</c>.</param>
    public async Task<IReadOnlyDictionary<(int TableDefId, long? SheetCopyId), RequiredInputPlan>> PlanManyAsync(
        long documentId, int periodKey, int templateVersionId, IReadOnlyCollection<(TableDef Table, long? SheetCopyId)> tables, CancellationToken ct,
        TemplateVersionSnapshot? snapshot = null)
    {
        ArgumentNullException.ThrowIfNull(tables);
        var result = new Dictionary<(int TableDefId, long? SheetCopyId), RequiredInputPlan>();
        if (tables.Count == 0)
        {
            return result;
        }

        // R4: a sheet approved in this month is asked about the inputs of the methodologies it was approved with.
        List<int> tableIds = [.. tables.Select(t => t.Table.Id).Distinct()];
        var ofMonth = await ResultBindings
            .ReadWithoutVersionsAsync(methodologies, documentId, [periodKey], tableIds, ct).ConfigureAwait(false);
        var present = ofMonth is null
            ? await methodologies.GetMethodologyIdsBoundPerTableAsync(tableIds, ct).ConfigureAwait(false)
            : null;
        var bound = tables
            .DistinctBy(t => (t.Table.Id, t.SheetCopyId))
            .Select(t => (t.Table, t.SheetCopyId, MethodologyIds: ofMonth is null
                ? present!.GetValueOrDefault(t.Table.Id) ?? []
                : ofMonth.MethodologiesOf(periodKey, t.SheetCopyId, t.Table.Id)))
            .Where(t => t.MethodologyIds.Count > 0)
            .ToList();
        if (bound.Count == 0)
        {
            return result;
        }

        var bounds = await periods.FindPeriodBoundsAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (bounds is null)
        {
            return result;
        }

        var resolver = new MethodologyRequiredInputs(methodologies, columnMapper, rowExclusion) { Memo = [] };
        await resolver
            .PrefetchAsync(
                [.. bound.SelectMany(t => t.MethodologyIds).Distinct()], bounds.PeriodEnd, ct,
                // ✎ perf-missing-inputs-panel: переклад колонок і прапорці D-425 — теж одним зверненням на всі таблиці.
                templateVersionId, [.. bound.Select(t => t.Table.Id).Distinct()])
            .ConfigureAwait(false);
        var known = new Dictionary<(int TableDefId, string Methodologies), RequiredInputPlan>();
        foreach (var (table, sheetCopyId, methodologyIds) in bound)
        {
            // Copies with the same bindings share the plan of the original.
            var same = (table.Id, string.Join('.', methodologyIds));
            if (known.TryGetValue(same, out var shared))
            {
                if (!shared.IsEmpty)
                {
                    result[(table.Id, sheetCopyId)] = shared;
                }

                continue;
            }

            var applicable = await resolver
                .ResolveAsync(methodologyIds, bounds.PeriodEnd, templateVersionId, table.Id, ct, derivedFor: table, derivedMonth: MonthOf(periodKey), snapshot: snapshot)
                .ConfigureAwait(false);
            var plan = new RequiredInputPlan(
                applicable, MethodologyRequiredInputs.ColumnIds(applicable), await StatusRuleAsync(templateVersionId, table.Id, ct).ConfigureAwait(false));
            known[same] = plan;
            if (!plan.IsEmpty)
            {
                result[(table.Id, sheetCopyId)] = plan;
            }
        }

        return result;
    }

    /// <summary>
    /// ✎ A6b: місяць періоду (<c>yyyyMM</c> → 1..12) — та сама арифметика, що в причинах «Missing input»
    /// (<c>CalculationRejectionReasons</c>: <c>period % 100</c>); інакше <c>null</c>.
    /// </summary>
    internal static int? MonthOf(int periodKey) => periodKey % 100 is var m and >= 1 and <= 12 ? m : null;

    /// <summary>Незаповнені входи всіх рядків зрізу (порядок — рядки за <c>Id</c>, колонки — перша поява).</summary>
    /// <param name="plan">План (<see cref="PlanAsync"/>).</param>
    /// <param name="table">Таблиця.</param>
    /// <param name="columnsById">Колонки версії (заголовки для тексту).</param>
    /// <param name="cells">Зріз екземпляра (логічний — з колонками власників, як у сітці).</param>
    /// <param name="rowIds">Рядки екземпляра: ключ → <c>Id</c>.</param>
    /// <param name="language">Мова тексту.</param>
    /// <param name="notAsked">Columns added after the approval of the month (<c>LateColumnRule</c>): it is not asked for them.</param>
    /// <returns>Повідомлення <c>ECR-CALC-0437</c> з колонкою (вимога без колонки у версії — C1 — пропускається).</returns>
    public static List<Validation.ValidationMessage> Scan(
        RequiredInputPlan plan,
        TableDef table,
        IReadOnlyDictionary<int, ColumnDef> columnsById,
        IReadOnlyList<CellRecord> cells,
        IReadOnlyDictionary<string, long> rowIds,
        string? language,
        IReadOnlySet<int>? notAsked = null)
        => Scan(plan, table, columnsById, cells, rowIds, language, int.MaxValue, _ => true, out _, notAsked);

    /// <summary>
    /// ✎ Огляд H4: те саме зі стелею — у список потрапляє щонайбільше <paramref name="limit"/> повідомлень, що проходять
    /// <paramref name="include"/>, а <paramref name="total"/> рахує всі такі (подання й «Перевірити» не будують мегабайтних
    /// переліків під винятковим замком).
    /// </summary>
    public static List<Validation.ValidationMessage> Scan(
        RequiredInputPlan plan,
        TableDef table,
        IReadOnlyDictionary<int, ColumnDef> columnsById,
        IReadOnlyList<CellRecord> cells,
        IReadOnlyDictionary<string, long> rowIds,
        string? language,
        int limit,
        Func<Validation.ValidationMessage, bool> include,
        out int total,
        IReadOnlySet<int>? notAsked = null)
    {
        ArgumentNullException.ThrowIfNull(include);
        total = 0;
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(rowIds);

        var byRow = new Dictionary<long, Dictionary<int, CellValueData>>();
        var started = new HashSet<long>();
        foreach (var cell in cells)
        {
            var rowId = cell.Address.TableRowId;
            if (!byRow.TryGetValue(rowId, out var row))
            {
                byRow[rowId] = row = [];
            }

            row[cell.Address.ColumnDefId] = cell.Value;
            if (!cell.Value.IsEmptyOrBlank() && !cell.Value.IsCalculated)
            {
                started.Add(rowId);
            }
        }

        var silent = notAsked is not { Count: > 0 }
            ? []
            : table.Columns.Where(c => !c.IsDeleted && notAsked.Contains(c.Id)).Select(c => c.Code).ToHashSet(StringComparer.Ordinal);
        var predefined = table.Rows.Select(r => r.RowKeyValue).ToHashSet(StringComparer.Ordinal);

        // ✎ DOCUX (живий прохід 27.11): порожній ключ правил розпочатого рядка, якого не порахує жодна методологія, —
        // попередження (MethodologyRequiredInputs.RuleKeyWarnings). Лише поля вводу таблиці: обчислені, формульні й «лише для
        // читання» людина не заповнює.
        var formulaColumns = table.Formulas
            .Where(f => !f.IsDeleted && f.ColumnDefId is not null)
            .Select(f => f.ColumnDefId!.Value)
            .ToHashSet();
        var inputColumns = table.Columns
            .Where(c => !c.IsDeleted && !c.IsComputed && !c.IsReadOnly && !formulaColumns.Contains(c.Id))
            .Select(c => c.Id)
            .ToHashSet();
        Func<int, bool> ruleKeyInput = inputColumns.Contains;
        // Службові рядки шаблону (група, підсумок, примітка, заголовок) методологія не рахує — ключів правил вони не потребують.
        var serviceRows = table.Rows
            .Where(r => r.RowKind != Domain.Enums.RowKind.Item)
            .Select(r => r.RowKeyValue)
            .ToHashSet(StringComparer.Ordinal);
        var rendered = new Dictionary<(int Column, string Codes, bool Error, bool Blocks, LocalizedText? Hint), Validation.ValidationMessage>();
        var messages = new List<Validation.ValidationMessage>();
        var statusRule = plan.TableRule is { StatusRequired: true } r ? r : null;
        var dataColumns = statusRule is null ? [] : RowStatusRequirement.DataColumns(table, statusRule.StatusColumnDefId);
        var totals = Recalculation.FormulaOutputs.TotalsOfRows(table);
        foreach (var (rowKey, rowId) in rowIds.OrderBy(kv => kv.Value))
        {
            if (!started.Contains(rowId) && !predefined.Contains(rowKey))
            {
                continue;
            }

            var row = byRow.GetValueOrDefault(rowId);
            string? ValueOf(int columnId)
                => row is not null && row.TryGetValue(columnId, out var value) && !value.IsEmptyOrBlank()
                    ? MethodologyRequiredInputs.Text(value)
                    : null;

            // Як у воротах запису (C-5, B175): немає запису комірки — дефолт колонки заповнює вимогу; явна порожнеча — ні.
            bool IsFilled(int columnId)
                => ValueOf(columnId) is not null
                   || totals(rowKey, columnId)
                   || ((row is null || !row.ContainsKey(columnId))
                       && Recalculation.ColumnDefaultValues.HasEffectiveDefault(table, rowKey, columnId));

            var missing = MethodologyRequiredInputs.EvaluateRow(
                plan.Applicable, plan.ColumnIds, ValueOf, IsFilled, humanBatch: true,
                ruleKeyInput: started.Contains(rowId) && !serviceRows.Contains(rowKey) ? ruleKeyInput : null,
                rowKey: rowKey, isStored: columnId => row is not null && row.ContainsKey(columnId));

            // ✎ R3 F2 (AC-6): статус правила таблиці обов'язковий у рядку з ВВЕДЕНИМИ даними (обчислене не рахується).
            if (statusRule is not null
                && started.Contains(rowId)
                && RowStatusRequirement.IsMissing(
                    statusRule, table, rowKey, dataColumns,
                    c => row is not null && row.TryGetValue(c, out var v) && !v.IsEmptyOrBlank() && !v.IsCalculated,
                    ValueOf(statusRule.StatusColumnDefId),
                    row is not null && row.ContainsKey(statusRule.StatusColumnDefId)))
            {
                missing.StatusMissing = (statusRule.StatusColumnDefId, true);
            }

            foreach (var message in missing.Messages(table.Id, columnsById, rowKey, language, rendered))
            {
                if (message.ColumnCode is null || silent.Contains(message.ColumnCode) || !include(message))
                {
                    continue;
                }

                total++;
                if (messages.Count < limit)
                {
                    messages.Add(message);
                }
            }
        }

        return messages;
    }
}

/// <summary>Чинні методології таблиці з вимогами і колонки, які треба прочитати.</summary>
/// <param name="Applicable">Методології.</param>
/// <param name="ColumnIds">Колонки зіставлення правил і вимог.</param>
/// <param name="TableRule">✎ R3 F2 (AC-6): правило таблиці «Rows excluded when» з обов'язковим статусом; <c>null</c> — немає.</param>
public sealed record RequiredInputPlan(
    IReadOnlyList<ApplicableMethodology> Applicable, IReadOnlyList<int> ColumnIds, TableRowExclusionRule? TableRule = null)
{
    /// <summary>✎ R3 F2: чи план узагалі має що перевіряти.</summary>
    public bool IsEmpty => Applicable.Count == 0 && TableRule is not { StatusRequired: true };
}
