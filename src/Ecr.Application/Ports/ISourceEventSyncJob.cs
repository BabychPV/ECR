// src/Ecr.Application/Ports/ISourceEventSyncJob.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Маркер задачі синхронізації подій джерела в рядки таблиць (HSE301 A5b,
/// FEATURE-HSE301-VIEW §4.7.4, <c>SourceEventSyncJob</c>).
/// </summary>
/// <remarks>
/// ⚠ Потрібен із тієї самої причини, що й решта маркерів: планувальник приймає
/// ТИП, а прикладний шар не бачить реалізацій з інфраструктури. Ціль злиття —
/// <see cref="SourceEventSyncTarget.Of"/>: дві постановки на ту саму сутність — це
/// одна робота (<see cref="IBackgroundJobScheduler.EnqueueCoalescedAsync{TJob}"/>).
/// </remarks>
public interface ISourceEventSyncJob : IBackgroundJob;

/// <summary>Завдання на синхронізацію подій сутності-шаблону.</summary>
/// <param name="SourceEntityId">Сутність джерела — шаблон подій.</param>
/// <param name="FromUtc">Початок вікна; <c>null</c> — за <c>LookbackDays</c> розкладу.</param>
/// <param name="ToUtc">Кінець вікна, виключно; <c>null</c> — «зараз».</param>
/// <param name="ConfirmRemoval">
/// Ручне підтвердження масового видалення подій, зниклих з джерела (ліміт «повної звірки»): ставить лише обробник з
/// правом <c>Integration.Manage</c>; розклад і збір його не ставлять.
/// </param>
/// <param name="ConfirmedRemovals">
/// What exactly a person has confirmed: the mapping, how many rows and which ones, as they were shown. Beyond the limit only these mappings are
/// touched, and only when exactly these rows are missing; without the list <see cref="ConfirmRemoval"/> opens nothing.
/// </param>
/// <param name="ChangedSinceUtc">
/// ✎ integ-pi-source-wizard lane 3: межа дельти (сутність з роллю «час зміни»): читаються лише змінені рядки, зниклих
/// прогін не визначає; <c>null</c> — повне читання. Ставить лише плановий збір (<c>CollectionSchedule.DeltaSince</c>).
/// </param>
public sealed record SourceEventSyncRequest(
    int SourceEntityId,
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,
    bool ConfirmRemoval = false,
    IReadOnlyList<Integration.SourceEvents.SourceEventRemovalConfirmation>? ConfirmedRemovals = null,
    DateTime? ChangedSinceUtc = null)
{
    /// <summary>Which repeat after a row that was changed at every attempt this is; 0 - none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int Repeat { get; init; }

    /// <summary>
    /// The documents and periods whose rows were being changed: this run is repeated for them alone, and whoever waits for another document does
    /// not wait for it. <c>null</c> - an ordinary run.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SourceEventBusyRows>? Busy { get; init; }

    /// <summary>Written by the run at its end: the repeat it has left and what for; <c>null</c> - nothing is left.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SourceEventRepeat? Left { get; init; }

    /// <summary>Whether a run of this request reads everything the source has from <paramref name="fromUtc"/> to <paramref name="toUtc"/>.</summary>
    /// <param name="fromUtc">Start.</param>
    /// <param name="toUtc">End.</param>
    public bool Covers(DateTime fromUtc, DateTime toUtc)
        => ChangedSinceUtc is null && (FromUtc is null || FromUtc <= fromUtc) && (ToUtc is null || ToUtc >= toUtc);

    /// <summary>
    /// One run for this request, which waits, and for <paramref name="added"/>: the wider window, only the changes when both ask for them, the
    /// documents of both when both are for named ones, and the removals a person has confirmed in either (of two for one mapping the smaller number, and rows that fit nothing when they name different ones: then it is asked again). The queue in the database has the same rule (<c>DbJobQueue.EventWindowSql</c>).
    /// </summary>
    /// <param name="added">The later request of the same source.</param>
    public SourceEventSyncRequest MergedWith(SourceEventSyncRequest added)
    {
        ArgumentNullException.ThrowIfNull(added);
        return this with
        {
            FromUtc = Pick(FromUtc, added.FromUtc, earlier: true),
            ToUtc = Pick(ToUtc, added.ToUtc, earlier: false),
            ChangedSinceUtc = Pick(ChangedSinceUtc, added.ChangedSinceUtc, earlier: true),
            Repeat = Math.Max(Repeat, added.Repeat),
            Busy = Busy is { } mine && added.Busy is { } theirs ? [.. mine.Union(theirs)] : null,
            ConfirmRemoval = ConfirmRemoval || added.ConfirmRemoval,
            ConfirmedRemovals = !ConfirmRemoval && !added.ConfirmRemoval
                ? null
                : [.. Confirmed(this).Concat(Confirmed(added)).GroupBy(c => c.MapId).Select(g =>
                    new Integration.SourceEvents.SourceEventRemovalConfirmation(
                        g.Key, g.Min(c => c.Candidates), g.Any(c => c.Rows is null) ? null : g.All(c => c.Rows == g.First().Rows) ? g.First().Rows : string.Empty))],
        };

        static IReadOnlyList<Integration.SourceEvents.SourceEventRemovalConfirmation> Confirmed(SourceEventSyncRequest request)
            => request.ConfirmRemoval ? request.ConfirmedRemovals ?? [] : [];

        // No limit is wider than any.
        static DateTime? Pick(DateTime? mine, DateTime? theirs, bool earlier)
            => mine is not { } a || theirs is not { } b ? null : a < b == earlier ? a : b;
    }

    private static readonly System.Text.Json.JsonSerializerOptions Options =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Розбирає завдання черги: типізоване або JSON.</summary>
    /// <param name="payload">Завдання.</param>
    /// <returns>Завдання з ненульовою сутністю.</returns>
    public static SourceEventSyncRequest Parse(object? payload)
    {
        if (payload is SourceEventSyncRequest typed)
        {
            return Validate(typed);
        }

        var json = payload as string ?? System.Text.Json.JsonSerializer.Serialize(payload);
        var request = System.Text.Json.JsonSerializer.Deserialize<SourceEventSyncRequest>(json, Options)
                      ?? throw new InvalidOperationException(
                          "Завдання синхронізації подій не розбирається: невідома форма payload.");

        return Validate(request);
    }

    // ⛔ Нульова сутність — не «синхронізувати всі»: задача без адресата мовчки не
    // робила б нічого, і побачити це можна було б лише за порожнім реєстром.
    private static SourceEventSyncRequest Validate(SourceEventSyncRequest request)
        => request.SourceEntityId > 0
            ? request
            : throw new InvalidOperationException(
                "Завдання синхронізації подій не називає сутності джерела: синхронізувати нічого.");
}

/// <summary>A document and period with a row that was being changed when an event was written.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Period.</param>
public sealed record SourceEventBusyRows(long DocumentId, int PeriodKey);

/// <summary>The run that comes again for the rows that were being changed.</summary>
/// <param name="JobId">Its job.</param>
/// <param name="Rows">The documents and periods whose values are still to be written.</param>
public sealed record SourceEventRepeat(string JobId, IReadOnlyList<SourceEventBusyRows> Rows);

/// <summary>Ціль злиття завдань синхронізації подій.</summary>
public static class SourceEventSyncTarget
{
    /// <summary>Ціль «сутність-шаблон подій».</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <returns>Ключ цілі.</returns>
    public static string Of(int sourceEntityId)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"source-events-e{sourceEntityId}");

    /// <summary>
    /// Ціль підтвердженого масового видалення: власна, щоб злиття з уже поставленою звичайною синхронізацією не
    /// губило прапор підтвердження.
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <returns>Ключ цілі.</returns>
    public static string OfConfirmed(int sourceEntityId)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"source-events-e{sourceEntityId}-confirm");
}
