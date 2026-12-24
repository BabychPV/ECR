using Ecr.Expressions.Ast;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.RegistryReads;

/// <summary>Expressions with their own names: the version itself, or one library.</summary>
/// <param name="Name">Library name as it is written in a call (<c>LIB.f()</c>); empty - the version itself.</param>
/// <param name="Roots">Every expression that is calculated.</param>
/// <param name="Names">Variable or formula → its expressions (several, when it is assigned in branches).</param>
/// <param name="Functions">User functions: parameters and body.</param>
public sealed record RegistryReadScope(
    string Name,
    IReadOnlyList<AstNode> Roots,
    ILookup<string, AstNode> Names,
    IReadOnlyDictionary<string, (IReadOnlyList<string> Parameters, AstNode Body)> Functions);

/// <summary>Scopes of a script and of a formula version, for <see cref="RegistryReadResolver"/>.</summary>
public static class RegistryReadScopeBuilder
{
    /// <summary>The script, then its libraries (also those imported by a library).</summary>
    /// <param name="script">Compiled script.</param>
    public static IReadOnlyList<RegistryReadScope> Of(CompiledScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        var result = new List<RegistryReadScope>();
        var pending = new Queue<(string Name, CompiledScript Script)>([(string.Empty, script)]);
        while (pending.TryDequeue(out var item))
        {
            if (result.Exists(s => s.Name == item.Name))
            {
                continue;
            }

            result.Add(new RegistryReadScope(
                item.Name,
                [.. ScriptRegistryScopes.Roots(item.Script)],
                Variables(item.Script.Statements).ToLookup(v => v.Name, v => v.Expr, StringComparer.Ordinal),
                item.Script.Functions.ToDictionary(f => f.Key, f => (f.Value.Parameters, f.Value.Body), StringComparer.Ordinal)));
            foreach (var (name, library) in item.Script.Libraries)
            {
                pending.Enqueue((name, library));
            }
        }

        return result;
    }

    /// <summary>The formulas of the version (with its category rule), then the library formulas it reaches.</summary>
    /// <param name="own">Parsed formulas of the version.</param>
    /// <param name="library">Parsed formulas of its libraries.</param>
    public static IReadOnlyList<RegistryReadScope> Of(IEnumerable<ParsedFormula> own, IEnumerable<ParsedFormula> library)
        => [Scope(string.Empty, own), Scope("library", library)];

    private static RegistryReadScope Scope(string name, IEnumerable<ParsedFormula> formulas)
    {
        var parsed = formulas.Where(f => f.Root is not null).ToList();
        return new RegistryReadScope(
            name,
            [.. parsed.Select(f => f.Root!)],
            parsed.ToLookup(f => f.Code, f => f.Root!, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, (IReadOnlyList<string> Parameters, AstNode Body)>());
    }

    private static IEnumerable<VarStatement> Variables(IEnumerable<ScriptStatement> statements)
        => statements.SelectMany(s => s switch
        {
            VarStatement variable => [variable],
            IfStatement branch => Variables(branch.Then.Statements.Concat(branch.Else?.Statements ?? [])),
            ForeachSubstanceStatement loop => Variables(loop.Body.Statements),
            _ => (IEnumerable<VarStatement>)[],
        });
}
