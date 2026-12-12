// src/Ecr.Application/Integration/SourceReadGate.cs
using Ecr.Application.Errors;
using Ecr.Domain.Errors;

namespace Ecr.Application.Integration;

/// <summary>Чим закінчилося читання <see cref="SourceReadGate.RunAsync"/>, що не повернуло результат.</summary>
public enum SourceReadRefusal
{
    /// <summary>Усі місця (процесу чи користувача) зайняті — читання не почалося.</summary>
    Busy,

    /// <summary>Джерело не відповіло за межу.</summary>
    TimedOut,

    /// <summary>Транспорт упав некодованою відмовою (лише з <c>translateFailures</c>).</summary>
    Unavailable,
}

/// <summary>
/// Стеля одночасних інтерактивних читань зовнішнього джерела з екрана (майстер «Add PI data», перегляд і перевірка потоку
/// розрахунку) і межа очікування, що діє навіть тоді, коли драйвер токена не слухає.
/// </summary>
/// <remarks>
/// ✎ SRC-6 (аудит джерел 2026-12): винесено з <c>SourceObjectCatalogHandler.BoundedAsync</c> (огляд #1121 LOW3/MED1), бо
/// перегляд і перевірка потоку розрахунку (<c>CalcSubjectStreamService</c>) читали PI без межі й без стелі — кожен запит
/// міг тримати потік пулу, доки драйвер не поверне керування. Тепер обидва шляхи ділять ОДНУ стелю на процес
/// (<see cref="Shared"/>), а один користувач займає не більше <see cref="MaxReadsPerUser"/> місць — чужі вкладки чи скрипт
/// однієї людини не забирають усю стелю в інших.
/// <para>
/// ODBC PI SQL Client на напіввідкритому сокеті ігнорує і токен, і <c>CommandTimeout</c>: читання — на пулі потоків,
/// очікування — <c>WaitAsync</c>; після межі — відмова, а повисле читання лишається сиротою, чию відмову спостережено і чиє
/// місце звільняється, коли драйвер поверне керування — повислі потоки не накопичуються без меж.
/// </para>
/// </remarks>
/// <param name="maxReads">Стеля одночасних читань на процес.</param>
/// <param name="maxReadsPerUser">Стеля одночасних читань одного користувача.</param>
public sealed class SourceReadGate(int maxReads = SourceReadGate.DefaultMaxReads, int maxReadsPerUser = SourceReadGate.DefaultMaxReadsPerUser)
{
    /// <summary>Типова стеля одночасних читань на процес.</summary>
    public const int DefaultMaxReads = 4;

    /// <summary>Типова стеля одночасних читань одного користувача.</summary>
    public const int DefaultMaxReadsPerUser = 2;

    /// <summary>Спільна стеля процесу — і в DI, і там, де обробник створено без неї.</summary>
    public static SourceReadGate Shared { get; } = new();

    // Лічильники під одним замком: місце процесу й місце користувача займаються і звільняються разом.
    private readonly Dictionary<int, int> perUser = [];
    private readonly Lock gate = new();
    private int free = maxReads;

    /// <summary>Стеля одночасних читань на процес.</summary>
    public int MaxReads { get; } = maxReads;

    /// <summary>Стеля одночасних читань одного користувача.</summary>
    public int MaxReadsPerUser { get; } = maxReadsPerUser;

    /// <summary>Вільних місць читання зараз.</summary>
    public int FreeReads
    {
        get
        {
            lock (gate)
            {
                return free;
            }
        }
    }

    /// <summary>Скільки місць займає користувач зараз.</summary>
    /// <param name="userId">Користувач.</param>
    public int HeldBy(int userId)
    {
        lock (gate)
        {
            return perUser.GetValueOrDefault(userId);
        }
    }

    /// <summary>Читання <paramref name="read"/> зі стелею й межею <paramref name="timeout"/>.</summary>
    /// <param name="userId">Хто читає; <c>null</c> — без стелі користувача (системний виклик).</param>
    /// <param name="timeout">Межа очікування.</param>
    /// <param name="time">Годинник межі.</param>
    /// <param name="read">Читання; отримує токен, що спрацює на межі чи скасуванні.</param>
    /// <param name="refuse">Відмова, яку кинути: <see cref="SourceReadRefusal"/> → виняток для клієнта.</param>
    /// <param name="translateFailures">
    /// <c>true</c> — некодована відмова транспорту (чи <c>SourceUnavailable</c>) стає <see cref="SourceReadRefusal.Unavailable"/>,
    /// як у майстрі; <c>false</c> — летить як є.
    /// </param>
    /// <param name="ct">Скасування запиту.</param>
    public async Task<T> RunAsync<T>(
        int? userId,
        TimeSpan timeout,
        TimeProvider time,
        Func<CancellationToken, Task<T>> read,
        Func<SourceReadRefusal, Exception> refuse,
        bool translateFailures,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(refuse);

        if (!TryEnter(userId))
        {
            throw refuse(SourceReadRefusal.Busy);
        }

        var released = 0;
        void Release()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                Leave(userId);
            }
        }

        using var deadline = new CancellationTokenSource(timeout, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = bounded.Token;
        var running = Task.Run(() => read(token), CancellationToken.None);

        try
        {
            return await running.WaitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!running.IsCompleted)
        {
            Abandon(running, Release);
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw refuse(SourceReadRefusal.TimedOut);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw refuse(SourceReadRefusal.TimedOut);
        }

        // Кодовані відмови (вʼюхи немає, не SELECT, автентифікація) — як є; «джерело лежить» від транспорту — Unavailable.
        catch (Exception e) when (translateFailures
                                  && (e is not EcrException and not OperationCanceledException and not ArgumentException
                                      || e is BusinessRuleException { ErrorCode: ErrorCodes.SourceUnavailable }))
        {
            throw refuse(SourceReadRefusal.Unavailable);
        }
        finally
        {
            if (running.IsCompleted)
            {
                Release();
            }
        }
    }

    private bool TryEnter(int? userId)
    {
        lock (gate)
        {
            if (userId is { } user && perUser.GetValueOrDefault(user) >= MaxReadsPerUser)
            {
                return false;
            }

            if (free == 0)
            {
                return false;
            }

            free--;

            if (userId is { } holder)
            {
                perUser[holder] = perUser.GetValueOrDefault(holder) + 1;
            }

            return true;
        }
    }

    private void Leave(int? userId)
    {
        lock (gate)
        {
            if (userId is { } user && perUser.TryGetValue(user, out var held))
            {
                if (held <= 1)
                {
                    perUser.Remove(user);
                }
                else
                {
                    perUser[user] = held - 1;
                }
            }

            free++;
        }
    }

    /// <summary>Сирота: відмову спостережено (інакше <c>UnobservedTaskException</c>), місце звільняється, коли драйвер поверне керування.</summary>
    private static void Abandon<T>(Task<T> running, Action release)
        => _ = running.ContinueWith(
            finished =>
            {
                release();
                _ = finished.Exception;
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
