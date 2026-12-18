// src/Ecr.Application/Calculations/Scripting/ScriptDerivedRules.cs
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Scripting;

/// <summary>
/// ✎ integ-ms-script-rules (рішення людини 18.12, варіант A): правила рядків версії-скрипта, ВИВЕДЕНІ з умов
/// <c>rows from … where</c> (<see cref="MatchRules"/>), у формі формульних правил (<see cref="MethodologyRule.MatchJson"/> —
/// «ColumnDefId → текст значення»). Виводяться ОДИН раз — при публікації (і дозаписом старту для версій, опублікованих
/// раніше), і далі працюють тим самим кодом, що й правила формульних версій: підказка «що приймає методологія» з її назвою,
/// код правила проблеми (текст умови) і застосовність обов'язкових входів (Block для рядків у межах умови).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Усе або нічого: якщо БУДЬ-ЯКЕ речення має умову, якої рівності не виражають (<see cref="MatchRuleSet.Recognized"/>),
/// таблицю не знайдено, колонки немає чи терм-комбінацій забагато, — правил немає ЗОВСІМ. Часткові правила зробили б рядки
/// нерозпізнаного речення «поза методологією» (мовчки без вимог); без правил версія лишається на точному обчислювачі рядків
/// (<c>ScriptRowActivity</c>) і попередженнях, а підказка чесно каже «умову не розпізнано».
/// </para>
/// <para>
/// Значення <c>entry("ДОВІДНИК","КОД")</c> — текст Id запису (так порівнює і прогін: <c>ScriptRuntime.EntryIdText</c>);
/// запис, якого немає, не дорівнює нічому — терм із ним не збігається ні з чим і випадає (точно, як у прогоні).
/// Ключі — Id колонок останньої опублікованої версії шаблону таблиці; на версію шаблону документа їх перекладає
/// <c>MethodologyKeyLocalizer</c> (C1), як і ключі формульних правил.
/// </para>
/// </remarks>
public static class ScriptDerivedRules
{
    /// <summary>Стеля виведених правил на версію.</summary>
    public const int MaxRules = MatchRules.MaxTerms;

    /// <summary>Виводить правила.</summary>
    /// <param name="versionId">Версія-скрипт.</param>
    /// <param name="script">Скомпільований скрипт.</param>
    /// <param name="rowTables">Розв'язані таблиці речень <c>rows from</c> (<see cref="ScriptEnvironment.RowTables"/>).</param>
    /// <param name="entryId">Id запису довідника за (код довідника, код запису); <c>null</c> — запису немає.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Правила; порожньо — умову не розпізнано (<see cref="ScriptDerivedRuleSet.Unrecognized"/> — її текст) або речень немає.
    /// </returns>
    public static async Task<ScriptDerivedRuleSet> BuildAsync(
        int versionId,
        CompiledScript script,
        IReadOnlyList<LiveTable> rowTables,
        Func<string, string, CancellationToken, Task<long?>> entryId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(rowTables);
        ArgumentNullException.ThrowIfNull(entryId);

        if (script.IsLibrary || script.Rows.Count == 0)
        {
            return ScriptDerivedRuleSet.None;
        }

        var specific = new List<(string MatchJson, string Text)>();
        var whole = new List<string>();
        var entries = new Dictionary<(string, string), long?>();
        foreach (var clause in script.Rows)
        {
            var set = MatchRules.Derive(clause.Where);
            if (!set.Recognized)
            {
                return ScriptDerivedRuleSet.Fail(set.Text);
            }

            foreach (var reference in clause.Tables)
            {
                var live = rowTables
                    .Where(t => string.Equals(t.TableCode, reference.TableCode, StringComparison.OrdinalIgnoreCase)
                                && (reference.TemplateCode is null
                                    || string.Equals(t.TemplateCode, reference.TemplateCode, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                if (live.Count != 1)
                {
                    return ScriptDerivedRuleSet.Fail(Describe(reference, set));
                }

                var table = live[0];
                foreach (var term in set.Terms)
                {
                    if (term.Atoms.Count == 0)
                    {
                        whole.Add("rows from " + reference);
                        continue;
                    }

                    var pairs = new List<(int ColumnId, string Value)>(term.Atoms.Count);
                    var satisfiable = true;
                    foreach (var atom in term.Atoms)
                    {
                        var column = table.Columns.FirstOrDefault(c => string.Equals(c.Code, atom.Column, StringComparison.OrdinalIgnoreCase));
                        if (column is null)
                        {
                            return ScriptDerivedRuleSet.Fail(Describe(reference, set));
                        }

                        string? value;
                        switch (atom.Value)
                        {
                            case MatchValue.Text text:
                                value = text.Value;
                                break;
                            case MatchValue.Entry entry:
                                if (!entries.TryGetValue((entry.RegistryCode, entry.EntryCode), out var id))
                                {
                                    id = await entryId(entry.RegistryCode, entry.EntryCode, ct).ConfigureAwait(false);
                                    entries[(entry.RegistryCode, entry.EntryCode)] = id;
                                }

                                value = id?.ToString(CultureInfo.InvariantCulture);
                                break;
                            default:
                                return ScriptDerivedRuleSet.Fail(Describe(reference, set));
                        }

                        if (value is null)
                        {
                            satisfiable = false;
                            break;
                        }

                        pairs.Add((column.Id, value));
                    }

                    if (satisfiable)
                    {
                        specific.Add((Json(pairs), set.Text));
                    }
                }
            }
        }

        var ordered = specific
            .DistinctBy(s => s.MatchJson, StringComparer.Ordinal)
            .Select(s => (s.MatchJson, s.Text))
            .Concat(whole.Count == 0 ? [] : [("{}", string.Join("; ", whole.Distinct(StringComparer.OrdinalIgnoreCase)))])
            .ToList();
        if (ordered.Count > MaxRules)
        {
            return ScriptDerivedRuleSet.Fail(string.Join("; ", script.Rows.Select(r => MatchRules.Derive(r.Where).Text).Where(t => t.Length > 0)));
        }

        return new ScriptDerivedRuleSet([.. ordered.Select((r, i) => MethodologyRule.Derived(versionId, i + 1, r.MatchJson, r.Text))], null);
    }

    private static string Describe(TableRef reference, MatchRuleSet set)
        => set.Text.Length == 0 ? "rows from " + reference : set.Text;

    private static string Json(List<(int ColumnId, string Value)> pairs)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (columnId, value) in pairs.OrderBy(p => p.ColumnId))
            {
                writer.WriteString(columnId.ToString(CultureInfo.InvariantCulture), value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// <summary>✎ integ-ms-script-rules: результат виведення правил рядків версії-скрипта.</summary>
/// <param name="Rules">Виведені правила; порожньо — не виведено.</param>
/// <param name="Unrecognized">Текст умови, з якої правил не виведено; <c>null</c> — виведено або умов немає.</param>
public sealed record ScriptDerivedRuleSet(IReadOnlyList<MethodologyRule> Rules, string? Unrecognized)
{
    /// <summary>Речень <c>rows from</c> немає (бібліотека, модульна методологія).</summary>
    public static ScriptDerivedRuleSet None { get; } = new([], null);

    /// <summary>Умову не розпізнано.</summary>
    /// <param name="text">Текст умови.</param>
    /// <returns>Результат без правил.</returns>
    public static ScriptDerivedRuleSet Fail(string text) => new([], text.Length == 0 ? "?" : text);
}
