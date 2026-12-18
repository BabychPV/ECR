using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Ecr.Scripting;

/// <summary>Що каже умова гілок поля для рядка.</summary>
public enum BranchGuardOutcome : byte
{
    /// <summary>Гілка, що читає поле, виконується — поле потрібне.</summary>
    Executes = 0,

    /// <summary>Жодна гілка, що читає поле, не виконується — поле рядку не потрібне.</summary>
    Skipped = 1,

    /// <summary>Умову не обчислити: порожні поля самої умови (<see cref="BranchGuardResult.MissingColumns"/>).</summary>
    ConditionMissing = 2,

    /// <summary>Умову не розпізнано (функція, тип значення, режим) — лише попередження.</summary>
    Unrecognized = 3,
}

/// <summary>Результат умови для рядка.</summary>
/// <param name="Outcome">Висновок.</param>
/// <param name="MissingColumns">Для <see cref="BranchGuardOutcome.ConditionMissing"/> — порожні колонки умови.</param>
public readonly record struct BranchGuardResult(BranchGuardOutcome Outcome, IReadOnlyList<int> MissingColumns);

/// <summary>Як рантайм скрипта подає значення колонки.</summary>
public enum GuardColumnKind : byte
{
    /// <summary>Число (Int, Decimal).</summary>
    Number = 0,

    /// <summary>Текст.</summary>
    Text = 1,

    /// <summary>Запис довідника (текст значення — Id).</summary>
    Registry = 2,

    /// <summary>Логічне.</summary>
    Bool = 3,

    /// <summary>Інше (дата, одиниця) — умову з ним не розпізнано.</summary>
    Other = 4,
}

/// <summary>
/// ✎ integ-ms-script-rules: таблиця умов гілок версії (<see cref="ScriptGuardSet.Conditions"/>), розібрана РАЗ на текст (кеш
/// процесу; опублікована версія незмінна) і обчислювана над уже прочитаними значеннями рядка — без звернень до бази. Семантика —
/// та сама, що в рушії (<c>Evaluator</c>): null поширюється арифметикою й порівнянням, рівність порівнює порожнечу, <c>+</c> двох
/// текстів склеює. Поле умови, порожнє в рядку, — <see cref="BranchGuardOutcome.ConditionMissing"/> (рушій прочитав би його й не
/// порахував рядок). Кожна умова обчислюється для рядка не більше одного разу й лише тоді, коли в рядку бракує поля з гілки.
/// </summary>
public sealed class BranchGuard
{
    private const int MaxCached = 50_000;
    private static readonly ConcurrentDictionary<string, BranchGuard?> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, int[]?[]?> PathCache = new(StringComparer.Ordinal);

    private readonly Node[] conditions;
    private readonly bool entryRef;

    private BranchGuard(Node[] conditions, bool entryRef, IReadOnlyList<string> fields)
    {
        this.conditions = conditions;
        this.entryRef = entryRef;
        Fields = fields;
    }

    /// <summary>Поля рядка, які читають умови (за порядком першої появи).</summary>
    public IReadOnlyList<string> Fields { get; }

    /// <summary>Розбирає таблицю умов версії (кеш за текстом); <c>null</c> — битий текст.</summary>
    /// <param name="text">Серіалізована таблиця умов.</param>
    public static BranchGuard? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (Cache.TryGetValue(text, out var known))
        {
            return known;
        }

        BranchGuard? parsed;
        try
        {
            using var document = JsonDocument.Parse(text);
            var fields = new List<string>();
            var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var r = document.RootElement.TryGetProperty("r", out var flag) && flag.GetInt32() == 1;
            var c = document.RootElement.GetProperty("c");
            parsed = new BranchGuard([.. c.EnumerateArray().Select(e => Build(e, fields, index))], r, fields);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        {
            parsed = null;
        }

        Remember(Cache, text, parsed);
        return parsed;
    }

