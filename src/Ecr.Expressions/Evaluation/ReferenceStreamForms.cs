using System.Globalization;
using Ecr.Expressions.Ast;

namespace Ecr.Expressions.Evaluation;

/// <summary>
/// ✎ calc-pi-2b: <c>STREAMVALUE(stream, column, asOf [, keyColumn1, keyValue1, …])</c> — значення довідкового потоку
/// розрахунку (<c>calc.CalcSubject</c> з джерелом, рядки синку <c>calc.CalcSubjectSourceRow</c>) станом на момент <c>asOf</c>
/// за ключами.
/// </summary>
/// <remarks>
/// <para>
/// Серед збережених рядків потоку з кодом <c>stream</c> (без регістру) лишаються ті, у яких кожна пара «колонка ключа —
/// значення» збігається (числа — за <see cref="decimal"/>, коли обидві сторони читаються інваріантною культурою, інакше
/// обрізаний текст без регістру) і час рядка (<c>RowDate ?? SourceTime</c>) не пізніший за <c>asOf</c>; з них береться
/// найпізніший (за рівного часу — пізніший <c>SourceTime</c>, далі більший <c>RowKey</c> порядково). Відповідь — значення
/// колонки <c>column</c> цього рядка: число, коли воно числове, дата — датою, інакше текст; колонки немає чи вона порожня —
/// <c>null</c>.
/// </para>
/// <para>
/// ⚠ Відповіді: помилка аргументу — вона сама; кількість аргументів не 3 + 2k (k ≤ <see cref="MaxKeyPairs"/>) чи не той
/// тип — <c>#VALUE</c>; <c>null</c> потоку, колонки чи <c>asOf</c> — <c>null</c>; підготовлених потоків немає (перегляд,
/// тест без сховища) — <c>null</c>; потік не підготовлено (код не літералом — модуль готує лише літерали першого
/// аргументу) — <c>#REF</c>; потік підготовлено, а рядка немає (невідомий код потоку теж: у нього рядків немає) —
/// <c>#N/A</c>.
/// </para>
/// <para>
/// ⚠ <c>asOf</c> порівнюється як є: дата без часу — північ, тож рядок того самого дня о 10:00 у відповідь не входить.
/// </para>
/// <para>⛔ Жодного звернення до БД: дані — лише з підготовленого до обчислення <see cref="IReferenceStreamLookup"/>.</para>
/// </remarks>
public static class ReferenceStreamForms
{
    /// <summary>Ім'я функції — одне написання для каталогу, обчислення, компілятора скриптів і сканерів.</summary>
    public const string Name = "STREAMVALUE";

    /// <summary>Найбільше пар «колонка ключа — значення».</summary>
    public const int MaxKeyPairs = 8;

    /// <summary>Найменше аргументів.</summary>
    public const int MinArgs = 3;

    /// <summary>Найбільше аргументів.</summary>
    public const int MaxArgs = MinArgs + (2 * MaxKeyPairs);

    /// <summary>Чи допустима кількість аргументів: 3 + парне число, не більше <see cref="MaxArgs"/>.</summary>
    /// <param name="count">Кількість аргументів.</param>
    public static bool IsValidArgumentCount(int count)
        => count is >= MinArgs and <= MaxArgs && (count - MinArgs) % 2 == 0;

