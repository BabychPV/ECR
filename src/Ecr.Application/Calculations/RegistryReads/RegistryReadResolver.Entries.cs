using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Calculations.RegistryReads;

/// <summary>Whose entry an expression can give.</summary>
public sealed partial class RegistryReadResolver
{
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
}
