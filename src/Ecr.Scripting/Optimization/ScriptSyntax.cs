using System.Globalization;
using System.Text;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;
using Ecr.Scripting.Syntax;

namespace Ecr.Scripting.Optimization;

/// <summary>Вузол виразу разом із тим, чи обчислюється він завжди, коли обчислюється корінь (а не лише в одній гілці).</summary>
/// <param name="Node">Вузол.</param>
/// <param name="Unconditional">
/// <c>true</c> — рушій обчислює вузол щоразу, коли обчислює корінь (операнди операторів, умова <c>?:</c>, аргументи звичайних
/// функцій); <c>false</c> — лише в гілці (<c>?:</c>, <c>if</c>/<c>ifs</c>, запасна гілка <c>IFERROR</c>).
/// </param>
internal readonly record struct ExprSite(Expr Node, bool Unconditional);

/// <summary>Структурні ключі й обхід синтаксичного дерева виразів для оптимізатора (без позицій у тексті).</summary>
internal static class ScriptSyntax
{
    /// <summary>
    /// Канонічний ключ виразу: два вирази з однаковим ключем рушій обчислює однаково (позиції й дужки не враховуються;
    /// число — з масштабом, <c>0.50</c> і <c>0.5</c> різні).
    /// </summary>
    /// <param name="e">Вираз.</param>
    public static string Key(Expr e)
    {
        var sb = new StringBuilder();
        Append(sb, e);
        return sb.ToString();
    }

    /// <summary>Кількість вузлів виразу (ціна повторного обчислення).</summary>
    /// <param name="e">Вираз.</param>
    public static int Size(Expr e) => AllNodes(e).Count();