    /// <summary>Обчислює <c>STREAMVALUE</c>.</summary>
    /// <param name="args">Обчислені аргументи.</param>
    /// <param name="context">Контекст обчислення з підготовленими потоками.</param>
    public static ExpressionValue Invoke(IReadOnlyList<ExpressionValue> args, IEvaluationContext context)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);

        if (!IsValidArgumentCount(args.Count))
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        foreach (var arg in args)
        {
            if (arg.IsError)
            {
                return arg;
            }
        }

        if (args[0].IsNull || args[1].IsNull || args[2].IsNull)
        {
            return ExpressionValue.Null;
        }

        if (args[0].Value is not string stream || string.IsNullOrWhiteSpace(stream)
            || args[1].Value is not string column || string.IsNullOrWhiteSpace(column)
            || AsInstant(args[2]) is not { } asOf)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var keys = new List<ReferenceStreamKey>((args.Count - MinArgs) / 2);
        for (var i = MinArgs; i < args.Count; i += 2)
        {
            if (args[i].Value is not string keyColumn || string.IsNullOrWhiteSpace(keyColumn))
            {
                return ExpressionValue.Error(ExpressionErrors.BadValue);
            }

            keys.Add(new ReferenceStreamKey(keyColumn, args[i + 1].Value));
        }

        if (context.ReferenceStreams is not { } lookup)
        {
            return ExpressionValue.Null;
        }

        var read = lookup.Read(stream, asOf, keys);
        if (read.Miss == ReferenceStreamMiss.NotLoaded)
        {
            return ExpressionValue.Error(ExpressionErrors.BadReference);
        }

        if (read.Row is not { } row)
        {
            return ExpressionValue.Error(ExpressionErrors.NotAvailable);
        }

        return row.Values.TryGetValue(column, out var value) ? ToValue(value) : ExpressionValue.Null;
    }

    /// <summary>Коди потоків із літералів першого аргументу <c>STREAMVALUE</c> (без повторів, без регістру).</summary>
    /// <param name="root">Корінь розібраного виразу.</param>
    public static IEnumerable<string> StreamCodes(AstNode? root)
        => root is null
            ? []
            : Calls(root)
                .Select(c => c.Arguments.Count > 0 && c.Arguments[0] is LiteralNode { Value: string code } ? code : null)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Груба текстова ознака без розбору: хибне «так» коштує одного зайвого розбору.</summary>
    /// <param name="expression">Текст виразу.</param>
    public static bool MayUse(string? expression)
        => expression is not null && expression.Contains(Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Чи збігається значення колонки рядка зі значенням ключа.</summary>
    /// <param name="rowValue">Значення рядка (<c>decimal</c>, текст, дата або <c>null</c>).</param>
    /// <param name="keyValue">Значення ключа з виразу.</param>
    /// <remarks>Числа — за <see cref="decimal"/>, коли обидві сторони числові; інакше обрізаний текст без регістру.</remarks>
    public static bool KeyEquals(object? rowValue, object? keyValue)
    {
        if (rowValue is null || keyValue is null)
        {
            return rowValue is null && keyValue is null;
        }

        if (AsDecimal(rowValue) is { } left && AsDecimal(keyValue) is { } right)
        {
            return left == right;
        }

        return string.Equals(AsText(rowValue).Trim(), AsText(keyValue).Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ✎ PERF-2 (аудит calc-perf): клас еквівалентності <see cref="KeyEquals"/> — для індексу рядків за ключами:
    /// <c>KeyEquals(a, b)</c> ⇔ <c>KeyPartOf(a) == KeyPartOf(b)</c>.
    /// </summary>
    /// <remarks>
    /// Обидва числа — порівняння числом (decimal: 1.0 = 1.00, однаковий хеш). Число й не-число: <see cref="KeyEquals"/>
    /// порівнює тексти, але текст числа — розбірне число, а варіант регістру розбірного числа теж розбірний (символи — цифри,
    /// знак, крапка, e/E, пробіли) — тож не-число з ним не збігається ніколи, і окремі класи «число»/«текст» точні. Текст —
    /// обрізаний, порівняння без регістру тим самим <see cref="StringComparer.OrdinalIgnoreCase"/>.
    /// </remarks>
    /// <param name="value">Значення колонки рядка чи ключа.</param>
    /// <exception cref="OverflowException">Число double поза межами decimal (як і в <see cref="KeyEquals"/>).</exception>
    internal static ReferenceStreamKeyPart KeyPartOf(object? value)
        => value is null ? default
            : AsDecimal(value) is { } number ? new ReferenceStreamKeyPart(1, number, null)
            : new ReferenceStreamKeyPart(2, 0m, AsText(value).Trim());

    private static ExpressionValue ToValue(object? value) => value switch
    {
        null => ExpressionValue.Null,
        DateTime date => ExpressionValue.Date(date),
        _ when AsDecimal(value) is { } number => ExpressionValue.Number(number),
        _ => ExpressionValue.Text(AsText(value)),
    };

    private static DateTime? AsInstant(ExpressionValue value) => value.Value switch
    {
        DateTime date => date,
        DateOnly day => day.ToDateTime(TimeOnly.MinValue),
        DateTimeOffset offset => offset.UtcDateTime,
        _ => null,
    };

    private static decimal? AsDecimal(object value) => value switch
    {
        decimal m => m,
        double d when double.IsFinite(d) => (decimal)d,
        int i => i,
        long l => l,
        string s when decimal.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
    };

    private static string AsText(object value) => value switch
    {
        DateTime date => date.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture),
        bool b => b ? "1" : "0",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    /// <summary>Усі виклики <c>STREAMVALUE</c> у дереві; обхід явним стеком (L7-01).</summary>
    private static IEnumerable<FunctionNode> Calls(AstNode root)
    {
        var pending = new Stack<AstNode>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case FunctionNode function:
                    if (string.Equals(function.Name, Name, StringComparison.OrdinalIgnoreCase))
                    {
                        yield return function;
                    }

                    foreach (var argument in function.Arguments)
                    {
                        pending.Push(argument);
                    }

                    break;

                case UnaryNode unary:
                    pending.Push(unary.Operand);
                    break;

                case BinaryNode binary:
                    pending.Push(binary.Left);
                    pending.Push(binary.Right);
                    break;

                case ConditionalNode conditional:
                    pending.Push(conditional.Condition);
                    pending.Push(conditional.WhenTrue);
                    pending.Push(conditional.WhenFalse);
                    break;

                case CellReferenceNode { Row: RowSelector.Predicate predicate }:
                    pending.Push(predicate.Condition);
                    break;
            }
        }
    }
}

