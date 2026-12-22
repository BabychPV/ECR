using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Calculations.RegistryReads;

/// <summary>
/// fx-registry-use-complete: the single answer to "which registries can this version read". Every writer of <c>cfg.RegistryUse</c>
/// for methodologies asks here.
/// </summary>
/// <remarks>
/// <para>
/// The answer may be too wide, never too narrow: a missing registry leaves results silently wrong, an extra one only marks a month that
/// did not have to be marked. When the source of an entry cannot be proven, the answer is the same set the run loads - all lookup
/// registries of the bound tables (<c>ScriptCalculationModule.ResolveRegistryIdsAsync</c>).
/// </para>
/// <para>A registry name that is not a literal is not followed: the run never loads such a registry, the result is <c>#REF</c>.</para>
/// </remarks>
public sealed class RegistryReadResolver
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

    /// <summary>Arguments of the calls of a function: parameter → expressions with the scope of the caller.</summary>
    private readonly Dictionary<(RegistryReadScope Scope, string Parameter), List<(AstNode Node, RegistryReadScope Scope)>> _arguments = [];

    private RegistryReadResolver(IReadOnlyList<RegistryReadScope> scopes, IReadOnlyList<LookupColumn> columns, IRegistryShapeSource shapes)
    {
        _scopes = scopes;
        _columns = columns.ToLookup(c => c.Code, c => c.RegistryCode, StringComparer.OrdinalIgnoreCase);
        _lookupRegistries = columns.Select(c => c.RegistryCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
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

        foreach (var column in columns.Where(c => c.HasDefault))
        {
            resolver.Add(column.RegistryCode, RegistryReadReasons.ColumnDefault);
        }

        return (
            [.. resolver._found.Where(f => !resolver._named.Contains(f.Key))
                .OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select(f => new RegistryRead(f.Key, f.Value))],
            resolver._unproven);
    }

    private bool _unproven;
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
            Owners(registry);
        }
    }

    private void AddNamed(string registry, RegistryReadScope scope)
    {
        if (scope.Name.Length > 0)
        {
            Add(registry, RegistryReadReasons.Library);
            return;
        }

        if (_named.Add(registry))
        {
            Owners(registry);
        }
    }

    /// <summary>A part is visible only while its owner is (<c>RegistryResolver.VisibleWithCompositionParents</c>).</summary>
    private void Owners(string registry)
    {
        foreach (var field in _shapes.FindRegistry(registry)?.Fields ?? [])
        {
            if (field is { IsComposition: true, LookupRegistryCode: { } owner })
            {
                Add(owner, RegistryReadReasons.ThroughRegistry);
            }
        }
    }

    private void CollectCalls(AstNode node, RegistryReadScope scope)
    {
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
        if (node is RowFieldNode field && row is not null)
        {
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
        var (registries, proven) = Entries(call.Arguments[0], row, scope, new HashSet<AstNode>(ReferenceEqualityComparer.Instance));
        if (!proven)
        {
            _unproven = true;
            foreach (var registry in _lookupRegistries)
            {
                Add(registry, RegistryReadReasons.PossibleLookupColumn);
                registries.Add(registry);
            }
        }

        var path = call.Arguments[1] is LiteralNode { Value: string text } ? text.Split('.') : null;
        foreach (var registry in registries)
        {
            Path(registry, path);
        }
    }

    /// <summary>Registries on a path; <c>null</c> - the path is not a literal: everything reachable, as the snapshot loader does.</summary>
    private void Path(string registry, IReadOnlyList<string>? path)
    {
        if (path is null)
        {
            var pending = new Stack<string>([registry]);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { registry };
            while (pending.TryPop(out var current))
            {
                foreach (var target in (_shapes.FindRegistry(current)?.Fields ?? []).Select(f => f.LookupRegistryCode).OfType<string>().Where(seen.Add))
                {
                    Add(target, RegistryReadReasons.ThroughRegistry);
                    pending.Push(target);
                }
            }

            return;
        }

        foreach (var target in Targets(registry, path))
        {
            Add(target, RegistryReadReasons.ThroughRegistry);
        }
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

    /// <summary>
    /// Registries whose entry the expression can give; <c>false</c> - something here could give an entry of a registry we do not know.
    /// </summary>
    private (HashSet<string> Registries, bool Proven) Entries(
        AstNode node, string? row, RegistryReadScope scope, HashSet<AstNode> seen)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!seen.Add(node))
        {
            return (result, true);
        }

        var proven = true;
        void Union(AstNode part, RegistryReadScope owner)
        {
            var (registries, known) = Entries(part, row, owner, seen);
            result.UnionWith(registries);
            proven &= known;
        }

        switch (node)
        {
            case LiteralNode { Value: null }:
                break;
            case FunctionNode call when Named(call) is { } code && call.Name is RegistryForms.Find or RegistryForms.One or "$entry":
                result.Add(code);
                break;
            case FunctionNode { Name: "$key" } key when key.Arguments is [LiteralNode { Value: string column }]:
                proven = FromColumn(column, result);
                break;
            case SymbolReferenceNode { Kind: SymbolKind.Argument } argument:
                proven = FromColumn(argument.Name, result);
                break;
            case SymbolReferenceNode { Kind: SymbolKind.Formula } name:
                var definitions = Definitions(name.Name, scope);

                // A parameter of a function that nothing calls: the function never runs.
                proven = definitions.Count > 0
                         || (!_calledFromOutside && scope.Functions.Values.Any(f => f.Parameters.Contains(name.Name, StringComparer.Ordinal)));
                foreach (var (definition, owner) in definitions)
                {
                    Union(definition, owner);
                }

                break;
            case ConditionalNode conditional:
                Union(conditional.WhenTrue, scope);
                Union(conditional.WhenFalse, scope);
                break;
            case FunctionNode { Name: "if", Arguments.Count: 3 } choice:
                Union(choice.Arguments[1], scope);
                Union(choice.Arguments[2], scope);
                break;
            case FunctionNode call when string.Equals(call.Name, "IFERROR", StringComparison.OrdinalIgnoreCase):
                foreach (var argument in call.Arguments)
                {
                    Union(argument, scope);
                }

                break;
            case FunctionNode call when Function(call.Name, scope) is { } function:
                Union(function.Body, function.Scope);
                break;
            case FunctionNode { Name: RegistryForms.Field, Arguments: [var entry, LiteralNode { Value: string text }] }:
                var (sources, known) = Entries(entry, row, scope, seen);
                proven = known;
                result.UnionWith(sources.Select(r => Targets(r, text.Split('.')).LastOrDefault()).OfType<string>());
                break;
            case RowFieldNode field when row is not null:
                if (Targets(row, field.Path).LastOrDefault() is { } last)
                {
                    result.Add(last);
                }

                break;
            default:
                proven = false;
                break;
        }

        return (result, proven);
    }

    private bool FromColumn(string column, HashSet<string> result)
    {
        if (!_columns.Contains(column))
        {
            return false;
        }

        foreach (var registry in _columns[column])
        {
            Add(registry, RegistryReadReasons.LookupColumn);
            result.Add(registry);
        }

        return true;
    }

    /// <summary>
    /// What a name can stand for: a definition of its own scope, the arguments of a function, or - for a library parameter and an imported
    /// formula - a definition of another scope.
    /// </summary>
    private List<(AstNode Node, RegistryReadScope Scope)> Definitions(string name, RegistryReadScope scope)
    {
        List<(AstNode, RegistryReadScope)> own = [.. scope.Names[name].Select(n => (n, scope))];
        if (_arguments.TryGetValue((scope, name), out var arguments))
        {
            own.AddRange(arguments);
        }

        return own.Count > 0 ? own : [.. _scopes.Where(s => s != scope).SelectMany(s => s.Names[name].Select(n => (n, s)))];
    }

    private (RegistryReadScope Scope, IReadOnlyList<string> Parameters, AstNode Body)? Function(string call, RegistryReadScope scope)
    {
        const string prefix = "$call:";
        if (!call.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var name = call[prefix.Length..];
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var owner = dot < 0 ? scope : _scopes.FirstOrDefault(s => string.Equals(s.Name, name[..dot], StringComparison.Ordinal));
        return owner is not null && owner.Functions.TryGetValue(name[(dot + 1)..], out var function)
            ? (owner, function.Parameters, function.Body)
            : null;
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
