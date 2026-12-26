// src/Ecr.Infrastructure/Jobs/QuartzMoment.cs
using Quartz;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The one place that makes a moment for a trigger. Quartz fires by the clock of this machine, and <c>IClock</c> follows the database
/// (<see cref="DatabaseClock"/>): a moment of it would make a job late, or lose its wait, by the difference of the two.
/// </summary>
internal static class QuartzMoment
{
    /// <summary>The moment this long from now, by the clock Quartz fires by.</summary>
    /// <param name="delay">Wait.</param>
    public static DateTimeOffset After(TimeSpan delay) => SystemTime.UtcNow().Add(delay);
}
