// src/Ecr.Application/Calculations/Scripting/ScriptTableColumns.cs
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Scripting;

/// <summary>What a script takes from the tables it reads by name.</summary>
/// <param name="Columns">The columns by the code of the table (<see cref="ScriptTableColumns.Of"/>).</param>
/// <param name="Months">
/// For which months it takes the month columns, by the code of the table and the name in the text. A name that is not here is taken without a month.
/// </param>
/// <param name="Named">
/// The columns the text names, by the code of the table, also where <paramref name="Columns"/> says "any": an edit of a row that was there before changes
/// nothing else for the script. A new row does.
/// </param>
public sealed record ScriptTableTakes(
    IReadOnlyDictionary<string, IReadOnlySet<string>?> Columns, IReadOnlyDictionary<string, IReadOnlyDictionary<string, MonthIndexes>> Months,
    IReadOnlyDictionary<string, IReadOnlySet<string>> Named);

/// <summary>
/// F338.1: the columns a script takes from the tables it reads by name (<c>table T = CODE;</c>). <c>calc.MethodologyReadTable</c> only says "reads
/// the table", and an edit of a column nobody asks for must not make the months that read another one look out of date.
/// </summary>
/// <remarks>
/// "Not known" stands for the whole table. A mistake is possible on the side of "reads it" only: a missed read leaves an old number that looks right.
/// </remarks>
public static partial class ScriptTableColumns
{
    /// <summary>The columns by the code of the table: codes of columns, and names of month columns.</summary>
    /// <param name="text">Text of the script.</param>
    /// <param name="mode">Numeric mode of the version.</param>
    /// <param name="isLibrary">The methodology is a library.</param>
    /// <returns>
    /// A table with <c>null</c> - any of its columns may matter. A table that is not here is not declared in the text. <c>null</c> - the text cannot be read.
    /// </returns>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>?>? Of(string? text, NumericMode mode, bool isLibrary)
        => TakenBy(text, mode, isLibrary)?.Columns;

