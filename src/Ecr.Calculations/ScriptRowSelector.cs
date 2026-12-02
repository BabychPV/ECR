using Ecr.Application.Calculations.RowExclusion;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Scripting;

namespace Ecr.Calculations;

/// <summary>
/// Вибір рядків таблиці реченнями <c>rows from … where … active when …</c> версії-скрипта (MS, план §3.6, §4.5).
/// </summary>
/// <remarks>
/// ⛔ Таблиця читається РІВНО тим самим кодом, що й у старому зіставленні правил
/// (<c>MethodologyResolver.ReadTableAsync</c>: екземпляр, ключі рядків, зріз з дефолтами колонок), і результат несе той
/// самий <see cref="TableSliceRead"/>, щоб <see cref="CalculationInputBuilder"/> не читав зріз удруге.
/// <para>
/// ⚠ «Текст збігу» колонки — <see cref="MethodologyRuleMatcher.Text"/>, ключ — КОД колонки (не Id) зі знімка
/// метаданих версії шаблону екземпляра: скрипт переносний між версіями шаблону, правила за Id — ні.
/// </para>
/// </remarks>
public sealed class ScriptRowSelector(
    MethodologyResolver resolver,
    IMetadataCache metadata,
    IScriptRuntimeStore? templates = null)
{
    /// <summary>Підбирає рядки екземпляра таблиці.</summary>
    /// <param name="script">Скрипт версії.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці документа.</param>
    /// <param name="entryIdText">
    /// Текст Id запису довідника за (код довідника, код запису) — для <c>entry()</c> в умовах;
    /// <c>null</c> результат — «запису немає» (нічому не дорівнює). Зазвичай <see cref="ScriptRuntime.EntryIdText"/>.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="allRows">
    /// Рівень <c>Module</c> (HSE400): скрипт без <c>rows</c>, рахуються усі рядки таблиці (код правила — код таблиці).
    /// </param>
    /// <returns>
    /// Збіги (код правила — код таблиці), ключі всіх рядків, «неактивні» рядки й уже прочитаний зріз.
    /// Екземпляр таблиці, коду якої в скрипті немає, — <c>RowMatchOutcome([], null)</c> (як версія без правил).
    /// </returns>
    public async Task<RowMatchOutcome> MatchAsync(
        CompiledScript script,
        long tableInstanceId,
        Func<string, string, string?> entryIdText,
        CancellationToken ct,
        bool allRows = false)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(entryIdText);

        var table = await resolver.ReadTableAsync(tableInstanceId, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(table.Instance.TemplateVersionId, ct).ConfigureAwait(false);
        var tableCode = ScriptRuntime.TableCodeOf(snapshot, table.Instance.TableDefId);

        string? templateCode = null;
        if (templates is not null && ScriptRowActivity.NeedsTemplateCode(script))
        {
            var codes = await templates.GetTemplateCodesAsync([table.Instance.TemplateVersionId], ct).ConfigureAwait(false);
            templateCode = codes.GetValueOrDefault(table.Instance.TemplateVersionId);
        }

        // ✎ R3 F1: речення таблиці й оцінка рядка — ЄДИНА функція провайдера виключення рядків (ScriptRowActivity), та сама,
        // що в обов'язкових входах і поданні; семантика — дослівно та, що була тут.
        var clauses = ScriptRowActivity.ClausesFor(script, tableCode, templateCode);
        if (allRows)
        {
            return new RowMatchOutcome(
                [.. table.RowIds.OrderBy(r => r.Value).Select(r => new RowRuleMatch(r.Key, tableCode))],
                [.. table.RowIds.OrderBy(r => r.Value).Select(r => r.Key)])
            {
                Read = new TableSliceRead(tableInstanceId, table.Period, table.Slice, table.RowIds),
            };
        }

        if (clauses.Count == 0)
        {
            return new RowMatchOutcome([], null);
        }

        var codeById = snapshot.ColumnsById.ToDictionary(p => p.Key, p => p.Value.Code);
        var byRow = table.Slice
            .GroupBy(c => c.Address.TableRowId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var texts = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var cell in g)
                    {
                        if (codeById.TryGetValue(cell.Address.ColumnDefId, out var code))
                        {
                            texts[code] = MethodologyRuleMatcher.Text(cell.Value);
                        }
                    }

                    return texts;
                });

        var matched = new List<RowRuleMatch>();
        var excluded = new List<string>();
        var excludedEmpty = new List<string>();
        var excludedByKey = new List<string>();
        var empty = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var (rowKey, rowId) in table.RowIds)
        {
            var texts = byRow.GetValueOrDefault(rowId) ?? empty;
            string? ColumnText(string column) => texts.GetValueOrDefault(column);

            var outcome = ScriptRowActivity.Classify(clauses, ColumnText, entryIdText, rowKey);
            if (outcome == RowExclusionOutcome.Included)
            {
                matched.Add(new RowRuleMatch(rowKey, tableCode));
            }
            else if (RowExclusionRule.IsExcluded(outcome))
            {
                excluded.Add(rowKey);
                if (outcome == RowExclusionOutcome.ExcludedEmpty)
                {
                    excludedEmpty.Add(rowKey);
                }
            }
            else if (ScriptRowActivity.ExcludedByKey(clauses, ColumnText, entryIdText, rowKey))
            {
                // ✎ integ-water-v3: `where row.key != "S3_9"` — виключено за задумом: ні «немає правила», ні «неактивний».
                excludedByKey.Add(rowKey);
            }
        }

        return new RowMatchOutcome(
            matched,
            [.. table.RowIds.OrderBy(r => r.Value).Select(r => r.Key)],
            excluded)
        {
            Read = new TableSliceRead(tableInstanceId, table.Period, table.Slice, table.RowIds),
            ExcludedEmpty = excludedEmpty,
            ExcludedByKey = excludedByKey,
        };
    }
}