/// <summary>Пара «колонка ключа — значення» виклику <c>STREAMVALUE</c>.</summary>
/// <param name="Column">Колонка рядка потоку.</param>
/// <param name="Value">Значення з виразу (<c>decimal</c>/<c>double</c>, текст, дата, логічне або <c>null</c>).</param>
public readonly record struct ReferenceStreamKey(string Column, object? Value);

/// <summary>Чому рядка потоку немає.</summary>
public enum ReferenceStreamMiss : byte
{
    /// <summary>Потік до обчислення не підготовлено (код не літералом першого аргументу) — <c>#REF</c>.</summary>
    NotLoaded = 1,

    /// <summary>Потік підготовлено, а рядка за ключами й часом немає — <c>#N/A</c>.</summary>
    NoRow = 2,
}

/// <summary>Результат читання потоку.</summary>
/// <param name="Row">Знайдений рядок; <c>null</c> — немає.</param>
/// <param name="Miss">Причина, коли рядка немає.</param>
public readonly record struct ReferenceStreamRead(ReferenceStreamRow? Row, ReferenceStreamMiss? Miss);

/// <summary>Збережений рядок довідкового потоку (значення вже розібрано з <c>ValuesJson</c>).</summary>
public sealed class ReferenceStreamRow
{
    /// <summary>Створює рядок.</summary>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="sourceTime">Час події в джерелі (UTC).</param>
    /// <param name="rowDate">Дата рядка; <c>null</c> — немає.</param>
    /// <param name="values">Колонки й значення (<c>decimal</c>, текст, <see cref="DateTime"/>, <c>null</c>).</param>
    public ReferenceStreamRow(
        string rowKey, DateTime sourceTime, DateTime? rowDate, IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(rowKey);
        ArgumentNullException.ThrowIfNull(values);
        RowKey = rowKey;
        SourceTime = sourceTime;
        RowDate = rowDate;
        var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in values)
        {
            map.TryAdd(name, value);
        }

        Values = map;
    }

    /// <summary>Ключ рядка.</summary>
    public string RowKey { get; }

    /// <summary>Час події в джерелі (UTC).</summary>
    public DateTime SourceTime { get; }

    /// <summary>Дата рядка.</summary>
    public DateTime? RowDate { get; }

    /// <summary>Час рядка для «станом на»: <c>RowDate ?? SourceTime</c>.</summary>
    public DateTime Time => RowDate ?? SourceTime;

    /// <summary>Колонки й значення (без регістру імені).</summary>
    public IReadOnlyDictionary<string, object?> Values { get; }
}