    /// <summary>The columns, and for which months.</summary>
    /// <param name="text">Text of the script.</param>
    /// <param name="mode">Numeric mode of the version.</param>
    /// <param name="isLibrary">The methodology is a library.</param>
    /// <returns><c>null</c> - the text cannot be read.</returns>
    public static ScriptTableTakes? TakenBy(string? text, NumericMode mode, bool isLibrary)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Libraries are not looked for, and a version of the level "Module" has no rows: neither hides a column. After any other mistake a part of the
        // text may be left out.
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(mode, isLibrary));
        try
        {
            if (compiled.Script is not { } script
                || !compiled.Diagnostics.All(d => d.Code is ScriptDiagnosticCodes.UnknownImport or ScriptDiagnosticCodes.MissingRows))
            {
                return null;
            }

            var aliases = script.Tables.GroupBy(t => t.Value.TableCode, t => t.Key, StringComparer.OrdinalIgnoreCase).ToList();
            var columns = aliases.ToDictionary(g => g.Key, g => ColumnsOf(script, [.. g]), StringComparer.OrdinalIgnoreCase);
            var (printed, complete) = script.Tables.Count > 0 ? ScriptReadFields.Print(script) : (string.Empty, false);
            return new ScriptTableTakes(
                columns.ToDictionary(c => c.Key, c => c.Value.IsAll ? (IReadOnlySet<string>?)c.Value.Named : null, StringComparer.OrdinalIgnoreCase),
                complete
                    ? aliases.ToDictionary(g => g.Key, g => (IReadOnlyDictionary<string, MonthIndexes>)MonthsOf(printed, [.. g]), StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, IReadOnlyDictionary<string, MonthIndexes>>(),
                columns.ToDictionary(c => c.Key, c => (IReadOnlySet<string>)c.Value.Named, StringComparer.OrdinalIgnoreCase));
        }
        catch (InsufficientExecutionStackException)
        {
            // Too deep to be read: the same as a text that cannot be read, and the edit goes on.
            return null;
        }
    }

    /// <summary>A column that is also taken without a month is left out: then nothing is known of its months.</summary>
    private static Dictionary<string, MonthIndexes> MonthsOf(string printed, HashSet<string> aliases)
    {
        var months = ScriptMonthIndexes.OfPrinted(printed, aliases);
        foreach (Match plain in Plain().Matches(printed))
        {
            if (aliases.Contains(plain.Groups["table"].Value))
            {
                months.Remove(plain.Groups["column"].Value);
            }
        }

        return months;
    }

    // The tree prints table.X as $cell('table', 'X').
    [GeneratedRegex(@"\$cell\('(?<table>[^']*)', '(?<column>[^']*)'")]
    private static partial Regex Plain();

    /// <returns>The columns the text names, and whether they are all that may matter.</returns>
    private static (HashSet<string> Named, bool IsAll) ColumnsOf(CompiledScript script, string[] aliases)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isAll = true;
        foreach (var alias in aliases)
        {
            isAll &= !script.Aggregates.Any(a => a.TableAlias == alias && !SkipsEmptyRow(a, alias));
            names.UnionWith((script.TableColumns.GetValueOrDefault(alias) ?? []).Select(c => c.Name));
        }

        if (names.Overlaps(DerivedArgumentNames.All))
        {
            // Made of other columns of the row.
            isAll = false;
            names.UnionWith(DerivedArgumentNames.Sources);
        }

        return (names, isAll);
    }

    /// <summary>
    /// Whether a row with nothing in the columns the aggregate names changes nothing in it. If it does (<c>Count</c>, a value made of an empty cell), a new
    /// row counts whatever is typed into it, and the columns do not tell the whole story.
    /// </summary>
    private static bool SkipsEmptyRow(AggregateInfo aggregate, string alias)
        => aggregate.Value is { } value && IsPlain(value, alias) && IsEmptyWithout(value, alias)
           && (aggregate.Where is not { } where || IsPlain(where, alias));

    /// <summary>An empty cell cannot make an error of it.</summary>
    private static bool IsPlain(AstNode node, string alias)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return !Names(node, alias) || node switch
        {
            UnaryNode unary => IsPlain(unary.Operand, alias),
            BinaryNode { Operator: BinaryOperator.Divide or BinaryOperator.Modulo } divided
                => IsPlain(divided.Left, alias) && !Names(divided.Right, alias),
            BinaryNode binary => IsPlain(binary.Left, alias) && IsPlain(binary.Right, alias),
            FunctionNode { Name: "$cell" } => true,
            FunctionNode { Name: "$cellMonth" } cell => !cell.Arguments.Skip(2).Any(a => Names(a, alias)),
            FunctionNode { Name: "in" } listed => listed.Arguments.All(a => IsPlain(a, alias)),
            _ => false,
        };
    }

    /// <summary>It has no value while the cells it names are empty: then the aggregate passes the row by.</summary>
    private static bool IsEmptyWithout(AstNode node, string alias)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return node switch
        {
            UnaryNode unary => IsEmptyWithout(unary.Operand, alias),
            BinaryNode
            {
                Operator: BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply or BinaryOperator.Divide
                or BinaryOperator.Modulo or BinaryOperator.Power,
            } binary => IsEmptyWithout(binary.Left, alias) || IsEmptyWithout(binary.Right, alias),
            FunctionNode { Name: "$cell" or "$cellMonth" } => Names(node, alias),
            _ => false,
        };
    }

    /// <summary>The expression takes a cell of the row; one with an aggregate inside may.</summary>
    private static bool Names(AstNode node, string alias)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return node switch
        {
            LiteralNode or SymbolReferenceNode or PeriodPropertyNode => false,
            UnaryNode unary => Names(unary.Operand, alias),
            BinaryNode binary => Names(binary.Left, alias) || Names(binary.Right, alias),
            ConditionalNode conditional
                => Names(conditional.Condition, alias) || Names(conditional.WhenTrue, alias) || Names(conditional.WhenFalse, alias),
            FunctionNode { Name: "$agg" } => true,
            FunctionNode { Name: "$cell" or "$cellMonth", Arguments: [LiteralNode { Value: string table }, ..] } when table == alias => true,
            FunctionNode function => function.Arguments.Any(a => Names(a, alias)),
            _ => true,
        };
    }
}
