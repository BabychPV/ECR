// src/Ecr.Infrastructure/Jobs/DocumentRecalcWaiters.cs
namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-recalc-coalesce (рішення людини 17.12): задачі документа, що не взяли лок (<see cref="RecalculationDocumentLock"/>),
/// чекають не фіксовані <see cref="RecalculationDocumentLock.DeferDelay"/>, а ЗВІЛЬНЕННЯ лока — прогін, що його тримав,
/// звільняючи, будить першу з них.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Доти задача, що застала лок, чекала 1 с і відкладалась на 5 с — і так кожні 6 с увесь чужий прогін: правка, зроблена
/// під час автоперерахунку, знімала проблему за 10–17 с (b70 AC-3), а спроб лока ставало тим більше, чим довший прогін.
/// Тепер задача паркується (її триґер — запобіжник <see cref="RecalculationDocumentLock.ParkBackstopAfter"/>), а звільнення
/// лока будить запарковані негайно — спроба лока лише тоді, коли він справді звільнився, а не одна на кожні 6 с.
/// </para>
/// <para>
/// ⚠ Гонка «лок звільнили між невдалою спробою і паркуванням» закрита номером звільнення (<see cref="Generation"/>): задача
/// запам'ятовує його ДО спроби лока, і паркування з уже застарілим номером будить її одразу.
/// </para>
/// <para>
/// ⚠ У пам'яті процесу — це лише швидкий шлях. Правильність не залежить від нього: лок СУБД серіалізує прогони між
/// процесами, позначка в базі (<see cref="DocumentRecalcMarks"/>) переживає перезапуск, а задачу, яку розбудити не
/// вдалось (власник лока — інший процес), запускає її власний триґер-запобіжник.
/// </para>
/// </remarks>
public static class DocumentRecalcWaiters
{
    private static readonly Lock Gate = new();

    private static readonly Dictionary<long, long> Generations = [];

    /// <summary>
    /// ⛔ L-огляд #1307 (LOW): скільки документів тримати в <see cref="Generations"/> — понад межу записи документів без
    /// запаркованих задач викидаються, а їхнім номером стає <see cref="floor"/>.
    /// </summary>
    internal const int MaxTracked = 4096;

    /// <summary>Наскрізний лічильник звільнень процесу (номер кожного звільнення унікальний і росте).</summary>
    private static long clock;

    /// <summary>
    /// Номер документа без запису: <see cref="clock"/> на момент останнього викидання. Задача, що прочитала номер до
    /// викидання, після нього бачить інший (≥ будь-якого викинутого) — розбудження не губиться, у гіршому разі зайве.
    /// </summary>
    private static long floor;

    /// <summary>Скільки документів зараз у таблиці номерів (тести).</summary>
    internal static int TrackedCount
    {
        get
        {
            lock (Gate)
            {
                return Generations.Count;
            }
        }
    }

    private static readonly Dictionary<long, LinkedList<Func<Task<bool>>>> Parked = [];

    /// <summary>Спостерігач розбудження для тестів (документ); задається в async-контексті тесту.</summary>
    internal static readonly AsyncLocal<Action<long>?> WakeObserver = new();

    /// <summary>Номер звільнення лока документа в цьому процесі.</summary>
    /// <param name="documentId">Документ.</param>
    /// <returns>Поточний номер (росте з кожним звільненням).</returns>
    public static long Generation(long documentId)
    {
        lock (Gate)
        {
            return Generations.TryGetValue(documentId, out var known) ? known : floor;
        }
    }

    /// <summary>Скільки задач документа запарковано (тести, метрики).</summary>
    /// <param name="documentId">Документ.</param>
    public static int ParkedCount(long documentId)
    {
        lock (Gate)
        {
            return Parked.TryGetValue(documentId, out var list) ? list.Count : 0;
        }
    }

    /// <summary>
    /// Паркує задачу до звільнення лока документа. Звільнення вже сталося після <paramref name="seenGeneration"/> — будить
    /// одразу.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="seenGeneration">Номер звільнення, прочитаний ДО спроби лока.</param>
    /// <param name="wake">
    /// Розбудження; <c>true</c> — задачу справді поставлено на старт (її триґер ще живий), <c>false</c> — її вже немає
    /// (стартувала за запобіжником, скасована).
    /// </param>
    public static void Park(long documentId, long seenGeneration, Func<Task<bool>> wake)
    {
        ArgumentNullException.ThrowIfNull(wake);
        bool now;
        lock (Gate)
        {
            now = (Generations.TryGetValue(documentId, out var known) ? known : floor) != seenGeneration;
            if (!now)
            {
                if (!Parked.TryGetValue(documentId, out var list))
                {
                    Parked[documentId] = list = new LinkedList<Func<Task<bool>>>();
                }

                list.AddLast(wake);
            }
        }

        if (now)
        {
            _ = FireAsync(documentId, wake);
        }
    }

    /// <summary>Лок документа звільнено: номер звільнення +1 і розбудження всіх запаркованих задач документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <remarks>
    /// ⚠ Усіх, а не першу: розбуджена могла б не взяти лок зовсім (пауза обслуговування, межа типу, черга документа
    /// Quartz) — і тоді решта чекала б свого запобіжника. Задач на документ одиниці (злиття на ціль), тож решта
    /// програє лок і паркується знову до наступного звільнення; черга <c>sp_getapplock</c> справедлива.
    /// </remarks>
    public static void Release(long documentId)
    {
        List<Func<Task<bool>>>? all = null;
        lock (Gate)
        {
            Generations[documentId] = ++clock;
            if (Parked.Remove(documentId, out var list))
            {
                all = [.. list];
            }

            if (Generations.Count > MaxTracked)
            {
                foreach (var idle in Generations.Keys.Where(key => !Parked.ContainsKey(key)).ToList())
                {
                    Generations.Remove(idle);
                }

                floor = clock;
            }
        }

        foreach (var wake in all ?? [])
        {
            _ = FireAsync(documentId, wake);
        }
    }

    private static async Task FireAsync(long documentId, Func<Task<bool>> wake)
    {
        try
        {
            WakeObserver.Value?.Invoke(documentId);
            await wake().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Розбудження — лише швидкий шлях: збій лишає задачу на її запобіжнику.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
