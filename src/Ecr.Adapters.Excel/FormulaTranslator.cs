using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Parsing;

namespace Ecr.Adapters.Excel;

// ⚠ CA1822 (methods can be made static) is disabled deliberately. Both classes
// are named by the CONSTRUCTOR `ExcelExporter` in the package contract (`05g` §1) and
// live in the container as collaborators. Static methods would make the constructor
// parameters redundant - and both the contract and the ability to substitute behaviour in
// tests would disappear for the sake of a saving that does not exist: both classes are stateless and
// created once as a Singleton.
#pragma warning disable CA1822

/// <summary>
/// Translates our expressions into Excel syntax and back.
/// </summary>
/// <remarks>
/// This is the trickiest part of export: our language addresses rows by
/// <c>RowKey</c>, Excel by coordinates. So a **reverse coordinate
/// mapper** is needed, and it must be built at export time, not "somehow later"
/// (spec §13.5 item 6 - a separate trap that is easy to underestimate).
/// </remarks>
public sealed class FormulaTranslator
{
    /// <summary>
    /// What is returned instead of a reference that is missing from the coordinate map.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>#REF!</c>, not an empty place and not zero. A reference to a row that
    /// did not make it into the export is a lost link; Excel shows it as an
    /// error, and the person sees that the formula is incomplete. Zero would look like a
    /// value.
    /// </remarks>
    public const string MissingReference = "#REF!";

    /// <summary>Our expression → Excel formula.</summary>
    /// <param name="expression">Expression in our grammar.</param>
    /// <param name="coordinates">Map <c>(TableCode, RowKey, ColumnCode)</c> → Excel cell address.</param>
    /// <remarks>
    /// ⚠ The map is keyed by <b>codes</b>, not identifiers. An expression addresses a
    /// cell precisely by codes (<c>[T1].[R10].[C3]</c>), and to convert them into
    /// identifiers the translator would need a structure snapshot - i.e. yet
    /// another dependency that can diverge from the one the workbook was built with.
    /// </remarks>
    public string ToExcel(string expression, IReadOnlyDictionary<(string, string, string), string> coordinates)
        => ToExcel(expression, coordinates, new FormulaContext(null, null));

