using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// After how many hours without a finished run a nightly job counts as overdue on the health page. Each card has a key of its own, so
/// that changing one card does not silence another; the allowed range is one place for the startup check and for the readers.
/// </summary>
public static class NightlyOverdueLimit
{
    /// <summary>Key: hours without a finished data consistency check after which the card <c>consistency</c> turns yellow.</summary>
    public const string ConsistencyCheckHoursKey = "Jobs:ConsistencyCheck:OverdueAfterHours";

    /// <summary>Two nights: an ordinary night and the 25-hour one do not turn a card yellow.</summary>
    public const int DefaultHours = 48;

    /// <summary>Smallest allowed value, hours.</summary>
    public const int MinHours = 1;

    /// <summary>Largest allowed value, hours (30 days). A card that waits longer than that warns nobody.</summary>
    public const int MaxHours = 720;

    /// <summary>Keys of all such limits, for the startup check.</summary>
    public static readonly IReadOnlyList<string> Keys =
        [ConsistencyCheckHoursKey, Persistence.SupersededPurgeOptions.NotDeletingAfterHoursKey];

    /// <summary>The limit of a card; never throws, because the health page and the catch-up of all nightly jobs read it.</summary>
    /// <param name="configuration">Configuration.</param>
    /// <param name="key">Key of the card.</param>
    /// <returns>The value within the allowed range; <see cref="DefaultHours"/> when there is none or it is not a number.</returns>
    public static TimeSpan Read(IConfiguration configuration, string key)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return TimeSpan.FromHours(
            int.TryParse(configuration[key]?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
                ? Math.Clamp(hours, MinHours, MaxHours)
                : DefaultHours);
    }
}
