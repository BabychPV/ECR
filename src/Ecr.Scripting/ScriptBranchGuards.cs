using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Expressions.Ast;
using Ecr.Scripting.Binding;

namespace Ecr.Scripting;

/// <summary>
/// ✎ integ-ms-script-rules (рішення людини: «блокувати лише тоді, коли гілка справді виконується для рядка, а інакше нічого
/// не вимагати»): для кожного поля рядка, яке скрипт читає НЕ на кожному шляху (<see cref="ScriptRequiredReads"/>), — умова
/// гілок, за якої воно читається: диз'юнкція шляхів, кожен шлях — кон'юнкція умов <c>if</c>/<c>?:</c>/<c>&amp;&amp;</c>/<c>||</c>/
/// <c>reject when</c>/<c>skip when</c>/<c>applies when</c> з полярністю. Змінні й скалярні константи вбудовано, записи
/// довідника (<c>entry()</c>) розв'язано в Id на момент збереження версії — вираз самодостатній і обчислюється над уже
/// прочитаними значеннями рядка (<see cref="BranchGuard"/>) без звернень до бази.
/// </summary>
/// <remarks>
/// <para>
/// Формат — компактний JSON. Таблиця умов версії (<c>{"r":1,"c":[умова…]}</c>; <c>r</c> — значення поля довідника в рантаймі
/// є Id запису, скрипт кличе <c>entry()</c>) — один раз на версію; поле — шляхи <c>[[1,-3],[],null]</c>: номер умови з 1, мінус —
/// умова хибна, <c>[]</c> — завжди, <c>null</c> — шлях не розпізнано. Умова — вузли <c>f</c> (поле), <c>s</c>/<c>n</c>/<c>b</c>/<c>z</c> (текст, число, логічне, null), оператори <c>eq ne lt le gt ge add sub
/// mul div cat and or not neg if in strip</c>, <c>u</c> — «не розпізнано» (функція користувача, поле в тілі функції, невідомий
/// оператор, <c>$lookup</c> мапи, …).
/// </para>
/// <para>
/// ⛔ Консервативно: усе, чого не розпізнано, обчислюється як «не розпізнано» (вимога — лише попередження), ніколи як
/// «гілка виконується» чи «не виконується». Без кодів і назв методологій — лише дерево скрипта.
/// </para>
/// </remarks>
public static class ScriptBranchGuards
{
    /// <summary>Стеля шляхів на поле; більше — поле «не розпізнано».</summary>
    public const int MaxPaths = 32;

    /// <summary>Стеля вузлів дерева умови поля; більше — поле «не розпізнано».</summary>
    public const int MaxNodes = 4000;

    /// <summary>Позначка поля, умову якого не розпізнано цілком (стелі).</summary>
    public const string Unrecognized = "?";

    /// <summary>Функції, усі аргументи яких обчислюються завжди (без розгалуження) і які дерево умови вміє обчислити чи пропустити.</summary>
    private static readonly HashSet<string> Eager = new(StringComparer.OrdinalIgnoreCase)
    {
        "in", "$lookup", "$entry", "$periodEndKey", ScriptBinder.StripSpacesHost,
        "ROUND", "ROUNDUP", "ROUNDDOWN", "ABS", "MIN", "MAX", "SUM", "SQRT", "POWER", "EXP", "LN", "LOG", "LOG10",
        "FLOOR", "CEILING", "TRUNC", "INT", "MOD", "SIGN", "AVERAGE",
    };

