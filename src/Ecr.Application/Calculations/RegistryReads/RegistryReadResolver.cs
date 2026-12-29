using System.Runtime.CompilerServices;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Calculations.RegistryReads;

/// <summary>A field a version reads: the registry of the entry and the path from it.</summary>
/// <param name="RegistryCode">Registry the path starts from.</param>
/// <param name="Path">Field codes; <c>null</c> - the path is computed, so any field on the way may be read.</param>
public sealed record RegistryFieldRead(string RegistryCode, IReadOnlyList<string>? Path);

/// <summary>Fields that <c>DOCVALUE</c> picks rows of another document by: a read of that registry field too.</summary>
public static class SourceDocumentFieldReads
{
    /// <summary>The reads of the expressions.</summary>
    /// <param name="roots">Parsed expressions.</param>
    public static IReadOnlyList<RegistryFieldRead> Of(IEnumerable<AstNode?> roots)
        => [.. SourceTableReads.OfAll(roots)
            .Where(r => r is { RegistryCode: not null, RegistryField: not null })
            .Select(r => new RegistryFieldRead(r.RegistryCode!, [r.RegistryField!]))];
}

/// <summary>
/// fx-registry-use-complete: the single answer to "which registries can this version read". Every writer of <c>cfg.RegistryUse</c>
/// for methodologies asks here.
/// </summary>
/// <remarks>
/// <para>
/// The answer may be too wide, never too narrow: a missing registry leaves results silently wrong, an extra one only marks a month that
/// did not have to be marked. When the source of an entry cannot be proven, it can be an entry of every registry the run loads: the lookup
/// registries of the bound tables, the registries named in the text (<c>ScriptCalculationModule.ResolveRegistryIdsAsync</c>) and all that
/// these refer to (<c>RegistrySnapshotLoader</c>).
/// </para>
/// <para>A registry name that is not a literal is not followed: the run never loads such a registry, the result is <c>#REF</c>.</para>
/// </remarks>
public sealed partial class RegistryReadResolver
{
    /// <summary>Weakest last: one registry keeps the strongest reason.</summary>
    private static readonly string[] Strength =
    [
        RegistryReadReasons.LookupColumn, RegistryReadReasons.ThroughRegistry, RegistryReadReasons.Library,
        RegistryReadReasons.ColumnDefault, RegistryReadReasons.PossibleLookupColumn,
    ];

    private readonly IReadOnlyList<RegistryReadScope> _scopes;
    private readonly ILookup<string, string> _columns;
    private readonly HashSet<string> _lookupRegistries;
    private readonly IRegistryShapeSource _shapes;
    private readonly Dictionary<string, string> _found = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _named = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registries the run starts its load from: the lookup columns and every name in the text, also of a library.</summary>
    private readonly HashSet<string> _loaded;

    private readonly List<RegistryFieldRead> _fieldReads = [];

    /// <summary>Paths read from an entry of unknown source (<c>null</c> - the path is not a literal). Walked last: all names are known then.</summary>
    private readonly List<string[]?> _unprovenPaths = [];

    /// <summary>Arguments of the calls of a function: parameter → expressions with the scope of the caller.</summary>
    private readonly Dictionary<(RegistryReadScope Scope, string Parameter), List<(AstNode Node, RegistryReadScope Scope)>> _arguments = [];

