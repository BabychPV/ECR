using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Limits of "Get the newest values of the source".</summary>
/// <param name="Reuse">A reading that ended well not longer ago than this before the press is new enough: the source is not asked again.</param>
/// <param name="MaxReading">How long a source may be read, from the start of the reading; waiting in the queue does not count.</param>
public sealed record SourceRefreshSettings(TimeSpan Reuse, TimeSpan MaxReading)
{
    /// <summary>Configuration key of <see cref="Reuse"/>, minutes.</summary>
    public const string ReuseMinutesKey = "Integration:SourceRefresh:ReuseMinutes";

    /// <summary>Configuration key of <see cref="MaxReading"/>, minutes.</summary>
    public const string MaxReadingMinutesKey = "Integration:SourceRefresh:MaxReadingMinutes";

    /// <summary>The values when nothing is configured.</summary>
    public static readonly SourceRefreshSettings Default = new(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30));

    /// <summary>Reads the configuration; an invalid value stops the start of the application (<c>EcrConfigurationValidation.Integers</c>).</summary>
    /// <param name="configuration">Configuration.</param>
    public static SourceRefreshSettings Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new(Minutes(ReuseMinutesKey, 0, Default.Reuse), Minutes(MaxReadingMinutesKey, 1, Default.MaxReading));

        TimeSpan Minutes(string key, int least, TimeSpan otherwise)
            => int.TryParse(configuration[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= least
                ? TimeSpan.FromMinutes(value)
                : otherwise;
    }
}
