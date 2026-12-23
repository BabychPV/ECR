using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal: the recalculations stored with their change that are not queued yet (<see cref="IRecalcOutbox"/>: migration,
/// opened months, changed rows, approval of a source) and the live jobs of a project that will queue the documents.
/// <para>
/// A migration and changed rows hold until they are queued: an approved sheet is not recalculated later, so an old number would stay for
/// good. The way out while the queue is broken: a recalculation of the whole document that began after the change. Opened months and the
/// approval of a source hold only for <see cref="HoldMinutesKey"/>; after that "Validate" warns
/// (<see cref="CascadePendingReason.NotQueuedOverdue"/>). So does an intent that cannot be read: nobody knows which documents it names.
/// </para>
/// </summary>
public sealed partial class SourceCascadePendingGate
{
    /// <summary>Configuration key: how long a recalculation that is stored but not queued yet holds submit and approve, minutes.</summary>
    public const string HoldMinutesKey = "Jobs:RecalcOutbox:SubmitHoldMinutes";

    /// <summary>
    /// Default of <see cref="HoldMinutesKey"/>: the first three retries (5 s, 30 s, 2 min) fit in, so a short failure of the queue
    /// never lets old numbers through, and a long one does not stop the work of people.
    /// </summary>
    public const int DefaultHoldMinutes = 5;

    /// <summary>What the last question found, so <see cref="GetWaitingAsync"/> needs no second read.</summary>
    private (long Document, int Period, WaitingRecalculation? Waiting)? _last;

    // Kind M: the job of the project that will queue the document (ProjectMonthsJobs); it holds the year like the job of the document.
    // A property: the order of static fields of two files is not defined.
    private static string ProjectJobsSql => """
        SELECT N'M', months.TargetKey, months.[State], NULL, NULL, NULL, NULL, NULL, @doc, months.PeriodKey / 100, NULL, NULL, NULL
          FROM (
        """ + "\n" + ProjectMonthsJobs.LiveMonthsOfDocumentSql + "\n" + """
               ) AS months
         WHERE months.PeriodKey / 100 = @period / 100
        UNION ALL
        SELECT N'M', migrated.TargetKey, migrated.[State], NULL, NULL, NULL, NULL, NULL, @doc, @period / 100, NULL, NULL, NULL
          FROM (
        """ + "\n" + ProjectMonthsJobs.LiveMigratedProjectSql + "\n) AS migrated";

    // Kind K: keys of live project jobs (JobId in the payload column); their payload is read only when the consumer has sources.
    private static string LiveProjectKeysSql =>
        "SELECT N'K', keys.TargetKey, keys.[State], keys.JobId, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL\n  FROM (\n"
        + ProjectMonthsJobs.LiveKeysSql + "\n) AS keys WHERE @t IS NOT NULL";

    // The hold counts from the last change that merged into the waiting intent (RecalcOutbox.AddAsync), not from the first one. The gate
    // may read the intents of others: one with an unreadable payload must not fail the statement of everybody.
    private const string IntentMoment =
        "COALESCE(CASE WHEN ISJSON(o.PayloadJson) = 1 THEN JSON_VALUE(o.PayloadJson, '$.changedAt') END, CONVERT(nvarchar(30), o.CreatedAt, 126))";

    private const string ProjectOfIntent = "CASE WHEN ISJSON(o.PayloadJson) = 1 THEN JSON_VALUE(o.PayloadJson, '$.projectId') END";

    // Kind I: intents of the project of the document. TargetKey - kind of the intent, State - when its change was last made, Payload -
    // its months. These kinds have few rows. A key longer than 200 characters is a hash: there the project is compared in the payload.
    private const string StoredIntentsSql = $"""
        SELECT N'I', o.Kind, {IntentMoment}, CAST(NULL AS nvarchar(max)), NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
          FROM doc.Document AS d
          JOIN itg.RecalcOutbox AS o WITH (INDEX(UX_RecalcOutbox_Dedup), FORCESEEK)
            ON o.Kind = '{RecalcIntents.MigrationRecalc}' AND o.DedupKey = CONCAT(N'project', d.ProjectId)
         WHERE d.Id = @doc AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        UNION ALL
        SELECT N'I', o.Kind, {IntentMoment}, o.PayloadJson, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
          FROM doc.Document AS d
          JOIN itg.RecalcOutbox AS o WITH (INDEX(UX_RecalcOutbox_Dedup), FORCESEEK)
            ON o.Kind IN ('{RecalcIntents.OpenedPeriod}', '{RecalcIntents.DocumentPeriods}')
           AND (o.DedupKey LIKE CONCAT(N'project', d.ProjectId, N':%')
                OR (o.DedupKey LIKE N'sha:%' AND {ProjectOfIntent} = CAST(d.ProjectId AS nvarchar(10))))
         WHERE d.Id = @doc AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        """;

    // The same intents while a dispatcher holds them: a part of the read of all claimed ones. With the queue in the database the claim
    // commits together with the job, so nobody ever sees one; with another queue it is visible until the job is there.
    private const string ClaimedOfProject = $"""
        (o.Kind IN ('{RecalcIntents.MigrationRecalc}', '{RecalcIntents.OpenedPeriod}', '{RecalcIntents.DocumentPeriods}')
                AND {ProjectOfIntent} = (SELECT CAST(d.ProjectId AS nvarchar(10)) FROM doc.Document AS d WHERE d.Id = @doc))
        """;

    // Kind A: the approval or the return of a source sheet that has not reached its consumers yet, with the template of the source (the
    // consumers are documents of its project).
    private const string SourceApprovalsSql = $"""
        SELECT N'A', o.Kind, {IntentMoment}, o.PayloadJson, NULL, NULL, v.TemplateId, NULL, source.Id, NULL, NULL, NULL, NULL
          FROM itg.RecalcOutbox AS o WITH (INDEX(UX_RecalcOutbox_Dedup), FORCESEEK)
          JOIN doc.Document AS source ON source.Id = CAST(CASE WHEN ISJSON(o.PayloadJson) = 1 THEN JSON_VALUE(o.PayloadJson, '$.documentId') END AS bigint)
          JOIN doc.Document AS d ON d.Id = @doc AND d.ProjectId = source.ProjectId
          JOIN cfg.SheetDef AS s ON s.Id = CAST(CASE WHEN ISJSON(o.PayloadJson) = 1 THEN JSON_VALUE(o.PayloadJson, '$.sheetDefId') END AS int)
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
         WHERE o.Kind = '{RecalcIntents.SourceApproval}' AND @t IS NOT NULL AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        """;

    /// <inheritdoc />
    public async Task<bool> IsPendingAsync(long documentId, int periodKey, CancellationToken ct)
        => await GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false)
            is not (CascadePendingReason.None or CascadePendingReason.NotQueuedOverdue);

    /// <inheritdoc />
    public async Task<WaitingRecalculation?> GetWaitingAsync(long documentId, int periodKey, CancellationToken ct)
    {
        if (_last is not { } known || known.Document != documentId || known.Period != periodKey)
        {
            await GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false);
        }

        return _last?.Waiting;
    }

    /// <inheritdoc />
    public async Task<CascadePendingReason> GetPendingReasonAsync(long documentId, int periodKey, CancellationToken ct)
    {
        var intents = new WaitingIntents(clock?.UtcNow, HoldLimit());
        var reason = await FindReasonAsync(documentId, periodKey, intents, ct).ConfigureAwait(false);
        if (reason is CascadePendingReason.None or CascadePendingReason.NotQueued && intents.OwnSince is { } changed
            && await CalculatedAfterAsync(documentId, periodKey, changed, ct).ConfigureAwait(false))
        {
            // The numbers are right although the intent still waits: only what the sources of the document wait for is left.
            intents = new WaitingIntents(clock?.UtcNow, HoldLimit(), ignoreOwn: true);
            reason = await FindReasonAsync(documentId, periodKey, intents, ct).ConfigureAwait(false);
        }

        _last = (documentId, periodKey, reason is CascadePendingReason.None or CascadePendingReason.NotQueued ? intents.Found : null);
        return reason == CascadePendingReason.None && intents.Found is not null ? CascadePendingReason.NotQueuedOverdue : reason;
    }

    /// <summary>
    /// Whether the numbers of the month come from a run of the whole document that read its data after the change: somebody has
    /// recalculated it although the intent still waits. One statement, asked only when such an intent is there.
    /// </summary>
    private async Task<bool> CalculatedAfterAsync(long documentId, int periodKey, DateTime changed, CancellationToken ct)
        => await db.Database.SqlQueryRaw<int>(
                CalculatedAfterSql,
                new Microsoft.Data.SqlClient.SqlParameter("@d", documentId),
                new Microsoft.Data.SqlClient.SqlParameter("@p", periodKey),
                new Microsoft.Data.SqlClient.SqlParameter("@changed", System.Data.SqlDbType.DateTime2) { Value = changed })
            .SingleAsync(ct).ConfigureAwait(false) == 1;

    private static string CalculatedAfterSql => $"""
        SELECT CASE WHEN EXISTS (
            SELECT 1
              FROM doc.Document AS d
              JOIN calc.CalculationRun AS r ON r.ProjectId = d.ProjectId
             WHERE d.Id = @d AND r.PeriodKey = @p AND r.DocumentId = @d AND r.Status = '{Domain.Entities.Calculations.CalculationRun.CurrentStatus}'
               AND COALESCE(r.InputsAsOfUtc, r.StartedAt) > @changed
               AND {FullCalculation.Since("r")} IS NOT NULL) THEN 1 ELSE 0 END AS Value
        """;

    private TimeSpan HoldLimit()
        => TimeSpan.FromMinutes(
            int.TryParse(
                configuration?[HoldMinutesKey], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out var set) && set > 0
                ? set
                : DefaultHoldMinutes);

    /// <summary>
    /// Whether the approval or the return of a source sheet leads to the document: an edge of the source that is read only when approved
    /// (another edge follows the cells of the source, not its approval) to the template of the document or of one of its sources.
    /// </summary>
    private static bool ApprovalReaches(
        Upstream upstream, HashSet<int> templates, int consumer, PeriodKind consumerKind, GateRow row, int periodKey)
    {
        var sourcePeriod = RecalcIntents.Read<RecalcIntents.SourceApprovalPayload>(row.Payload!).PeriodKey;
        return upstream.Edges.Any(e => e.SourceTemplateId == row.SourceTemplateId && !upstream.AutoSources.Contains(e.EdgeKey)
                                       && (e.ConsumerTemplateId == consumer || templates.Contains(e.ConsumerTemplateId))
                                       && Affects(e.Scope, sourcePeriod / 100, null, periodKey, consumerKind));
    }

    /// <summary>A stored recalculation (<see cref="RecalcIntents"/>) that is not queued yet.</summary>
    /// <param name="Since">When its change was last made (UTC).</param>
    /// <param name="Periods">Its periods for every document of the project; <c>null</c> - all, or <paramref name="Documents"/>.</param>
    /// <param name="Documents">Its documents with their periods; <c>null</c> - every document of the project.</param>
    /// <param name="Limited">It holds only up to the limit.</param>
    private sealed record StoredIntent(
        DateTime Since, IReadOnlyList<int>? Periods, IReadOnlyList<RecalcIntents.DocumentPeriodsItem>? Documents, bool Limited = true)
    {
        /// <summary>The intents of the project among the rows of the statement.</summary>
        public static IEnumerable<StoredIntent> In(IEnumerable<GateRow> rows) => rows.Where(r => r.Kind == "I").Select(Of);

        public static StoredIntent Of(GateRow row)
        {
            var since = Moment(row.State!);
            try
            {
                return row.TargetKey switch
                {
                    RecalcIntents.OpenedPeriod => new(since, RecalcIntents.Read<RecalcIntents.OpenedPeriodPayload>(row.Payload!).PeriodKeys, null),
                    RecalcIntents.DocumentPeriods
                        => new(since, null, RecalcIntents.Read<RecalcIntents.DocumentPeriodsPayload>(row.Payload!).Documents, Limited: false),
                    _ => new(since, null, null, Limited: row.TargetKey != RecalcIntents.MigrationRecalc),
                };
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                return new(since, null, null); // nobody knows its months: up to the limit it holds its whole project
            }
        }

        /// <summary>The moment as the statements write it.</summary>
        public static DateTime Moment(string text)
            => DateTime.Parse(
                text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

        /// <summary>Whether the document waits for it in the year (the gate holds whole years, see above).</summary>
        public bool Names(long documentId, int year)
            => Documents is { } named
                ? named.Any(d => d.DocumentId == documentId && d.PeriodKeys.Any(p => p / 100 == year))
                : Periods is null || Periods.Any(p => p / 100 == year);
    }

    /// <summary>Applies the limit to the intents of one question and remembers what is told to the person.</summary>
    /// <param name="now">The time of the question; <c>null</c> (tests) - no clock: every intent counts as just stored, so it holds.</param>
    /// <param name="limit">How long an intent with a limit holds.</param>
    /// <param name="ignoreOwn">The document was calculated after the changes behind its own intents: only those of its sources count.</param>
    private sealed class WaitingIntents(DateTime? now, TimeSpan limit, bool ignoreOwn = false)
    {
        /// <summary>The intent that holds longest, otherwise the oldest one over the limit; <c>null</c> - none.</summary>
        public WaitingRecalculation? Found { get; private set; }

        /// <summary>The last change behind the intents of the document itself; <c>null</c> - only its sources wait, or nothing.</summary>
        public DateTime? OwnSince { get; private set; }

        /// <summary>Forgets what was found: the question is asked again.</summary>
        public void Clear() => (Found, OwnSince) = (null, null);

        /// <summary>Whether one of the intents still holds the month.</summary>
        /// <param name="waiting">Intents that change the numbers of the document.</param>
        /// <param name="own">They recalculate the document itself, not a source it reads.</param>
        public bool Hold(IEnumerable<StoredIntent> waiting, bool own = false)
        {
            foreach (var intent in own && ignoreOwn ? [] : waiting)
            {
                var age = now is { } asked ? asked - intent.Since : TimeSpan.Zero;
                int? held = !intent.Limited ? null : age < limit ? (int)Math.Ceiling((limit - age).TotalMinutes) : 0;
                Found = Longest(Found, new WaitingRecalculation(Math.Max(0, (int)age.TotalMinutes), held, OfSource: !own));
                if (own)
                {
                    OwnSince = OwnSince is { } known && known > intent.Since ? known : intent.Since;
                }
            }

            return Found is not null and not { HeldMinutes: 0 };
        }

        private static WaitingRecalculation Longest(WaitingRecalculation? known, WaitingRecalculation next)
            => known is null || (next.HeldMinutes ?? int.MaxValue) > (known.HeldMinutes ?? int.MaxValue)
               || (next.HeldMinutes == known.HeldMinutes && next.WaitingMinutes > known.WaitingMinutes)
                ? next
                : known;
    }
}
