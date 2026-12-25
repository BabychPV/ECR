using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Consistency;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Check <c>recalcoutbox</c>: recalculations stored with their change (<see cref="IRecalcOutbox"/>) that could not be queued. People
/// whose sheet waits for one are sent to the administrator; this is where the administrator sees how many, since when and why.
/// </summary>
/// <remarks>
/// <para>
/// Yellow: some waiting recalculation has failed at least once, or a due one was not taken for <see cref="NotTaken"/> while NOTHING was
/// dispatched (the dispatcher does not run). A large publish may wait in line for longer; while the line moves, it is not reported.
/// </para>
/// <para>
/// ⛔ Only <c>Degraded</c>: data entry works and the system tries again by itself. The error is in the text only for a user with
/// <c>System.ViewHealth</c>: <c>/health/ready</c> answers every signed-in user.
/// </para>
/// <para>
/// One statement. It looks at <see cref="Window"/> waiting rows from each end of the narrow index of the pending ones: a failed
/// row is planned later than the new ones, and one that nobody took again is among the earliest. A full window is shown as «N+».
/// </para>
/// </remarks>
public sealed partial class RecalcOutboxHealthCheck(
    EcrDbContext db, IClock clock, IUiStringCatalog catalog, ICurrentUser currentUser, IAccessDecisionService access) : IHealthCheck
{
    /// <summary>Waiting rows looked at from each end of the index.</summary>
    public const int Window = 200;

    /// <summary>Documents named on the card; the others are counted.</summary>
    public const int DocumentsShown = 3;

    /// <summary>The longest error shown.</summary>
    public const int ErrorShown = 200;

    /// <summary>A due intent that was not taken while nothing else was dispatched for so long: the dispatcher does not run.</summary>
    public static readonly TimeSpan NotTaken = TimeSpan.FromMinutes(15);

    private const string WaitingSql = """
        /* ecr:recalcoutbox-health */
        SELECT s.NotTakenSince, s.Seen, f.Failed, f.FailedSince, f.IntentId, f.DedupKey, f.LastError, f.PayloadJson, f.AvailableAt
        FROM (SELECT (SELECT TOP (1) o.CreatedAt FROM itg.RecalcOutbox AS o WITH (INDEX(IX_RecalcOutbox_Pending))
                      WHERE o.DispatchedAt IS NULL AND o.AvailableAt <= @overdue
                        AND NOT EXISTS (SELECT 1 FROM itg.RecalcOutbox AS d WITH (INDEX(IX_RecalcOutbox_Dispatched)) WHERE d.DispatchedAt > @overdue)
                      ORDER BY o.AvailableAt, o.Id) AS NotTakenSince,
                     (SELECT COUNT(*) FROM (SELECT TOP (@window) o.Id FROM itg.RecalcOutbox AS o WITH (INDEX(IX_RecalcOutbox_Pending))
                                            WHERE o.DispatchedAt IS NULL ORDER BY o.AvailableAt) AS w) AS Seen) AS s
        OUTER APPLY (
            SELECT TOP (1) COUNT(*) OVER () AS Failed, MIN(o.CreatedAt) OVER () AS FailedSince, o.Id AS IntentId, o.DedupKey, o.LastError,
                   o.PayloadJson, o.AvailableAt
            FROM (SELECT l.Id FROM (SELECT TOP (@window) o.Id FROM itg.RecalcOutbox AS o WITH (INDEX(IX_RecalcOutbox_Pending))
                                    WHERE o.DispatchedAt IS NULL ORDER BY o.AvailableAt DESC, o.Id DESC) AS l
                  UNION
                  SELECT e.Id FROM (SELECT TOP (@window) o.Id FROM itg.RecalcOutbox AS o WITH (INDEX(IX_RecalcOutbox_Pending))
                                    WHERE o.DispatchedAt IS NULL ORDER BY o.AvailableAt, o.Id) AS e) AS w
            INNER LOOP JOIN itg.RecalcOutbox AS o ON o.Id = w.Id
            WHERE o.DispatchedAt IS NULL AND o.Attempts > 0 AND o.LastError IS NOT NULL
            ORDER BY o.Attempts DESC, o.CreatedAt) AS f;
        """;

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        Waiting waiting;
        try
        {
            waiting = (await db.Database
                    .SqlQueryRaw<Waiting>(
                        WaitingSql, new SqlParameter("@window", Window),
                        new SqlParameter("@overdue", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = now - NotTaken })
                    .ToListAsync(cancellationToken).ConfigureAwait(false))
                .Single();
        }
        catch (System.Data.Common.DbException)
        {
            return HealthCheckResult.Degraded(await Text(
                "health.recalcoutbox.unknown",
                "It is not known whether recalculations are waiting: the database did not answer. See the card \"Database\" and the service log.",
                null, cancellationToken).ConfigureAwait(false));
        }

        if (waiting is { Failed: { } failed, FailedSince: { } since })
        {
            var minutes = MinutesSince(since, now);
            var text = await Text(
                "health.recalcoutbox.waiting",
                "Recalculations that could not be put in the queue: {count}; the oldest has been waiting for {minutes} min. The changes are "
                + "saved, but the numbers of these documents are old. After a methodology publish their sheets cannot be submitted or approved "
                + "either. The system keeps trying by itself; remove the cause, and it will succeed. After a publish, \"Recalculate whole "
                + "document\" in the document helps too.",
                Parameters(
                    ("count", Number(failed) + (waiting.Seen >= Window ? "+" : string.Empty)), ("minutes", Number(minutes))),
                cancellationToken).ConfigureAwait(false);
            var cause = await NamedAsync(waiting, cancellationToken).ConfigureAwait(false) is { } named
                ? await Text(
                    "health.recalcoutbox.cause", "Last error (recalculation intent {intent}, {key}): {error}",
                    Parameters(
                        ("intent", (waiting.IntentId ?? 0).ToString(CultureInfo.InvariantCulture)), ("key", named.Key), ("error", named.Error)),
                    cancellationToken).ConfigureAwait(false) + named.Which
                : await Text(
                    "health.recalcoutbox.causeHidden", "An administrator sees the cause on this card.", null, cancellationToken)
                    .ConfigureAwait(false);
            return HealthCheckResult.Degraded(
                $"{text} {cause}",
                data: new Dictionary<string, object>(StringComparer.Ordinal) { ["waiting"] = failed, ["oldestMinutes"] = minutes });
        }

        if (waiting.NotTakenSince is { } idle)
        {
            var minutes = MinutesSince(idle, now);
            return HealthCheckResult.Degraded(
                await Text(
                    "health.recalcoutbox.notTaken",
                    "Recalculations after a change have not been put in the queue for {minutes} min: the part of the service that does it is not "
                    + "running. The changes are saved, but the numbers of these documents are old. Restart the ECR service; the waiting "
                    + "recalculations then start by themselves.",
                    Parameters(("minutes", Number(minutes))), cancellationToken).ConfigureAwait(false),
                data: new Dictionary<string, object>(StringComparer.Ordinal) { ["oldestMinutes"] = minutes });
        }

        return HealthCheckResult.Healthy(await Text(
            "health.recalcoutbox.ok", "Every changed document was put in the recalculation queue.", null, cancellationToken)
            .ConfigureAwait(false));
    }

    /// <summary>The error as the card shows it: the first line, without values that look like secrets, not longer than the limit.</summary>
    /// <param name="error">Stored error.</param>
    internal static string Shown(string? error)
    {
        var line = (error ?? string.Empty).Split('\n', 2)[0].Trim();
        line = Secret().Replace(line, "$1=***");
        return line.Length > ErrorShown ? string.Concat(line.AsSpan(0, ErrorShown), "...") : line;
    }

    [GeneratedRegex(@"\b(password|pwd|user id|uid|secret|token|api[-_ ]?key)\s*[=:]\s*[^;,\s]+", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Secret();

    /// <summary>
    /// The key and the error for this reader, without the documents that reader may not open (<see cref="SourceDocumentNames"/>); <c>null</c> - the
    /// cause is not shown at all. The key goes as a whole, as in the findings of the nightly check; the number of the intent finds the record.
    /// </summary>
    private async Task<(string Key, string Error, string Which)?> NamedAsync(Waiting waiting, CancellationToken ct)
    {
        if (currentUser.UserId is not { } userId)
        {
            return null;
        }

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        if (!profile.Has("System.ViewHealth"))
        {
            return null;
        }

        var key = waiting.DedupKey ?? string.Empty;
        var error = waiting.LastError ?? string.Empty;
        var work = RecalcIntentKeys.WorkOf(waiting.PayloadJson);
        var documents = RecalcIntentKeys.DocumentsOf(key).Concat(work.Select(w => w.DocumentId)).ToHashSet();
        var open = await SourceDocumentNames.OfAsync(access, profile, documents, ct).ConfigureAwait(false);
        foreach (var hidden in documents.Where(d => !open.Contains(d)))
        {
            key = GetConsistencyIssuesHandler.HiddenDocument;
            error = Regex.Replace(
                error, $@"(?<!\d){hidden.ToString(CultureInfo.InvariantCulture)}(?!\d)", GetConsistencyIssuesHandler.HiddenDocument,
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        return (key, Shown(error), await WhichAsync(work, open, waiting, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Which documents and months wait, when the next attempt is and what a person can do. A document this reader may not open is counted
    /// with those that do not fit. Empty when the recalculation names no document (a whole project or registry).
    /// </summary>
    private async Task<string> WhichAsync(
        IReadOnlyList<(long DocumentId, IReadOnlyList<int> PeriodKeys)> work, IReadOnlySet<long> open, Waiting waiting, CancellationToken ct)
    {
        if (work.Count == 0)
        {
            return string.Empty;
        }

        var shown = work.Where(w => open.Contains(w.DocumentId)).Take(DocumentsShown).ToList();
        long[] ids = [.. shown.Select(w => w.DocumentId)];
        var names = (await (
                    from document in db.Documents.AsNoTracking()
                    where ids.Contains(document.Id)
                    join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                    select new { document.Id, document.BusinessKey, document.NameL10n, Project = project.NameL10n })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(
                d => d.Id,
                d => $"{d.NameL10n?.Get(currentUser.Language) ?? d.BusinessKey} ({d.Project.Get(currentUser.Language) ?? d.BusinessKey})");
        List<string> parts =
        [
            .. shown.Where(w => names.ContainsKey(w.DocumentId))
                .Select(w => $"{names[w.DocumentId]}: {string.Join(", ", w.PeriodKeys.Select(Month))}"),
        ];
        if (work.Count > parts.Count)
        {
            parts.Add("+" + Number(work.Count - parts.Count));
        }

        var which = await Text(
            "health.recalcoutbox.which",
            "Waiting: {documents}. The next attempt is at {next}. Until then these months cannot be submitted or approved. Remove the cause; "
            + "the service log has the details under the number of the recalculation intent.",
            Parameters(
                ("documents", string.Join("; ", parts)),
                ("next", waiting.AvailableAt?.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) ?? "-")),
            ct).ConfigureAwait(false);
        return waiting.LastError == LostRecalculations.LostError
            ? $" {which} " + await Text(
                "health.recalcoutbox.restart", "To try again at once, restart the ECR service after that.", null, ct).ConfigureAwait(false)
            : " " + which;
    }

    /// <summary>A month as year and number; a year has no number.</summary>
    private static string Month(int periodKey)
        => periodKey % 100 == 0
            ? Number(periodKey / 100)
            : string.Create(CultureInfo.InvariantCulture, $"{periodKey / 100:D4}-{periodKey % 100:D2}");

    private static int MinutesSince(DateTime since, DateTime now) => (int)Math.Max(0, (now - since).TotalMinutes);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static Dictionary<string, string> Parameters(params (string Name, string Value)[] values)
        => values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);

    private Task<string> Text(
        string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);

    private sealed record Waiting(
        DateTime? NotTakenSince, int Seen, int? Failed, DateTime? FailedSince, long? IntentId, string? DedupKey, string? LastError,
        string? PayloadJson, DateTime? AvailableAt);
}