/// <summary>
/// Рядки ОДНОГО потоку, упорядковані за часом для читання «станом на»: двійковий пошук межі <c>asOf</c> і перегляд назад
/// до першого рядка з потрібними ключами.
/// </summary>
public sealed class ReferenceStreamRows
{
    private readonly ReferenceStreamRow[] _rows;

    // ✎ PERF-2: індекси за наборами колонок ключа; потік читають паралельні гілки прогону — тому Concurrent + Lazy.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Dictionary<ReferenceStreamKeyTuple, List<int>>?>> _indexes =
        new(StringComparer.Ordinal);

    /// <summary>Упорядковує рядки: час, далі <c>SourceTime</c>, далі <c>RowKey</c> порядково.</summary>
    /// <param name="rows">Рядки потоку.</param>
    public ReferenceStreamRows(IEnumerable<ReferenceStreamRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        _rows = [.. rows
            .OrderBy(r => r.Time)
            .ThenBy(r => r.SourceTime)
            .ThenBy(r => r.RowKey, StringComparer.Ordinal)];
    }

    /// <summary>Кількість рядків.</summary>
    public int Count => _rows.Length;

    /// <summary>Найпізніший рядок із часом ≤ <paramref name="asOf"/>, у якому збігаються всі ключі.</summary>
    /// <param name="asOf">Момент «станом на».</param>
    /// <param name="keys">Ключі.</param>
    /// <returns>Рядок або <c>null</c>.</returns>
    /// <remarks>
    /// ✎ PERF-2 (аудит calc-perf): рядки індексуються за значеннями ключа (окремо на кожен набір колонок, ліниво й раз на
    /// підготовку потоку) — читання бере позиції саме цього кортежу й двійковим пошуком найпізнішу до межі <paramref name="asOf"/>.
    /// Раніше кожне читання переглядало рядки назад від межі до першого збігу: на потоці з довгою історією й рідкісним
    /// ключем — усю історію на КОЖЕН рядок прогону. Результат той самий: позиції — у тому ж порядку сортування, а рівність
    /// кортежів — клас <see cref="ReferenceStreamForms.KeyEquals"/>.
    /// </remarks>
    public ReferenceStreamRow? Latest(DateTime asOf, IReadOnlyList<ReferenceStreamKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        var bound = UpperBound(asOf);
        if (keys.Count > 0 && bound > 0)
        {
            var index = _indexes.GetOrAdd(Columns(keys), _ => new Lazy<Dictionary<ReferenceStreamKeyTuple, List<int>>?>(() => Build(keys))).Value;
            if (index is not null)
            {
                ReferenceStreamKeyTuple tuple;
                try
                {
                    var parts = new ReferenceStreamKeyPart[keys.Count];
                    for (var k = 0; k < keys.Count; k++)
                    {
                        parts[k] = ReferenceStreamForms.KeyPartOf(keys[k].Value);
                    }

                    tuple = new ReferenceStreamKeyTuple(parts);
                }
                catch (OverflowException)
                {
                    return Scan(bound, keys);
                }

                if (!index.TryGetValue(tuple, out var positions))
                {
                    return null;
                }

                // Найбільша позиція < bound.
                var at = positions.BinarySearch(bound);
                at = at >= 0 ? at - 1 : ~at - 1;
                return at >= 0 ? _rows[positions[at]] : null;
            }
        }

        return Scan(bound, keys);
    }

