using System.Collections.Concurrent;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ fx-calc-subject-superseded-scan (MED-2 огляду #1167): пам'ять проходу «періоди на заміщеній версії» — суб'єкт, відкриті
/// періоди якого вже звірено (жоден не на заміщеній версії), не читає результати кожні 10 хв, поки не зміниться відбиток.
/// </summary>
/// <remarks>
/// Заміщена версія лишається в базі назавжди, тож без пам'яті прохід читав би всі актуальні результати суб'єкта вічно.
/// Відбиток: набір заміщених версій, позначка опублікованих, найбільший Id прогону суб'єкта (будь-який новий прогін, зокрема
/// запущений до публікації й завершений після неї, його міняє) і набір відкритих періодів. Лише «чисто» запам'ятовується —
/// знайдене застаріле завжди читається знову. Пам'ять процесу: після перезапуску — одне читання на суб'єкта.
/// </remarks>
public sealed class CalcSubjectSupersededScanMemo
{
    private readonly ConcurrentDictionary<int, string> _clean = new();

    private long _reads;

    /// <summary>Скільки разів результати суб'єкта справді читались (тести: звірений суб'єкт — 0 нових).</summary>
    public long Reads => Interlocked.Read(ref _reads);

    internal bool IsClean(int subjectId, string fingerprint)
        => _clean.TryGetValue(subjectId, out var known) && string.Equals(known, fingerprint, StringComparison.Ordinal);

    internal void MarkClean(int subjectId, string fingerprint) => _clean[subjectId] = fingerprint;

    internal void Forget(int subjectId) => _clean.TryRemove(subjectId, out _);

    internal void CountRead() => Interlocked.Increment(ref _reads);
}