    private RegistryReadResolver(IReadOnlyList<RegistryReadScope> scopes, IReadOnlyList<LookupColumn> columns, IRegistryShapeSource shapes)
    {
        _scopes = scopes;
        _columns = columns.ToLookup(c => c.Code, c => c.RegistryCode, StringComparer.OrdinalIgnoreCase);
        _lookupRegistries = columns.Select(c => c.RegistryCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _loaded = new HashSet<string>(_lookupRegistries, StringComparer.OrdinalIgnoreCase);
        _shapes = shapes;
    }

    /// <summary>Registries that can be read, except those the version names in its own text (these have their own records).</summary>
    /// <param name="scopes">The version first, then its libraries.</param>
    /// <param name="columns">Lookup columns of the bound tables; a library has none.</param>
    /// <param name="shapes">Registry definitions.</param>
    /// <param name="calledFromOutside">The version is a library: its functions are called with entries we do not see here.</param>
    /// <returns>One line per registry with the strongest reason; whether the source of some entry could not be proven.</returns>
    public static (IReadOnlyList<RegistryRead> Reads, bool ReadsUnprovenEntries) Resolve(
        IReadOnlyList<RegistryReadScope> scopes, IReadOnlyList<LookupColumn> columns, IRegistryShapeSource shapes,
        bool calledFromOutside = false)
    {
        var resolver = Run(scopes, columns, shapes, calledFromOutside);
        return (
            [.. resolver._found.Where(f => !resolver._named.Contains(f.Key))
                .OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select(f => new RegistryRead(f.Key, f.Value))],
            resolver._unprovenPaths.Count > 0);
    }

    /// <summary>
    /// Every field the expressions can read, by the same walk as <see cref="Resolve"/>. An entry of unknown source gives the path for
    /// every registry it can belong to: the answer is never narrower than what the run can do.
    /// </summary>
    /// <param name="scopes">The version first, then its libraries.</param>
    /// <param name="columns">Lookup columns of the bound tables.</param>
    /// <param name="shapes">Registry definitions.</param>
    /// <param name="calledFromOutside">The version is a library.</param>
    /// <param name="everyRegistry">
    /// All registries. A library reads entries its importer hands over, and which registry they belong to is not in its text: such a
    /// read counts for every registry that has the field.
    /// </param>
    public static IReadOnlyList<RegistryFieldRead> FieldReads(
        IReadOnlyList<RegistryReadScope> scopes, IReadOnlyList<LookupColumn> columns, IRegistryShapeSource shapes,
        bool calledFromOutside = false, IEnumerable<string>? everyRegistry = null)
    {
        var run = Run(scopes, columns, shapes, calledFromOutside);
        if (!calledFromOutside || everyRegistry is null || run._unprovenPaths.Count == 0)
        {
            return run._fieldReads;
        }

        return
        [
            .. run._fieldReads,
            .. everyRegistry.SelectMany(registry => run._unprovenPaths
                .Where(path => path is null || shapes.FindRegistry(registry)?.FindField(path[0]) is not null)
                .Select(path => new RegistryFieldRead(registry, path))),
        ];
    }

    private static RegistryReadResolver Run(
        IReadOnlyList<RegistryReadScope> scopes, IReadOnlyList<LookupColumn> columns, IRegistryShapeSource shapes,
        bool calledFromOutside)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(shapes);

        var resolver = new RegistryReadResolver(scopes, columns, shapes) { _calledFromOutside = calledFromOutside };
        foreach (var scope in scopes)
        {
            foreach (var root in scope.Roots)
            {
                resolver.CollectCalls(root, scope);
            }
        }

        foreach (var scope in scopes)
        {
            foreach (var root in scope.Roots)
            {
                resolver.Walk(root, null, scope);
            }
        }

        resolver.WalkUnprovenPaths();
        foreach (var column in columns.Where(c => c.HasDefault))
        {
            resolver.Add(column.RegistryCode, RegistryReadReasons.ColumnDefault);
        }

        return resolver;
    }

    private bool _calledFromOutside;

    private void Add(string registry, string reason)
    {
        if (_found.TryGetValue(registry, out var known) && Array.IndexOf(Strength, known) <= Array.IndexOf(Strength, reason))
        {
            return;
        }

        var first = known is null;
        _found[registry] = reason;
        if (first)
        {
            Owners(registry, reason == RegistryReadReasons.PossibleLookupColumn ? reason : RegistryReadReasons.ThroughRegistry);
        }
    }

    private void AddNamed(string registry, RegistryReadScope scope)
    {
        _loaded.Add(registry);
        if (scope.Name.Length > 0)
        {
            Add(registry, RegistryReadReasons.Library);
            return;
        }

        if (_named.Add(registry))
        {
            Owners(registry, RegistryReadReasons.ThroughRegistry);
        }
    }

    /// <summary>A part is visible only while its owner is (<c>RegistryResolver.VisibleWithCompositionParents</c>).</summary>
    private void Owners(string registry, string reason)
    {
        foreach (var field in _shapes.FindRegistry(registry)?.Fields ?? [])
        {
            if (field is { IsComposition: true, LookupRegistryCode: { } owner })
            {
                Add(owner, reason);
            }
        }
    }

    private void CollectCalls(AstNode node, RegistryReadScope scope)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (node is FunctionNode call && Function(call.Name, scope) is { } function)
        {
            for (var i = 0; i < Math.Min(call.Arguments.Count, function.Parameters.Count); i++)
            {
                var key = (function.Scope, function.Parameters[i]);
                if (!_arguments.TryGetValue(key, out var list))
                {
                    _arguments[key] = list = [];
                }

                list.Add((call.Arguments[i], scope));
            }
        }

