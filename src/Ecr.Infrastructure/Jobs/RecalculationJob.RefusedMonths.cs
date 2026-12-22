// src/Ecr.Infrastructure/Jobs/RecalculationJob.RefusedMonths.cs
using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-closed-month-reason-in-job: a month that was in the plan of a document's recalculation and may not be written any more (it
/// was closed or approved while the job ran) is named, with the reason, in the summary of the job.
/// </summary>
/// <remarks>
/// The reasons come from the check every step makes anyway (<see cref="RefusedPeriodsAsync"/>) - no additional database command.
/// The job stays Succeeded: the other months are calculated, and this one keeps the numbers it had when it was closed. An
/// archived project needs nothing here: the whole job is refused with its own error.
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>Summary: months not calculated because they are closed.</summary>
    public const string MonthsClosedKey = "jobs.recalcMonthsClosed";

    /// <summary>Summary: months not calculated because they are approved.</summary>
    public const string MonthsApprovedKey = "jobs.recalcMonthsApproved";

    /// <summary>Suffix of both keys when another summary follows (<c>{message}</c>).</summary>
    private const string WithMoreSuffix = "More";

    private const string RefusedClosed = "closed";

    private const string RefusedApproved = "approved";

    /// <summary>Why the last <see cref="RefusedPeriodsAsync"/> refused a month.</summary>
    private readonly Dictionary<int, string> _refusalReasons = [];

    /// <summary>
    /// The refused months of the chain so far ("202605:closed"): those of earlier steps and the months of the plan refused now.
    /// The plan of the first step is not written down yet; the months it was asked for by name are known (cascade, screen).
    /// </summary>
    /// <param name="request">Payload of the step.</param>
    /// <param name="refused">Months the document's recalculation may not write now.</param>
    private string[] RefusedPlannedMonths(RecalculationRequest request, IReadOnlySet<int> refused)
    {
        var planned = request.ChainPlan ?? [.. (request.CascadePeriods ?? []).Concat(request.ScreenPeriods ?? [])];
        var now = planned
            .Where(refused.Contains)
            .Where(_refusalReasons.ContainsKey)
            .Select(month => string.Create(CultureInfo.InvariantCulture, $"{month}:{_refusalReasons[month]}"));
        return [.. (request.ChainRefused ?? []).Concat(now).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>The summary with the refused months first; <paramref name="rest"/> is dropped if both do not fit the column.</summary>
    /// <param name="refused">Months with reasons (<see cref="RefusedPlannedMonths"/>).</param>
    /// <param name="rest">The summary the job has anyway; <c>null</c> - none.</param>
    internal static JobProgressMessageEnvelope RefusedMonthsEnvelope(IReadOnlyList<string> refused, JobProgressMessageEnvelope? rest)
    {
        var full = Compose(rest);
        return JobProgressMessageCodec.Encode(full).Length <= JobProgressMessageCodec.MaxEncodedLength ? full : Compose(null);

        JobProgressMessageEnvelope Compose(JobProgressMessageEnvelope? inner)
        {
            foreach (var (reason, key) in new[] { (RefusedApproved, MonthsApprovedKey), (RefusedClosed, MonthsClosedKey) })
            {
                var months = refused
                    .Where(r => r.EndsWith($":{reason}", StringComparison.Ordinal))
                    .Select(r => $"{r[..4]}-{r[4..6]}")
                    .ToList();
                if (months.Count > 0)
                {
                    inner = new JobProgressMessageEnvelope(
                        inner is null ? key : key + WithMoreSuffix,
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["months"] = string.Join(", ", months) },
                        inner);
                }
            }

            return inner!;
        }
    }
}
