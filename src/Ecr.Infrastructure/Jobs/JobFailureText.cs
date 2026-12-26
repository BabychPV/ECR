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

        var details = error switch
        {
            EcrException ecr => ecr.Details,
            Ecr.Domain.Abstractions.DomainException domain => domain.Details,
            _ => null,
        };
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

        if (details is not null
            && details.TryGetValue("messageKey", out var key)
            && key is string messageKey
            && !string.IsNullOrWhiteSpace(messageKey))
        {
            var parameters = Ecr.Application.Localization.MessageNames.ForStorage(details);
            parameters.Remove("messageKey");

            return EncodeWhole(messageKey, parameters);
        }

        return For(error, correlationId);
    }

    /// <summary>Порушення обмеження бази — повтор нічого не змінить.</summary>
    /// <summary>
    /// The envelope within <see cref="IJobProgressStore.MaxErrorLength"/>: cutting the finished JSON would show the reader a
    /// piece of it. Lists (<c>A: …; B: …</c>) keep as many whole entries as fit, then <c>… (+N)</c>, the same number in every
    /// language.
    /// </summary>
    private static string EncodeWhole(string key, Dictionary<string, string> parameters)
    {
        var encoded = Encode(key, parameters);
        if (encoded.Length <= IJobProgressStore.MaxErrorLength)
        {
            return encoded;
        }

        var lists = parameters.ToDictionary(p => p.Key, p => p.Value.Split("; "), StringComparer.Ordinal);
        var kept = parameters;
        for (var keep = lists.Values.Max(l => l.Length) - 1; keep > 0 && encoded.Length > IJobProgressStore.MaxErrorLength; keep--)
        {
            kept = lists.ToDictionary(
                l => l.Key,
                l => l.Value.Length <= keep
                    ? parameters[l.Key]
                    : string.Create(CultureInfo.InvariantCulture, $"{string.Join("; ", l.Value.Take(keep))}; … (+{l.Value.Length - keep})"),
                StringComparer.Ordinal);
            encoded = Encode(key, kept);
        }

        // One entry is longer than the column: its text is shortened, the longest first; numbers and codes beside it stay whole.
        foreach (var name in kept.OrderByDescending(p => p.Value.Length).Select(p => p.Key).ToList())
        {
            if (encoded.Length <= IJobProgressStore.MaxErrorLength)
            {
                break;
            }

            encoded = JobProgressMessageCodec.EncodeWithinLimit(
                new JobProgressMessageEnvelope(key, kept), name, IJobProgressStore.MaxErrorLength);
            kept = new Dictionary<string, string>(kept, StringComparer.Ordinal) { [name] = "…" };
        }

        return encoded;

        static string Encode(string key, Dictionary<string, string> parameters)
            => JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(key, parameters.Count == 0 ? null : parameters));
    }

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
