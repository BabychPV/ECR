// src/Ecr.Application/Integration/SourceEvents/SourceEventSyncOutcome.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Ecr.Application.Ports;

namespace Ecr.Application.Integration.SourceEvents;

/// <summary>
/// D-464: масове видалення зниклих подій, заблоковане лімітом «повної звірки» за прогін синку
/// (<c>JobStatus.eventRemovalBlocked</c>): скільки подій чекають підтвердження і яка межа.
/// </summary>
/// <param name="Maps">Скільки мапінгів прогону заблоковано.</param>
/// <param name="Candidates">Скільки рядків було б видалено (сума за заблокованими мапінгами).</param>
/// <param name="Limit">Дозволено без підтвердження (сума меж заблокованих мапінгів).</param>
/// <param name="Linked">Зв'язків-з-рядками у вікні (сума за заблокованими мапінгами) — база відсотка.</param>
/// <param name="PerMap">
/// The blocked mappings a person can confirm: exactly the rows shown in each. Fewer than <c>maps</c> when the summary has no room for all; the next
/// run asks about the others (<c>POST …/source-events/sync</c> with <c>confirmRemovals</c>); <c>null</c> - a summary written before they were named.
/// </param>
/// <param name="Changed">A removal was confirmed for this run, but the events have changed since: that is why it is asked again.</param>
/// <param name="WithoutRows">A removal was confirmed for this run without <c>rows</c>, so nobody can tell which events were meant: it is asked again.</param>
/// <param name="NotConfirmed">A removal was confirmed for this run, but not in all the mappings that need it: it is asked for the others.</param>
public sealed record SourceEventRemovalBlock(
    int Maps, int Candidates, int Limit, int Linked, IReadOnlyList<SourceEventRemovalConfirmation>? PerMap = null, bool? Changed = null,
    bool? WithoutRows = null, bool? NotConfirmed = null);

/// <summary>
/// ✎ Аудит 31.10 (G3): підтвердження масового видалення, прив'язане до того, що людина бачила: мапінг і скільки
/// кандидатів на видалення в ньому було заблоковано. The job removes beyond the limit only in this mapping, and only
/// exactly the rows that were shown; otherwise the ordinary limits hold and it asks again.
/// </summary>
/// <param name="MapId">Мапінг подій.</param>
/// <param name="Candidates">Скільки рядків людина погодилась видалити (кандидатів у заблокованому прогоні).</param>
/// <param name="Rows">Which rows these are, as it came with the block; without it nothing beyond the limit is removed.</param>
public sealed record SourceEventRemovalConfirmation(
    int MapId,
    int Candidates,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Rows = null);

/// <summary>
/// Підсумок синку подій (<c>SourceEventSyncJob</c>) у СИРОМУ конверті повідомлення задачі: ключ і параметри
/// <c>jobs.sourceEventsDone</c>, а з D-464 — і блок ліміту видалення для кнопки «Підтвердити видалення».
/// </summary>
/// <remarks>
/// ⛔ Окреме поле <see cref="JobStatus.EventRemovalBlocked"/>, а не розбір тексту на клієнті: повідомлення приходить
/// клієнтові вже перекладеним (<c>JobProgressMessageResolver</c>), лічильників із нього не дістати — той самий прийом,
/// що <see cref="FormulaRecalcOutcome"/>.
/// </remarks>
public static class SourceEventSyncOutcome
{
    /// <summary>Ключ підсумку прогону.</summary>
    public const string DoneKey = "jobs.sourceEventsDone";

    /// <summary>Параметр: скільки мапінгів заблоковано лімітом видалення (0 — не заблоковано).</summary>
    public const string RemovalBlockedParam = "removalBlocked";

    /// <summary>Параметр: кандидати на видалення в заблокованих мапінгах.</summary>
    public const string RemovalCountParam = "removalCount";

    /// <summary>Параметр: межа без підтвердження.</summary>
    public const string RemovalLimitParam = "removalLimit";

    /// <summary>Параметр: зв'язків-з-рядками у вікні.</summary>
    public const string RemovalLinkedParam = "removalLinked";

    /// <summary>Parameter: mappings whose removal was confirmed for other rows than those that are missing now; absent - none.</summary>
    public const string RemovalChangedParam = "removalChanged";

    /// <summary>Parameter: mappings whose removal was confirmed without saying which rows; absent - none.</summary>
    public const string RemovalWithoutRowsParam = "removalWithoutRows";

    /// <summary>Parameter: mappings the confirmation of this run does not name; absent - none, or nothing was confirmed.</summary>
    public const string RemovalNotConfirmedParam = "removalNotConfirmed";

    /// <summary>Length of <see cref="RowsOf"/>: short, because the summary of a run has room for 400 characters.</summary>
    public const int RowsLength = 8;