    /// <summary>Перегляд назад від межі до першого рядка з потрібними ключами (без індексу).</summary>
    private ReferenceStreamRow? Scan(int bound, IReadOnlyList<ReferenceStreamKey> keys)
    {
        for (var i = bound - 1; i >= 0; i--)
        {
            var row = _rows[i];
            if (Matches(row, keys))
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>Перший індекс із часом &gt; <paramref name="asOf"/> (кількість рядків «станом на»).</summary>
    private int UpperBound(DateTime asOf)
    {
        int low = 0, high = _rows.Length;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (_rows[middle].Time <= asOf)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>
    /// ✎ PERF-2: індекс набору колонок ключа — кортеж значень → позиції рядків (за зростанням). <c>null</c> — набір не
    /// індексується (значення поза decimal), читання — переглядом.
    /// </summary>
    private Dictionary<ReferenceStreamKeyTuple, List<int>>? Build(IReadOnlyList<ReferenceStreamKey> keys)
    {
        try
        {
            var index = new Dictionary<ReferenceStreamKeyTuple, List<int>>();
            for (var i = 0; i < _rows.Length; i++)
            {
                var parts = new ReferenceStreamKeyPart[keys.Count];
                for (var k = 0; k < keys.Count; k++)
                {
                    _rows[i].Values.TryGetValue(keys[k].Column, out var value);
                    parts[k] = ReferenceStreamForms.KeyPartOf(value);
                }

                var tuple = new ReferenceStreamKeyTuple(parts);
                if (!index.TryGetValue(tuple, out var positions))
                {
                    positions = [];
                    index[tuple] = positions;
                }

                positions.Add(i);
            }

            return index;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>Набір колонок ключа (порядок і кількість — як у виклику; імена без регістру).</summary>
    private static string Columns(IReadOnlyList<ReferenceStreamKey> keys)
        => string.Join('\u0001', keys.Select(k => k.Column.ToUpperInvariant()));

    private static bool Matches(ReferenceStreamRow row, IReadOnlyList<ReferenceStreamKey> keys)
    {
        foreach (var key in keys)
        {
            row.Values.TryGetValue(key.Column, out var value);
            if (!ReferenceStreamForms.KeyEquals(value, key.Value))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Довідкові потоки, підготовлені до обчислення (синхронний діалект виразів): рядки потоків, які версія читає
/// літералом <c>STREAMVALUE("код", …)</c>, до кінця періоду прогону.
/// </summary>
public interface IReferenceStreamLookup
{
    /// <summary>Найпізніший рядок потоку <paramref name="streamCode"/> станом на <paramref name="asOf"/> за ключами.</summary>
    /// <param name="streamCode">Код потоку (без регістру).</param>
    /// <param name="asOf">Момент «станом на».</param>
    /// <param name="keys">Пари «колонка — значення».</param>
    public ReferenceStreamRead Read(string streamCode, DateTime asOf, IReadOnlyList<ReferenceStreamKey> keys);
}

/// <summary>✎ PERF-2: значення ключа в класі еквівалентності <see cref="ReferenceStreamForms.KeyEquals"/> (0 — NULL, 1 — число, 2 — текст).</summary>
internal readonly struct ReferenceStreamKeyPart(byte kind, decimal number, string? text) : IEquatable<ReferenceStreamKeyPart>
{
    private readonly byte _kind = kind;
    private readonly decimal _number = number;
    private readonly string? _text = text;

    public bool Equals(ReferenceStreamKeyPart other)
        => _kind == other._kind
           && (_kind != 1 || _number == other._number)
           && (_kind != 2 || StringComparer.OrdinalIgnoreCase.Equals(_text, other._text));

    public override bool Equals(object? obj) => obj is ReferenceStreamKeyPart other && Equals(other);

    public override int GetHashCode()
        => _kind switch
        {
            1 => HashCode.Combine(_kind, _number),
            2 => HashCode.Combine(_kind, StringComparer.OrdinalIgnoreCase.GetHashCode(_text!)),
            _ => _kind,
        };
}

/// <summary>✎ PERF-2: кортеж значень ключа (порядок колонок — як у виклику).</summary>
internal sealed class ReferenceStreamKeyTuple(ReferenceStreamKeyPart[] parts) : IEquatable<ReferenceStreamKeyTuple>
{
    private readonly ReferenceStreamKeyPart[] _parts = parts;

    public bool Equals(ReferenceStreamKeyTuple? other)
        => other is not null && _parts.AsSpan().SequenceEqual(other._parts);

    public override bool Equals(object? obj) => Equals(obj as ReferenceStreamKeyTuple);

    public override int GetHashCode()
    {
        var hash = default(HashCode);
        foreach (var part in _parts)
        {
            hash.Add(part);
        }

        return hash.ToHashCode();
    }
}
