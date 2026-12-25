// src/Ecr.Infrastructure/Jobs/JobDeferral.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Стеля відкладень (борг O1): задача, що відкладається (<see cref="JobDeferredException"/>)
/// довше за <see cref="MaxDeferral"/> від ПЕРШОГО відкладення, закривається <c>Failed</c>
/// з конвертом <see cref="ExhaustedKey"/>, а не повторюється вічно.
/// </summary>
/// <remarks>
/// ⛔ Без стелі лок, що ніколи не звільниться (зависла сесія власника, забутий
/// <c>sp_getapplock</c>), означав би безкінечні повтори кожні
/// <see cref="RecalculationDocumentLock.DeferDelay"/>: стан вічно «у черзі», жодного
/// сигналу оператору. Відкладення не рахуються спробами — тож і
/// <c>JobRetryPolicy</c> їх не зупинить.
/// <para>
/// Момент першого відкладення: черга в базі — властивість <see cref="PayloadProperty"/>
/// у JSON-об'єкті payload (без міграції; задачі десеріалізують payload у свої
/// типи, і зайву властивість System.Text.Json пропускає); Quartz —
/// <see cref="QuartzSinceKey"/> у <c>JobDataMap</c> триґера. Ретрай після провалу
/// і ручний перезапуск починають відлік заново.
/// </para>
/// <para>
/// ⛔ Д-1 огляду O1: свіжа дельта не успадковує чужий відлік. Злиття, що додає
/// НОВІ комірки в задачу злиття (<c>IFormulaRecalculationJob</c>), знімає момент
/// відкладення (і позначку <see cref="RequeuedProperty"/>); поглинання повернутої
/// задачі задачею позаду свій момент туди не переносить. Інакше правка о t0+29 хв
/// падала б разом із задачею о t0+30 і не рахувалася б до нічного прогону. Другий
/// захист — <see cref="RequeuePayload"/>: вичерпана стеля перепоставляє комірки раз.
/// </para>
/// </remarks>
public static class JobDeferral
{
    /// <summary>Ключ каталогу причини «відкладення вичерпано».</summary>
    public const string ExhaustedKey = "jobs.deferralExhausted";

    /// <summary>The same limit, reached because old manual marks could not be moved (<c>IManualMarkProtection</c>).</summary>
    public const string ManualMarksKey = "jobs.manualMarksNotMoved";

    /// <summary>The same limit, reached because a save of the document stayed open the whole time (<c>JournalOrder</c>).</summary>
    public const string SaveStillOpenKey = "jobs.saveStillOpen";

    /// <summary>Властивість payload черги в базі з моментом першого відкладення (ISO 8601, UTC).</summary>
    public const string PayloadProperty = "ecrDeferredSince";

    /// <summary>Ключ <c>JobDataMap</c> триґера Quartz: момент першого відкладення, тіки UTC.</summary>
    public const string QuartzSinceKey = "ecr.deferredSince";

    /// <summary>
    /// Властивість payload задачі злиття, перепоставленої після вичерпаної стелі
    /// (<see cref="RequeuePayload"/>): друга стеля — вже <c>Failed</c> без перепостановки.
    /// </summary>
    public const string RequeuedProperty = "ecrDeferralRequeued";

    /// <summary>
    /// Найдовший сумарний час відкладень однієї задачі за замовчуванням (30 хв) — з запасом довший за
    /// найдовший законний повний перерахунок документа. Чинне значення — <see cref="ReadMaxDeferral"/>
    /// (<see cref="MaxDeferralMinutesKey"/>).
    /// </summary>
    public static readonly TimeSpan MaxDeferral = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Ключ стелі відкладень у хвилинах (AN-13 D4): до цього стеля була лише константою, і довгий
    /// законний прогін на обладнанні замовника не було чим підняти без нової збірки.
    /// </summary>
    public const string MaxDeferralMinutesKey = "Jobs:Recalculation:MaxDeferralMinutes";

    /// <summary>Стеля відкладень з конфігурації; не задано чи недійсне — <see cref="MaxDeferral"/>.</summary>
    /// <param name="configuration">Конфігурація служби (Api або воркер пулу).</param>
    /// <remarks>Недійсне значення старт Api зупиняє раніше (<c>EcrConfigurationValidation.Integers</c>).</remarks>
    public static TimeSpan ReadMaxDeferral(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return int.TryParse(
                   configuration[MaxDeferralMinutesKey], NumberStyles.Integer, CultureInfo.InvariantCulture,
                   out var minutes)
               && minutes >= 1
            ? TimeSpan.FromMinutes(minutes)
            : MaxDeferral;
    }

    /// <summary>Чи вичерпано стелю: від першого відкладення минуло БІЛЬШЕ за <paramref name="max"/>.</summary>
    /// <param name="since">Перше відкладення; <c>null</c> — задача ще не відкладалась.</param>
    /// <param name="now">Зараз (UTC).</param>
    /// <param name="max">Стеля.</param>
    public static bool IsExhausted(DateTime? since, DateTime now, TimeSpan max)
        => since is { } first && now - first > max;

    /// <summary>
    /// ✎ P3 (вікно обслуговування, ризик 2 плану): момент першого відкладення без часу паузи
    /// [<paramref name="pausedFrom"/>, <paramref name="pausedUntil"/>) — пауза в стелю НЕ рахується.
    /// </summary>
    /// <param name="since">Перше відкладення; <c>null</c> — відліку немає (лишається <c>null</c>).</param>
    /// <param name="pausedFrom">Початок паузи.</param>
    /// <param name="pausedUntil">Кінець паузи.</param>
    /// <returns>Відлік до паузи — зсунутий на її тривалість; відлік, що почався під час паузи, — з її кінця.</returns>
    /// <remarks>
    /// ⛔ Без цього стеля 30 хв перетворила б паузу перенесення (до 30 хв очікування + саме перенесення) на масові
    /// <c>Failed</c>: задача, що відкладалась за локом о 03:55, першим же відкладенням після паузи була б «вичерпаною».
    /// </remarks>
    public static DateTime? ExcludePause(DateTime? since, DateTime pausedFrom, DateTime pausedUntil)
    {
        if (since is not { } first || pausedUntil <= pausedFrom || first >= pausedUntil)
        {
            return since;
        }

        return first < pausedFrom ? first + (pausedUntil - pausedFrom) : pausedUntil;
    }

