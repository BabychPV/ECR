namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ perf-doc93: лічильник запитів користувачів до <c>/api/</c>, що зараз виконуються, — щоб фоновий прогрів після старту
/// поступався першим користувачам, а не змагався з ними за пул з'єднань і процесор.
/// </summary>
/// <remarks>
/// ⚠ Прогрів не зупиняється назавжди: між своїми викликами він чекає тиші не довше <c>maxWait</c>, далі йде однаково.
/// Інакше під безперервним потоком запитів кеш не прогрівся б ніколи, і перші відкриття лишились би холодними.
/// </remarks>
public sealed class UserRequestActivity
{
    private int inFlight;

    /// <summary>Скільки запитів користувачів зараз виконується.</summary>
    public int InFlight => Volatile.Read(ref inFlight);

    /// <summary>Запит почався.</summary>
    public void Enter() => Interlocked.Increment(ref inFlight);

    /// <summary>Запит закінчився.</summary>
    public void Exit() => Interlocked.Decrement(ref inFlight);

    /// <summary>Дочекатися, доки запитів користувачів немає, але не довше <paramref name="maxWait"/>.</summary>
    /// <param name="maxWait">Найдовше очікування.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — тиша настала; <c>false</c> — вийшов час.</returns>
    public async Task<bool> WaitQuietAsync(TimeSpan maxWait, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)maxWait.TotalMilliseconds;
        while (InFlight > 0)
        {
            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Крок перевірки тиші.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);
}