    /// <summary>
    /// Шляхи поля (кеш за текстом): масив шляхів, шлях — номери умов з 1 (мінус — умова хибна), <c>null</c> — шлях не розпізнано;
    /// <c>null</c> цілком — поле не розпізнано.
    /// </summary>
    /// <param name="text">Серіалізовані шляхи поля.</param>
    public static int[]?[]? ParsePaths(string? text)
    {
        if (string.IsNullOrEmpty(text) || text == ScriptBranchGuards.Unrecognized)
        {
            return null;
        }

        if (PathCache.TryGetValue(text, out var known))
        {
            return known;
        }

        int[]?[]? parsed;
        try
        {
            using var document = JsonDocument.Parse(text);
            parsed = [.. document.RootElement.EnumerateArray()
                .Select(p => p.ValueKind == JsonValueKind.Null ? null : p.EnumerateArray().Select(i => i.GetInt32()).ToArray())];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            parsed = null;
        }

        Remember(PathCache, text, parsed);
        return parsed;
    }

    private static void Remember<T>(ConcurrentDictionary<string, T> cache, string text, T value)
    {
        if (cache.Count >= MaxCached)
        {
            cache.Clear();
        }

        cache[text] = value;
    }

    /// <summary>Прив'язує поля умов до колонок таблиці (раз на версію й таблицю, не на рядок).</summary>
    /// <param name="column">Колонка й вид значення за кодом поля; <c>null</c> — поля в таблиці немає (умову не розпізнано).</param>
    public BoundBranchGuard Bind(Func<string, (int ColumnId, GuardColumnKind Kind)?> column)
    {
        ArgumentNullException.ThrowIfNull(column);
        var bound = new (int ColumnId, GuardColumnKind Kind)?[Fields.Count];
        for (var i = 0; i < Fields.Count; i++)
        {
            bound[i] = column(Fields[i]);
        }

        return new BoundBranchGuard(conditions, entryRef, bound);
    }

    private static Node Build(JsonElement e, List<string> fields, Dictionary<string, int> index)
    {
        var op = e[0].GetString();
        Node Arg(int i) => Build(e[i], fields, index);
        Node[] Args() => [.. Enumerable.Range(1, e.GetArrayLength() - 1).Select(Arg)];
        return op switch
        {
            "f" => Field(e[1].GetString()!, e.GetArrayLength() > 2 && e[2].GetInt32() == 1),
            "s" => new Const(V.Text(e[1].GetString()!)),
            "n" => new Const(V.Num(decimal.Parse(e[1].GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture))),
            "b" => new Const(V.Bool(e[1].GetInt32() == 1)),
            "z" => new Const(V.Null),
            "u" => new Const(V.Unrec),
            "paths" or "path" => new Junction(op == "path", Args()),
            "and" or "or" => new Logic(op == "and", Arg(1), Arg(2)),
            "not" => new Not(Arg(1)),
            "neg" => new Neg(Arg(1)),
            "strip" => new Strip(Arg(1)),
            "if" => new If(Arg(1), Arg(2), Arg(3)),
            "in" => new In(Arg(1), [.. Enumerable.Range(2, e.GetArrayLength() - 2).Select(Arg)]),
            "eq" or "ne" or "lt" or "le" or "gt" or "ge" or "add" or "sub" or "mul" or "div" or "cat" => new Bin(op!, Arg(1), Arg(2)),
            _ => new Const(V.Unrec),
        };

        Node Field(string code, bool optional)
        {
            if (!index.TryGetValue(code, out var at))
            {
                index[code] = at = fields.Count;
                fields.Add(code);
            }

            return new FieldRef(at, optional);
        }
    }

    internal enum K : byte { Null, Num, Text, Bool, Missing, Unrec }

    internal readonly record struct V(K Kind, decimal Number, string? String, bool Flag, bool NumberLike)
    {
        public static V Null => new(K.Null, 0, null, false, false);

        public static V Missing => new(K.Missing, 0, null, false, false);

        public static V Unrec => new(K.Unrec, 0, null, false, false);

        public static V Num(decimal n) => new(K.Num, n, null, false, false);

        public static V Text(string s, bool numberLike = false) => new(K.Text, 0, s, false, numberLike);

        public static V Bool(bool b) => new(K.Bool, 0, null, b, false);

        public bool Stops => Kind is K.Missing or K.Unrec;
    }

