// src/Ecr.Application/Calculations/BindingOverview.cs
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Scripting;

namespace Ecr.Application.Calculations;

/// <summary>A binding with its table and its state.</summary>
/// <param name="Fact">Binding and column.</param>
/// <param name="Table">Table with the template version.</param>
/// <param name="State">State.</param>
public sealed record ClassifiedBinding(BindingFact Fact, BoundTable Table, BindingState State);

/// <summary>
/// ms-bindings-summary: all bindings of a methodology compared with what the program connects by itself. The bindings, the
/// calculation and the publication are not changed, this only reads.
/// </summary>
/// <remarks>The number of commands does not depend on the number of bindings, tables or template versions.</remarks>
public sealed class BindingOverview
{
    /// <summary>How many codes of tables and outputs an exception names; the counts are always full.</summary>
    public const int MaxNames = 20;

    private readonly ScriptRule? _script;
    private readonly MonthColumnCodes _monthCodes;

    private BindingOverview(ScriptRule? script, MonthColumnCodes monthCodes)
    {
        _script = script;
        _monthCodes = monthCodes;
    }

    /// <summary>Script version the bindings are compared with; null when the methodology has no script.</summary>
    public string? ScriptVersion => _script?.Version;

    /// <summary>Bindings: current template versions first, then the newest; inside a version by table, column and output.</summary>
    public IReadOnlyList<ClassifiedBinding> Bindings { get; private init; } = [];

    /// <summary>Current version of each template the bindings or the script reach, by template.</summary>
    public IReadOnlyDictionary<int, BoundTemplateVersion> Current { get; private init; } = new Dictionary<int, BoundTemplateVersion>();

    /// <summary>Current tables the script names.</summary>
    public IReadOnlyList<LiveTable> LiveTables { get; private init; } = [];

    /// <summary>Reads and compares the bindings.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="withLiveTables">Also the current tables of the script: needed to find what is not connected.</param>
    /// <param name="bindings">Bindings.</param>
    /// <param name="drafts">Methodologies with their versions.</param>
    /// <param name="methodologies">Tables of the script.</param>
    /// <param name="monthCodes">Naming of month columns that the template does not link.</param>
    /// <param name="today">Date the script version is chosen for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="units">Units, to name a result and a column that cannot be converted; <c>null</c> - not compared.</param>
    /// <exception cref="NotFoundException">There is no such methodology.</exception>
    public static async Task<BindingOverview> LoadAsync(
        int methodologyId,
        bool withLiveTables,
        ICalculationBindingStore bindings,
        IMethodologyDraftStore drafts,
        IMethodologyStore methodologies,
        MonthColumnCodes monthCodes,
        DateOnly today,
        CancellationToken ct,
        IUnitCatalog? units = null)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(drafts);
        ArgumentNullException.ThrowIfNull(methodologies);

