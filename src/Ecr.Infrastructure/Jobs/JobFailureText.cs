// src/Ecr.Infrastructure/Jobs/JobFailureText.cs
using System.Globalization;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Що з провалу задачі можна показати людині в <c>/jobs</c>, і чи варто його повторювати.
/// </summary>
/// <remarks>
/// ⛔ V-03 (UX-прохід 2026-09-24): задача перерахунку впала на
/// <c>Violation of PRIMARY KEY constraint 'PK__#BF40…'. Cannot insert duplicate
/// key in object 'dbo.@cells'</c>, і рівно цей текст стояв у <c>/jobs</c> —
/// імена об'єктів бази й значення ключа, тобто те саме, що ФВ-6.11 уже
/// ховає від 500 на HTTP (<c>ExceptionHandlingMiddleware.Map</c>). Текст
/// винятку бази — для журналу, не для екрана; журнал отримує його повністю.
///
/// ⚠ Решта винятків лишається як є — і це свідомо: причина збору («PI Web
/// API відповів відмовою…», <c>QuartzJobFailureMessageTests</c>) написана
/// для оператора і є єдиним, що каже йому, що робити далі.
///
/// ⛔ І друга половина того самого інциденту: порушення обмеження
/// (первинний/унікальний ключ, зовнішній ключ, CHECK, обрізання) повтором не
/// лікується — той самий вхід дає той самий конфлікт. Задача ретраїла його
/// хвилинами (30 + 60 + 120 с), і весь цей час <c>/jobs</c> показував
/// «виконується», хоча результат був відомий із першої спроби.
/// </remarks>
internal static class JobFailureText
{
    /// <summary>
    /// A detail of the exception: the envelope of the whole reason, when the reason itself must not say something to everybody who may open the
    /// job. It goes to <see cref="DetailsForStored"/> only.
    /// </summary>
    public const string WholeReasonDetail = "wholeReason";

    /// <summary>Номери помилок SQL Server, що означають порушення обмеження.</summary>
    /// <remarks>
    /// 2627 — PRIMARY KEY / UNIQUE constraint, 2601 — унікальний індекс,
    /// 547 — FOREIGN KEY / CHECK, 2628 і 8152 — обрізання рядка.
    /// </remarks>
    private static readonly HashSet<int> ConstraintViolations = [2627, 2601, 547, 2628, 8152];

    /// <summary>Текст провалу для <c>/jobs</c>.</summary>
    /// <param name="error">Виняток задачі.</param>
    /// <param name="correlationId">Кореляція — за нею запис знаходиться в журналі.</param>
    public static string For(Exception error, string correlationId)
    {
        ArgumentNullException.ThrowIfNull(error);

        // ⛔ SEC (TIER2): сирий `Exception.Message` довільного винятку (рядок
        // підключення з Password=…, шлях файлу, ім'я сервера, SQL) у `/jobs` і
        // `System.ViewHealth` не йде. Показується лише текст власних винятків
        // продукту (EcrException/DomainException — його пише розробник, і він
        // однаково їде клієнтові через ExceptionHandlingMiddleware); решта —
        // код каталогу + кореляція, а повний виняток лишається журналу сервера.
        // Сама логіка — у `SafeErrorText` (спільна для задач, збору й сповіщень).
        return SafeErrorText.For(error, correlationId, "the job");
    }

    /// <summary>
    /// ✎ fx-live-1214-texts AC-2: текст провалу для ЗБЕРЕЖЕНОГО <c>itg.JobProgress.Error</c>. Власний виняток із <c>messageKey</c>
    /// пишеться конвертом ключа каталогу (<c>{"k":…,"p":{…}}</c>) — мовою читача він стає при читанні статусу
    /// (<c>GetJobStatusHandler</c>); раніше там лежало готове українське речення на будь-якому інтерфейсі. Решта — як <see cref="For"/>.
    /// </summary>
    /// <param name="error">Виняток задачі.</param>
    /// <param name="correlationId">Кореляція.</param>
    public static string ForStored(Exception error, string correlationId)
    {
        ArgumentNullException.ThrowIfNull(error);

        var details = DetailsOf(error);
        // ✎ fx-live-b72-meds AC-2: синк потоку (тайм-аут місяця, межа читання) уже несе конверт ключа каталогу в `stateMessage` — той
        // самий, що йде в стан потоку; у `/jobs` він теж мовою читача й з датою, з якої продовжить повтор, а не англійським
        // реченням розробника.
        if (details is not null
            && details.TryGetValue(CalcSubjectSyncHandler.StateMessageDetail, out var state)
            && state is string stateEnvelope
            && JobProgressMessageCodec.TryDecode(stateEnvelope, out _))
        {
            return stateEnvelope;
        }

        return Envelope(details) is { } reason
            ? EncodeWhole(reason.Key, reason.Parameters, IJobProgressStore.MaxErrorLength)
            : For(error, correlationId);
    }

