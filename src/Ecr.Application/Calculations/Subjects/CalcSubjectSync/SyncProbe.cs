// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncProbe.cs
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture (DESIGN §3): памʼять проби змін синку потоку — відбиток «ID + час зміни» подій місяця на момент
/// останнього ПОВНОГО читання цього місяця потоком, і короткий спільний кеш відбитків проби на джерело (кілька потоків над тією
/// самою вʼюхою пробують її один раз).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Памʼять — оптимізація, не джерело правди: процес перезапущено чи інший інстанс — памʼяті немає, місяць читається повністю
/// (як до правки). Тому без міграції й без стану в базі.</item>
/// <item>⛔ «Без змін» лише за умов: той самий підпис конфігурації й діапазону, той самий відбиток проби, і повне читання місяця
/// було не давніше за <see cref="CalcSubjectSyncOptions.ProbeFullRefresh"/> — значення подій, що рахуються з тегів без зміни
/// часу зміни події (не захоплені значення AF), раз на цей строк перечитуються повністю.</item>
/// <item>Розмір обмежено (<see cref="MaxEntries"/>): при переповненні — найстаріші записи геть.</item>
/// </list>
/// </remarks>
public sealed class SyncProbeMemory
{
    /// <summary>Найбільше записів у кожному словнику.</summary>
    public const int MaxEntries = 50_000;

    private readonly ConcurrentDictionary<(int Subject, string Signature, DateTime From, DateTime To), (string Fingerprint, DateTime ReadAt)> months = new();

    private readonly ConcurrentDictionary<(int Source, string Probe, DateTime From, DateTime To), (string Fingerprint, DateTime At)> shared = new();

    /// <summary>Спільна на процес.</summary>
    public static SyncProbeMemory Shared { get; } = new();

    /// <summary>Чи місяць потоку не змінився від останнього повного читання (див. умови в описі класу).</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="signature">Чистий підпис діапазону й конфігурації синку.</param>
    /// <param name="month">Місяць (шматок синку).</param>
    /// <param name="fingerprint">Відбиток проби зараз.</param>
    /// <param name="nowUtc">Зараз.</param>
    /// <param name="fullRefresh">Найдовший вік повного читання, після якого місяць перечитується повністю.</param>
    public bool Unchanged(int subjectId, string signature, SyncInterval month, string fingerprint, DateTime nowUtc, TimeSpan fullRefresh)
        => fullRefresh > TimeSpan.Zero
           && months.TryGetValue((subjectId, signature, month.FromUtc, month.ToUtc), out var last)
           && string.Equals(last.Fingerprint, fingerprint, StringComparison.Ordinal)
           && nowUtc >= last.ReadAt
           && nowUtc - last.ReadAt < fullRefresh;

    /// <summary>Місяць потоку прочитано повністю й записано з відбитком проби <paramref name="fingerprint"/>.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="signature">Чистий підпис.</param>
    /// <param name="month">Місяць.</param>
    /// <param name="fingerprint">Відбиток проби, знятий ПЕРЕД повним читанням.</param>
    /// <param name="nowUtc">Час повного читання.</param>
    public void Remember(int subjectId, string signature, SyncInterval month, string fingerprint, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(fingerprint);
        Trim(months, e => e.ReadAt);
        months[(subjectId, signature, month.FromUtc, month.ToUtc)] = (fingerprint, nowUtc);
    }

    /// <summary>Відбиток проби джерела, знятий іншим (чи цим) синком не давніше <paramref name="ttl"/>.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="probe">Текст проби.</param>
    /// <param name="month">Місяць.</param>
    /// <param name="nowUtc">Зараз.</param>
    /// <param name="ttl">Вік, до якого відбиток спільний.</param>
    /// <param name="fingerprint">Відбиток.</param>
    public bool TryShared(int dataSourceId, string probe, SyncInterval month, DateTime nowUtc, TimeSpan ttl, out string fingerprint)
    {
        if (ttl > TimeSpan.Zero
            && shared.TryGetValue((dataSourceId, probe, month.FromUtc, month.ToUtc), out var entry)
            && nowUtc >= entry.At
            && nowUtc - entry.At < ttl)
        {
            fingerprint = entry.Fingerprint;
            return true;
        }

        fingerprint = string.Empty;
        return false;
    }

    /// <summary>Запамʼятати відбиток проби джерела для інших синків.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="probe">Текст проби.</param>
    /// <param name="month">Місяць.</param>
    /// <param name="fingerprint">Відбиток.</param>
    /// <param name="nowUtc">Зараз.</param>
    public void Share(int dataSourceId, string probe, SyncInterval month, string fingerprint, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(fingerprint);
        Trim(shared, e => e.At);
        shared[(dataSourceId, probe, month.FromUtc, month.ToUtc)] = (fingerprint, nowUtc);
    }