    /// <summary>Безпосередні дочірні вирази з ознакою безумовного обчислення відносно батька.</summary>
    /// <param name="e">Вираз.</param>
    /// <remarks>
    /// ⚠ Усередину агрегатів, викликів бібліотек і спецформ довідників (<c>REG*</c>) обхід не заходить: їхні аргументи
    /// обчислюються в іншій області (рядок таблиці, рядок довідника) — заміняти там підвирази не можна.
    /// </remarks>
    public static IEnumerable<ExprSite> Children(Expr e)
    {
        switch (e)
        {
            case CallExpr call when IsRegistryForm(call.Name):
                yield break;
            case CallExpr call when string.Equals(call.Name, "if", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(call.Name, "ifs", StringComparison.OrdinalIgnoreCase):
                for (var i = 0; i < call.Args.Count; i++)
                {
                    yield return new ExprSite(call.Args[i], i == 0);
                }

                yield break;
            case CallExpr call when string.Equals(call.Name, "IFERROR", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(call.Name, "IFABSENT", StringComparison.OrdinalIgnoreCase):
                for (var i = 0; i < call.Args.Count; i++)
                {
                    yield return new ExprSite(call.Args[i], i == 0);
                }

                yield break;
            case CallExpr call:
                foreach (var a in call.Args)
                {
                    yield return new ExprSite(a, true);
                }

                yield break;
            case MemberExpr m:
                yield return new ExprSite(m.Target, true);
                yield break;
            case IndexExpr ix:
                yield return new ExprSite(ix.Target, true);
                foreach (var k in ix.Keys)
                {
                    yield return new ExprSite(k, true);
                }

                yield break;
            case UnaryExpr u:
                yield return new ExprSite(u.Operand, true);
                yield break;
            case BinaryExpr b:
                // `&&`/`||` у рушії обчислюють обидва операнди (Evaluator.Logic), тож обидва — безумовні.
                yield return new ExprSite(b.Left, true);
                yield return new ExprSite(b.Right, true);
                yield break;
            case TernaryExpr t:
                yield return new ExprSite(t.Cond, true);
                yield return new ExprSite(t.WhenTrue, false);
                yield return new ExprSite(t.WhenFalse, false);
                yield break;
            case InExpr i:
                yield return new ExprSite(i.Value, true);
                foreach (var item in i.Items)
                {
                    yield return new ExprSite(item, true);
                }

                yield break;
            default:
                yield break;
        }
    }

    /// <summary>Усі вузли виразу (корінь теж) з ознакою безумовного обчислення відносно кореня.</summary>
    /// <param name="root">Корінь.</param>
    /// <param name="unconditional">Чи обчислюється сам корінь безумовно.</param>
    public static IEnumerable<ExprSite> Descendants(Expr root, bool unconditional = true)
    {
        var stack = new Stack<ExprSite>();
        stack.Push(new ExprSite(root, unconditional));
        while (stack.Count > 0)
        {
            var site = stack.Pop();
            yield return site;
            foreach (var child in Children(site.Node).Reverse())
            {
                stack.Push(child with { Unconditional = site.Unconditional && child.Unconditional });
            }
        }
    }

    /// <summary>Імена (<c>NameExpr</c>), на які посилається вираз, включно з агрегатами й аргументами спецформ.</summary>
    /// <param name="e">Вираз.</param>
    public static IEnumerable<string> Names(Expr e)
    {
        foreach (var node in AllNodes(e))
        {
            if (node is NameExpr n)
            {
                yield return n.Name;
            }
        }
    }

    /// <summary>Усі вузли без винятків (і в агрегатах, і в аргументах спецформ) — для пошуку посилань.</summary>
    /// <param name="e">Вираз.</param>
    public static IEnumerable<Expr> AllNodes(Expr e)
    {
        yield return e;
        IEnumerable<Expr> children = e switch
        {
            CallExpr c => c.Args,
            LibCallExpr l => l.Args,
            AggregateExpr a => a.Where is null ? [a.Arg] : [a.Arg, a.Where],
            MemberExpr m => [m.Target],
            IndexExpr ix => [ix.Target, .. ix.Keys],
            UnaryExpr u => [u.Operand],
            BinaryExpr b => [b.Left, b.Right],
            TernaryExpr t => [t.Cond, t.WhenTrue, t.WhenFalse],
            InExpr i => [i.Value, .. i.Items],
            _ => [],
        };
        foreach (var child in children)
        {
            foreach (var node in AllNodes(child))
            {
                yield return node;
            }
        }
    }

    /// <summary>Спецформа довідника (<c>REGFIND</c>, <c>REGONE</c>, <c>REGFIELD</c>, …): аргументи — в області рядка довідника.</summary>
    /// <param name="name">Ім'я функції.</param>
    public static bool IsRegistryForm(string name)
        => RegistryForms.RowScopeNames.Contains(name)
           || name.StartsWith("REG", StringComparison.OrdinalIgnoreCase);

    /// <summary>Усі корені виразів оператора (без вкладених блоків) з ознакою безумовного обчислення.</summary>
    /// <param name="statement">Оператор.</param>
    public static IEnumerable<ExprSite> Roots(StatementSyntax statement)
    {
        switch (statement)
        {
            case VarSyntax v:
                yield return new ExprSite(v.Init, true);
                break;
            case OutputSyntax o:
                if (o.Applies is { } applies)
                {
                    yield return new ExprSite(applies, true);
                }

                // ✎ b29: вираз виходу з реченням `when` обчислюється не завжди (умова «невідомо» — без виразу).
                yield return new ExprSite(o.Init, o.Applies is null);
                break;
            case RejectSyntax r:
                yield return new ExprSite(r.Cond, true);
                break;
            case SkipSyntax s:
                yield return new ExprSite(s.Cond, true);
                break;
            case IfSyntax i:
                yield return new ExprSite(i.Cond, true);
                break;
            default:
                break;
        }
    }

    /// <summary>Вкладені блоки оператора.</summary>
    /// <param name="statement">Оператор.</param>
    public static IEnumerable<BlockSyntax> Blocks(StatementSyntax statement)
    {
        switch (statement)
        {
            case IfSyntax i:
                yield return i.Then;
                if (i.Else is { } e)
                {
                    yield return e;
                }

                break;
            case ForeachSubstanceSyntax f:
                yield return f.Body;
                break;
            default:
                break;
        }
    }

    /// <summary>Усі корені виразів оператора й усіх вкладених блоків (обхід піддерева).</summary>
    /// <param name="statement">Оператор.</param>
    /// <param name="skipReject">
    /// Без умов <c>reject when</c>: їхній ТЕКСТ іде в причину відхилення рядка (<c>ECR-CALC-0422</c>, проблема
    /// <c>CategoryRuleRejected</c>), тож будь-яка зміна тексту там змінила б видиму користувачу проблему.
    /// </param>
    public static IEnumerable<Expr> SubtreeRoots(StatementSyntax statement, bool skipReject = false)
    {
        if (!(skipReject && statement is RejectSyntax))
        {
            foreach (var root in Roots(statement))
            {
                yield return root.Node;
            }
        }

        foreach (var block in Blocks(statement))
        {
            foreach (var s in block.Statements)
            {
                foreach (var root in SubtreeRoots(s, skipReject))
                {
                    yield return root;
                }
            }
        }
    }

    /// <summary>Імена, які оголошує піддерево оператора (<c>var</c>, <c>output</c>, змінна <c>foreach</c>).</summary>
    /// <param name="statement">Оператор.</param>
    public static IEnumerable<string> Declared(StatementSyntax statement)
    {
        switch (statement)
        {
            case VarSyntax v:
                yield return v.Name;
                break;
            case OutputSyntax o:
                yield return o.Code;
                break;
            case ForeachSubstanceSyntax f:
                yield return f.VarName;
                break;
            default:
                break;
        }

        foreach (var block in Blocks(statement))
        {
            foreach (var s in block.Statements)
            {
                foreach (var name in Declared(s))
                {
                    yield return name;
                }
            }
        }
    }

    /// <summary>Літерал рядка мови скрипта.</summary>
    /// <param name="value">Текст.</param>
    public static string StringLiteral(string value)
        => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static void Append(StringBuilder sb, Expr e)
    {
        switch (e)
        {
            case NumberExpr n:
                sb.Append("N:").Append(n.Value.ToString(CultureInfo.InvariantCulture));
                return;
            case StringExpr s:
                sb.Append("S:").Append(StringLiteral(s.Value));
                return;
            case BoolExpr b:
                sb.Append(b.Value ? "true" : "false");
                return;
            case NullExpr:
                sb.Append("null");
                return;
            case NameExpr n:
                sb.Append("V:").Append(n.Name);
                return;
            case RowExpr r:
                sb.Append("R:").Append(r.Field).Append(r.IsOptional ? "?" : string.Empty);
                return;
            case KeyExpr k:
                sb.Append("K:").Append(k.Field).Append(k.IsOptional ? "?" : string.Empty);
                return;
            case PeriodExpr p:
                sb.Append("P:").Append(p.Property);
                return;
            case HeaderExpr h:
                sb.Append("H:").Append(h.Name);
                return;
            case EntryExpr en:
                sb.Append("E:").Append(StringLiteral(en.Registry)).Append('/').Append(StringLiteral(en.Code));
                return;
            case CallExpr c:
                sb.Append("C:").Append(c.Name).Append('(');
                AppendList(sb, c.Args);
                sb.Append(')');
                return;
            case LibCallExpr l:
                sb.Append("L:").Append(l.Library).Append('.').Append(l.Name).Append('(');
                AppendList(sb, l.Args);
                sb.Append(')');
                return;
            case AggregateExpr a:
                sb.Append("A:").Append(a.Kind.ToString()).Append('(');
                Append(sb, a.Arg);
                if (a.Where is { } where)
                {
                    sb.Append(" where ");
                    Append(sb, where);
                }

                sb.Append(')');
                return;
            case MemberExpr m:
                sb.Append("M:(");
                Append(sb, m.Target);
                sb.Append(").").Append(m.Name);
                return;
            case IndexExpr ix:
                sb.Append("I:(");
                Append(sb, ix.Target);
                sb.Append(")[");
                AppendList(sb, ix.Keys);
                sb.Append(']');
                return;
            case UnaryExpr u:
                sb.Append('U').Append((int)u.Op).Append('(');
                Append(sb, u.Operand);
                sb.Append(')');
                return;
            case BinaryExpr b:
                sb.Append('B').Append((int)b.Op).Append('(');
                Append(sb, b.Left);
                sb.Append(',');
                Append(sb, b.Right);
                sb.Append(')');
                return;
            case TernaryExpr t:
                sb.Append("T(");
                Append(sb, t.Cond);
                sb.Append('?');
                Append(sb, t.WhenTrue);
                sb.Append(':');
                Append(sb, t.WhenFalse);
                sb.Append(')');
                return;
            case InExpr i:
                sb.Append("IN(");
                Append(sb, i.Value);
                sb.Append(';');
                AppendList(sb, i.Items);
                sb.Append(')');
                return;
            default:
                sb.Append('?').Append(e.GetType().Name);
                return;
        }
    }

    private static void AppendList(StringBuilder sb, IReadOnlyList<Expr> list)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            Append(sb, list[i]);
        }
    }

