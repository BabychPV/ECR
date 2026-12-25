// src/Ecr.Infrastructure/Jobs/SourceEventSyncJob.Lock.cs
using System.Data;
using System.Globalization;
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// F106: "one event, one row" holds between two runs too. An ordinary run and one with a confirmed removal have different targets in the
/// queue, and so have two templates of one table, so they can meet: both saw no link and made a row each, or one of them failed.
/// </summary>
/// <remarks>
/// One run at a time reads the links of a table of a document, plans and writes. The source is read before, so a slow source holds up
/// nobody. Order of the locks: this one is the outermost (event rows, then <c>doc-structure</c>, <c>sheet-edit</c>, months and rows); only
/// this job takes it, one at a time and outside a transaction, so no saving, submission or approval by a person waits for it.
/// </remarks>
public sealed partial class SourceEventSyncJob
{
    /// <summary>Mappings of ONE run that another run did not let begin in time.</summary>
    private readonly HashSet<int> _notBegun = [];

    /// <summary>The lock on the event rows of a table of a document.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefId">Table of the mapping.</param>
    internal static string RowsResourceOf(long documentId, int tableDefId)
        => string.Create(CultureInfo.InvariantCulture, $"ecr:source-event-rows:{documentId}:{tableDefId}");

    /// <summary>
    /// Events of the other mappings of the table that a run has written which began after this one: this reading of them is older. In the
    /// round trip that takes the lock, after it was granted.
    /// </summary>
    private const string NewerLinksSql = """
        SELECT l.SourceEventId
          FROM ext.SourceEventMap AS own
          JOIN ext.SourceEntity AS mine ON mine.Id = own.SourceEntityId
          JOIN ext.SourceEventMap AS m ON m.DocumentId = own.DocumentId AND m.TableDefId = own.TableDefId AND m.Id <> own.Id
          JOIN ext.SourceEntity AS e ON e.Id = m.SourceEntityId AND e.DataSourceId = mine.DataSourceId
          JOIN ext.SourceEventLink AS l ON l.SourceEventMapId = m.Id
         WHERE own.Id = @mapId AND l.LastSyncAt > @startedAt;
        """;

    /// <summary>The table of a mapping, held until the links and the journal are saved.</summary>
    /// <param name="Lock">The lock; <c>null</c>: not SQL Server.</param>
    /// <param name="Newer">Events written by a run that began later (<see cref="NewerLinksSql"/>).</param>
    private sealed record HeldRows(SqlDistributedLock? Lock, HashSet<string> Newer) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Lock?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    /// <summary>Takes the table of the mapping, or leaves the mapping to the repeat of this job (<see cref="LeaveToRepeat"/>).</summary>
    /// <param name="map">Mapping.</param>
    /// <param name="startedAt">When this run began: before it read the source.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c>: another run has the table.</returns>
    private async Task<HeldRows?> HoldRowsAsync(SourceEventMap map, DateTime startedAt, CancellationToken ct)
    {
        var newer = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!db.Database.IsSqlServer() || db.Database.GetConnectionString() is not { } connectionString)
        {
            return new HeldRows(null, newer);
        }

        var mapId = map.Id;
        var side = new SqlLockSideBatch(
            NewerLinksSql,
            () =>
            [
                new SqlParameter("@mapId", SqlDbType.Int) { Value = mapId },
                new SqlParameter("@startedAt", SqlDbType.DateTime2) { Value = startedAt },
            ],
            async (reader, token) =>
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    newer.Add(reader.GetString(0));
                }
            });
        var taken = await SqlDistributedLock.AcquireAsync(
                connectionString, RowsResourceOf(map.DocumentId, map.TableDefId), _options.RowsLockWait, side, ct)
            .ConfigureAwait(false);
        return taken is null ? null : new HeldRows(taken, newer);
    }

    /// <summary>
    /// The mapping was not begun: the repeat brings its events. It names every month they can lie in, because a refresh of a month asks
    /// whether its values are still owed.
    /// </summary>
    /// <param name="map">Mapping.</param>
    /// <param name="periods">Periods of the project.</param>
    /// <param name="instances">Table instance of each period.</param>
    private void LeaveToRepeat(SourceEventMap map, List<SourceEventPeriod> periods, Dictionary<int, long> instances)
    {
        _notBegun.Add(map.Id);
        _busy.UnionWith(periods
            .Where(p => p.State is PeriodState.Open or PeriodState.Grace && instances.ContainsKey(p.PeriodKey))
            .Select(p => new SourceEventBusyRows(map.DocumentId, p.PeriodKey)));
        LogRowsTaken(_logger, map.Id, map.DocumentId, map.TableDefId, _options.RowsLockWait.TotalSeconds);
    }

    /// <summary>
    /// The plan without the events a later run has written: the older reading says nothing about them, neither a value nor that they are
    /// gone. The others stay, so that a slow run beside a quick one writes its own events all the same.
    /// </summary>
    private static SourceEventSyncPlan WithoutNewer(SourceEventSyncPlan plan, HashSet<string> newer)
    {
        if (newer.Count == 0)
        {
            return plan;
        }

        var unjudged = new HashSet<string>(newer, StringComparer.OrdinalIgnoreCase);
        unjudged.UnionWith(plan.Unjudged ?? new HashSet<string>());
        unjudged.UnionWith(plan.Items.Where(IsOlder).Select(i => i.Event.EventId));

        return plan with
        {
            Items = [.. plan.Items.Where(i => !IsOlder(i))],
            Missing = Judged(plan.Missing),
            Gone = Judged(plan.Gone ?? []),
            HandedOff = Judged(plan.HandedOff ?? []),
            Unjudged = unjudged,
        };

        // By the link too: the later run may know the event under another identifier.
        bool IsOlder(SourceEventPlanItem item)
            => newer.Contains(item.Event.EventId) || (item.Link is { } link && newer.Contains(link.SourceEventId));

        List<SourceEventLinkState> Judged(IReadOnlyList<SourceEventLinkState> links) => [.. links.Where(l => !newer.Contains(l.SourceEventId))];
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "SourceEventSyncJob: another synchronisation writes the events of document {DocumentId}, table {TableDefId}; mapping {MapId} waited {Seconds} s and is left to the repeat of this job.")]
    private static partial void LogRowsTaken(ILogger logger, int mapId, long documentId, int tableDefId, double seconds);
}
