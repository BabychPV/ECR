using System.Runtime.CompilerServices;
using Ecr.Application.Templates;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Calculations.RegistryReads;

/// <summary>Whose entry an expression can give.</summary>
public sealed partial class RegistryReadResolver
{
    /// <summary>What is known so far about the entry an expression gives, in a scope and inside an aggregate over <c>Row</c>.</summary>
    private readonly Dictionary<EntrySource, EntryRegistries> _entries = [];
    private readonly HashSet<EntrySource> _visited = [];
    private bool _changed;

    /// <summary>
    /// Registries whose entry the expression can give; <c>false</c> - something here could give an entry of a registry we do not know.
    /// </summary>
    /// <remarks>
    /// Names can form a cycle (a parameter is named as a variable, a function is applied to its own result), so the answer is repeated until
    /// it stops growing. One pass visits each expression once; a repeated visit takes what is known by then.
    /// </remarks>
    private (IReadOnlyCollection<string> Registries, bool Proven) Entries(AstNode node, string? row, RegistryReadScope scope)
    {
        EntryRegistries result;
        do
        {
            _changed = false;
            _visited.Clear();
            result = Visit(node, row, scope);
        }
        while (_changed);

        return ([.. result.Registries], result.Proven);
    }

    private EntryRegistries Visit(AstNode node, string? row, RegistryReadScope scope)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        var key = new EntrySource(node, row, scope);
        if (!_entries.TryGetValue(key, out var known))
        {
            _entries[key] = known = new EntryRegistries(new HashSet<string>(StringComparer.OrdinalIgnoreCase), true);
        }

        if (!_visited.Add(key))
        {
            return known;
        }

        var (registries, proven) = Sources(node, row, scope);
        var before = known.Registries.Count;
        known.Registries.UnionWith(registries);
        _changed |= known.Registries.Count > before || (known.Proven && !proven);
        return _entries[key] = known with { Proven = known.Proven && proven };
    }

    private EntryRegistries Sources(AstNode node, string? row, RegistryReadScope scope)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var proven = true;
        List<(AstNode Node, RegistryReadScope Scope)> parts = [];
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
            case SymbolReferenceNode { Kind: SymbolKind.Header } header:
                proven = FromColumn(TemplateRegistryUses.HeaderColumnCode(header.Name), result);
                break;
            case SymbolReferenceNode { Kind: SymbolKind.Formula } name:
                var definitions = Definitions(name.Name, scope);

                // A parameter of a library that is published: importers call the function too, with entries we do not see. Otherwise a
                // parameter without arguments belongs to a function that never runs.
                var parameter = scope.Functions.Values.Any(f => f.Parameters.Contains(name.Name, StringComparer.Ordinal));
                proven = parameter ? !_calledFromOutside || !ReferenceEquals(scope, _scopes[0]) : definitions.Count > 0;
                parts.AddRange(definitions);
                break;
            case ConditionalNode conditional:
                parts.AddRange([(conditional.WhenTrue, scope), (conditional.WhenFalse, scope)]);
                break;
            case FunctionNode { Name: "if", Arguments.Count: 3 } choice:
                parts.AddRange([(choice.Arguments[1], scope), (choice.Arguments[2], scope)]);
                break;
            case FunctionNode call when string.Equals(call.Name, "IFERROR", StringComparison.OrdinalIgnoreCase):
                parts.AddRange(call.Arguments.Select(a => (a, scope)));
                break;
            case FunctionNode call when Function(call.Name, scope) is { } function:
                parts.Add((function.Body, function.Scope));
                break;
            case FunctionNode { Name: RegistryForms.Field, Arguments: [var entry, LiteralNode { Value: string text }] }:
                (var sources, proven) = Visit(entry, row, scope);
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

        // What the expression can stand for: any of the parts.
        foreach (var (part, owner) in parts)
        {
            var (registries, known) = Visit(part, row, owner);
            result.UnionWith(registries);
            proven &= known;
        }

        return new EntryRegistries(result, proven);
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

        // The columns of a library say nothing about the tables of its importers.
        return !_calledFromOutside;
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

    /// <summary>Registries of an entry; not proven - it can also belong to a registry we do not know.</summary>
    private readonly record struct EntryRegistries(HashSet<string> Registries, bool Proven);

    /// <summary>The node by reference: equal texts in different places can have different names behind them.</summary>
    private readonly struct EntrySource(AstNode node, string? row, RegistryReadScope scope) : IEquatable<EntrySource>
    {
        private readonly AstNode _node = node;
        private readonly string? _row = row;
        private readonly RegistryReadScope _scope = scope;

        public bool Equals(EntrySource other)
            => ReferenceEquals(_node, other._node) && ReferenceEquals(_scope, other._scope)
               && string.Equals(_row, other._row, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is EntrySource other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(
                RuntimeHelpers.GetHashCode(_node), RuntimeHelpers.GetHashCode(_scope),
                StringComparer.OrdinalIgnoreCase.GetHashCode(_row ?? string.Empty));
    }
}
