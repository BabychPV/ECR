using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Limits of "Get the newest values of the source".</summary>
/// <param name="Reuse">A reading that ended well not longer ago than this before the press is new enough: the source is not asked again.</param>
/// <param name="MaxReading">How long a source may be read, from the start of the reading; waiting in the queue does not count.</param>
/// <param name="MaxHold">
/// How long after the press submit and approval may wait for a refresh at all, waiting in the queue included. After that the refresh ends as
/// failed, and nobody waits for it even when no worker runs that could end it: a sheet must never be left that nobody can approve.
/// </param>
/// <param name="MaxQuestionsAtOnce">
/// How many questions for the values of row windows may be open at a source at the same time, for one document and month. The limit of the source
/// itself (<c>ext.DataSource.MaxParallel</c>) holds as well: the smaller one counts.
/// </param>
public sealed record SourceRefreshSettings(
    TimeSpan Reuse, TimeSpan MaxReading, TimeSpan MaxHold, int MaxQuestionsAtOnce = SourceRefreshSettings.DefaultQuestionsAtOnce)
{
    /// <summary>Configuration key of <see cref="Reuse"/>, minutes.</summary>
    public const string ReuseMinutesKey = "Integration:SourceRefresh:ReuseMinutes";

    /// <summary>Configuration key of <see cref="MaxReading"/>, minutes.</summary>
    public const string MaxReadingMinutesKey = "Integration:SourceRefresh:MaxReadingMinutes";

    /// <summary>Configuration key of <see cref="MaxHold"/>, minutes.</summary>
    public const string MaxHoldMinutesKey = "Integration:SourceRefresh:MaxHoldMinutes";

    /// <summary>Configuration key of <see cref="MaxQuestionsAtOnce"/>.</summary>
    public const string MaxQuestionsAtOnceKey = "Integration:SourceRefresh:MaxQuestionsAtOnce";

    /// <summary><see cref="MaxQuestionsAtOnce"/> when nothing is configured.</summary>
    public const int DefaultQuestionsAtOnce = 4;

    /// <summary>The values when nothing is configured.</summary>
    public static readonly SourceRefreshSettings Default = new(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(120));

    /// <summary>Reads the configuration; an invalid value stops the start of the application (<c>EcrConfigurationValidation.Integers</c>).</summary>
    /// <param name="configuration">Configuration.</param>
    public static SourceRefreshSettings Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new(
            Minutes(ReuseMinutesKey, 0, Default.Reuse), Minutes(MaxReadingMinutesKey, 1, Default.MaxReading), Minutes(MaxHoldMinutesKey, 1, Default.MaxHold),
            Whole(MaxQuestionsAtOnceKey, 1) ?? Default.MaxQuestionsAtOnce);

        TimeSpan Minutes(string key, int least, TimeSpan otherwise) => Whole(key, least) is { } value ? TimeSpan.FromMinutes(value) : otherwise;

        int? Whole(string key, int least)
            => int.TryParse(configuration[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= least ? value : null;
    }
}