    /// <summary>Our expression → Excel formula for a SPECIFIC workbook cell.</summary>
    /// <param name="expression">Expression in our grammar.</param>
    /// <param name="coordinates">Map <c>(TableCode, RowKey, ColumnCode)</c> → Excel cell address.</param>
    /// <param name="context">
    /// Table and row of the cell the formula goes into: they resolve
    /// references without a table (<c>[A]</c> - "column A of my table") and
    /// the current row (<c>[A]</c> in a column formula - "A of the same row").
    /// </param>
    /// <remarks>
    /// ⛔ `V-10`. Without context both kinds of references - and this is exactly how
    /// template formulas are written (<c>[CDEC] * 2</c>, <c>[R1].[CDEC] + [R2].[CDEC]</c>) -
    /// became <c>#REF!</c>, and the workbook showed an error where the system
    /// holds a number.
    /// </remarks>
    public string ToExcel(
        string expression,
        IReadOnlyDictionary<(string, string, string), string> coordinates,
        FormulaContext context)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(expression))
        {
            return string.Empty;
        }

        var parsed = new Parser().Parse(expression, ExpressionDialect.Template);

        // ⚠ An unparsed expression is NOT carried over "as is". The text of our grammar
        // in an Excel cell is either #NAME? or, worse, an accidentally valid
        // formula that would compute something of its own.
        if (!parsed.IsSuccess || parsed.Expression is null)
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder();
        Write(parsed.Expression.Root, coordinates, context, builder);

        return builder.Length == 0 ? string.Empty : "=" + builder;
    }

    /// <summary>Excel formula → our expression (for importing structure from an arbitrary file).</summary>
    /// <param name="excelFormula">Formula from the workbook.</param>
    /// <param name="reverseCoordinates">Excel address → <c>(TableCode, RowKey, ColumnCode)</c>.</param>
    /// <remarks>
    /// ⚠ Reverse translation is best-effort, and it **does not guess** what it fails to recognise:
    /// it returns <c>null</c> so the user sees the formula the system did not
    /// understand. A silent guess would create a wrong calculation rule,
    /// and the error would be found in the numbers, not in the configuration.
    /// </remarks>
    public string? FromExcel(
        string excelFormula, IReadOnlyDictionary<string, (string, string, string)> reverseCoordinates)
    {
        ArgumentNullException.ThrowIfNull(reverseCoordinates);

        if (string.IsNullOrWhiteSpace(excelFormula))
        {
            return null;
        }

        var text = excelFormula.TrimStart('=').Trim();
        var builder = new System.Text.StringBuilder(text.Length);
        var index = 0;

        while (index < text.Length)
        {
            var symbol = text[index];

            if (!char.IsLetter(symbol) && symbol != '$' && symbol != '\'')
            {
                builder.Append(symbol);
                index++;
                continue;
            }

            var start = index;

            // ⛔ Inside a QUOTED sheet name the token does not end at
            // a space (audit 2026-09-16, §8.4). The tokenizer always ended it,
            // so `'Sheet Name'!B3` fell apart into two unrecognised
            // tokens and the translation returned `null` - even though the forward direction
            // (`ExcelExporter`) QUOTES names with spaces precisely because they
            // "can contain spaces". That is, export could write what the
            // reverse parse could not read.
            var inQuotes = false;

            while (index < text.Length)
            {
                var current = text[index];

                if (current == '\'')
                {
                    inQuotes = !inQuotes;
                    index++;
                    continue;
                }

                // Outside quotes a token is letters, digits and reference separators.
                // In quotes - everything except the quote itself: a sheet name may contain
                // spaces, hyphens, parentheses.
                if (inQuotes || char.IsLetterOrDigit(current) || current is '$' or '!' or '.' or '_')
                {
                    index++;
                    continue;
                }

                break;
            }

            var token = text[start..index];

            if (reverseCoordinates.TryGetValue(Normalize(token), out var address))
            {
                builder.Append(CultureInfo.InvariantCulture, $"[{address.Item1}].[{address.Item2}].[{address.Item3}]");
                continue;
            }

            // A name that is neither our reference nor a known function is
            // a reason to refuse entirely, not to leave half of an expression.
            if (!IsKnownFunction(token))
            {
                return null;
            }

            builder.Append(token);
        }

        return builder.ToString();
    }

    /// <summary>Functions that have a same-named counterpart in Excel.</summary>
    /// <remarks>
    /// ⛔ <c>CONVERT</c> is not in the list: Excel has no such function, and
    /// export "with formulas" loses part of the semantics exactly here. This is
    /// told to the user, not hidden - on reverse import
    /// multiplication by a constant does not turn back into <c>CONVERT</c>.
    /// </remarks>
    private static readonly HashSet<string> ExcelFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SUM", "AVERAGE", "MIN", "MAX", "COUNT", "ROUND", "ABS", "IF", "IFERROR", "AND", "OR", "NOT",
    };

    private static bool IsKnownFunction(string token) => ExcelFunctions.Contains(token);

    /// <summary>Writes a node in Excel syntax.</summary>
    private static void Write(
        AstNode node,
        IReadOnlyDictionary<(string, string, string), string> coordinates,
        FormulaContext context,
        System.Text.StringBuilder builder)
    {
        // ⛔ L7-01: the left spine of a chain - recursion as deep as the number of links.
        RuntimeHelpers.EnsureSufficientExecutionStack();

        switch (node)
        {
            case LiteralNode literal:
                builder.Append(Literal(literal));
                break;

            case UnaryNode { Operator: UnaryOperator.Not } negation:
                // ⚠ Negation in Excel is the NOT function, not `!`: the exclamation mark
                // there separates the sheet name, and a formula with it does not open.
                builder.Append("NOT(");
                Write(negation.Operand, coordinates, context, builder);
                builder.Append(')');
                break;

            case UnaryNode unary:
                builder.Append(unary.Operator switch
                {
                    UnaryOperator.Negate => '-',
                    UnaryOperator.Not => '!',
                    _ => '+',
                });
                Write(unary.Operand, coordinates, context, builder);
                break;

            case BinaryNode { Operator: BinaryOperator.Modulo } modulo:
                // ⚠ Remainder in Excel is the MOD function, not an operator. There is no infix
                // counterpart, and '%' in Excel means percent: the expression
                // a % b would compute something entirely different and would not fail.
                builder.Append("MOD(");
                Write(modulo.Left, coordinates, context, builder);
                builder.Append(',');
                Write(modulo.Right, coordinates, context, builder);
                builder.Append(')');
                break;

            case BinaryNode binary:
                builder.Append('(');
                Write(binary.Left, coordinates, context, builder);
                builder.Append(Operator(binary.Operator));
                Write(binary.Right, coordinates, context, builder);
                builder.Append(')');
                break;

            case ConditionalNode conditional:
                builder.Append("IF(");
                Write(conditional.Condition, coordinates, context, builder);
                builder.Append(',');
                Write(conditional.WhenTrue, coordinates, context, builder);
                builder.Append(',');
                Write(conditional.WhenFalse, coordinates, context, builder);
                builder.Append(')');
                break;

            case FunctionNode function:
                WriteFunction(function, coordinates, context, builder);
                break;

            case CellReferenceNode reference:
                builder.Append(Reference(reference, coordinates, context));
                break;

            default:
                // The methodology dialect (<c>@Arg</c>, <c>CST.X</c>) and the calendar
                // context have no counterpart in Excel: they live in the
                // methodology, not in the workbook.
                builder.Append(MissingReference);
                break;
        }
    }

    private static void WriteFunction(
        FunctionNode function,
        IReadOnlyDictionary<(string, string, string), string> coordinates,
        FormulaContext context,
        System.Text.StringBuilder builder)
    {
        // ⚠ CONVERT turns into just the value without a multiplier: the coefficient
        // lives in the unit reference book, and writing it as a number into the workbook would mean
        // freezing the conversion at export time. The user is warned about the loss of
        // semantics by the exporter.
        if (string.Equals(function.Name, "CONVERT", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count > 0)
        {
            Write(function.Arguments[0], coordinates, context, builder);
            return;
        }

        if (!IsKnownFunction(function.Name))
        {
            builder.Append(MissingReference);
            return;
        }

        builder.Append(function.Name.ToUpperInvariant()).Append('(');

        for (var i = 0; i < function.Arguments.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            Write(function.Arguments[i], coordinates, context, builder);
        }

        builder.Append(')');
    }

    /// <summary>Reference to a cell or range in workbook coordinates.</summary>
    private static string Reference(
        CellReferenceNode reference,
        IReadOnlyDictionary<(string, string, string), string> coordinates,
        FormulaContext context)
    {
        // ⚠ A reference to ANOTHER period (`PeriodOffset`) has no coordinate
        // in a single-period workbook: the previous month is not in it.
        if (reference.IsCrossPeriod)
        {
            return MissingReference;
        }

        var table = reference.TableCode ?? context.TableCode ?? string.Empty;
        var column = reference.ColumnSelector;

        switch (reference.Row)
        {
            case RowSelector.Current when context.RowKey is { } current:
                return coordinates.TryGetValue((table, current, column), out var own)
                    ? own
                    : MissingReference;

            case RowSelector.Single single:
                return coordinates.TryGetValue((table, single.RowKey, column), out var one)
                    ? one
                    : MissingReference;

            case RowSelector.Range
                when context.PublishedRanges is { } published
                     && published.TryGetValue(reference.Position, out var publishedKeys):
                // ⛔ FR-0.2: the range rows are those that PUBLICATION expanded and the calculation reads, not everything
                // between the ends per the current workbook layout: a presentational reorder (FR-7.2) changes the
                // layout, but not the composition of the formula's range.
                return PublishedRange(table, publishedKeys, column, coordinates);

            case RowSelector.Range range:
                var from = coordinates.TryGetValue((table, range.FromRowKey, column), out var head)
                    ? head
                    : null;
                var to = coordinates.TryGetValue((table, range.ToRowKey, column), out var tail) ? tail : null;

                // A range with only one known end is not a range.
                // Excel would accept A5:A5 and silently compute one row instead of
                // ten.
                return from is not null && to is not null ? $"{from}:{to}" : MissingReference;

            default:
                // The predicate is evaluated at runtime from data, and the current row
                // depends on where the formula is placed: neither turns into a static
                // coordinate.
                return MissingReference;
        }
    }

    /// <summary>Excel cell address: optional sheet prefix, column, row.</summary>
    private static readonly System.Text.RegularExpressions.Regex AddressPattern = new(
        @"^(?<sheet>.*!)?\$?(?<col>[A-Za-z]{1,3})\$?(?<row>\d+)$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Range keys expanded by publication, in workbook coordinates: <c>A3:A5</c> if they run contiguously and ascending
    /// in the workbook, otherwise a union of references <c>(A3,A6,A5)</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ A union is the only way to give Excel EXACTLY the rows the system calculates when the workbook layout
    /// no longer matches the publication order. A range between the ends would count other rows and silently
    /// give a different number. If even one key has no coordinate - <see cref="MissingReference"/>:
    /// the formula is not written to the workbook, the cell stays a value (<c>V-10</c>).
    /// </remarks>
    private static string PublishedRange(
        string table,
        IReadOnlyList<string> keys,
        string column,
        IReadOnlyDictionary<(string, string, string), string> coordinates)
    {
        if (keys.Count == 0)
        {
            return MissingReference;
        }

        var cells = new List<string>(keys.Count);

        foreach (var key in keys)
        {
            if (!coordinates.TryGetValue((table, key, column), out var address))
            {
                return MissingReference;
            }

            cells.Add(address);
        }

        return IsContiguous(cells)
            ? $"{cells[0]}:{cells[^1]}"
            : "(" + string.Join(',', cells) + ")";
    }

    /// <summary>Whether addresses in one column of one sheet run contiguously, row by row, ascending.</summary>
    private static bool IsContiguous(List<string> cells)
    {
        string? sheet = null;
        string? column = null;
        var previous = 0;

        for (var i = 0; i < cells.Count; i++)
        {
            var match = AddressPattern.Match(cells[i]);
            if (!match.Success)
            {
                return false;
            }

            var row = int.Parse(match.Groups["row"].Value, CultureInfo.InvariantCulture);
            var currentSheet = match.Groups["sheet"].Value;
            var currentColumn = match.Groups["col"].Value.ToUpperInvariant();

            if (i > 0 && (currentSheet != sheet || currentColumn != column || row != previous + 1))
            {
                return false;
            }

            sheet = currentSheet;
            column = currentColumn;
            previous = row;
        }

        return true;
    }

    private static string Literal(LiteralNode literal) => literal.Value switch
    {
        null => string.Empty,
        decimal number => number.ToString(CultureInfo.InvariantCulture),
        double number => number.ToString(CultureInfo.InvariantCulture),
        int number => number.ToString(CultureInfo.InvariantCulture),
        bool flag => flag ? "TRUE" : "FALSE",
        DateTime date => $"DATE({date.Year},{date.Month},{date.Day})",
        _ => "\"" + literal.Value.ToString()?.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
    };

    private static string Operator(BinaryOperator op) => op switch
    {
        BinaryOperator.Add => "+",
        BinaryOperator.Subtract => "-",
        BinaryOperator.Multiply => "*",
        BinaryOperator.Divide => "/",
        BinaryOperator.Power => "^",
        BinaryOperator.Concat => "&",
        BinaryOperator.Equal => "=",
        BinaryOperator.NotEqual => "<>",
        BinaryOperator.Less => "<",
        BinaryOperator.LessOrEqual => "<=",
        BinaryOperator.Greater => ">",
        BinaryOperator.GreaterOrEqual => ">=",
        BinaryOperator.And => "*",
        BinaryOperator.Or => "+",
        _ => "+",
    };

    /// <summary>Whether the formula contains a reference the workbook does not have.</summary>
    /// <remarks>
    /// ⛔ `V-10`: such a formula is NOT written to the workbook - the cell stays with its
    /// value. Excel must not show <c>#REF!</c> where the system holds
    /// a number, and a formula that "almost" reproduces the rule is worse than its absence.
    /// </remarks>
    public static bool IsBroken(string formula)
        => formula.Contains(MissingReference, StringComparison.Ordinal);

    /// <summary>Address without absolute markers: <c>$B$7</c> and <c>B7</c> are one cell.</summary>
    private static string Normalize(string address)
        => address.Replace("$", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
}
#pragma warning restore CA1822

/// <summary>Workbook cell the formula is translated for.</summary>
/// <param name="TableCode">Cell's table; <c>null</c> - unknown.</param>
/// <param name="RowKey">Cell's row; <c>null</c> - unknown.</param>
/// <param name="PublishedRanges">
/// Formula ranges by reference position in the expression text → row keys expanded by publication
/// (<c>cfg.FormulaDependency</c>, FR-0.2); <c>null</c> or a missing position - the range follows the workbook layout.
/// </param>
public sealed record FormulaContext(
    string? TableCode,
    string? RowKey,
    IReadOnlyDictionary<int, IReadOnlyList<string>>? PublishedRanges = null);