    /// <summary>✎ Аудит 31.10 (G3): параметр «мапінг:кандидати:rows» заблокованих мапінгів через кому.</summary>
    public const string RemovalMapsParam = "removalMaps";

    /// <summary>Стеля підтверджень в одному запиті (мапінгів однієї сутності).</summary>
    public const int MaxConfirmations = 200;

    /// <summary>
    /// A short name of a set of rows, the same in whatever order they come: another row, one more or one less gives another name. The link alone is not
    /// enough: an event that comes back in another month and is gone again has the same link and another row.
    /// </summary>
    /// <param name="rows">The rows that would be removed: the link of the event, the period and the key of the row.</param>
    public static string RowsOf(IEnumerable<(long LinkId, int PeriodKey, string RowKey)> rows)
    {
        var text = string.Join('\n', rows.OrderBy(r => r.LinkId).Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.LinkId}:{r.PeriodKey}:{r.RowKey}")));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..RowsLength].Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Adds <see cref="RemovalMapsParam"/> (<c>12:37:Ab3dE9_x,15:20:…</c>) and why it is asked again. Mappings the message has no room for are left
    /// out: they are asked about after those that are named.
    /// </summary>
    /// <param name="parameters">The other parameters of the summary.</param>
    /// <param name="perMap">Заблоковані мапінги.</param>
    /// <param name="reasons">Why they are asked again though something was confirmed: the parameter and how many mappings.</param>
    public static void AddMaps(
        IDictionary<string, string> parameters, IEnumerable<SourceEventRemovalConfirmation> perMap, params (string Parameter, int Maps)[] reasons)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(perMap);
        ArgumentNullException.ThrowIfNull(reasons);
        foreach (var (parameter, maps) in reasons.Where(r => r.Maps > 0))
        {
            parameters[parameter] = maps.ToString(CultureInfo.InvariantCulture);
        }

        parameters[RemovalMapsParam] = string.Empty;
        var room = JobProgressMessageCodec.MaxEncodedLength
                   - JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(DoneKey, new Dictionary<string, string>(parameters))).Length;
        var text = new StringBuilder();
        foreach (var m in perMap)
        {
            var one = string.Create(CultureInfo.InvariantCulture, $"{(text.Length > 0 ? "," : "")}{m.MapId}:{m.Candidates}:{m.Rows}");
            if (text.Length + one.Length > room)
            {
                break;
            }

            text.Append(one);
        }

        parameters[RemovalMapsParam] = text.ToString();
    }

    /// <summary>Розбирає <see cref="RemovalMapsParam"/>; нерозбірне — пропускається.</summary>
    /// <param name="text">Значення параметра.</param>
    public static IReadOnlyList<SourceEventRemovalConfirmation> ParseMaps(string? text)
    {
        var result = new List<SourceEventRemovalConfirmation>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = part.Split(':');
            if (pair.Length is 2 or 3
                && int.TryParse(pair[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var map) && map > 0
                && int.TryParse(pair[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count > 0)
            {
                result.Add(new SourceEventRemovalConfirmation(map, count, pair.Length == 3 && pair[2].Length > 0 ? pair[2] : null));
            }
        }

        return result;
    }

    /// <summary>Параметр: скільки подій не записано через затверджений аркуш (D-464).</summary>
    public const string SheetLockedParam = "sheetLocked";

    /// <summary>
    /// Блок ліміту видалення з сирого конверта <c>Succeeded</c> синку; <c>null</c> — інша задача, не завершена,
    /// старий конверт чи видалення не блокувалось.
    /// </summary>
    /// <param name="state">Збережений стан задачі.</param>
    /// <param name="rawMessage">Сире повідомлення (до резолвера каталогу).</param>
    public static SourceEventRemovalBlock? RemovalBlockOf(string state, string? rawMessage)
    {
        if (!string.Equals(state, "Succeeded", StringComparison.Ordinal)
            || !JobProgressMessageCodec.TryDecode(rawMessage, out var envelope)
            || !string.Equals(envelope.Key, DoneKey, StringComparison.Ordinal)
            || envelope.Params is not { } p
            || Number(p, RemovalBlockedParam) is not { } maps
            || maps == 0)
        {
            return null;
        }

        return new SourceEventRemovalBlock(
            maps,
            Number(p, RemovalCountParam) ?? 0,
            Number(p, RemovalLimitParam) ?? 0,
            Number(p, RemovalLinkedParam) ?? 0,
            p.TryGetValue(RemovalMapsParam, out var perMap) ? ParseMaps(perMap) : null,
            Number(p, RemovalChangedParam) > 0 ? true : null,
            Number(p, RemovalWithoutRowsParam) > 0 ? true : null,
            Number(p, RemovalNotConfirmedParam) > 0 ? true : null);
    }

    private static int? Number(IReadOnlyDictionary<string, string> parameters, string name)
        => parameters.TryGetValue(name, out var text)
           && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
           && value >= 0
            ? value
            : null;
}
