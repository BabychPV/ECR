using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Registries;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Кеш складу газу з документів HSE400 (PERF-11, аудит 21.11): один на процес, ключ — ВІДБИТОК усіх входів складу.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Коректність важливіша за швидкість: запис кешу читається лише за ТОЧНОГО збігу відбитка, який
/// <c>SourceDocumentCompositionReader</c> рахує на кожному виклику дешевими запитами (екземпляри, рядки, описи, актуальні
/// прогони, затверджені місяці — без читання комірок). Жодного TTL і жодної ручної інвалідації: інше значення будь-якого
/// входу — інший відбиток, старий запис просто перестає адресуватися.
/// </para>
/// <para>
/// ⚠ Що саме бачить відбиток: кількість, найбільший і СУМА <c>doc.TableRow.RowVersion</c> обраних рядків (версію піднімає
/// кожен запис комірок через <c>NormalizedCellStore</c>; сума — бо версії видаються на початку транзакцій, а комітяться в
/// іншому порядку: максимум і кількість не бачать коміту «старішої» транзакції, сума бачить); набір обраних екземплярів
/// (інший «останній документ року» чи видалений рядок); коди таблиць-потоків; код/порядок рядків і місячні колонки; Id
/// актуальних прогонів (нові розрахункові <c>F_&lt;X&gt;</c> = новий актуальний прогін); затверджені місяці.
/// ⛔ Шляхи, що пишуть комірки БЕЗ піднімання версії рядка (перерахунок формул документа, прив'язка до дозволів), відбитку
/// невидимі: тому за наявності формули чи прив'язки на таблицях складу завантажувач кеш не вмикає (див. його remarks).
/// A month that lies in the archive cannot be edited; its numbers change only when the year is given back, corrected and moved again, and
/// that is another completed run of <c>itg.ArchiveRun</c>, which is part of the fingerprint.
/// Пряма SQL-правка <c>doc.CellValue</c> без версії рядка також не видна — як і оптимістичному блокуванню рядка.
/// </para>
/// <para>
/// ⚠ Пам'ять процесу (PERF-17): кожен вузол Api/воркера має свій кеш і однаково коректний — відбиток читається з бази, а не
/// передається між вузлами.
/// </para>
/// <para>
/// perf-recalc-source-scan: a scope (<c>server|database|template|project</c>, and the years when only some are read) keeps the
/// last <see cref="MaxStatesPerScope"/> states.
/// With a single one, jobs holding the old and the new run of the source pushed each other out and read all cells again every time.
/// <see cref="MaxScopes"/> bounds the number of scopes.
/// </para>
/// </remarks>
public sealed class SourceDocumentCompositionCache
{
    /// <summary>How many scopes are kept; when one more comes, the one that was not used the longest leaves.</summary>
    public const int MaxScopes = 16;

    /// <summary>How many source states (fingerprints) a scope keeps, the least recently used one leaves first.</summary>
    public const int MaxStatesPerScope = 4;

    private readonly ConcurrentDictionary<string, Scope> _entries = new(StringComparer.Ordinal);

    /// <summary>Held while a scope is added: two new scopes at once don't exceed the limit.</summary>
    private readonly Lock _adding = new();
    private long _uses;
    private long _hits;
    private long _misses;

    /// <summary>Скільки разів склад узято з кешу.</summary>
    public long Hits => Interlocked.Read(ref _hits);

    /// <summary>Скільки разів склад довелося читати з документів.</summary>
    public long Misses => Interlocked.Read(ref _misses);

    /// <summary>Склад під цим відбитком, якщо він у кеші.</summary>
    /// <param name="scope">Область (<c>сервер|база|шаблон|довідник</c>).</param>
    /// <param name="fingerprint">Відбиток входів.</param>
    /// <param name="value">Склад і роки документів.</param>
    /// <returns><c>true</c> — збіг відбитка.</returns>
    internal bool TryGet(string scope, string fingerprint, out SourceDocumentComposition value)
    {
        if (_entries.TryGetValue(scope, out var found))
        {
            found.UsedAt = Interlocked.Increment(ref _uses);
            var states = found.States;
            lock (states)
            {
                var index = states.FindIndex(e => string.Equals(e.Fingerprint, fingerprint, StringComparison.Ordinal));
                if (index >= 0)
                {
                    var entry = states[index];
                    states.RemoveAt(index);
                    states.Add(entry);
                    Interlocked.Increment(ref _hits);
                    value = entry.Value;
                    return true;
                }
            }
        }

        Interlocked.Increment(ref _misses);
        value = default;
        return false;
    }

    /// <summary>Stores the composition under its fingerprint; a full scope loses its least recently used state.</summary>
    /// <param name="scope">Область.</param>
    /// <param name="fingerprint">Відбиток входів.</param>
    /// <param name="value">Склад і роки документів (незмінні записи).</param>
    internal void Set(string scope, string fingerprint, SourceDocumentComposition value)
    {
        var states = ScopeOf(scope).States;
        lock (states)
        {
            states.RemoveAll(e => string.Equals(e.Fingerprint, fingerprint, StringComparison.Ordinal));
            if (states.Count >= MaxStatesPerScope)
            {
                states.RemoveAt(0);
            }

            states.Add(new Entry(fingerprint, value));
        }
    }