        foreach (var child in Children(node))
        {
            CollectCalls(child, scope);
        }
    }

    private void Walk(AstNode node, string? row, RegistryReadScope scope)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (node is RowFieldNode field && row is not null)
        {
            _fieldReads.Add(new RegistryFieldRead(row, field.Path));
            Path(row, field.Path);
            return;
        }

        string? opened = null;
        if (node is FunctionNode call)
        {
            if (call.Name == RegistryForms.Field && call.Arguments.Count == 2)
            {
                ReadField(call, row, scope);
            }
            else if (Named(call) is { } code)
            {
                AddNamed(code, scope);
                if (call.Name == RegistryForms.Find)
                {
                    // The values of the key are compared: a changed one finds nothing or another record. Shapes without keys add nothing.
                    _fieldReads.AddRange((_shapes.FindRegistry(code)?.Keys.FirstOrDefault(k => k.IsPrimary)?.FieldCodes ?? [])
                        .Select(field => new RegistryFieldRead(code, [field])));
                }

                opened = RegistryForms.RowScopeNames.Contains(call.Name) ? code : null;
            }

            for (var i = 0; i < call.Arguments.Count; i++)
            {
                Walk(call.Arguments[i], opened is not null && i > 0 ? opened : row, scope);
            }

            return;
        }

        foreach (var child in Children(node))
        {
            Walk(child, row, scope);
        }
    }

    /// <summary><c>REGFIELD(entry, 'A.B')</c>: the registries of the entry, then every registry on the path.</summary>
    private void ReadField(FunctionNode call, string? row, RegistryReadScope scope)
    {
        var (registries, proven) = Entries(call.Arguments[0], row, scope);
        var path = call.Arguments[1] is LiteralNode { Value: string text } ? text.Split('.') : null;
        if (!proven)
        {
            _unprovenPaths.Add(path);
        }

        foreach (var registry in registries)
        {
            _fieldReads.Add(new RegistryFieldRead(registry, path));
            Path(registry, path);
        }
    }

    /// <summary>
    /// An entry of unknown source: every loaded registry that has the field, and the path from it. The lookup registries count without that
    /// condition.
    /// </summary>
    private void WalkUnprovenPaths()
    {
        if (_unprovenPaths.Count == 0)
        {
            return;
        }

        foreach (var registry in Reachable(_loaded))
        {
            foreach (var path in _unprovenPaths)
            {
                if (path is null || _lookupRegistries.Contains(registry) || _shapes.FindRegistry(registry)?.FindField(path[0]) is not null)
                {
                    _fieldReads.Add(new RegistryFieldRead(registry, path));
                    Add(registry, RegistryReadReasons.PossibleLookupColumn);
                    Path(registry, path, RegistryReadReasons.PossibleLookupColumn);
                }
            }
        }
    }

    /// <summary>Registries on a path; <c>null</c> - the path is not a literal: everything reachable, as the snapshot loader does.</summary>
    private void Path(string registry, IReadOnlyList<string>? path, string reason = RegistryReadReasons.ThroughRegistry)
    {
        foreach (var target in path is null ? Reachable([registry]).Skip(1) : Targets(registry, path))
        {
            Add(target, reason);
        }
    }

    /// <summary>The registries, then everything their lookup fields refer to.</summary>
    private List<string> Reachable(IEnumerable<string> registries)
    {
        List<string> result = [.. registries];
        var seen = result.ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < result.Count; i++)
        {
            result.AddRange((_shapes.FindRegistry(result[i])?.Fields ?? []).Select(f => f.LookupRegistryCode).OfType<string>().Where(seen.Add));
        }

        return result;
    }

    /// <summary>Registries behind the lookup fields of the path, in order. The last one counts: a closed target gives <c>#REF</c>.</summary>
    private IEnumerable<string> Targets(string registry, IReadOnlyList<string> path)
    {
        var current = registry;
        foreach (var code in path)
        {
            if (_shapes.FindRegistry(current)?.FindField(code) is not { DataType: CellDataType.Lookup, LookupRegistryCode: { } target })
            {
                yield break;
            }

            yield return target;
            current = target;
        }
    }

    private static string? Named(FunctionNode call)
        => call.Arguments.Count > 0
           && call.Name != RegistryForms.Field
           && (call.Name == "$entry" || RegistryForms.Handles(call.Name, ExpressionDialect.Methodology))
            ? ReferenceResolver.RegistryCodeLiteral(call.Arguments[0])
            : null;

    private static IEnumerable<AstNode> Children(AstNode node) => node switch
    {
        FunctionNode call => call.Arguments,
        BinaryNode binary => [binary.Left, binary.Right],
        UnaryNode unary => [unary.Operand],
        ConditionalNode conditional => [conditional.Condition, conditional.WhenTrue, conditional.WhenFalse],
        _ => [],
    };
}
