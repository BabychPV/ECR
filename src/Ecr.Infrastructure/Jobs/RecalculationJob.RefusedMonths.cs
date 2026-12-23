// src/Ecr.Infrastructure/Jobs/RecalculationJob.RefusedMonths.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-closed-month-reason-in-job: a month that was in the plan of a document's recalculation and may not be written any more (it
/// was closed or approved while the job waited or ran) is named in the summary of the job, with the document, the reason and what to do.
/// </summary>
/// <remarks>
/// The reasons come from the check every step makes anyway (<see cref="RefusedPeriodsAsync"/>); only a job that has such months
/// reads one thing more, the name of its document.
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
    /// The plan of the first step is not written down yet. A person who asked for the whole year learns every month of it that is
    /// left out - also one closed or approved while the job was still waiting; of a system job only the months it was asked for by
    /// name are known (cascade, screen).
    /// </summary>
    /// <param name="request">Payload of the step.</param>
    /// <param name="refused">Months the document's recalculation may not write now.</param>
    private string[] RefusedPlannedMonths(RecalculationRequest request, IReadOnlySet<int> refused)
    {
        var yearOfPerson = request is { TriggeredByUserId: not null, ForeignOwnerPass: false, PeriodKey: null, CascadePeriods: null };
        var planned = request.ChainPlan
                      ?? (yearOfPerson
                          ? [.. _refusalReasons.Keys]
                          : [.. (request.CascadePeriods ?? []).Concat(request.ScreenPeriods ?? [])]);
        var now = planned
            .Where(refused.Contains)
            .Where(_refusalReasons.ContainsKey)
            .Select(month => string.Create(CultureInfo.InvariantCulture, $"{month}:{_refusalReasons[month]}"));
        return [.. (request.ChainRefused ?? []).Concat(now).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>How much of a document's name the summary shows.</summary>
    private const int DocumentNameShown = 60;

    /// <summary>The name people know the document by; without one - its key.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<string> DocumentNameAsync(EcrDbContext db, long documentId, CancellationToken ct)
    {
        var document = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.BusinessKey, d.NameL10n })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return document?.NameL10n?.Get("en") is { Length: > 0 } name
            ? name
            : document?.BusinessKey ?? documentId.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The summary with the refused months first; <paramref name="rest"/> is dropped if both do not fit the column.</summary>
    /// <param name="refused">Months with reasons (<see cref="RefusedPlannedMonths"/>).</param>
    /// <param name="rest">The summary the job has anyway; <c>null</c> - none.</param>
    /// <param name="document">Name of the document.</param>
    internal static JobProgressMessageEnvelope RefusedMonthsEnvelope(
        IReadOnlyList<string> refused, JobProgressMessageEnvelope? rest, string document)
    {
        // The message column is short: a long name is cut, the months and the reason never are.
        var name = document.Length <= DocumentNameShown ? document : string.Concat(document.AsSpan(0, DocumentNameShown - 1), "…");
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
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["document"] = name, ["months"] = string.Join(", ", months) },
                        inner);
                }
            }

            return inner!;
        }
    }
}
