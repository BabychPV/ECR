// src/Ecr.Application/Documents/CalculationIssueHints.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>Підказки «що приймають правила» і поточні значення рядків для переліку проблем розрахунку.</summary>
/// <param name="Tables">Підказки таблиць.</param>
/// <param name="CurrentValues">(TableDefId, RowKey) → значення в колонках підказки таблиці.</param>
internal sealed record CalculationIssueHintSet(
    IReadOnlyList<CalculationIssueTableHintDto> Tables,
    IReadOnlyDictionary<(int TableDefId, string RowKey), IReadOnlyList<string>> CurrentValues)
{
    /// <summary>Без підказок.</summary>
    public static readonly CalculationIssueHintSet Empty =
        new([], new Dictionary<(int, string), IReadOnlyList<string>>());
}

/// <summary>
/// Що приймають правила методологій таблиці з рядками без правила і що стоїть у рядку зараз (UAT 08.11 b3).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Вибір версії — той самий, що в прогоні й у gate запису (<c>MethodologyResolver</c>,
/// <c>PatchCellsHandler.ResolveApplicableAsync</c>): чинна на кінець періоду, компаратор домену
/// <see cref="MethodologyVersionKey.Currency"/>. Ключі предикатів — через <see cref="MethodologyKeyLocalizer"/> (C1):
/// у сховищі Id колонок тієї версії шаблону, де правило писали.
/// </para>
/// <para>
/// ⚠ Правило потрапляє в підказку таблиці, лише коли ВСІ його ключі — колонки ЦІЄЇ таблиці: правило з ключем іншої
/// таблиці (або без відповідника) з рядком цієї таблиці не збігається ніколи, і показати його значення як «допустиме»
/// було б неправдою. Правило <c>{}</c> збігається з усім — рядка без правила за нього не буває, тож у підказку не йде.
/// </para>
/// <para>
/// ⛔ Безпека: хоч одна колонка підказки прихована від читача — підказки для таблиці немає зовсім (ні варіантів, ні
/// поточних значень): значення прихованої колонки не повинні витікати ні з комірки, ні з правила.
/// </para>
/// <para>
/// ⛔ Поточні значення — логічний зріз (<see cref="ICellStore.ReadSlicesAsync(IReadOnlyList{long}, PeriodKey, CancellationToken)"/>),
/// а не фізичне <c>ReadCellsAsync</c>: у таблицях «місяці в колонках» значення власника видно і в не-власному місяці (B10).
/// </para>
/// </remarks>
internal sealed partial class CalculationIssueHints(
    IRowStore rowStore,
    ICellStore cellStore,
    IMetadataCache metadata,
    IPeriodStore periods,
    IMethodologyStore methodologies,
    IColumnPathMapper? columnMapper,
    IMonthColumnRouter? monthRouter = null)
{
    /// <summary>Стеля варіантів на таблицю (клієнт показує 8 і «+N» з переліком решти).</summary>
    public const int MaxOptions = 500;

    /// <summary>Будує підказки для видимих проблем.</summary>
    public async Task<CalculationIssueHintSet> BuildAsync(
        long documentId,
        PeriodKey period,
        long? sheetCopyId,
        IReadOnlyList<CalculationIssueRow> issues,
        Func<int, bool> canReadColumn,
        CancellationToken ct)
    {
        var tableIds = issues.Select(i => i.TableDefId).Distinct().ToList();

        var bounds = await periods.FindPeriodBoundsAsync(documentId, period.Value, ct).ConfigureAwait(false);
        if (bounds is null)
        {
            return CalculationIssueHintSet.Empty;
        }

        var instances = InstancesOf(
            await rowStore.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false), sheetCopyId, tableIds);
        if (instances.Count == 0)
        {
            return CalculationIssueHintSet.Empty;
        }

        // R4: the stored issues of an approved month belong to the methodologies it was approved with, and so do the hints.
        var ofMonth = await ResultBindings
            .ReadWithoutVersionsAsync(methodologies, documentId, [period.Value], tableIds, ct)
            .ConfigureAwait(false);
        var methodologyIds = ofMonth is null
            ? await methodologies.GetMethodologyIdsBoundToTablesAsync(tableIds, ct).ConfigureAwait(false)
            : [.. tableIds.SelectMany(t => ofMonth.MethodologiesOf(period.Value, sheetCopyId, t)).Distinct().Order()];
        if (methodologyIds.Count == 0)
        {
            return CalculationIssueHintSet.Empty;
        }

        var published = (await methodologies.GetPublishedVersionsOfAsync(methodologyIds, ct).ConfigureAwait(false))
            .ToLookup(v => v.MethodologyId);
        var chosenVersions = ChooseVersions(methodologyIds, published, bounds.PeriodEnd);
        var chosen = chosenVersions.Select(v => v.Id).ToList();
        if (chosen.Count == 0)
        {
            return CalculationIssueHintSet.Empty;
        }

        var rules = (await methodologies.GetRulesOfVersionsAsync(chosen, ct).ConfigureAwait(false))
            .Where(r => r.IsActive)
            .ToList();

        // ✎ integ-ms-script-rules: версія-скрипт, з умови якої правил не виведено, — чесна підказка «умову не розпізнано»
        // з її текстом (MethodologyVersion.UnrecognizedCondition), а не порожнеча.
        var unrecognized = UnrecognizedAmong(chosenVersions, rules);
        if (rules.Count == 0 && unrecognized.Count == 0)
        {
            return CalculationIssueHintSet.Empty;
        }

        var labels = await methodologies.GetVersionLabelsAsync(chosen, ct).ConfigureAwait(false);
        IReadOnlyDictionary<int, IReadOnlyList<int>> boundPerTable = unrecognized.Count == 0
            ? new Dictionary<int, IReadOnlyList<int>>()
            : ofMonth is null
                ? await methodologies.GetMethodologyIdsBoundPerTableAsync(tableIds, ct).ConfigureAwait(false)
                : tableIds.ToDictionary(t => t, t => ofMonth.MethodologiesOf(period.Value, sheetCopyId, t));

        var (tables, columnsOf) = await TablesAsync(
                issues, instances, rules, unrecognized, labels, boundPerTable, canReadColumn, _ => Task.FromResult(columnMapper), ct)
            .ConfigureAwait(false);
        if (tables.Count == 0)
        {
            return CalculationIssueHintSet.Empty;
        }

        var current = await CurrentValuesAsync(period, issues, instances, columnsOf, ct).ConfigureAwait(false);

        return new CalculationIssueHintSet(tables, current);
    }

    /// <summary>The instance of each table with issues: of the original or of the asked sheet copy.</summary>
    private static Dictionary<int, TableInstanceRef> InstancesOf(
        IReadOnlyList<TableInstanceRef> ofPeriod, long? sheetCopyId, List<int> tableIds)
        => ofPeriod
            .Where(i => i.SheetCopyId == sheetCopyId && tableIds.Contains(i.TableDefId))
            .GroupBy(i => i.TableDefId)
            .ToDictionary(g => g.Key, g => g.First());

    /// <summary>The version of each methodology in effect at the end of the period.</summary>
    private static List<MethodologyVersion> ChooseVersions(
        IReadOnlyList<int> methodologyIds, ILookup<int, MethodologyVersion> published, DateOnly periodEnd)
        => methodologyIds
            .Select(id => published[id]
                .Where(v => v.EffectiveFrom is not null && v.EffectiveFrom <= periodEnd)
                .OrderByDescending(v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id), MethodologyVersionKey.Currency)
                .FirstOrDefault())
            .OfType<MethodologyVersion>()
            .DistinctBy(v => v.Id)
            .ToList();

    /// <summary>By methodology: the versions whose condition was not recognised and which have no rules.</summary>
    private static Dictionary<int, MethodologyVersion> UnrecognizedAmong(List<MethodologyVersion> versions, List<MethodologyRule> rules)
        => versions
            .Where(v => v.UnrecognizedCondition is not null && !rules.Exists(r => r.MethodologyVersionId == v.Id))
            .ToDictionary(v => v.MethodologyId);

    /// <summary>The hints of the tables of one period and the columns whose present values go with them.</summary>
    private async Task<(List<CalculationIssueTableHintDto> Tables, Dictionary<int, IReadOnlyList<ColumnDef>> ColumnsOf)> TablesAsync(
        IReadOnlyList<CalculationIssueRow> issues,
        Dictionary<int, TableInstanceRef> instances,
        List<MethodologyRule> rules,
        Dictionary<int, MethodologyVersion> unrecognized,
        IReadOnlyDictionary<int, MethodologyVersionLabel> labels,
        IReadOnlyDictionary<int, IReadOnlyList<int>> boundPerTable,
        Func<int, bool> canReadColumn,
        Func<int, Task<IColumnPathMapper?>> mapperOf,
        CancellationToken ct)
    {
        var tables = new List<CalculationIssueTableHintDto>();
        var columnsOf = new Dictionary<int, IReadOnlyList<ColumnDef>>();
        foreach (var group in instances.Values.GroupBy(i => i.TemplateVersionId))
        {
            var snapshot = await metadata.GetAsync(group.Key, ct).ConfigureAwait(false);
            var localized = await MethodologyKeyLocalizer
                .LocalizeAsync(await mapperOf(group.Key).ConfigureAwait(false), group.Key, rules, requiredInputs: null, ct)
                .ConfigureAwait(false);

            foreach (var instance in group.OrderBy(i => i.TableDefId))
            {
                var hint = HintOf(instance.TableDefId, snapshot, rules, localized.Rules, labels, canReadColumn);
                if (hint is null)
                {
                    if (UnrecognizedOf(instance.TableDefId, boundPerTable, unrecognized, labels) is { } honest)
                    {
                        var at = issues.First(i => i.TableDefId == instance.TableDefId);
                        tables.Add(new CalculationIssueTableHintDto(
                            at.TableCode, at.SheetCopyId, honest.Methodologies, [], [], honest.Condition));
                    }

                    continue;
                }

                var first = issues.First(i => i.TableDefId == instance.TableDefId);
                tables.Add(new CalculationIssueTableHintDto(
                    first.TableCode,
                    first.SheetCopyId,
                    hint.Value.Methodologies,
                    [.. hint.Value.Columns.Select(c => new CalculationIssueColumnDto(c.Code, c.HeaderL10n))],
                    hint.Value.Options,
                    OptionsPart: Common.ListPart.Of(hint.Value.Options.Count, hint.Value.OptionCount)));
                columnsOf[instance.TableDefId] = hint.Value.Columns;
            }
        }

        return (tables, columnsOf);
    }

    /// <summary>
    /// ✎ integ-ms-script-rules: підказка таблиці, прив'язаної до версії-скрипта, умову якої не розпізнано: методологія й
    /// текст умови (без переліку значень — його чесно немає).
    /// </summary>
    private static (IReadOnlyList<CalculationIssueMethodologyDto> Methodologies, string Condition)? UnrecognizedOf(
        int tableDefId,
        IReadOnlyDictionary<int, IReadOnlyList<int>> boundPerTable,
        Dictionary<int, MethodologyVersion> unrecognized,
        IReadOnlyDictionary<int, MethodologyVersionLabel> labels)
    {
        var versions = (boundPerTable.GetValueOrDefault(tableDefId) ?? [])
            .Select(id => unrecognized.GetValueOrDefault(id))
            .OfType<MethodologyVersion>()
            .ToList();
        if (versions.Count == 0)
        {
            return null;
        }

        var methodologies = versions
            .Select(v => labels.GetValueOrDefault(v.Id))
            .OfType<MethodologyVersionLabel>()
            .DistinctBy(l => l.MethodologyCode, StringComparer.Ordinal)
            .OrderBy(l => l.MethodologyCode, StringComparer.Ordinal)
            .Select(l => new CalculationIssueMethodologyDto(l.MethodologyCode, l.MethodologyNameL10n))
            .ToList();
        var condition = string.Join("; ", versions.Select(v => v.UnrecognizedCondition!).Distinct(StringComparer.Ordinal));
        return (methodologies, condition);
    }

    private static (IReadOnlyList<CalculationIssueMethodologyDto> Methodologies, IReadOnlyList<ColumnDef> Columns, IReadOnlyList<IReadOnlyList<string>> Options, int OptionCount)?
        HintOf(
            int tableDefId,
            TemplateVersionSnapshot snapshot,
            List<MethodologyRule> rules,
            IReadOnlyList<LocalizedRule> localized,
            IReadOnlyDictionary<int, MethodologyVersionLabel> labels,
            Func<int, bool> canReadColumn)
    {
        var applicable = new List<(MethodologyRule Rule, IReadOnlyList<KeyValuePair<int, string?>> Pairs)>();
        for (var i = 0; i < rules.Count && i < localized.Count; i++)
        {
            if (localized[i].UnmappedColumnIds.Count > 0
                || MethodologyRuleMatcher.CanonicalPairs(localized[i].MatchJson) is not { Count: > 0 } pairs)
            {
                continue;
            }

            var keyed = new List<KeyValuePair<int, string?>>(pairs.Count);
            foreach (var pair in pairs)
            {
                if (!int.TryParse(pair.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var columnId)
                    || !snapshot.ColumnsById.TryGetValue(columnId, out var column)
                    || column.TableDefId != tableDefId)
                {
                    keyed.Clear();
                    break;
                }

                keyed.Add(new KeyValuePair<int, string?>(columnId, pair.Value));
            }

            if (keyed.Count > 0)
            {
                applicable.Add((rules[i], keyed));
            }
        }

        if (applicable.Count == 0)
        {
            return null;
        }

        var columns = applicable
            .SelectMany(a => a.Pairs.Select(p => p.Key))
            .Distinct()
            .Select(id => snapshot.ColumnsById[id])
            .OrderBy(c => c.Ordinal)
            .ThenBy(c => c.Id)
            .ToList();

        // ⛔ Прихована колонка — жодної підказки для таблиці (див. remarks класу).
        if (columns.Any(c => !canReadColumn(c.Id)))
        {
            return null;
        }

        var options = applicable
            .Select(a =>
            {
                var values = a.Pairs.ToDictionary(p => p.Key, p => p.Value);
                return (IReadOnlyList<string>)[.. columns.Select(c => values.GetValueOrDefault(c.Id) ?? string.Empty)];
            })
            .DistinctBy(o => string.Join('\u001f', o), StringComparer.Ordinal)
            .OrderBy(o => string.Join('\u001f', o), StringComparer.Ordinal)
            .ToList();

        // UAT 08.11 (свіжий погляд): людині — назва методології; код — лише запасний підпис.
        var methodologies = applicable
            .Select(a => labels.TryGetValue(a.Rule.MethodologyVersionId, out var label) ? label : null)
            .OfType<MethodologyVersionLabel>()
            .DistinctBy(l => l.MethodologyCode, StringComparer.Ordinal)
            .OrderBy(l => l.MethodologyCode, StringComparer.Ordinal)
            .Select(l => new CalculationIssueMethodologyDto(l.MethodologyCode, l.MethodologyNameL10n))
            .ToList();

        return (methodologies, columns, [.. options.Take(MaxOptions)], options.Count);
    }

    private async Task<IReadOnlyDictionary<(int TableDefId, string RowKey), IReadOnlyList<string>>> CurrentValuesAsync(
        PeriodKey period,
        IReadOnlyList<CalculationIssueRow> issues,
        Dictionary<int, TableInstanceRef> instances,
        IReadOnlyDictionary<int, IReadOnlyList<ColumnDef>> columnsOf,
        CancellationToken ct)
    {
        var instanceIds = columnsOf.Keys.Select(id => instances[id].TableInstanceId).ToList();
        var rowIds = await rowStore.GetRowIdsBatchAsync(instanceIds, period, ct).ConfigureAwait(false);

        var wanted = new List<(int TableDefId, string RowKey, long RowId)>();
        foreach (var issue in issues.Where(i => columnsOf.ContainsKey(i.TableDefId)))
        {
            var instanceId = instances[issue.TableDefId].TableInstanceId;
            if (rowIds.TryGetValue(instanceId, out var keys) && keys.TryGetValue(issue.RowKey, out var rowId))
            {
                wanted.Add((issue.TableDefId, issue.RowKey, rowId));
            }
        }

        // B10 (клас RI1-B / Q-17): ЛОГІЧНИЙ зріз періоду — той самий ReadSlicesAsync(ids, period), що читає прогін
        // (RecalculationService) і класифікація проблем. У таблицях «місяці в колонках» значення колонки з чужим
        // власником (якір року / місяць M{m}) живе в екземплярі-власнику; фізичне ReadCellsAsync за адресою перегляду
        // його не бачить (MonthRoutedCellStore лишає ReadCellsAsync фізичним за задумом), і підказка в не-власному
        // місяці показувала порожнечу замість значення, за яким правило й не збіглося. Немаршрутизована таблиця —
        // той самий фізичний зріз, тож значення ті самі.
        var cells = new Dictionary<CellAddress, CellValueData>();
        if (wanted.Count > 0)
        {
            var wantedRows = wanted.Select(w => w.RowId).ToHashSet();
            var wantedColumns = columnsOf.Values.SelectMany(c => c).Select(c => c.Id).ToHashSet();
            var slices = await cellStore
                .ReadSlicesAsync([.. wanted.Select(w => instances[w.TableDefId].TableInstanceId).Distinct()], period, ct)
                .ConfigureAwait(false);
            foreach (var record in slices.Values.SelectMany(s => s))
            {
                if (wantedRows.Contains(record.Address.TableRowId) && wantedColumns.Contains(record.Address.ColumnDefId))
                {
                    cells[record.Address] = record.Value;
                }
            }
        }

        var result = new Dictionary<(int, string), IReadOnlyList<string>>();
        foreach (var (tableDefId, rowKey, rowId) in wanted)
        {
            result[(tableDefId, rowKey)] =
            [
                .. columnsOf[tableDefId].Select(c =>
                    cells.TryGetValue(new CellAddress(period, rowId, c.Id), out var value)
                        ? MethodologyRuleMatcher.Text(value) ?? string.Empty
                        : string.Empty),
            ];
        }

        return result;
    }
}