    /// <summary>The scope, added when it is new: then the one that was not used the longest makes room for it.</summary>
    private Scope ScopeOf(string scope)
    {
        if (!_entries.TryGetValue(scope, out var found))
        {
            lock (_adding)
            {
                if (!_entries.TryGetValue(scope, out found))
                {
                    while (_entries.Count >= MaxScopes)
                    {
                        _entries.TryRemove(_entries.MinBy(e => e.Value.UsedAt).Key, out _);
                    }

                    found = new Scope { UsedAt = Interlocked.Increment(ref _uses) };
                    _entries[scope] = found;
                    return found;
                }
            }
        }

        found.UsedAt = Interlocked.Increment(ref _uses);
        return found;
    }

    /// <summary>Скидає кеш (тести, діагностика).</summary>
    public void Clear() => _entries.Clear();

    /// <summary>Відбиток входів складу: SHA-256 за впорядкованим текстовим поданням.</summary>
    internal static string Fingerprint(
        bool approvedOnly,
        IEnumerable<(long Id, long DocumentId, int TableDefId, int PeriodKey)> instances,
        long rowCount,
        byte[] rowStamp,
        decimal rowSum,
        IReadOnlyDictionary<int, string> tableCodes,
        IEnumerable<(int TableDefId, string RowKey, int Ordinal, string Export)> rowDefs,
        IEnumerable<(int Id, int TableDefId, string Code, int Month)> monthColumns,
        IEnumerable<(long DocumentId, int PeriodKey, long RunId)> currentRuns,
        IEnumerable<(long Id, long? ArchiveRunId, bool HasSnapshot)> archived,
        IEnumerable<(long DocumentId, int TableDefId, int Year, int Month)> approvedMonths)
    {
        var text = new StringBuilder();
        text.Append(approvedOnly ? "A" : "Y").Append('\n');
        Section(text, "i", instances.OrderBy(x => x.Id), x => F($"{x.Id},{x.DocumentId},{x.TableDefId},{x.PeriodKey}"));
        text.Append("[r]").Append(CultureInfo.InvariantCulture, $"{rowCount},{rowSum},").Append(Convert.ToHexString(rowStamp)).Append((char)10);
        Section(text, "t", tableCodes.OrderBy(x => x.Key), x => F($"{x.Key},{x.Value}"));
        Section(text, "d", rowDefs.OrderBy(x => x.TableDefId).ThenBy(x => x.RowKey, StringComparer.Ordinal).ThenBy(x => x.Ordinal),
            x => F($"{x.TableDefId},{x.RowKey},{x.Ordinal},{x.Export}"));
        Section(text, "c", monthColumns.OrderBy(x => x.Id), x => F($"{x.Id},{x.TableDefId},{x.Code},{x.Month}"));
        Section(text, "u", currentRuns.OrderBy(x => x.DocumentId).ThenBy(x => x.PeriodKey).ThenBy(x => x.RunId),
            x => F($"{x.DocumentId},{x.PeriodKey},{x.RunId}"));
        Section(text, "m", archived.OrderBy(x => x.Id), x => F($"{x.Id},{x.ArchiveRunId},{(x.HasSnapshot ? 1 : 0)}"));
        Section(text, "a", approvedMonths.OrderBy(x => x.DocumentId).ThenBy(x => x.TableDefId).ThenBy(x => x.Year).ThenBy(x => x.Month),
            x => F($"{x.DocumentId},{x.TableDefId},{x.Year},{x.Month}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static string F(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

    private static void Section<T>(StringBuilder text, string tag, IEnumerable<T> items, Func<T, string> render)
    {
        text.Append('[').Append(tag).Append(']');
        foreach (var item in items)
        {
            text.Append(render(item)).Append(';');
        }

        text.Append('\n');
    }

    private sealed record Entry(string Fingerprint, SourceDocumentComposition Value);

    private sealed class Scope
    {
        private long _usedAt;

        /// <summary>States of the scope, the most recently used one last; the list is locked while used.</summary>
        public List<Entry> States { get; } = [];

        /// <summary>Number of the last use, among those of all scopes.</summary>
        public long UsedAt
        {
            get => Interlocked.Read(ref _usedAt);
            set => Interlocked.Exchange(ref _usedAt, value);
        }
    }
}

/// <summary>Склад газу з документів HSE400 разом із місяцями, де він «введений нулями».</summary>
/// <param name="Rows">Рядки складу.</param>
/// <param name="Years">Роки, за які є документ.</param>
/// <param name="EmptyMonths">✎ land-gas-silent-zero: місяці потоків, де все введене - нулі (<see cref="SourceDocumentEmptyMonths"/>).</param>
internal readonly record struct SourceDocumentComposition(
    IReadOnlyList<SourceDocumentCompositionRow> Rows,
    IReadOnlyCollection<int> Years,
    IReadOnlyList<SourceDocumentEmptyMonth> EmptyMonths);
