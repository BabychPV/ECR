// src/Ecr.Infrastructure/Jobs/MaterializationScheduler.Windows.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Row windows of months and sheets that can be written again.</summary>
public sealed partial class MaterializationScheduler
{
    /// <summary>
    /// Takes the records of windows without a full answer off (<c>@tables</c>: tables with their months), so that they are read whatever their age. A number
    /// that met an edit keeps its record: it is asked for at any age, and the record says whose number is in the cell. So does the number of a person.
    /// </summary>
    internal const string UnansweredSql = $"""
        SET NOCOUNT ON;
        SELECT DISTINCT j.p AS PeriodKey, j.t AS TableInstanceId INTO #opened FROM OPENJSON(@tables) WITH (p int, t bigint) AS j;
        UPDATE v
           SET IsCurrent = 0
          FROM #opened AS o
         INNER LOOP JOIN ext.RowWindowValue AS v WITH (FORCESEEK (UX_RowWindowValue_Current (PeriodKey, TableInstanceId)))
            ON v.PeriodKey = o.PeriodKey AND v.TableInstanceId = o.TableInstanceId
         WHERE v.IsCurrent = 1
           AND v.Status IN (N'{nameof(RowWindowValueStatus.NoData)}', N'{nameof(RowWindowValueStatus.Partial)}', N'{nameof(RowWindowValueStatus.SourceError)}')
           AND ISNULL(v.ErrorCode, '') <> '{ErrorCodes.CellConflict}';
        """;

    internal static SqlParameter UnansweredTables(IEnumerable<RowWindowFetchRequest> tables)
        => new("@tables", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(tables.Select(t => new { p = t.PeriodKey, t = t.TableInstanceId })) };

    /// <summary>Queues every table with row windows in the months that have been opened.</summary>
    /// <remarks>
    /// F417. The load skips a month that is closed, and the hourly job asks again only for some days after the end of a window
    /// (<c>RefetchWithinDays</c>). A month opened later kept its gaps for good. All tables with an active mapping are queued, not only those with a
    /// record that waits: a row that was never read has none. The records are taken off first: a job that starts at once has to find them gone, and a
    /// repeated call queues the same tables again.
    /// </remarks>
    private async Task EnqueueWindowsOfOpenedAsync(int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        // A month a move has left on the former version has its table there, while the mapping names the new one (B2): up to the first month of that version.
        var correspondences = MappingTargetResolver.Correspondences(db);
        var active = db.RowWindowMaps.AsNoTracking().Where(m => m.IsActive);
        var mapped = await active
            .Select(m => new { m.TableDefId, Before = int.MaxValue })
            .Union(
                from k in correspondences
                join v in db.ProjectTemplateVersions.AsNoTracking() on k.MapVersionId equals v.TemplateVersionId
                where v.ProjectId == projectId && active.Any(m => m.TableDefId == k.MapTableDefId)
                select new { k.TableDefId, Before = v.FromPeriodKey })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (mapped.Count == 0)
        {
            return;
        }

        var before = mapped.GroupBy(m => m.TableDefId).ToDictionary(m => m.Key, m => m.Max(x => x.Before));
        var tableDefs = before.Keys.ToList();
        var keys = periodKeys.Distinct().ToList();
        var instances = await (
                from t in db.TableInstances.AsNoTracking().OriginalOnly()
                join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
                join p in db.Periods.AsNoTracking() on new { d.ProjectId, t.PeriodKeyValue } equals new { p.ProjectId, p.PeriodKeyValue }
                where d.ProjectId == projectId && keys.Contains(t.PeriodKeyValue) && tableDefs.Contains(t.TableDefId)
                      && (p.State == PeriodState.Open || p.State == PeriodState.Grace)
                orderby t.Id
                select new { t.Id, t.PeriodKeyValue, t.TableDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        List<RowWindowFetchRequest> tables =
            [.. instances.Where(t => t.PeriodKeyValue < before[t.TableDefId]).Select(t => new RowWindowFetchRequest(t.Id, t.PeriodKeyValue))];
        if (tables.Count == 0)
        {
            return;
        }

        await db.Database.ExecuteSqlRawAsync(UnansweredSql, [UnansweredTables(tables)], ct).ConfigureAwait(false);
        await EnqueueWindowsAsync(tables, ct).ConfigureAwait(false);
    }

    /// <summary>Queues the row windows whose value was refused by the state of a sheet.</summary>
    /// <remarks>
    /// The hourly job reads a refused window again only for some days after its end (<c>RefetchWithinDays</c>), and a month is often
    /// returned later. So the refusal stops being the current record: a window without one is read again whatever its age.
    /// F417: only in open months. The load skips a closed one, so its refusals stay for the day it is opened (<see cref="EnqueueWindowsOfOpenedAsync"/>).
    /// </remarks>
    private async Task EnqueueRefusedWindowsAsync(int projectId, List<int> months, HashSet<long> instances, CancellationToken ct)
    {
        if (instances.Count == 0)
        {
            return;
        }

        var ids = instances.ToList();
        var refused = db.RowWindowValues.Where(v => v.IsCurrent
                                                    && months.Contains(v.PeriodKey)
                                                    && ids.Contains(v.TableInstanceId)
                                                    && v.Status == RowWindowValueStatus.SourceError
                                                    && v.ErrorCode == ErrorCodes.AccessDenied
                                                    && db.Periods.Any(p => p.ProjectId == projectId && p.PeriodKeyValue == v.PeriodKey
                                                                           && (p.State == PeriodState.Open || p.State == PeriodState.Grace)));
        var windows = await refused
            .AsNoTracking()
            .Select(v => new { v.TableInstanceId, v.PeriodKey })
            .Distinct()
            .OrderBy(v => v.TableInstanceId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (windows.Count == 0)
        {
            return;
        }

        // Queued first: if the queue fails, the refusal stays current and a later return finds it again.
        await EnqueueWindowsAsync([.. windows.Select(w => new RowWindowFetchRequest(w.TableInstanceId, w.PeriodKey))], ct).ConfigureAwait(false);
        await refused.ExecuteUpdateAsync(set => set.SetProperty(v => v.IsCurrent, false), ct).ConfigureAwait(false);
    }

    private async Task EnqueueWindowsAsync(List<RowWindowFetchRequest> tables, CancellationToken ct)
    {
        if (jobs.EnqueuesInBatch)
        {
            await jobs
                .EnqueueCoalescedManyAsync<IRowWindowFetchJob>([.. tables.Select(t => (RowWindowFetchTarget.Of(t.TableInstanceId), (object?)t))], ct)
                .ConfigureAwait(false);
            return;
        }

        foreach (var table in tables)
        {
            await jobs
                .EnqueueCoalescedAsync<IRowWindowFetchJob>(RowWindowFetchTarget.Of(table.TableInstanceId), table, ct, createdByUserId: null)
                .ConfigureAwait(false);
        }
    }
}
