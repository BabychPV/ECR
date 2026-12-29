using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Validation;

/// <summary>
/// F335: the results of methodologies that the rules and comparisons of a sheet read and that the freshness of the sheet in the checked month does not
/// answer for: of the sheet in another month, and of another sheet in any month. In a year document the column says the month, and a result is kept in
/// that month: a rule about January and February, checked in February, would judge an old number of January.
/// </summary>
/// <remarks>
/// Only what the checked month answers for (F334): a rule over other months only is checked there. A rule reads its own table and no other period; a
/// comparison may read another sheet. In memory, but for the first question about a version that has comparisons.
/// </remarks>
internal static class ResultsReadElsewhere
{
    /// <summary>The rules of a version by table. The snapshot comes from the cache of versions and doesn't change; the entry goes with it.</summary>
    private static readonly ConditionalWeakTable<TemplateVersionSnapshot, Dictionary<int, List<Reads>>> OfVersions = [];

    /// <summary>The comparisons that read a result. A change of a relation drops the snapshot from its cache, as it says itself whether there is any.</summary>
    private static readonly ConditionalWeakTable<TemplateVersionSnapshot, List<Compared>> Comparisons = [];

    /// <summary>A sheet and a month whose results are read.</summary>
    /// <param name="SheetDefId">Sheet.</param>
    /// <param name="PeriodKey">Month (<c>YYYYMM</c>).</param>
    /// <param name="OnlyWarns">Whatever reads them is of the kind "warning": the person may submit against it.</param>
    internal sealed record Place(int SheetDefId, int PeriodKey, bool OnlyWarns);

    /// <summary>What one rule reads.</summary>
    /// <param name="CheckedIn">Months that check it; <c>null</c> - every month.</param>
    /// <param name="Results">Months whose results it names.</param>
    /// <param name="OnlyWarns">Its kind.</param>
    private sealed record Reads(IReadOnlySet<int>? CheckedIn, IReadOnlySet<int> Results, bool OnlyWarns);

    /// <summary>What one comparison reads.</summary>
    /// <param name="Tables">Its two tables.</param>
    /// <param name="Months">Months of the two numbers; <c>null</c> - the column has none.</param>
    /// <param name="Results">Sheets and months of the results among its numbers and keys.</param>
    /// <param name="OnlyWarns">Its kind.</param>
    private sealed record Compared(int[] Tables, int?[] Months, List<(int SheetDefId, int? Month)> Results, bool OnlyWarns)
    {
        /// <summary>As the comparison itself decides: a number of the month, or none has a month.</summary>
        public bool IsCheckedIn(int month) => Months.Contains(month) || Array.TrueForAll(Months, m => m is null);
    }