    /// <summary>Чи може вираз дати <c>NaN</c>/<c>±∞</c> у <c>Legacy</c> (арифметика або математична/власна функція).</summary>
    /// <param name="e">Вираз.</param>
    /// <remarks>
    /// ⛔ У <c>Legacy</c> КОЖЕН <c>var</c> маскує <c>NaN</c>/<c>±∞</c> у нуль (<c>CalculationSteps.FinishStep</c>, D-427), а
    /// всередині виразу така величина поширюється далі. Винести такий підвираз у <c>var</c> означало б змінити число.
    /// </remarks>
    public static bool MayBeNonFinite(Expr e)
        => AllNodes(e).Any(n => n switch
        {
            // `+` з текстовим літералом — конкатенація або #VALUE (текст + не-текст), але не NaN/∞.
            BinaryExpr { Op: BinaryOperator.Add } b when b.Left is StringExpr || b.Right is StringExpr => false,
            BinaryExpr b => b.Op is BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply
                or BinaryOperator.Divide or BinaryOperator.Modulo or BinaryOperator.Power,
            UnaryExpr u => u.Op == UnaryOperator.Negate,
            CallExpr c => !FiniteFunctions.Contains(c.Name),
            LibCallExpr or AggregateExpr => true,
            IndexExpr => false,
            _ => false,
        });

    // Функції, що за побудовою не дають NaN/∞: текст, логіка, довідники (значення з бази — decimal), DOCVALUE (збережене число), STREAMVALUE (збережене значення потоку).
    private static readonly HashSet<string> FiniteFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "StripSpaces", "CONTAINS", "SUBSTANCE_APPLICABLE", "REGFIELD", "REGFIND", "REGONE", "REGCOUNT",
        "ISBLANK", "ISNULL", "UPPER", "LOWER", "TRIM", "LEFT", "RIGHT", "LEN", "STARTSWITH", "ENDSWITH", "DOCVALUE",
        "STREAMVALUE",
    };
}
