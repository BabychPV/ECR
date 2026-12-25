// src/Ecr.Infrastructure/Jobs/QuartzRecalculationMerge.cs
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ Огляд M4/M5 (D-577, черга в пам'яті): злиття постановки перерахунку документа в задачу цілі, що ЧЕКАЄ, — ті самі правила,
/// що в черзі в базі (<c>DbJobQueue.CoalescePayloadSql</c>), а не «тіло першої постановки». Requests that arrive while the job runs
/// are merged with each other by the same rules, for the job queued after the run.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Місяці правки джерела — <see cref="QuartzSourceMonths.Merge"/> (PERF-06b).</item>
/// <item><c>sourceHop</c> — МЕНША з двох (немає — 0): задача ланки 7, що поглинула правку ланки 1, інакше впиралась би в стелю
/// ланцюжка джерел раніше.</item>
/// <item><c>approverSheets</c> (M5, D-442) — ПЕРЕТИН: аркуш без позначки «після подання» лише тоді, коли кожна злита правка — правка
/// погоджувача цього аркуша; постановка без поля знімає звільнення (консервативно — позначка).</item>
/// <item><c>skipIfFresh</c> — лише коли обидві його мають: злитий запит без нього (натискання, хук джерела, збір) має виконатись.</item>
/// <item><c>adminClosedPeriods</c> (AC-45, P-1201-LIMITS) — ОБ'ЄДНАННЯ: правка адміністратора в закритому періоді не губиться.</item>
/// <item><c>screenPeriods</c> - union: the month each person has on the screen is calculated. It gives no right to a closed month, only
/// <c>adminClosedPeriods</c> does, and the two lists are never mixed.</item>
/// <item><c>readerPasses</c> - union: the higher count of every month holds (<see cref="ReaderPassHistory"/>), a merge never starts it again.</item>
/// <item><c>fanOutParentJobId</c> - the later project run holds; a request without one leaves it.</item>
/// <item><c>overrideConfirmedAt</c> - approved months confirmed again while the job waits: the later moment holds, with its author and
/// reason. The job of a source change carries the same fields and is merged here too.</item>
/// <item><c>personEdit</c>, <c>settingsChanged</c>, <c>forceFull</c> - either one is enough, a missing flag means no: the job then carries
/// the change of a person, no other run may stand for it, or it calculates every month.</item>
/// <item>Every other field, the person who asked included, stays as in the first request.</item>
/// </list>
/// </remarks>
public static class QuartzRecalculationMerge
{
    private const string Hop = "sourceHop";
    private const string Approver = "approverSheets";
    private const string SkipIfFresh = "skipIfFresh";
    private const string FanOutParent = "fanOutParentJobId";
    private const string IncludeApproved = "includeApproved";
    private const string ConfirmedAt = "overrideConfirmedAt";
    private static readonly string[] Override = [ConfirmedAt, "overrideUserId", "overrideReason"];
    private static readonly string[] EitherOne = ["personEdit", "settingsChanged", "forceFull"];
    private static readonly string[] PeriodLists = ["adminClosedPeriods", "screenPeriods", "readerPasses"];

    /// <summary>Злиття (тіло задачі, що чекає; тіло нової постановки) → нове тіло.</summary>
    /// <param name="baseJson">Тіло задачі, що чекає.</param>
    /// <param name="addJson">Тіло нової постановки.</param>
    /// <returns>Злите тіло.</returns>
    public static string Merge(string baseJson, string addJson)
    {
        ArgumentNullException.ThrowIfNull(baseJson);
        ArgumentNullException.ThrowIfNull(addJson);

        var merged = QuartzSourceMonths.Merge(baseJson, addJson);
        JsonObject? target;
        JsonObject? add;
        try
        {
            target = JsonNode.Parse(merged) as JsonObject;
            add = JsonNode.Parse(addJson) as JsonObject;
        }
        catch (JsonException)
        {
            return merged;
        }

        if (target is null || add is null)
        {
            return merged;
        }

        var hop = Math.Min(IntOf(target[Hop]), IntOf(add[Hop]));
        if (hop != IntOf(target[Hop]))
        {
            target[Hop] = hop;
        }

        if (target[Approver] is JsonArray mine)
        {
            var theirs = add[Approver] is JsonArray other
                ? other.Select(IntOf).ToHashSet()
                : [];
            var kept = mine.Select(IntOf).Where(theirs.Contains).Distinct().Order().ToList();
            target.Remove(Approver);
            if (kept.Count > 0)
            {
                target[Approver] = new JsonArray([.. kept.Select(id => (JsonNode)JsonValue.Create(id))]);
            }
        }

        foreach (var list in PeriodLists)
        {
            if (add[list] is JsonArray more)
            {
                var periods = more.Concat(target[list] as JsonArray ?? []).Select(IntOf).Distinct().Order().ToList();
                target[list] = new JsonArray([.. periods.Select(p => (JsonNode)JsonValue.Create(p))]);
            }
        }

        if (add[FanOutParent] is JsonValue parent)
        {
            target[FanOutParent] = parent.DeepClone();
        }

        if (BoolOf(target[SkipIfFresh]) && !BoolOf(add[SkipIfFresh]))
        {
            target[SkipIfFresh] = false;
        }

        foreach (var flag in EitherOne)
        {
            if (BoolOf(add[flag]) && !BoolOf(target[flag]))
            {
                target[flag] = true;
            }
        }

        if (BoolOf(target[IncludeApproved]) && MomentOf(add[ConfirmedAt]) is { } later && !(MomentOf(target[ConfirmedAt]) >= later))
        {
            foreach (var field in Override)
            {
                target[field] = add[field]?.DeepClone();
            }
        }

        return target.ToJsonString();
    }

    private static DateTime? MomentOf(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<DateTime>(out var moment) ? moment : null;

    private static int IntOf(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    private static bool BoolOf(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}
