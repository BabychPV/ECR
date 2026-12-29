using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Validation;

/// <summary>
/// F335: the other months whose results the rules and comparisons of a sheet read. In a year document the column says the month, and a result is
/// kept in that month: a rule about January and February, checked in February, would judge an old number of January.
/// </summary>
/// <remarks>Only what the checked month answers for (F334): a rule over other months only is checked there. A rule reads no other period.</remarks>
internal static class ResultsOfOtherMonths
{
    /// <summary>The rules of a version by table. The snapshot comes from the cache of versions and doesn't change; the entry goes with it.</summary>
    private static readonly ConditionalWeakTable<TemplateVersionSnapshot, Dictionary<int, List<Reads>>> OfVersions = [];

    /// <summary>What one rule reads.</summary>
    /// <param name="CheckedIn">Months that check it; <c>null</c> - every month.</param>
    /// <param name="Results">Months whose results it names.</param>
    private sealed record Reads(IReadOnlySet<int>? CheckedIn, IReadOnlySet<int> Results);

    /// <summary>The months, without the checked one; empty - nothing is read elsewhere.</summary>
    /// <param name="versions">Relations of the version; asked only when a table of the sheet shows results in month columns.</param>
    /// <param name="snapshot">Template version.</param>
    /// <param name="templateVersionId">Its id.</param>
    /// <param name="sheetTableIds">Tables of the sheet.</param>
    /// <param name="periodKey">Checked month.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<int>> FindAsync(
        ITemplateVersionStore versions, TemplateVersionSnapshot snapshot, int templateVersionId, IReadOnlyCollection<int> sheetTableIds,
        int periodKey, CancellationToken ct)
    {
        var month = periodKey % 100;
        var ofVersion = OfVersions.GetValue(snapshot, OfRules);
        var found = sheetTableIds.SelectMany(id => ofVersion.GetValueOrDefault(id) ?? [])
            .Where(r => r.CheckedIn is null || r.CheckedIn.Contains(month))
            .SelectMany(r => r.Results)
            .ToHashSet();

        if (snapshot.HasActiveRollupOrCheck && sheetTableIds.Any(ofVersion.ContainsKey))
        {
            var tables = Tables(snapshot).ToDictionary(t => t.Id);
            foreach (var relation in await versions.ListTableRelationsAsync(templateVersionId, ct).ConfigureAwait(false))
            {
                if (relation is { IsActive: true, RelationKind: TableRelationKind.Check }
                    && (sheetTableIds.Contains(relation.SourceTableDefId) || sheetTableIds.Contains(relation.TargetTableDefId))
                    && RelationSpecParser.ParseCheck(relation.MapJson).Value is { } check)
                {
                    var left = Side(tables.GetValueOrDefault(relation.SourceTableDefId), check.Left);
                    var right = Side(tables.GetValueOrDefault(relation.TargetTableDefId), check.Right);
                    if (left.Month == month && right is { Month: { } ofRight, IsResult: true })
                    {
                        found.Add(ofRight);
                    }

                    if (right.Month == month && left is { Month: { } ofLeft, IsResult: true })
                    {
                        found.Add(ofLeft);
                    }
                }
            }
        }

        found.Remove(month);
        return [.. found.Order().Select(m => (periodKey / 100 * 100) + m)];
    }

    /// <summary>Tables with results in month columns, each with its rules that name one.</summary>
    private static Dictionary<int, List<Reads>> OfRules(TemplateVersionSnapshot snapshot)
    {
        var parser = new Parser();
        var results = new MethodologyResultReads(snapshot);
        var found = new Dictionary<int, List<Reads>>();
        foreach (var table in Tables(snapshot).Where(t => t.Columns.Any(c => MonthOf(c) is not null && MethodologyResultReads.IsResult(t, c))))
        {
            var ofTable = found[table.Id] = [];
            foreach (var rule in table.ValidationRules.Where(r => r.IsActive))
            {
                if (parser.Parse(rule.Expression, ExpressionDialect.Template) is not { IsSuccess: true, Expression: { } parsed })
                {
                    continue;
                }

                var months = results.FindForRule(parsed.Root, table.Id, rule.ColumnDefId)
                    .Select(d => d.MessageParams?.GetValueOrDefault("column"))
                    .Select(code => table.Columns.FirstOrDefault(c => !c.IsDeleted && c.Code == code))
                    .Select(c => c is null ? null : MonthOf(c))
                    .OfType<int>()
                    .ToHashSet();
                if (months.Count > 0)
                {
                    ofTable.Add(new Reads(CheckedIn(rule, parsed.Root, table, snapshot), months));
                }
            }
        }

        return found;
    }

    /// <summary>The months that check the rule, as <see cref="TableValidation"/> has it.</summary>
    private static HashSet<int>? CheckedIn(ValidationRule rule, Ecr.Expressions.Ast.AstNode root, TableDef table, TemplateVersionSnapshot snapshot)
    {
        if (table.Columns.FirstOrDefault(c => c.Id == rule.ColumnDefId) is { } own && MonthOf(own) is { } ofRule)
        {
            return [ofRule];
        }

        var months = ValidationEngine.CellReads(root, rule, table, snapshot)?.Select(r => MonthOf(r.Column)).OfType<int>().ToHashSet();
        return months is { Count: > 0 } ? months : null;
    }

    private static (int? Month, bool IsResult) Side(TableDef? table, string code)
        => table?.Columns.FirstOrDefault(c => !c.IsDeleted && c.Code == code) is { } column
            ? (MonthOf(column), MethodologyResultReads.IsResult(table, column))
            : (null, false);

    private static int? MonthOf(ColumnDef column) => column is { IsMonthColumn: true, MonthNumber: >= 1 and <= 12 } ? column.MonthNumber : null;

    private static IEnumerable<TableDef> Tables(TemplateVersionSnapshot snapshot)
        => snapshot.Sheets.SelectMany(s => s.Tables).Where(t => !t.IsDeleted).DistinctBy(t => t.Id);
}
