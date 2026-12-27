// src/Ecr.Calculations/ScriptTableReads.cs
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;
using Ecr.Scripting;

namespace Ecr.Calculations;

/// <summary>What one aggregate of a script reads of its table, by the text of the script.</summary>
/// <param name="Values">Columns the value is made of; with a month - its expression.</param>
/// <param name="Conditions">Columns that decide which rows count, also those a read inside this one takes from the row.</param>
internal sealed record TableReadShape(
    IReadOnlyList<(string Column, AstNode? Month)> Values, IReadOnlyList<(string Column, AstNode? Month)> Conditions)
{
    /// <summary>The columns of an aggregate.</summary>
    /// <param name="script">Script the aggregate belongs to.</param>
    /// <param name="aggregate">Aggregate.</param>
    public static TableReadShape Of(CompiledScript script, AggregateInfo aggregate)
    {
        var values = new List<(string Column, AstNode? Month)>();
        var conditions = new List<(string Column, AstNode? Month)>();
        Collect(script, aggregate.TableAlias, aggregate.Value, values, conditions);
        Collect(script, aggregate.TableAlias, aggregate.Where, conditions, conditions);
        return new TableReadShape(values, conditions);
    }

    /// <summary>
    /// Whether a step tells more than its plain inputs: a read by month or of another table. By the text only, so all steps of one
    /// formula are recorded alike.
    /// </summary>
    /// <param name="root">Expression.</param>
    public static bool TellsMore(AstNode root)
    {
        var pending = new Stack<AstNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case FunctionNode { Name: "$agg" or "$month" }:
                    return true;

                case BinaryNode binary:
                    pending.Push(binary.Left);
                    pending.Push(binary.Right);
                    break;

                case UnaryNode unary:
                    pending.Push(unary.Operand);
                    break;

                case FunctionNode function:
                    foreach (var argument in function.Arguments)
                    {
                        pending.Push(argument);
                    }

                    break;

                default:
                    break;
            }
        }

        return false;
    }

    private static void Collect(
        CompiledScript script, string alias, AstNode? root, List<(string Column, AstNode? Month)> found,
        List<(string Column, AstNode? Month)> inner)
    {
        if (root is null)
        {
            return;
        }

        var pending = new Stack<(AstNode Node, List<(string Column, AstNode? Month)> Into)>();
        pending.Push((root, found));
        while (pending.TryPop(out var next))
        {
            var into = next.Into;
            switch (next.Node)
            {
                case BinaryNode binary:
                    pending.Push((binary.Right, into));
                    pending.Push((binary.Left, into));
                    break;

                case UnaryNode unary:
                    pending.Push((unary.Operand, into));
                    break;

                case ConditionalNode conditional:
                    pending.Push((conditional.WhenFalse, into));
                    pending.Push((conditional.WhenTrue, into));
                    pending.Push((conditional.Condition, into));
                    break;

                // An aggregate names only aggregates written before it was finished, never itself: the walk ends.
                case FunctionNode { Name: "$agg", Arguments: [LiteralNode { Value: decimal index }] }
                    when index >= 0 && index < script.Aggregates.Count:
                    var nested = script.Aggregates[(int)index];
                    if (nested.Where is { } where)
                    {
                        pending.Push((where, inner));
                    }

                    if (nested.Value is { } value)
                    {
                        pending.Push((value, inner));
                    }

                    break;

                case FunctionNode function:
                    if (function.Name is "$cell" or "$cellMonth" && function.Arguments.Count > 1
                        && function.Arguments[0] is LiteralNode { Value: string table } && table == alias
                        && function.Arguments[1] is LiteralNode { Value: string column })
                    {
                        into.Add((column, function.Name == "$cellMonth" && function.Arguments.Count > 2 ? function.Arguments[2] : null));
                    }

                    for (var i = function.Arguments.Count - 1; i >= 0; i--)
                    {
                        pending.Push((function.Arguments[i], into));
                    }

                    break;

                default:
                    break;
            }
        }
    }
}

/// <summary>
/// The reads of other tables a step did: one entry per read of the text, however many rows it went over and however often it was repeated.
/// </summary>
internal sealed class TableReadLog
{
    /// <summary>Reads one step keeps; what is over is told as left out.</summary>
    internal const int MaxReads = 20;

    /// <summary>Columns all reads of one step name together. A read is kept whole or not at all.</summary>
    internal const int MaxColumns = 100;

    /// <summary>Characters of a text a formula got.</summary>
    internal const int MaxValueLength = 200;

    private readonly Dictionary<(CompiledScript Script, int Index, string Columns), int> _places = [];
    private readonly List<Entry> _entries = [];
    private int _columns;
    private bool _leftOut;

    private sealed class Entry
    {
        public required TraceTableRead Read { get; set; }

        public int Times { get; set; }

        public bool Differs { get; set; }
    }

    /// <summary>Notes a read.</summary>
    /// <param name="script">Script of the aggregate.</param>
    /// <param name="index">Its number there.</param>
    /// <param name="read">What was read and what the formula got.</param>
    public void Note(CompiledScript script, int index, TraceTableRead read)
    {
        // The same text may read another month each time it is worked out: that is another read.
        var key = (script, index, string.Join('|', read.Columns) + "?" + string.Join('|', read.Conditions));
        if (_places.TryGetValue(key, out var place))
        {
            var known = _entries[place];
            known.Times++;
            known.Differs |= known.Read.Value != read.Value || known.Read.Rows != read.Rows || known.Read.RowKey != read.RowKey;
            if (!known.Read.Tables.SequenceEqual(read.Tables))
            {
                known.Differs = true;
                known.Read = known.Read with { Tables = [.. known.Read.Tables.Union(read.Tables)] };
            }

            return;
        }

        var columns = read.Columns.Count + read.Conditions.Count;
        if (_entries.Count >= MaxReads || _columns + columns > MaxColumns)
        {
            _leftOut = true;
            return;
        }

        _columns += columns;
        _places.Add(key, _entries.Count);
        _entries.Add(new Entry { Read = read, Times = 1 });
    }

    /// <summary>Forgets what was read: the next step starts.</summary>
    public void Clear()
    {
        if (_entries.Count == 0 && !_leftOut)
        {
            return;
        }

        _places.Clear();
        _entries.Clear();
        _columns = 0;
        _leftOut = false;
    }

    /// <summary>Adds what was read to the detail of the step it belongs to, and forgets it.</summary>
    /// <param name="detail">Detail of the step.</param>
    public TraceDetail AddTo(TraceDetail detail)
    {
        if (_entries.Count == 0 && !_leftOut)
        {
            return detail;
        }

        var reads = _entries.ConvertAll(e => e.Differs
            ? e.Read with { Value = null, RowKey = null, UnitCode = null, Times = e.Times }
            : e.Read);
        var told = detail with { Reads = reads, ReadsLeftOut = _leftOut };
        Clear();
        return told;
    }

    /// <summary>A text as long as the record of a step keeps it.</summary>
    /// <param name="value">Text; <c>null</c> - empty.</param>
    public static string? Shortened(string? value)
        => value is { Length: > MaxValueLength } ? string.Concat(value.AsSpan(0, MaxValueLength), "...") : value;
}
