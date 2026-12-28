// src/Ecr.Application/Integration/JobProgressMessageResolver.cs
using Ecr.Application.Localization;
using Ecr.Application.Ports;

namespace Ecr.Application.Integration;

/// <summary>
/// Резолвить структурований конверт прогресу задачі
/// (<see cref="JobProgressMessageEnvelope"/>) мовою ЧИТАЧА — на відміну від
/// запису, де мова читача ще невідома (детальний контраст —
/// <see cref="JobProgressMessageEnvelope"/>, <c>Q-326</c>).
/// </summary>
public static class JobProgressMessageResolver
{
    /// <summary>
    /// Резолвить <paramref name="rawMessage"/>.
    /// </summary>
    /// <param name="catalog">Каталог рядків.</param>
    /// <param name="languageCode">Мова читача (<c>ICurrentUser.Language</c>).</param>
    /// <param name="rawMessage">Сирий вміст <c>itg.JobProgress.Message</c>; <c>null</c> — без повідомлення.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>
    /// Текст мовою читача — якщо <paramref name="rawMessage"/> є структурованим
    /// конвертом (<c>Q-326</c>). Інакше <paramref name="rawMessage"/> повертається
    /// БЕЗ ЗМІН: це або стара пряма форма запису ДО цієї картки (готовий
    /// український текст — лишається читабельним як є), або дані, а не текст
    /// (<c>exportId</c> у повідомленні <c>ExcelExportJob</c> на 100 %).
    /// </returns>
    /// <remarks>
    /// ⛔ Будь-який збій самого резолву (каталог чи база недоступні) ковтається
    /// — той самий принцип, що й <c>HealthCatalogText</c> (<c>Q-304</c>):
    /// читання стану задачі не має падати вдруге через локалізацію, а сирий
    /// конверт (JSON із ключем) лишається кориснішим за виняток на
    /// <c>GET /api/v1/jobs/{jobId}</c>.
    /// </remarks>
    /// <param name="names">Names of the things the parameters name by number, as this reader may see them; <c>null</c> - the numbers stay.</param>
    /// <param name="periodKind">Kind of the periods of the document of the job (<see cref="JobPeriodKinds"/>); <c>null</c> - they are months.</param>
    public static async Task<string?> ResolveAsync(
        IUiStringCatalog catalog, string languageCode, string? rawMessage, CancellationToken ct,
        Func<IReadOnlyDictionary<string, string>, Task<IReadOnlyDictionary<string, string>>>? names = null, string? periodKind = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        if (rawMessage is null || !JobProgressMessageCodec.TryDecode(rawMessage, out var envelope))
        {
            return rawMessage;
        }

        try
        {
            var strings = await catalog.GetScopedAsync(languageCode, UiStringScope.Private, ct)
                .ConfigureAwait(false);

            if (names is not null && envelope.Params is { Count: > 0 } stored
                && await names(stored).ConfigureAwait(false) is { Count: > 0 } readable)
            {
                envelope = envelope with
                {
                    Params = stored.Concat(readable).DistinctBy(p => p.Key).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
                };
            }

            return Resolve(envelope, strings, periodKind);
        }
#pragma warning disable CA1031 // Причина — у ⛔ вище: друга відмова тут гірша за сирий конверт.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return rawMessage;
        }
    }

    /// <summary>
    /// Резолвить повідомлення цілого переліку з ОДНИМ завантаженням каталогу
    /// (BE-08): перелік опитується кожні кілька секунд, і каталог на рядок
    /// коштував би з'єднання на рядок. Без жодного конверта каталог не
    /// вантажиться зовсім; збій каталогу — сирі рядки, як і в одиночній формі.
    /// </summary>
    /// <param name="catalog">Catalog of texts.</param>
    /// <param name="languageCode">Language of the reader.</param>
    /// <param name="rawMessages">Stored messages.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="periodKinds">Kind of the periods for each message, as in <see cref="ResolveAsync"/>; <c>null</c> - all are months.</param>
    public static async Task<IReadOnlyList<string?>> ResolveManyAsync(
        IUiStringCatalog catalog, string languageCode, IReadOnlyList<string?> rawMessages, CancellationToken ct,
        IReadOnlyList<string?>? periodKinds = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(rawMessages);

        var result = rawMessages.ToArray();
        UiStringCatalog? strings = null;

        for (var i = 0; i < result.Length; i++)
        {
            if (result[i] is not { } raw || !JobProgressMessageCodec.TryDecode(raw, out var envelope))
            {
                continue;
            }

            try
            {
                strings ??= await catalog.GetScopedAsync(languageCode, UiStringScope.Private, ct)
                    .ConfigureAwait(false);
                result[i] = Resolve(envelope, strings, periodKinds?[i]);
            }
#pragma warning disable CA1031 // Той самий принцип, що в ResolveAsync: сирий конверт кращий за виняток.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                return rawMessages;
            }
        }

        return result;
    }

    /// <summary>Parameters whose value is a month key or a list of them (<c>202612</c>, <c>2026-12</c>, <c>202612,202701</c>).</summary>
    private static readonly string[] MonthParameters = ["period", "periodKey", "periods"];

    /// <summary>The same where the periods are not months: <c>months</c> is written as <c>2026-02</c>, which is no quarter and no year.</summary>
    private static readonly string[] LongPeriodParameters = [.. MonthParameters, "months"];

    /// <summary>Резолвить один рівень конверта, рекурсивно розгортаючи <see cref="JobProgressMessageEnvelope.Inner"/>.</summary>
    private static string Resolve(JobProgressMessageEnvelope envelope, UiStringCatalog strings, string? periodKind)
    {
        var template = UiStringResolver.Resolve(strings, envelope.Key);

        var stored = envelope.Params is null ? null : MessageNames.ForSentence(MessageNames.FromStorage(envelope.Params, strings.LanguageCode));
        if (stored is not null && periodKind is not null && !stored.ContainsKey(UiStringResolver.PeriodKindDetail))
        {
            stored = new Dictionary<string, string>(stored, StringComparer.Ordinal) { [UiStringResolver.PeriodKindDetail] = periodKind };
        }

        var parameters = stored is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(
                // A period whose kind is known first: the first quarter is not January.
                // The reason of a refusal is a key too, as in the answer of a request.
                UiStringResolver.WithLocalizedReason(
                    strings,
                    UiStringResolver.WithLocalizedPeriods(strings, stored)),
                StringComparer.Ordinal);

        // A period is named, not shown as its key: «202612» says nothing to a reader. A year («2026») is no key and stays.
        var kind = parameters.GetValueOrDefault(UiStringResolver.PeriodKindDetail) ?? periodKind;
        foreach (var name in (kind is null or nameof(Domain.Enums.PeriodKind.Monthly)) ? MonthParameters : LongPeriodParameters)
        {
            if (parameters.TryGetValue(name, out var raw))
            {
                // A long list was cut to the length of the column, perhaps in the middle of a key: the last piece gives way to the mark of the cut.
                parameters[name] = string.Join(
                    ", ",
                    raw.Split(',').Select(p => p.EndsWith('…') ? "…" : UiStringResolver.PeriodName(strings, kind, p.Trim()) ?? p.Trim()));
            }
        }

        if (envelope.Inner is not null)
        {
            // ⚠ `{message}` — зарезервоване ім'я параметра для вкладеного
            // повідомлення нижчого шару композиції. Явний параметр із таким
            // самим ім'ям у `envelope.Params` (якого в жодному наявному
            // ключі каталогу немає) був би тихо перезаписаний — прийнятний
            // компроміс заради простоти рекурсії без окремого механізму.
            parameters["message"] = Resolve(envelope.Inner, strings, periodKind);
        }

        // ✎ integ-row-label-messages: службовий ключ рядка (GUID) у текст журналу не потрапляє.
        return UiStringResolver.Format(template, RowKeyText.Humanize(parameters, strings.LanguageCode, strings));
    }
}