        // ⛔ B-07: an unknown methodology is a 404, not an empty list.
        var methodology = await drafts.FindAsync(methodologyId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Methodology {methodologyId} does not exist.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.methodology",
                    ["methodologyId"] = methodologyId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        var script = ScriptRule.Of(methodology, today);

        var facts = await bindings.ListBindingFactsAsync(methodologyId, ct).ConfigureAwait(false);
        var tables = (await bindings.ListBoundTablesAsync([.. facts.Select(f => f.TableDefId).Distinct()], ct).ConfigureAwait(false))
            .ToDictionary(t => t.TableDefId);
        var links = (await bindings
                .ListOutputMonthLinksAsync(
                    [.. tables.Keys], [.. facts.Select(f => f.OutputCode).Distinct(StringComparer.OrdinalIgnoreCase)], ct)
                .ConfigureAwait(false))
            .ToLookup(l => l.TableDefId, l => l.Link);
        var monthNames = tables.Keys.ToDictionary(id => id, id => new MonthColumnNames(links[id], monthCodes));
        IReadOnlyList<LiveTable> live = withLiveTables && script is { RowTables.Count: > 0 }
            ? await methodologies
                .FindLiveTablesByCodesAsync(
                    [.. script.RowTables.Select(t => t.TableCode).Distinct(StringComparer.OrdinalIgnoreCase)], ct)
                .ConfigureAwait(false)
            : [];
        var current = (await bindings
                .ListCurrentTemplateVersionsAsync(
                    [.. tables.Values.Select(t => t.Version.TemplateId).Concat(live.Select(t => t.TemplateId)).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(v => v.TemplateId);

        var catalog = units is not null && script is not null && facts.Any(f => f.ColumnUnitId is not null)
            ? await units.GetAsync(ct).ConfigureAwait(false)
            : null;

        // One number is stored for a row and a result: columns of a table in different units cannot all be right.
        var severalUnits = facts
            .Where(f => f is { IsActive: true, IsColumnDeleted: false, DataType: CellDataType.Calculated, ColumnUnitId: not null })
            .GroupBy(f => (f.TableDefId, Output: f.OutputCode.ToUpperInvariant()))
            .Where(g => g.Select(f => f.ColumnUnitId).Distinct().Count() > 1)
            .SelectMany(g => g.Select(f => f.Id))
            .ToHashSet();

        return new BindingOverview(script, monthCodes)
        {
            Current = current,
            LiveTables = script is null ? [] : script.TablesOf(live, [.. tables.Values.Select(t => t.Version.TemplateId)]),
            Bindings =
            [
                .. facts
                    .Where(f => tables.ContainsKey(f.TableDefId))
                    .Select(f => new ClassifiedBinding(f, tables[f.TableDefId], StateOf(
                        f, tables[f.TableDefId], script, monthNames[f.TableDefId], catalog, severalUnits.Contains(f.Id))))
                    .OrderByDescending(b => IsCurrent(b.Table.Version, current))
                    .ThenByDescending(b => b.Table.Version.PublishedAt)
                    .ThenByDescending(b => b.Table.Version.Id)
                    .ThenBy(b => b.Fact.TableDefId)
                    .ThenBy(b => b.Fact.ColumnDefId)
                    .ThenBy(b => b.Fact.OutputCode, StringComparer.OrdinalIgnoreCase),
            ],
        };
    }

    /// <summary>Whether the version is the one its template published last.</summary>
    /// <param name="version">Version.</param>
    public bool IsCurrent(BoundTemplateVersion version) => IsCurrent(version, Current);

    /// <summary>The short answer: the automatic part in numbers, the rest as groups.</summary>
    public BindingSummaryDto Summarize()
    {
        var bound = Bindings.ToLookup(b => b.Table.Version.Id);
        var versions = Bindings
            .Select(b => b.Table.Version)
            .Concat(LiveTables.Select(t => Current.GetValueOrDefault(t.TemplateId)).OfType<BoundTemplateVersion>())
            .DistinctBy(v => v.Id)
            .OrderByDescending(IsCurrent)
            .ThenByDescending(v => v.PublishedAt)
            .ThenByDescending(v => v.Id);

        return new BindingSummaryDto(
            ScriptVersion,
            Bindings.Count,
            [
                .. versions.Select(v =>
                {
                    var own = bound[v.Id].ToList();
                    var found = own
                        .Where(b => b.State != BindingState.Automatic)
                        .Select(b => new Finding(b.State, b.Table.Code, b.Fact.OutputCode, 1))
                        .Concat(IsCurrent(v) ? Missing(v, own) : []);

                    return new BindingTemplateVersionDto(
                        v.Id, v.TemplateCode, v.TemplateNameL10n, v.Version, v.Status, IsCurrent(v),
                        CountsOf(own.Where(b => b.State == BindingState.Automatic)
                            .Select(b => new Finding(b.State, b.Table.Code, b.Fact.OutputCode, 1))),
                        Group(found));
                }),
            ]);
    }

    private static bool IsCurrent(BoundTemplateVersion version, IReadOnlyDictionary<int, BoundTemplateVersion> current)
        => current.TryGetValue(version.TemplateId, out var latest) && latest.Id == version.Id;

    private static BindingState StateOf(
        BindingFact fact, BoundTable table, ScriptRule? script, MonthColumnNames monthNames, UnitCatalogSnapshot? catalog, bool hasSeveralUnits)
    {
        if (fact.IsColumnDeleted || table.IsDeleted)
        {
            return BindingState.ColumnDeleted;
        }

        if (!fact.IsActive)
        {
            return BindingState.SwitchedOff;
        }

        if (script is null)
        {
            return BindingState.NotCompared;
        }

        if (!script.OutputCodes.Contains(fact.OutputCode))
        {
            return BindingState.OutputMissing;
        }

        if (catalog is not null
            && script.OutputUnits.TryGetValue(fact.OutputCode, out var unitCode)
            && catalog.Units.TryGetValue(unitCode, out var unit)
            && OutputColumnUnits.AreOfOtherDimension(unit.Id, fact.ColumnUnitId, catalog))
        {
            return BindingState.OtherUnit;
        }

        if (hasSeveralUnits)
        {
            return BindingState.SeveralUnits;
        }

        if (fact.MatchJson != ScriptOutputColumns.WholeTable
            && !BindingPredicate.AreEquivalent(fact.MatchJson, ScriptOutputColumns.WholeTable))
        {
            return BindingState.Condition;
        }

        if (!ScriptOutputColumns.NamesTable(script.RowTables, table.Version.TemplateCode, table.Code))
        {
            return BindingState.OtherTable;
        }

        if (fact.DataType != CellDataType.Calculated)
        {
            return BindingState.FormulaColumn;
        }

        return ScriptOutputColumns.IsColumnOf(
            fact.OutputCode,
            new LiveColumn(fact.ColumnDefId, fact.ColumnCode, fact.DataType, fact.IsMonthColumn, fact.MonthNumber, UnitId: null),
            monthNames)
            ? BindingState.Automatic
            : BindingState.OtherName;
    }

    /// <summary>Outputs of the script that reach no column of the current version, and columns the next publication would connect.</summary>
    private IEnumerable<Finding> Missing(BoundTemplateVersion version, List<ClassifiedBinding> own)
    {
        if (_script is null)
        {
            yield break;
        }

        // A script without «rows from» runs where a person has bound it: there is no table to blame, only the output.
        if (_script.RowTables.Count == 0)
        {
            var shown = OutputsOf(own);
            foreach (var output in _script.Outputs.Where(o => own.Count > 0 && !shown.Contains(o)))
            {
                yield return new Finding(BindingState.OutputWithoutColumn, null, output, 0);
            }

            yield break;
        }

        var byTable = own.ToLookup(b => b.Fact.TableDefId);
        foreach (var table in LiveTables.Where(t => t.TemplateVersionId == version.Id))
        {
            var bound = byTable[table.TableDefId].ToList();
            var shown = OutputsOf(bound);
            var pairs = bound
                .Select(b => (b.Fact.ColumnDefId, b.Fact.OutputCode.ToUpperInvariant()))
                .ToHashSet();
            var monthNames = table.MonthNames(_monthCodes);
            var ownerless = table.Columns
                .Where(c => c is { DataType: CellDataType.Calculated, IsMonthColumn: true, MonthNumber: not null }
                            && monthNames.NamesOf(c.Id, c.Code, c.MonthNumber).Count == 0
                            && !_script.OutputCodes.Contains(c.Code))
                .Select(c => (int)c.MonthNumber!.Value)
                .ToHashSet();
            foreach (var output in _script.Outputs)
            {
                // A column kept once for the year is not connected by a publication (E17); one that is connected already counts.
                var columns = ScriptOutputColumns.Of(table, output, monthNames)
                    .Where(c => pairs.Contains((c.Id, output.ToUpperInvariant())) || !table.KeepsOnceForYear(c)).ToList();
                var free = columns.Count(c => !pairs.Contains((c.Id, output.ToUpperInvariant())));
                if (free > 0)
                {
                    yield return new Finding(BindingState.NotConnected, table.TableCode, output, free);
                }
                else if (columns.Count == 0 && !shown.Contains(output))
                {
                    yield return new Finding(BindingState.OutputWithoutColumn, table.TableCode, output, 0);
                }

                // The template links the output for some months only. The other months have result columns that belong to nobody: the
                // result of such a month is neither shown nor read, whatever the code of the column looks like.
                var unlinked = columns.Count > 0 && monthNames.IsLinked(output)
                    ? ownerless.Where(m => monthNames.LinkedColumnOf(output, m) is null).Order().ToArray()
                    : [];
                if (unlinked.Length > 0)
                {
                    yield return new Finding(BindingState.MonthNotLinked, table.TableCode, output, 0) { Months = unlinked };
                }
            }
        }
    }

    private static HashSet<string> OutputsOf(IEnumerable<ClassifiedBinding> bindings)
        => bindings
            .Where(b => b.State != BindingState.ColumnDeleted)
            .Select(b => b.Fact.OutputCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>One line for all tables that have the same problem with the same outputs.</summary>
    private static List<BindingIssueDto> Group(IEnumerable<Finding> findings)
        =>
        [
            .. findings
                .GroupBy(f => (f.State, Table: f.Table?.ToUpperInvariant(), Months: string.Join(',', f.Months)))
                .Select(g => (g.Key.State, g.Key.Months, Items: g.ToList(), Outputs: Distinct(g.Select(f => f.Output))))
                .GroupBy(t => (t.State, t.Months, Outputs: string.Join('\u0001', t.Outputs).ToUpperInvariant()))
                .Select(g =>
                {
                    var items = g.SelectMany(t => t.Items).ToList();
                    return new BindingIssueDto(
                        g.Key.State,
                        [.. Distinct(items.Select(f => f.Table).OfType<string>()).Take(MaxNames)],
                        [.. g.First().Outputs.Take(MaxNames)],
                        CountsOf(items),
                        items[0].Months);
                })
                .OrderBy(i => i.State)
                .ThenByDescending(i => i.Counts.Pairs)
                .ThenBy(i => i.TableCodes.Count > 0 ? i.TableCodes[0] : string.Empty, StringComparer.OrdinalIgnoreCase),
        ];

    private static List<string> Distinct(IEnumerable<string> codes)
        => [.. codes.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    private static BindingCountsDto CountsOf(IEnumerable<Finding> findings)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pairs = new HashSet<(string, string)>();
        var columns = 0;
        foreach (var finding in findings)
        {
            if (finding.Table is not null)
            {
                tables.Add(finding.Table);
            }

            outputs.Add(finding.Output);
            pairs.Add((finding.Table?.ToUpperInvariant() ?? string.Empty, finding.Output.ToUpperInvariant()));
            columns += finding.Columns;
        }

        return new BindingCountsDto(tables.Count, outputs.Count, pairs.Count, columns);
    }

    /// <summary>What the script in force says about tables and outputs.</summary>
    private sealed class ScriptRule(string version, CompiledScript script)
    {
        /// <summary>Script version.</summary>
        public string Version { get; } = version;

        /// <summary>Tables whose rows the script calculates.</summary>
        public IReadOnlyList<TableRef> RowTables { get; } = [.. ScriptOutputColumns.RowTables(script)];

        /// <summary>Outputs in the order of the script.</summary>
        public IReadOnlyList<string> Outputs { get; } = [.. script.Outputs.Select(o => o.Code)];

        /// <summary>The same outputs for a search.</summary>
        public HashSet<string> OutputCodes { get; } = script.Outputs.Select(o => o.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>Unit of each output.</summary>
        public Dictionary<string, string> OutputUnits { get; } = script.Outputs
            .GroupBy(o => o.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().UnitCode, StringComparer.OrdinalIgnoreCase);

        /// <summary>The script the page calls current: in force on the date, otherwise the newest draft, otherwise the newest.</summary>
        /// <param name="methodology">Methodology with its versions.</param>
        /// <param name="on">Date.</param>
        public static ScriptRule? Of(Methodology methodology, DateOnly on)
        {
            var version = methodology.VersionOn(on) is { } inForce && HasScript(inForce)
                ? inForce
                : methodology.Versions
                    .Where(HasScript)
                    .OrderByDescending(v => v.Status == TemplateVersionStatus.Draft)
                    .ThenByDescending(v => v.Id)
                    .FirstOrDefault();
            if (version is null)
            {
                return null;
            }

            // Tables and outputs do not need the libraries: an unresolved import is a diagnostic, the script itself is still built.
            var compiled = ScriptCompiler.Compile(
                    version.ScriptText!,
                    new ScriptCompileOptions(
                        version.NumericMode,
                        methodology.Kind == MethodologyKind.Library,
                        IsModuleLevel: ScriptSourceCompiler.IsModuleLevel(methodology, version)))
                .Script;
            return compiled is null ? null : new ScriptRule(version.Version, compiled);
        }

        /// <summary>
        /// The tables a publication of the script would bind. A code found in several templates is refused by the publication until
        /// the script names the template: then only templates that are bound already say anything about this methodology. Of
        /// several tables with one code in a template the publication takes the first (<see cref="ScriptEnvironmentChecker"/>).
        /// </summary>
        /// <param name="live">Current tables with the codes of the script.</param>
        /// <param name="boundTemplates">Templates the methodology is bound to.</param>
        public IReadOnlyList<LiveTable> TablesOf(IReadOnlyList<LiveTable> live, HashSet<int> boundTemplates)
            =>
            [
                .. live
                    .Where(t => ScriptOutputColumns.NamesTable(RowTables, t.TemplateCode, t.TableCode))
                    .GroupBy(t => t.TableCode, StringComparer.OrdinalIgnoreCase)
                    .SelectMany(g => g.Select(t => t.TemplateId).Distinct().Count() == 1
                        ? g
                        : g.Where(t => boundTemplates.Contains(t.TemplateId)
                                       || RowTables.Any(r => string.Equals(r.TemplateCode, t.TemplateCode, StringComparison.OrdinalIgnoreCase))))
                    .GroupBy(t => (t.TemplateId, t.TableCode.ToUpperInvariant()))
                    .Select(g => g.MinBy(t => t.TableDefId)!),
            ];

        private static bool HasScript(MethodologyVersion version)
            => version is { Engine: MethodologyEngine.Script, ScriptText.Length: > 0 };
    }

    private sealed record Finding(BindingState State, string? Table, string Output, int Columns)
    {
        /// <summary>Months the finding is about; empty when it is about the output as a whole.</summary>
        public IReadOnlyList<int> Months { get; init; } = [];
    }
}