    /// <summary>Конверт <see cref="ExhaustedKey"/> для <c>Message</c>.</summary>
    /// <param name="resource">Зайнятий ресурс (ім'я лока); <c>null</c> — невідомий.</param>
    /// <param name="waited">Скільки задача відкладалась.</param>
    public static string Envelope(string? resource, TimeSpan waited)
        => JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            ExhaustedKey,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["resource"] = resource ?? "—",
                ["waited"] = Format(waited),
            }));

    /// <summary>The summary of a job stopped at the limit: its own reason when it has one, else the held resource.</summary>
    /// <param name="deferred">The last deferral.</param>
    /// <param name="waited">How long the job was deferred.</param>
    public static string Envelope(JobDeferredException deferred, TimeSpan waited)
    {
        ArgumentNullException.ThrowIfNull(deferred);

        return deferred.ExhaustedKey is { } key
            ? JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                key, new Dictionary<string, string>(StringComparer.Ordinal) { ["waited"] = Format(waited) }))
            : Envelope(deferred.Resource, waited);
    }

    /// <summary>The same for the error of the job, in English.</summary>
    /// <param name="deferred">The last deferral.</param>
    /// <param name="waited">How long the job was deferred.</param>
    public static string ErrorText(JobDeferredException deferred, TimeSpan waited)
    {
        ArgumentNullException.ThrowIfNull(deferred);

        return deferred.ExhaustedKey is null
            ? $"The job was deferred for {Format(waited)} waiting for resource {deferred.Resource ?? "—"} and was stopped."
            : $"The job was deferred for {Format(waited)} and was stopped: {deferred.Message}";
    }

    /// <summary>Тривалість для тексту: <c>hh:mm:ss</c> без дробу секунд.</summary>
    public static string Format(TimeSpan waited)
        => TimeSpan.FromSeconds(Math.Floor(Math.Max(0, waited.TotalSeconds))).ToString("c", CultureInfo.InvariantCulture);

    /// <summary>
    /// Payload перепостановки задачі злиття, що вичерпала стелю (Д-1 огляду O1): без моменту
    /// відкладення (нова серія) і з позначкою <see cref="RequeuedProperty"/>.
    /// </summary>
    /// <param name="payloadJson">Payload задачі, що вичерпала стелю.</param>
    /// <returns><c>null</c> — не перепоставляти: вже перепоставлена раз або payload не об'єкт.</returns>
    /// <remarks>
    /// ⛔ Рівно одна перепостановка на серію. Лок, що не звільняється ніколи, інакше
    /// давав би нескінченний ланцюг «стеля → нова задача → стеля» кожні 30 хв. Позначку
    /// знімає лише злиття НОВИХ комірок (свіжа правка — нова серія), тож ланцюг
    /// обмежений правками людей, а не часом.
    /// </remarks>
    public static string? RequeuePayload(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(payloadJson) is not System.Text.Json.Nodes.JsonObject payload
                || payload.ContainsKey(RequeuedProperty))
            {
                return null;
            }

            payload.Remove(PayloadProperty);
            payload[RequeuedProperty] = true;

            return payload.ToJsonString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Чи перепоставляти задачу, що вичерпала стелю (раз на серію, <see cref="RequeuePayload"/>).
    /// </summary>
    /// <param name="jobCode">Код задачі.</param>
    /// <param name="targetKey">Ціль задачі (черга в базі — <c>TargetKey</c>; Quartz — ключ задачі з префіксом цілі).</param>
    /// <remarks>
    /// ⛔ AN-13 D4: окрім задачі злиття формул (Д-1 огляду O1) — перерахунок документа З ЦІЛЛЮ. Раніше він
    /// після стелі лишався <c>Failed</c>, і документ, чий лок 30 хв тримав інший прогін, не перераховувався
    /// до наступної ручної команди чи нічного прогону. Перепостановка — ЗЛИТТЯМ на ту саму ціль (без
    /// витіснення виконуваного, як автотригери <c>EnqueueCoalesced</c>): <c>EnqueueExclusive</c> перервав би
    /// саме той прогін, що тримає лок, і перепостановка стала б витісненням. Без цілі (поштучна задача)
    /// злиття немає, тож і перепостановки немає — інакше дві такі задачі давали б дві копії.
    /// </remarks>
    public static bool RequeuesOnExhaustion(string? jobCode, string? targetKey)
        => string.Equals(jobCode, JobPayloadMerge.MergeableJobCode, StringComparison.Ordinal)
           || (string.Equals(jobCode, JobListKinds.RecalculationJobCode, StringComparison.Ordinal)
               && !string.IsNullOrWhiteSpace(targetKey));

    /// <summary>Момент першого відкладення з payload черги в базі; <c>null</c> — немає або не читається.</summary>
    /// <param name="payloadJson">Payload задачі.</param>
    public static DateTime? SinceOf(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);

            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(PayloadProperty, out var value)
                   && value.ValueKind == JsonValueKind.String
                   && DateTime.TryParse(
                       value.GetString(), CultureInfo.InvariantCulture,
                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var since)
                ? DateTime.SpecifyKind(since, DateTimeKind.Utc)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
