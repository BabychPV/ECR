using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Validation;

/// <summary>
/// F335: a rule of validation over a column or a row that a methodology fills. The result is not stored in the cell, so the rule got nothing and
/// said "did not return a logical answer" in every row. It gets the number the grid shows (<see cref="ShownResults"/>), an old one too: at a
/// submission an old number is dealt with before the rules (<see cref="Workflow.SubmitBlockChecks"/>).
/// </summary>
/// <remarks>
/// ⚠ Only for tables where a rule names such a column or row: any other document reads what it read before. A required column is still asked for
/// its stored cell, so the numbers go to the rules only.
/// </remarks>
internal static class ResultsInRules
{
    /// <summary>The cells for the rules, by instance; an instance that is not here has rules over stored cells only.</summary>
    /// <param name="results">Results as they are shown; <c>null</c> - tests, stored cells.</param>
    /// <param name="engine">Parses the rules.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Checked month.</param>
    /// <param name="tables">Tables that are checked, with their version.</param>
    /// <param name="rowIds">Rows by instance.</param>
    /// <param name="cells">Stored cells by instance.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadAsync(
        ShownResults? results,
        ValidationEngine engine,
        long documentId,
        PeriodKey periodKey,
        IEnumerable<(TableInstanceRef Instance, TableDef Table, TemplateVersionSnapshot Snapshot)> tables,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds,
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cells,
        CancellationToken ct)
    {
        var reads = new Dictionary<int, MethodologyResultReads>();
        var wanted = new List<ShownTable>();
        foreach (var (instance, table, snapshot) in tables)
        {
            if (results is null || table.ValidationRules.Count == 0 || !table.Columns.Any(c => MethodologyResultReads.IsResult(table, c)))
            {
                continue;
            }

            if (!reads.TryGetValue(instance.TemplateVersionId, out var ofVersion))
            {
                reads[instance.TemplateVersionId] = ofVersion = new MethodologyResultReads(snapshot);
            }

            if (table.ValidationRules.Any(rule => engine.ReadsResult(rule, table, ofVersion, snapshot)))
            {
                wanted.Add(Shown(instance, table, rowIds, cells));
            }
        }

        return wanted.Count == 0
            ? new Dictionary<long, IReadOnlyList<CellRecord>>()
            : await results!.ApplyAsync(documentId, periodKey.Value, wanted, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// "Validate" says that the results of a sheet are out of date or were never calculated. What a rule or a comparison says about such a number is
    /// left out: it is about a number that is going to change. After the recalculation the check itself is out of date and is run again.
    /// </summary>
    /// <param name="messages">Findings of the month; changed in place.</param>
    /// <param name="snapshot">Template version.</param>
    /// <param name="engine">Parses the rules.</param>
    public static void LeaveOldNumbers(List<ValidationMessage> messages, TemplateVersionSnapshot snapshot, ValidationEngine engine)
    {
        var told = messages.Where(m => Workflow.SubmitBlockChecks.IsAboutFreshness(m.MessageKey)).Select(m => m.TableDefId).ToHashSet();
        if (told.Count == 0)
        {
            return;
        }

        var reads = new MethodologyResultReads(snapshot);
        var results = new HashSet<(int TableDefId, string Column)>();
        var rules = new HashSet<(int TableDefId, string Rule)>();
        foreach (var table in snapshot.Sheets.Where(s => s.Tables.Any(t => told.Contains(t.Id))).SelectMany(s => s.Tables))
        {
            foreach (var column in table.Columns.Where(c => MethodologyResultReads.IsResult(table, c)))
            {
                results.Add((table.Id, column.Code));
            }

            foreach (var rule in table.ValidationRules.Where(r => engine.NamesResult(r, table, reads)))
            {
                rules.Add((table.Id, rule.Code));
            }
        }

        messages.RemoveAll(m =>
            m.RuleCode.StartsWith(CheckPrefix, StringComparison.Ordinal)
                ? IsResult(m.TableDefId, m.ColumnCode) || IsResult(m.SourceTableDefId, m.SourceColumnCode)
                : rules.Contains((m.TableDefId, m.RuleCode == ValidationEngine.BrokenRuleCode ? m.Params?.GetValueOrDefault("rule") ?? string.Empty : m.RuleCode)));

        bool IsResult(int? tableDefId, string? column) => tableDefId is { } id && column is not null && results.Contains((id, column));
    }

    /// <summary>The findings of comparisons (<see cref="CheckEvaluator.ToMessages"/>).</summary>
    private const string CheckPrefix = "REL-";

    /// <summary>A table with what was read of it.</summary>
    /// <param name="instance">Instance.</param>
    /// <param name="table">Table.</param>
    /// <param name="rowIds">Rows by instance.</param>
    /// <param name="cells">Stored cells by instance.</param>
    internal static ShownTable Shown(
        TableInstanceRef instance,
        TableDef table,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds,
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cells)
        => new(
            instance, table,
            rowIds.TryGetValue(instance.TableInstanceId, out var rows) ? rows : new Dictionary<string, long>(StringComparer.Ordinal),
            cells.TryGetValue(instance.TableInstanceId, out var stored) ? stored : []);
}