    /// <summary>Умови гілок полів, які скрипт читає не на кожному шляху.</summary>
    /// <param name="script">Скомпільований скрипт.</param>
    /// <param name="entryId">Id запису довідника за (довідник, код); <c>null</c> — немає (умова з ним «не розпізнано»).</param>
    /// <returns>
    /// Таблиця умов версії (<see cref="ScriptGuardSet.Conditions"/>, спільна для всіх полів — кожна умова один раз) і для
    /// кожного поля «лише в гілці» — шляхи посиланнями на умови або <see cref="Unrecognized"/>; поля на кожному шляху відсутні.
    /// </returns>
    public static ScriptGuardSet Of(CompiledScript script, Func<string, string, long?>? entryId)
    {
        ArgumentNullException.ThrowIfNull(script);
        var always = ScriptRequiredReads.Unconditional(script);
        var walker = new Walker(script);
        walker.Block(script.Statements, Path.Empty, Scope.Empty);

        var conditions = new List<(AstNode Cond, Scope Scope)>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, paths) in walker.Paths)
        {
            if (always.Contains(field))
            {
                continue;
            }

            if (paths.Count > MaxPaths)
            {
                fields[field] = Unrecognized;
                continue;
            }

            var text = new StringBuilder("[");
            for (var p = 0; p < paths.Count; p++)
            {
                text.Append(p == 0 ? string.Empty : ",");
                if (paths[p].Unrecognized)
                {
                    text.Append("null");
                    continue;
                }

                text.Append('[');
                for (var c = 0; c < paths[p].Conditions.Count; c++)
                {
                    var (cond, polarity, scope) = paths[p].Conditions[c];
                    var key = scope.Key(cond);
                    if (!index.TryGetValue(key, out var at))
                    {
                        index[key] = at = conditions.Count;
                        conditions.Add((cond, scope));
                    }

                    text.Append(c == 0 ? string.Empty : ",")
                        .Append((polarity ? at + 1 : -(at + 1)).ToString(CultureInfo.InvariantCulture));
                }

                text.Append(']');
            }

            fields[field] = text.Append(']').ToString();
        }

        return new ScriptGuardSet(fields.Count == 0 ? null : Serialize(script, conditions, entryId), fields);
    }

    private static string Serialize(CompiledScript script, List<(AstNode Cond, Scope Scope)> conditions, Func<string, string, long?>? entryId)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteNumber("r", script.NeedsRegistries ? 1 : 0);
            json.WritePropertyName("c");
            json.WriteStartArray();
            foreach (var (cond, scope) in conditions)
            {
                // Умова понад стелю вузлів — «не розпізнано» (лише вона, не вся версія).
                var writer = new GuardWriter(script, scope, entryId);
                using var probe = new MemoryStream();
                using (var one = new Utf8JsonWriter(probe))
                {
                    writer.Write(one, cond, new HashSet<string>(StringComparer.Ordinal));
                }

                if (writer.Nodes > MaxNodes)
                {
                    json.WriteStartArray();
                    json.WriteStringValue("u");
                    json.WriteEndArray();
                }
                else
                {
                    json.WriteRawValue(probe.ToArray(), skipInputValidation: true);
                }
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Оголошення змінної: номер (унікальний на скрипт) і вираз.</summary>
    private sealed record Binding(int Id, AstNode Expr);

    /// <summary>
    /// ✎ L-огляд #1315: змінні, видимі в точці умови. Сусідні блоки можуть оголосити змінну з тим самим іменем (зовнішнє ім'я
    /// повторювати не можна — <c>ScriptBinder.CheckBlockName</c>), тож умова зберігає свою область: вбудовується саме ця змінна, і
    /// ключ однаковості умови — текст плюс номери оголошень, які вона (транзитивно) читає.
    /// </summary>
    private sealed record Scope(ImmutableDictionary<string, Binding> Vars)
    {
        public static Scope Empty { get; } = new(ImmutableDictionary.Create<string, Binding>(StringComparer.Ordinal));

        public Scope With(string name, Binding binding) => new(Vars.SetItem(name, binding));

        public string Key(AstNode cond)
        {
            var ids = new SortedSet<int>();
            Collect(cond, ids);
            return ids.Count == 0 ? AstPrinter.Print(cond) : AstPrinter.Print(cond) + "\u001d" + string.Join(",", ids);
        }

        private void Collect(AstNode node, SortedSet<int> ids)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (node)
            {
                case SymbolReferenceNode { Kind: SymbolKind.Formula } symbol:
                    if (Vars.TryGetValue(symbol.Name, out var binding) && ids.Add(binding.Id))
                    {
                        Collect(binding.Expr, ids);
                    }

                    break;
                case FunctionNode f:
                    foreach (var argument in f.Arguments)
                    {
                        Collect(argument, ids);
                    }

                    break;
                case ConditionalNode c:
                    Collect(c.Condition, ids);
                    Collect(c.WhenTrue, ids);
                    Collect(c.WhenFalse, ids);
                    break;
                case BinaryNode b:
                    Collect(b.Left, ids);
                    Collect(b.Right, ids);
                    break;
                case UnaryNode u:
                    Collect(u.Operand, ids);
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>Шлях до читання: умови з полярністю й областю; <see cref="Unrecognized"/> — шлях, якого не виражено.</summary>
    private sealed record Path(IReadOnlyList<(AstNode Cond, bool Polarity, Scope Scope)> Conditions, bool Unrecognized)
    {
        public static Path Empty { get; } = new([], false);

        public static Path Unknown { get; } = new([], true);

        public Path And(AstNode cond, bool polarity, Scope scope)
            => Unrecognized ? this : new Path([.. Conditions, (cond, polarity, scope)], false);

        public string Key()
            => Unrecognized
                ? "u"
                : string.Join("\u001e", Conditions.Select(c => (c.Polarity ? "+" : "-") + c.Scope.Key(c.Cond)));
    }

    private sealed class Walker(CompiledScript script)
    {
        private readonly HashSet<string> visited = new(StringComparer.Ordinal);

        public Dictionary<string, List<Path>> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, HashSet<string>> keys = new(StringComparer.OrdinalIgnoreCase);

        private int declarations;

        public void Block(IReadOnlyList<ScriptStatement> statements, Path path, Scope scope)
        {
            foreach (var statement in statements)
            {
                switch (statement)
                {
                    case VarStatement v:
                        scope = scope.With(v.Name, new Binding(++declarations, v.Expr));
                        break;
                    case OutputStatement o when o.Applies is { } applies:
                        Expr(applies, path, scope);
                        Expr(o.Expr, path.And(applies, true, scope), scope);
                        break;
                    case OutputStatement o:
                        Expr(o.Expr, path, scope);
                        break;
                    case RejectStatement r:
                        Expr(r.Cond, path, scope);
                        path = path.And(r.Cond, false, scope);
                        break;
                    case SkipStatement s:
                        Expr(s.Cond, path, scope);
                        path = path.And(s.Cond, false, scope);
                        break;
                    case IfStatement i:
                        Expr(i.Cond, path, scope);
                        Block(i.Then.Statements, path.And(i.Cond, true, scope), scope);
                        if (i.Else is { } otherwise)
                        {
                            Block(otherwise.Statements, path.And(i.Cond, false, scope), scope);
                        }

                        break;
                    case ForeachSubstanceStatement f:
                        Block(f.Body.Statements, f.Codes.Count == 0 ? Path.Unknown : path, scope);
                        break;
                    default:
                        path = Path.Unknown;
                        break;
                }
            }
        }

        private void Record(string field, Path path)
        {
            if (!Paths.TryGetValue(field, out var list))
            {
                Paths[field] = list = [];
                keys[field] = new HashSet<string>(StringComparer.Ordinal);
            }

            if (list.Count <= MaxPaths && keys[field].Add(path.Key()))
            {
                list.Add(path);
            }
        }

        private void Expr(AstNode node, Path path, Scope scope)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (node)
            {
                case SymbolReferenceNode { Kind: SymbolKind.Argument } row:
                    if (!row.IsOptional)
                    {
                        Record(row.Name, path);
                    }

                    break;
                case SymbolReferenceNode { Kind: SymbolKind.Formula } symbol:
                    if (scope.Vars.TryGetValue(symbol.Name, out var binding)
                        && visited.Add(binding.Id.ToString(CultureInfo.InvariantCulture) + "\u001f" + path.Key()))
                    {
                        Expr(binding.Expr, path, scope);
                    }

                    break;
                case FunctionNode { Name: "$month" } month when month.Arguments.Count >= 3:
                    if (month.Arguments[0] is LiteralNode { Value: string field }
                        && month.Arguments[2] is LiteralNode { Value: false })
                    {
                        Record(field, path);
                    }

                    Expr(month.Arguments[1], path, scope);
                    break;
                case FunctionNode { Name: "$key" } key when key.Arguments.Count >= 1:
                    // key(row.X): поле читається, але ScriptRequiredReads його не рахує безумовним — консервативно «не
                    // розпізнано» (лише попередження), як і до цього рішення.
                    if (key.Arguments[0] is LiteralNode { Value: string keyField })
                    {
                        Record(keyField, Path.Unknown);
                    }

                    break;
                case FunctionNode { Name: "if" } branch when branch.Arguments.Count == 3:
                    Expr(branch.Arguments[0], path, scope);
                    Expr(branch.Arguments[1], path.And(branch.Arguments[0], true, scope), scope);
                    Expr(branch.Arguments[2], path.And(branch.Arguments[0], false, scope), scope);
                    break;
                case FunctionNode call when call.Name.StartsWith("$call:", StringComparison.Ordinal):
                    foreach (var argument in call.Arguments)
                    {
                        Expr(argument, Path.Unknown, scope);
                    }

                    if (script.Functions.TryGetValue(call.Name["$call:".Length..], out var body)
                        && visited.Add("$fn:" + body.Name))
                    {
                        Expr(body.Body, Path.Unknown, scope);
                    }

                    break;
                case FunctionNode function:
                    var eager = Eager.Contains(function.Name);
                    foreach (var argument in function.Arguments)
                    {
                        Expr(argument, eager ? path : Path.Unknown, scope);
                    }

                    break;
                case ConditionalNode c:
                    Expr(c.Condition, path, scope);
                    Expr(c.WhenTrue, path.And(c.Condition, true, scope), scope);
                    Expr(c.WhenFalse, path.And(c.Condition, false, scope), scope);
                    break;
                case BinaryNode { Operator: BinaryOperator.And } and:
                    Expr(and.Left, path, scope);
                    Expr(and.Right, path.And(and.Left, true, scope), scope);
                    break;
                case BinaryNode { Operator: BinaryOperator.Or } or:
                    Expr(or.Left, path, scope);
                    Expr(or.Right, path.And(or.Left, false, scope), scope);
                    break;
                case BinaryNode b:
                    Expr(b.Left, path, scope);
                    Expr(b.Right, path, scope);
                    break;
                case UnaryNode u:
                    Expr(u.Operand, path, scope);
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>Пише умову деревом формату; вузли, яких не виражено, — <c>["u"]</c>.</summary>
    private sealed class GuardWriter(CompiledScript script, Scope scope, Func<string, string, long?>? entryId)
    {
        public int Nodes { get; private set; }

        public void Write(Utf8JsonWriter json, AstNode node, HashSet<string> inlining)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            Nodes++;
            if (Nodes > MaxNodes)
            {
                Unknown(json);
                return;
            }

            switch (node)
            {
                case LiteralNode literal:
                    Literal(json, literal.Value);
                    break;
                case SymbolReferenceNode { Kind: SymbolKind.Argument } row:
                    json.WriteStartArray();
                    json.WriteStringValue("f");
                    json.WriteStringValue(row.Name);
                    json.WriteNumberValue(row.IsOptional ? 1 : 0);
                    json.WriteEndArray();
                    break;
                case SymbolReferenceNode { Kind: SymbolKind.Constant or SymbolKind.Formula } symbol:
                    if (script.Constants.TryGetValue(symbol.Name, out var constant))
                    {
                        if (constant.Scalar is { } scalar && !scalar.IsError)
                        {
                            Literal(json, scalar.Value is double d ? (decimal)d : scalar.Value);
                        }
                        else
                        {
                            Unknown(json);
                        }
                    }
                    else if (symbol.Kind == SymbolKind.Formula
                             && scope.Vars.TryGetValue(symbol.Name, out var binding)
                             && inlining.Add(symbol.Name))
                    {
                        Write(json, binding.Expr, inlining);
                        inlining.Remove(symbol.Name);
                    }
                    else
                    {
                        Unknown(json);
                    }

                    break;
                case FunctionNode { Name: "if" } f when f.Arguments.Count == 3:
                    Op(json, "if", f.Arguments, inlining);
                    break;
                case FunctionNode { Name: "in" } f when f.Arguments.Count >= 2:
                    Op(json, "in", f.Arguments, inlining);
                    break;
                case FunctionNode { Name: ScriptBinder.StripSpacesHost } f when f.Arguments.Count == 1:
                    Op(json, "strip", f.Arguments, inlining);
                    break;
                case FunctionNode { Name: "$entry" } f
                    when f.Arguments is [LiteralNode { Value: string registry }, LiteralNode { Value: string code }]:
                    if (entryId?.Invoke(registry, code) is { } id)
                    {
                        Literal(json, (decimal)id);
                    }
                    else
                    {
                        Unknown(json);
                    }

                    break;
                case ConditionalNode c:
                    Op(json, "if", [c.Condition, c.WhenTrue, c.WhenFalse], inlining);
                    break;
                case BinaryNode b when Name(b.Operator) is { } name:
                    Op(json, name, [b.Left, b.Right], inlining);
                    break;
                case UnaryNode { Operator: UnaryOperator.Not } u:
                    Op(json, "not", [u.Operand], inlining);
                    break;
                case UnaryNode { Operator: UnaryOperator.Negate } u:
                    Op(json, "neg", [u.Operand], inlining);
                    break;
                case UnaryNode { Operator: UnaryOperator.Plus } u:
                    Write(json, u.Operand, inlining);
                    break;
                default:
                    Unknown(json);
                    break;
            }
        }

        private void Op(Utf8JsonWriter json, string name, IReadOnlyList<AstNode> arguments, HashSet<string> inlining)
        {
            json.WriteStartArray();
            json.WriteStringValue(name);
            foreach (var argument in arguments)
            {
                Write(json, argument, inlining);
            }

            json.WriteEndArray();
        }

        private static string? Name(BinaryOperator op) => op switch
        {
            BinaryOperator.Equal => "eq",
            BinaryOperator.NotEqual => "ne",
            BinaryOperator.Less => "lt",
            BinaryOperator.LessOrEqual => "le",
            BinaryOperator.Greater => "gt",
            BinaryOperator.GreaterOrEqual => "ge",
            BinaryOperator.Add => "add",
            BinaryOperator.Subtract => "sub",
            BinaryOperator.Multiply => "mul",
            BinaryOperator.Divide => "div",
            BinaryOperator.Concat => "cat",
            BinaryOperator.And => "and",
            BinaryOperator.Or => "or",
            _ => null,
        };

        private static void Literal(Utf8JsonWriter json, object? value)
        {
            json.WriteStartArray();
            switch (value)
            {
                case null:
                    json.WriteStringValue("z");
                    break;
                case string text:
                    json.WriteStringValue("s");
                    json.WriteStringValue(text);
                    break;
                case bool flag:
                    json.WriteStringValue("b");
                    json.WriteNumberValue(flag ? 1 : 0);
                    break;
                case decimal or int or long or double:
                    json.WriteStringValue("n");
                    json.WriteStringValue(Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                    break;
                default:
                    json.WriteStringValue("u");
                    break;
            }

            json.WriteEndArray();
        }

        private static void Unknown(Utf8JsonWriter json)
        {
            json.WriteStartArray();
            json.WriteStringValue("u");
            json.WriteEndArray();
        }
    }
}

/// <summary>Умови гілок версії: таблиця умов (один раз) і шляхи кожного поля «лише в гілці».</summary>
/// <param name="Conditions">Таблиця умов; <c>null</c> — полів «лише в гілці» немає.</param>
/// <param name="Fields">Поле → шляхи або <see cref="ScriptBranchGuards.Unrecognized"/>.</param>
public sealed record ScriptGuardSet(string? Conditions, IReadOnlyDictionary<string, string> Fields);
