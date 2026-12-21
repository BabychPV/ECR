using System.Globalization;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Collector settings (D-462): the read chunk length and deletion of raw points that no longer exist in the source.
/// </summary>
/// <param name="ChunkSize">
/// Length of the chunk each read interval is cut into; <c>null</c> - the interval is read whole (as before D-462).
/// </param>
/// <param name="DeleteMissingPoints">
/// Whether to delete raw points that the source did not return for a FULLY read chunk of the requested range.
/// </param>
/// <param name="DeleteMissingOnSecondary">
/// ✎ Audit 31.10 (G5): whether to delete vanished points even when the chunk was served by the FALLBACK address (may lag);
/// default <c>false</c>.
/// </param>
/// <remarks>
/// ⚠ The keys are read by <c>Program.cs</c> and passed to <see cref="DependencyInjection.AddPiAfAdapters"/>: the adapter does not
/// depend on configuration, like the rest of its settings (secrets - by name, queries - via
/// <c>ISecretProvider</c>).
/// </remarks>
public sealed record CollectionRunnerOptions(TimeSpan? ChunkSize, bool DeleteMissingPoints, bool DeleteMissingOnSecondary = false)
{
    /// <summary>Key of the switch for deleting vanished points based on the fallback address response (G5).</summary>
    public const string DeleteMissingOnSecondaryKey = "Collection:DeleteMissingOnSecondary";

    /// <summary>Key of the chunk length in days; <c>0</c> - no cutting.</summary>
    public const string ChunkDaysKey = "Collection:ChunkDays";

    /// <summary>Key of the switch for deleting vanished points.</summary>
    public const string DeleteMissingPointsKey = "Collection:DeleteMissingPoints";

    /// <summary>Default chunk length - 7 days (product owner decision, D-462).</summary>
    /// <remarks>
    /// ⛔ Cutting does NOT change the number of requests of an ordinary run: a range that fits in a chunk is read
    /// as one interval, as before D-462. Seven days is the typical schedule overlap (<c>LookbackDays</c> = 7), so a scheduled
    /// run is by default one request per tag. Only longer ranges are cut (manual collection over months,
    /// a long gap) - in order to resume from where it stopped. A schedule with <c>LookbackDays</c> above
    /// <c>Collection:ChunkDays</c> would be cut - for it the key must be raised.
    /// </remarks>
    public const int DefaultChunkDays = 7;

    /// <summary>
    /// Ceiling of timestamps of one attribute in one chunk up to which deletion of vanished points is still performed.
    /// </summary>
    /// <remarks>
    /// A million timestamps is 200 pages (<see cref="CollectionRunner.DefaultMaxPagesPerRead"/>), i.e. the entire ceiling
    /// of attribute reading per run; beyond it the chunk deletes nothing.
    /// </remarks>
    public const int MaxTrackedTimestamps = 1_000_000;

    /// <summary>Behavior before D-462: no cutting and no deletion.</summary>
    public static CollectionRunnerOptions Off { get; } = new(null, false);

    /// <summary>Product default values: a day, deletion enabled.</summary>
    public static CollectionRunnerOptions Default { get; } =
        new(TimeSpan.FromDays(DefaultChunkDays), DeleteMissingPoints: true);

    /// <summary>Settings from string configuration values; empty - default.</summary>
    /// <param name="chunkDays">Value of <see cref="ChunkDaysKey"/>.</param>
    /// <param name="deleteMissingPoints">Value of <see cref="DeleteMissingPointsKey"/>.</param>
    /// <param name="deleteMissingOnSecondary">Value of <see cref="DeleteMissingOnSecondaryKey"/>; empty - <c>false</c>.</param>
    /// <returns>Collector settings.</returns>
    /// <exception cref="FormatException">The value cannot be read (startup validation was bypassed).</exception>
    public static CollectionRunnerOptions From(string? chunkDays, string? deleteMissingPoints, string? deleteMissingOnSecondary = null)
    {
        var days = string.IsNullOrWhiteSpace(chunkDays)
            ? DefaultChunkDays
            : int.Parse(chunkDays, NumberStyles.Integer, CultureInfo.InvariantCulture);

        var delete = string.IsNullOrWhiteSpace(deleteMissingPoints) || bool.Parse(deleteMissingPoints);

        var onSecondary = !string.IsNullOrWhiteSpace(deleteMissingOnSecondary) && bool.Parse(deleteMissingOnSecondary);

        return new(days > 0 ? TimeSpan.FromDays(days) : null, delete, onSecondary);
    }
}
