// src/Ecr.Api/Health/ReportDatasetsUnknownSince.cs
using Ecr.Infrastructure.Reporting;

namespace Ecr.Api.Health;

/// <summary>
/// Since when the check <c>reportdatasets</c> has had no answer in time (F78). One for the service; any answer clears it.
/// </summary>
/// <remarks>
/// Without an answer for a while is usual: report views are being rebuilt. The longest build ends after <see cref="Limit"/>, so longer than
/// that something else holds the views, and a data set without its view would stay unnoticed.
/// </remarks>
/// <param name="time">The clock; the clock of the system if not given.</param>
public sealed class ReportDatasetsUnknownSince(TimeProvider? time = null)
{
    /// <summary>The longest build: all templates.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(ReportViewGenerator.AllTemplatesTimeoutSeconds);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private DateTimeOffset? _since;
    private DateTimeOffset _last;

    /// <summary>No answer in time.</summary>
    /// <returns>Since when, and whether that is longer than the longest build.</returns>
    public (DateTimeOffset Since, bool TooLong) Missed()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();

            // Nobody asked for longer than the limit: what was between is not known, and two short builds are not one long one.
            if (_since is not { } since || now - _last > Limit)
            {
                _since = since = now;
            }

            _last = now;
            return (since, now - since > Limit);
        }
    }

    /// <summary>The state was read.</summary>
    public void Answered()
    {
        lock (_gate)
        {
            _since = null;
        }
    }
}
