using Ecr.Expressions.Ast;

namespace Ecr.Scripting;

/// <summary>
/// ✎ integ-ms-script-rules: поля рядка, які скрипт читає ОБОВ'ЯЗКОВО на КОЖНОМУ шляху до виходу вибраного рядка — без них
/// рядок не рахується (проблема <c>MissingInputs</c>), тож вимога «заповніть» для них може блокувати, як вимога формульної
/// версії з правилами. Поле, яке читається лише в гілці (<c>if</c>, тернарний оператор, права частина <c>&amp;&amp;</c>/<c>||</c>,
/// після <c>skip</c>/<c>reject</c>, у застосовному лише за умовою виході, у тілі функції), необов'язковим зверненням
/// (<c>row.X?</c>) чи в невідомій функції, — НЕ обов'язкове: рядку, де гілка не виконується, воно не потрібне.
/// </summary>
/// <remarks>
/// Аналіз — над виконуваною формою (<see cref="CompiledScript.Statements"/>), консервативний: помилитися можна лише в бік
/// «не обов'язкове» (попередження замість блокування), ніколи в бік хибного блокування. Змінна враховується там, де на
/// неї посилається вихід (обчислення змінної, яку не читає жоден вихід, рядку не потрібне).
/// </remarks>
public static class ScriptRequiredReads
{
    /// <summary>Функції, усі аргументи яких обчислюються завжди (без розгалуження).</summary>
    private static readonly HashSet<string> Eager = new(StringComparer.OrdinalIgnoreCase)
    {
        "in", "$lookup", "$entry", "$periodEndKey",
        "ROUND", "ROUNDUP", "ROUNDDOWN", "ABS", "MIN", "MAX", "SUM", "SQRT", "POWER", "EXP", "LN", "LOG", "LOG10",
        "FLOOR", "CEILING", "TRUNC", "INT", "MOD", "SIGN", "AVERAGE",
    };

    /// <summary>Імена полів, обов'язкових на кожному шляху (без регістру).</summary>
    /// <param name="script">Скомпільований скрипт.</param>
    public static IReadOnlySet<string> Unconditional(CompiledScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        var walker = new Walker(script);
        walker.Block(script.Statements, conditional: false);
        return walker.Found;
    }

    private sealed class Walker(CompiledScript script)
    {
        private readonly Dictionary<string, AstNode> vars = new(StringComparer.Ordinal);
        private readonly HashSet<(string Var, bool Conditional)> visited = [];

        public HashSet<string> Found { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Block(IReadOnlyList<ScriptStatement> statements, bool conditional)
        {
            foreach (var statement in statements)
            {
                switch (statement)
                {
                    case VarStatement v:
                        vars[v.Name] = v.Expr;
                        break;
                    case OutputStatement o when o.Applies is { } applies:
                        Expr(applies, conditional);
                        Expr(o.Expr, true);
                        break;
                    case OutputStatement o:
                        Expr(o.Expr, conditional);
                        break;
                    case RejectStatement r:
                        Expr(r.Cond, conditional);
                        conditional = true;
                        break;
                    case SkipStatement s:
                        Expr(s.Cond, conditional);
                        conditional = true;
                        break;
                    case IfStatement i:
                        Expr(i.Cond, conditional);
                        Block(i.Then.Statements, true);
                        if (i.Else is { } otherwise)
                        {
                            Block(otherwise.Statements, true);
                        }

                        break;
                    case ForeachSubstanceStatement f:
                        Block(f.Body.Statements, conditional || f.Codes.Count == 0);
                        break;
                    default:
                        // Невідомий оператор — усе після нього вважаємо умовним (консервативно).
                        conditional = true;
                        break;
                }
            }

            return conditional;
        }

        private void Expr(AstNode node, bool conditional)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (node)
            {
                case SymbolReferenceNode { Kind: SymbolKind.Argument } row:
                    if (!conditional && !row.IsOptional)
                    {
                        Found.Add(row.Name);
                    }

                    break;
                case SymbolReferenceNode { Kind: SymbolKind.Formula } symbol:
                    if (vars.TryGetValue(symbol.Name, out var init) && visited.Add((symbol.Name, conditional)))
                    {
                        Expr(init, conditional);
                    }

                    break;
                case FunctionNode { Name: "$month" } month when month.Arguments.Count >= 3:
                    if (!conditional
                        && month.Arguments[0] is LiteralNode { Value: string field }
                        && month.Arguments[2] is LiteralNode { Value: false })
                    {
                        Found.Add(field);
                    }

                    Expr(month.Arguments[1], conditional);
                    break;
                case FunctionNode { Name: "if" } branch when branch.Arguments.Count == 3:
                    Expr(branch.Arguments[0], conditional);
                    Expr(branch.Arguments[1], true);
                    Expr(branch.Arguments[2], true);
                    break;
                case FunctionNode call when call.Name.StartsWith("$call:", StringComparison.Ordinal):
                    foreach (var argument in call.Arguments)
                    {
                        Expr(argument, true);
                    }

                    if (script.Functions.TryGetValue(call.Name["$call:".Length..], out var body)
                        && visited.Add(("$fn:" + body.Name, true)))
                    {
                        Expr(body.Body, true);
                    }

                    break;
                case FunctionNode function:
                    var eager = Eager.Contains(function.Name);
                    foreach (var argument in function.Arguments)
                    {
                        Expr(argument, conditional || !eager);
                    }

                    break;
                case ConditionalNode c:
                    Expr(c.Condition, conditional);
                    Expr(c.WhenTrue, true);
                    Expr(c.WhenFalse, true);
                    break;
                case BinaryNode { Operator: BinaryOperator.And or BinaryOperator.Or } logic:
                    Expr(logic.Left, conditional);
                    Expr(logic.Right, true);
                    break;
                case BinaryNode b:
                    Expr(b.Left, conditional);
                    Expr(b.Right, conditional);
                    break;
                case UnaryNode u:
                    Expr(u.Operand, conditional);
                    break;
                default:
                    break;
            }
        }
    }
}
