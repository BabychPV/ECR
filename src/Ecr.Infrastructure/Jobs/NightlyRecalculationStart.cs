using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The scheduled start of the nightly recalculation of a project: its payload, and how <see cref="SourceCascadePendingGate"/> finds it while
/// it decides which documents to queue.
/// </summary>
/// <remarks>
/// The schedule runs outside the queue: the row in <c>itg.JobProgress</c> has no target, no payload and no document, in both kinds of queue.
/// Its id is all there is, and it is made of the payload (<see cref="QuartzJobScheduler.RecurringJobId{TJob}"/>), so the id of a project can
/// be told and looked up by the key of the table.
/// </remarks>
public static class NightlyRecalculationStart
{
    /// <summary>Start of the id of every scheduled recalculation.</summary>
    internal const string IdPrefix = nameof(IRecalculationJob) + ":";

    /// <summary>
    /// Rows <c>(TargetKey, State)</c>: the live start for the project of the document <c>@doc</c>; the id stands for the target. Two seeks
    /// by the primary key: unchanged documents skipped, or not.
    /// </summary>
    internal static readonly string LiveSql = $"""
        SELECT q.JobId AS TargetKey, q.[State]
          FROM doc.Document AS owner
         CROSS JOIN (VALUES (@nightSkipping), (@nightEvery)) AS form(Rest)
          JOIN itg.JobProgress AS q WITH (INDEX(PK_JobProgress), FORCESEEK)
            ON q.JobId = CAST(CONCAT('{IdPrefix}', LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(@nightStart, owner.ProjectId, form.Rest)), 2), {QuartzJobScheduler.FingerprintLength.ToString(CultureInfo.InvariantCulture)})) AS nvarchar(100))
         WHERE owner.Id = @doc AND q.[State] IN ('Queued', 'Running')
        """;

    /// <summary>The serialized payload before and after the number of the project, for <c>@nightStart</c> and the two others.</summary>
    internal static readonly (string Start, string Skipping, string Every) Parts = PartsOfPayload();

    /// <summary>The payload of the schedule of a project, in the form <c>RecalculationJob</c> reads (<c>RecalculationRequest</c>).</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="skipUnchanged">Skip documents that did not change.</param>
    public static object PayloadOf(int projectId, bool skipUnchanged)
        => new
        {
            ProjectId = projectId,
            PeriodKey = (int?)null,
            TriggeredByUserId = (int?)null,
            Nightly = true,
            NightlySkipUnchanged = skipUnchanged,
        };

    private static (string Start, string Skipping, string Every) PartsOfPayload()
    {
        var number = int.MaxValue.ToString(CultureInfo.InvariantCulture);
        var skipping = QuartzJobScheduler.RecurringPayload(PayloadOf(int.MaxValue, skipUnchanged: true)).Split(number);
        var every = QuartzJobScheduler.RecurringPayload(PayloadOf(int.MaxValue, skipUnchanged: false)).Split(number);
        return (skipping[0], skipping[1], every[1]);
    }
}