    /// <summary>Найбільше рядків у спільних читаннях таблиць разом.</summary>
    public const int MaxSharedRows = 400_000;

    private readonly ConcurrentDictionary<(int Source, string Table, DateTime From, DateTime To), SharedRead> reads = new();

    /// <summary>
    /// ✎ integ-pi-read-architecture: читання таблиці за місяць, яке інший (чи цей) синк джерела зробив не давніше
    /// <paramref name="ttl"/> і яке має всі потрібні колонки.
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="table">Таблиця з межами (ключ: таблиця + колонка діапазону).</param>
    /// <param name="month">Місяць.</param>
    /// <param name="columns">Потрібні колонки.</param>
    /// <param name="nowUtc">Зараз.</param>
    /// <param name="ttl">Вік, до якого читання спільне.</param>
    /// <param name="print">
    /// ✎ огляд L MED-1: відбиток проби місяця, з яким читання повторно використовується, — лише той самий, з яким його зроблено.
    /// <c>null</c> (немає проби: відкритий місяць, потік без часу зміни, синк людини) — спільного читання немає.
    /// </param>
    /// <param name="read">Читання.</param>
    public bool TryRead(
        int dataSourceId, string table, SyncInterval month, IReadOnlyList<string> columns, DateTime nowUtc, TimeSpan ttl, string? print,
        out ExternalTable read)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(columns);
        if (ttl > TimeSpan.Zero
            && print is not null
            && reads.TryGetValue((dataSourceId, table.ToUpperInvariant(), month.FromUtc, month.ToUtc), out var entry)
            && nowUtc >= entry.At
            && nowUtc - entry.At < ttl
            && string.Equals(entry.Print, print, StringComparison.Ordinal)
            && columns.All(c => entry.Table.Columns.Contains(c, StringComparer.OrdinalIgnoreCase)))
        {
            read = entry.Table;
            return true;
        }

        read = new ExternalTable([], [], false);
        return false;
    }

    /// <summary>Запамʼятати читання таблиці за місяць для інших синків джерела (обмежено <see cref="MaxSharedRows"/>).</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="table">Таблиця з межами.</param>
    /// <param name="month">Місяць.</param>
    /// <param name="read">Читання.</param>
    /// <param name="nowUtc">Зараз.</param>
    /// <param name="print">Відбиток проби, знятої ДО цього читання; <c>null</c> — читання не спільне.</param>
    public void KeepRead(int dataSourceId, string table, SyncInterval month, ExternalTable read, DateTime nowUtc, string? print)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(read);
        if (print is null || read.Truncated || read.Rows.Count > MaxSharedRows)
        {
            return;
        }

        lock (reads)
        {
            var key = (dataSourceId, table.ToUpperInvariant(), month.FromUtc, month.ToUtc);
            reads[key] = new SharedRead(read, nowUtc, print);
            var total = reads.Values.Sum(e => (long)e.Table.Rows.Count);
            foreach (var old in reads.OrderBy(e => e.Value.At).ToList())
            {
                if (total <= MaxSharedRows)
                {
                    break;
                }

                if (!old.Key.Equals(key) && reads.TryRemove(old.Key, out var gone))
                {
                    total -= gone.Table.Rows.Count;
                }
            }
        }
    }

    private sealed record SharedRead(ExternalTable Table, DateTime At, string Print);

    /// <summary>
    /// Відбиток результату проби: перші дві колонки (ID, час зміни) кожного рядка, відсортовані, — SHA-256. Порядок рядків джерела
    /// не важить; час — у тіках UTC (інваріантно).
    /// </summary>
    /// <param name="table">Результат проби.</param>
    public static string Fingerprint(ExternalTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var lines = table.Rows
            .Select(r => string.Concat(Text(r.Count > 0 ? r[0] : null), "|", Text(r.Count > 1 ? r[1] : null)))
            .Order(StringComparer.Ordinal)
            .ToList();
        var text = string.Concat(lines.Count.ToString(CultureInfo.InvariantCulture), "\n", string.Join('\n', lines));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string Text(object? value) => value switch
    {
        null => string.Empty,
        DateTime t => (t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : t).Ticks.ToString(CultureInfo.InvariantCulture),
        DateTimeOffset o => o.UtcTicks.ToString(CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()?.Trim().ToUpperInvariant() ?? string.Empty,
    };

    private static void Trim<TKey, TValue>(ConcurrentDictionary<TKey, TValue> map, Func<TValue, DateTime> age)
        where TKey : notnull
    {
        if (map.Count < MaxEntries)
        {
            return;
        }

        foreach (var key in map.OrderBy(e => age(e.Value)).Take(map.Count - (MaxEntries * 3 / 4)).Select(e => e.Key).ToList())
        {
            map.TryRemove(key, out _);
        }
    }
}