    /// <summary>The sheets and the months (<c>YYYYMM</c>); empty - nothing is read elsewhere.</summary>
    /// <param name="versions">Relations of the version.</param>
    /// <param name="snapshot">Template version.</param>
    /// <param name="templateVersionId">Its id.</param>
    /// <param name="sheetTableIds">Tables of the sheet.</param>
    /// <param name="periodKey">Checked month.</param>
    /// <param name="byMonth">A result named by a month column is kept in that month (a year document); otherwise in the checked one.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<Place>> FindAsync(
        ITemplateVersionStore versions, TemplateVersionSnapshot snapshot, int templateVersionId, IReadOnlyCollection<int> sheetTableIds,
        int periodKey, bool byMonth, CancellationToken ct)
    {
        if (snapshot.Sheets.FirstOrDefault(s => s.Tables.Any(t => sheetTableIds.Contains(t.Id))) is not { } sheet)
        {
            return [];
        }

        var month = periodKey % 100;
        var found = new HashSet<Place>();
        if (byMonth)
        {
            var ofVersion = OfVersions.GetValue(snapshot, OfRules);
            found.UnionWith(sheetTableIds.SelectMany(id => ofVersion.GetValueOrDefault(id) ?? [])
                .Where(r => r.CheckedIn is null || r.CheckedIn.Contains(month))
                .SelectMany(r => r.Results, (r, m) => new Place(sheet.Id, KeptIn(m), r.OnlyWarns)));
        }

        if (snapshot.HasActiveRollupOrCheck)
        {
            found.UnionWith((await ComparisonsAsync(versions, snapshot, templateVersionId, ct).ConfigureAwait(false))
                .Where(c => c.Tables.Any(sheetTableIds.Contains) && (!byMonth || c.IsCheckedIn(month)))
                .SelectMany(c => c.Results, (c, r) => new Place(r.SheetDefId, KeptIn(r.Month), c.OnlyWarns)));
        }

        return
        [
            .. found.Where(p => p.SheetDefId != sheet.Id || p.PeriodKey != periodKey)
                .GroupBy(p => (p.SheetDefId, p.PeriodKey))
                .Select(g => new Place(g.Key.SheetDefId, g.Key.PeriodKey, g.All(p => p.OnlyWarns)))
                .OrderBy(p => p.PeriodKey).ThenBy(p => p.SheetDefId),
        ];

        int KeptIn(int? ofColumn) => byMonth && ofColumn is { } number ? (periodKey / 100 * 100) + number : periodKey;
    }

    private static async Task<List<Compared>> ComparisonsAsync(
        ITemplateVersionStore versions, TemplateVersionSnapshot snapshot, int templateVersionId, CancellationToken ct)
    {
        if (Comparisons.TryGetValue(snapshot, out var known))
        {
            return known;
        }

        var tables = Tables(snapshot).ToDictionary(t => t.Id);
        var found = new List<Compared>();
        if (tables.Values.Any(t => t.Columns.Any(c => MethodologyResultReads.IsResult(t, c))))
        {
            var sheets = snapshot.Sheets.SelectMany(s => s.Tables, (s, t) => (SheetDefId: s.Id, TableDefId: t.Id))
                .DistinctBy(x => x.TableDefId).ToDictionary(x => x.TableDefId, x => x.SheetDefId);
            foreach (var relation in await versions.ListTableRelationsAsync(templateVersionId, ct).ConfigureAwait(false))
            {
                // A comparison that only informs holds no submission.
                if (relation is { IsActive: true, RelationKind: TableRelationKind.Check }
                    && RelationSpecParser.ParseCheck(relation.MapJson).Value is { Severity: not CheckSeverity.Info } check
                    && RelationSpecParser.ParseMatch(relation.MatchJson).Value is { } match
                    && tables.GetValueOrDefault(relation.SourceTableDefId) is { } source
                    && tables.GetValueOrDefault(relation.TargetTableDefId) is { } target)
                {
                    List<(int SheetDefId, int? Month)> results =
                    [
                        .. Results(source, [.. match.Keys.Select(k => k.Source), check.Left]),
                        .. Results(target, [.. match.Keys.Select(k => k.Target), check.Right]),
                    ];
                    if (results.Count > 0)
                    {
                        found.Add(new Compared([source.Id, target.Id], [MonthOf(source, check.Left), MonthOf(target, check.Right)], results, check.Severity == CheckSeverity.Warn));
                    }
                }
            }

            IEnumerable<(int SheetDefId, int? Month)> Results(TableDef table, string[] codes)
                => table.Columns.Where(c => codes.Contains(c.Code) && MethodologyResultReads.IsResult(table, c)).Select(c => (sheets[table.Id], MonthOf(c)));
        }

        Comparisons.AddOrUpdate(snapshot, found);
        return found;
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
            foreach (var rule in table.ValidationRules.Where(r => r.IsActive && r.Severity != ValidationSeverity.Info))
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
                    ofTable.Add(new Reads(CheckedIn(rule, parsed.Root, table, snapshot), months, rule.Severity == ValidationSeverity.Warning));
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

    private static int? MonthOf(TableDef table, string code)
        => table.Columns.FirstOrDefault(c => !c.IsDeleted && c.Code == code) is { } column ? MonthOf(column) : null;

    private static int? MonthOf(ColumnDef column) => column is { IsMonthColumn: true, MonthNumber: >= 1 and <= 12 } ? column.MonthNumber : null;

    private static IEnumerable<TableDef> Tables(TemplateVersionSnapshot snapshot)
        => snapshot.Sheets.SelectMany(s => s.Tables).Where(t => !t.IsDeleted).DistinctBy(t => t.Id);
}