    /// <summary>
    /// The whole reason when <see cref="ForStored"/> had to leave something of it out: the person has to act on every entry of its lists.
    /// Within <see cref="IJobProgressStore.MaxErrorDetailsLength"/>; what doesn't fit even there is counted or shortened the same way.
    /// </summary>
    /// <param name="error">The exception of the job.</param>
    /// <returns>
    /// The envelope in <see cref="WholeReasonDetail"/> when the job gives one. <c>null</c> - there is nothing to add: the reason
    /// fits, or it is a plain sentence without lists, which is only shortened.
    /// </returns>
    public static string? DetailsForStored(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var details = DetailsOf(error);
        if (details is not null && details.TryGetValue(WholeReasonDetail, out var own) && own is string whole)
        {
            return whole.Length <= IJobProgressStore.MaxErrorDetailsLength ? whole : null;
        }

        return Envelope(details) is { } reason
               && Encode(reason.Key, reason.Parameters).Length > IJobProgressStore.MaxErrorLength
            ? EncodeWhole(reason.Key, reason.Parameters, IJobProgressStore.MaxErrorDetailsLength)
            : null;
    }

    private static IReadOnlyDictionary<string, object?>? DetailsOf(Exception error) => error switch
    {
        EcrException ecr => ecr.Details,
        Ecr.Domain.Abstractions.DomainException domain => domain.Details,
        _ => null,
    };

    private static (string Key, Dictionary<string, string> Parameters)? Envelope(IReadOnlyDictionary<string, object?>? details)
    {
        if (details is null
            || !details.TryGetValue("messageKey", out var key)
            || key is not string messageKey
            || string.IsNullOrWhiteSpace(messageKey))
        {
            return null;
        }

        var parameters = Ecr.Application.Localization.MessageNames.ForStorage(details);
        parameters.Remove("messageKey");
        parameters.Remove(WholeReasonDetail);
        return (messageKey, parameters);
    }

    /// <summary>
    /// The envelope within <paramref name="limit"/>: cutting the finished JSON would show the reader a
    /// piece of it. Lists (<c>A: …; B: …</c>) keep as many whole entries as fit, then <c>… (+N)</c>, the same number in every
    /// language.
    /// </summary>
    private static string EncodeWhole(string key, Dictionary<string, string> parameters, int limit)
    {
        var encoded = Encode(key, parameters);
        if (encoded.Length <= limit)
        {
            return encoded;
        }

        // As many entries as fit, by halving: a list of thousands isn't encoded thousands of times.
        var lists = parameters.ToDictionary(p => p.Key, p => p.Value.Split("; "), StringComparer.Ordinal);
        var kept = parameters;
        var (fits, tooMany) = (1, lists.Values.Select(l => l.Length).DefaultIfEmpty(1).Max());
        if (tooMany > 1)
        {
            while (tooMany - fits > 1)
            {
                var middle = (fits + tooMany) / 2;
                (fits, tooMany) = Encode(key, Keep(middle)).Length <= limit ? (middle, tooMany) : (fits, middle);
            }

            kept = Keep(fits);
            encoded = Encode(key, kept);
        }

        // One entry is longer than the limit: its text is shortened, the longest first; numbers and codes beside it stay whole.
        foreach (var name in kept.OrderByDescending(p => p.Value.Length).Select(p => p.Key).ToList())
        {
            if (encoded.Length <= limit)
            {
                break;
            }

            encoded = JobProgressMessageCodec.EncodeWithinLimit(new JobProgressMessageEnvelope(key, kept), name, limit);
            kept = new Dictionary<string, string>(kept, StringComparer.Ordinal) { [name] = "…" };
        }

        return encoded;

        Dictionary<string, string> Keep(int keep)
            => lists.ToDictionary(
                l => l.Key,
                l => l.Value.Length <= keep
                    ? parameters[l.Key]
                    : string.Create(CultureInfo.InvariantCulture, $"{string.Join("; ", l.Value.Take(keep))}; … (+{l.Value.Length - keep})"),
                StringComparer.Ordinal);
    }

    private static string Encode(string key, Dictionary<string, string> parameters)
        => JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(key, parameters.Count == 0 ? null : parameters));

    /// <summary>Порушення обмеження бази — повтор нічого не змінить.</summary>
    public static bool IsConstraintViolation(Exception error)
        => Chain(error).OfType<SqlException>().Any(e => ConstraintViolations.Contains(e.Number));

    private static IEnumerable<Exception> Chain(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