    internal sealed class Context(bool entryRef, (int ColumnId, GuardColumnKind Kind)?[] columns, Func<int, bool> filled, Func<int, string?> text)
    {
        public List<int> Missing { get; } = [];

        public V Read(int field, bool optional)
        {
            if (columns[field] is not { } column)
            {
                return V.Unrec;
            }

            if (!filled(column.ColumnId))
            {
                if (optional)
                {
                    return V.Null;
                }

                if (!Missing.Contains(column.ColumnId))
                {
                    Missing.Add(column.ColumnId);
                }

                return V.Missing;
            }

            var value = text(column.ColumnId);
            if (value is null)
            {
                return V.Null;
            }

            return column.Kind switch
            {
                GuardColumnKind.Number => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? V.Num(n) : V.Unrec,
                GuardColumnKind.Registry => entryRef && decimal.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? V.Num(id) : V.Unrec,
                GuardColumnKind.Bool => bool.TryParse(value, out var b) ? V.Bool(b) : V.Unrec,
                GuardColumnKind.Text => V.Text(value, double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)),
                _ => V.Unrec,
            };
        }
    }

    internal abstract class Node
    {
        public abstract V Eval(Context c);
    }

    private sealed class Const(V value) : Node
    {
        public override V Eval(Context c) => value;
    }

    private sealed class FieldRef(int field, bool optional) : Node
    {
        public override V Eval(Context c) => c.Read(field, optional);
    }

    /// <summary>Шляхи (<c>paths</c>) і умови шляху (<c>path</c>); порожній шлях — істина.</summary>
    private sealed class Junction(bool and, Node[] items) : Node
    {
        public override V Eval(Context c)
        {
            if (and)
            {
                foreach (var item in items)
                {
                    var v = item.Eval(c);
                    if (v.Stops)
                    {
                        return v;
                    }

                    if (v.Kind != K.Bool)
                    {
                        return V.Unrec;
                    }

                    if (!v.Flag)
                    {
                        return V.Bool(false);
                    }
                }

                return V.Bool(true);
            }

            // Шляхи: будь-який виконується — поле потрібне; інакше порожнє поле умови важливіше за нерозпізнаний шлях.
            var missing = false;
            var unrec = false;
            foreach (var item in items)
            {
                var v = item.Eval(c);
                if (v.Kind == K.Bool && v.Flag)
                {
                    return v;
                }

                missing |= v.Kind == K.Missing;
                unrec |= v.Kind == K.Unrec || (v.Kind != K.Bool && v.Kind != K.Missing);
            }

            return missing ? V.Missing : unrec ? V.Unrec : V.Bool(false);
        }
    }

    private sealed class Logic(bool and, Node left, Node right) : Node
    {
        public override V Eval(Context c)
        {
            var l = left.Eval(c);
            if (l.Stops)
            {
                return l;
            }

            if (l.Kind != K.Bool)
            {
                return V.Unrec;
            }

            if (and != l.Flag)
            {
                return l;
            }

            var r = right.Eval(c);
            return r.Stops ? r : r.Kind == K.Bool ? r : V.Unrec;
        }
    }

    private sealed class Not(Node operand) : Node
    {
        public override V Eval(Context c)
        {
            var v = operand.Eval(c);
            return v.Stops ? v : v.Kind == K.Bool ? V.Bool(!v.Flag) : V.Unrec;
        }
    }

    private sealed class Neg(Node operand) : Node
    {
        public override V Eval(Context c)
        {
            var v = operand.Eval(c);
            return v.Stops || v.Kind == K.Null ? v : v.Kind == K.Num ? V.Num(-v.Number) : V.Unrec;
        }
    }

    private sealed class Strip(Node operand) : Node
    {
        public override V Eval(Context c)
        {
            var v = operand.Eval(c);
            return v.Stops || v.Kind == K.Null
                ? v
                : v.Kind == K.Text ? V.Text(string.Concat(v.String!.Where(ch => !char.IsWhiteSpace(ch)))) : V.Unrec;
        }
    }

    private sealed class If(Node cond, Node then, Node otherwise) : Node
    {
        public override V Eval(Context c)
        {
            var v = cond.Eval(c);
            return v.Stops ? v : v.Kind != K.Bool ? V.Unrec : v.Flag ? then.Eval(c) : otherwise.Eval(c);
        }
    }

    private sealed class In(Node value, Node[] items) : Node
    {
        public override V Eval(Context c)
        {
            var v = value.Eval(c);
            if (v.Stops)
            {
                return v;
            }

            foreach (var item in items)
            {
                var i = item.Eval(c);
                if (i.Stops)
                {
                    return i;
                }

                var eq = Bin.Equal(v, i);
                if (eq.Kind != K.Bool)
                {
                    return eq;
                }

                if (eq.Flag)
                {
                    return eq;
                }
            }

            return V.Bool(false);
        }
    }

    private sealed class Bin(string op, Node left, Node right) : Node
    {
        public override V Eval(Context c)
        {
            var l = left.Eval(c);
            if (l.Stops)
            {
                return l;
            }

            var r = right.Eval(c);
            if (r.Stops)
            {
                return r;
            }

            switch (op)
            {
                case "eq":
                    return Equal(l, r);
                case "ne":
                    var e = Equal(l, r);
                    return e.Kind == K.Bool ? V.Bool(!e.Flag) : e;
                case "cat":
                    return Concat(l) is { } a && Concat(r) is { } b ? V.Text(a + b) : V.Unrec;
            }

            if (l.Kind == K.Null || r.Kind == K.Null)
            {
                return op == "div" && r.Kind == K.Null ? V.Unrec : V.Null;
            }

            if (op == "add" && l.Kind == K.Text && r.Kind == K.Text)
            {
                return V.Text(l.String + r.String);
            }

            if (op is "lt" or "le" or "gt" or "ge")
            {
                int order;
                if (l.Kind == K.Num && r.Kind == K.Num)
                {
                    order = l.Number.CompareTo(r.Number);
                }
                else if (l.Kind == K.Text && r.Kind == K.Text && !l.NumberLike && !r.NumberLike)
                {
                    order = string.CompareOrdinal(l.String, r.String);
                }
                else
                {
                    return V.Unrec;
                }

                return V.Bool(op switch { "lt" => order < 0, "le" => order <= 0, "gt" => order > 0, _ => order >= 0 });
            }

            if (l.Kind != K.Num || r.Kind != K.Num)
            {
                return V.Unrec;
            }

            try
            {
                return op switch
                {
                    "add" => V.Num(l.Number + r.Number),
                    "sub" => V.Num(l.Number - r.Number),
                    "mul" => V.Num(l.Number * r.Number),
                    "div" => r.Number == 0 ? V.Unrec : V.Num(l.Number / r.Number),
                    _ => V.Unrec,
                };
            }
            catch (OverflowException)
            {
                return V.Unrec;
            }
        }

        /// <summary>Рівність рушія: порожнеча дорівнює лише порожнечі; число з текстом-числом залежить від режиму — не розпізнано.</summary>
        internal static V Equal(V l, V r)
        {
            if (l.Kind == K.Null || r.Kind == K.Null)
            {
                return V.Bool(l.Kind == K.Null && r.Kind == K.Null);
            }

            if (l.Kind == K.Num && r.Kind == K.Num)
            {
                return V.Bool(l.Number == r.Number);
            }

            if ((l.Kind == K.Num && r is { Kind: K.Text, NumberLike: true }) || (r.Kind == K.Num && l is { Kind: K.Text, NumberLike: true }))
            {
                return V.Unrec;
            }

            if (l.Kind != r.Kind)
            {
                return V.Bool(false);
            }

            return V.Bool(l.Kind == K.Text ? string.Equals(l.String, r.String, StringComparison.Ordinal) : l.Flag == r.Flag);
        }

        private static string? Concat(V v) => v.Kind switch
        {
            K.Null => string.Empty,
            K.Text => v.String,
            _ => null,
        };
    }

    /// <summary>Таблиця умов, прив'язана до колонок таблиці.</summary>
    public sealed class BoundBranchGuard
    {
        private readonly Node[] conditions;
        private readonly bool entryRef;
        private readonly (int ColumnId, GuardColumnKind Kind)?[] columns;

        internal BoundBranchGuard(Node[] conditions, bool entryRef, (int ColumnId, GuardColumnKind Kind)?[] columns)
        {
            this.conditions = conditions;
            this.entryRef = entryRef;
            this.columns = columns;
            ColumnIds = [.. columns.Where(c => c is not null).Select(c => c!.Value.ColumnId).Distinct()];
        }

        /// <summary>Колонки, які читають умови (додаються до пакетного читання рядків — без окремих звернень).</summary>
        public IReadOnlyList<int> ColumnIds { get; }

        /// <summary>Пам'ять умов ОДНОГО рядка: кожна умова обчислюється не більше разу.</summary>
        /// <param name="filled">Чи заповнена колонка в рядку.</param>
        /// <param name="text">Текст значення колонки (як <c>MethodologyRequiredInputs.Text</c>).</param>
        public RowGuards ForRow(Func<int, bool> filled, Func<int, string?> text) => new(this, filled, text);

        /// <summary>Умови одного рядка.</summary>
        public sealed class RowGuards
        {
            private readonly BoundBranchGuard owner;
            private readonly Func<int, bool> filled;
            private readonly Func<int, string?> text;
            private readonly (V Value, List<int> Missing)?[] memo;

            internal RowGuards(BoundBranchGuard owner, Func<int, bool> filled, Func<int, string?> text)
            {
                this.owner = owner;
                this.filled = filled;
                this.text = text;
                memo = new (V, List<int>)?[owner.conditions.Length];
            }

            /// <summary>Висновок для поля з такими шляхами (<see cref="ParsePaths"/>).</summary>
            /// <param name="paths">Шляхи поля.</param>
            public BranchGuardResult Evaluate(int[]?[] paths)
            {
                ArgumentNullException.ThrowIfNull(paths);
                List<int>? missing = null;
                var unrecognized = false;
                foreach (var path in paths)
                {
                    if (path is null)
                    {
                        unrecognized = true;
                        continue;
                    }

                    var executes = true;
                    foreach (var signed in path)
                    {
                        var at = Math.Abs(signed) - 1;
                        if (at < 0 || at >= memo.Length)
                        {
                            unrecognized = true;
                            executes = false;
                            break;
                        }

                        var (value, lacking) = memo[at] ??= Compute(at);
                        if (value.Kind == K.Missing)
                        {
                            missing ??= [];
                            foreach (var column in lacking.Where(c => !missing.Contains(c)))
                            {
                                missing.Add(column);
                            }

                            executes = false;
                            break;
                        }

                        if (value.Kind != K.Bool)
                        {
                            unrecognized = true;
                            executes = false;
                            break;
                        }

                        if (value.Flag != signed > 0)
                        {
                            executes = false;
                            break;
                        }
                    }

                    if (executes)
                    {
                        return new BranchGuardResult(BranchGuardOutcome.Executes, []);
                    }
                }

                return missing is not null
                    ? new BranchGuardResult(BranchGuardOutcome.ConditionMissing, missing)
                    : unrecognized
                        ? new BranchGuardResult(BranchGuardOutcome.Unrecognized, [])
                        : new BranchGuardResult(BranchGuardOutcome.Skipped, []);
            }

            private (V, List<int>) Compute(int at)
            {
                var context = new Context(owner.entryRef, owner.columns, filled, text);
                return (owner.conditions[at].Eval(context), context.Missing);
            }
        }
    }
}
