using Ecr.Application.Common;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICollectionRunReader"/> over <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⚠ The entity and the join are attached in the SAME query: a page is one
/// database round trip, not one per row. The cursor goes down by <c>Id</c>, as in the delivery
/// log: <c>Id</c> is <c>IDENTITY</c>, so descending order is "newest first".
/// </remarks>
public sealed class CollectionRunReader(EcrDbContext db) : ICollectionRunReader
{
    /// <summary>Ceiling of coverage intervals in the detail of one run.</summary>
    internal const int MaxCoverage = 500;

    /// <inheritdoc />
    public async Task<PagedResult<CollectionRunView>> ListAsync(
        CollectionRunFilter filter, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);

        var decoded = Cursor.Decode(page.Cursor);
        var before = decoded == 0 ? long.MaxValue : decoded;

        // Local variables so that the conditions become query parameters.
        var dataSourceId = filter.DataSourceId;
        var sourceEntityId = filter.SourceEntityId;
        var status = filter.Status;
        var from = filter.FromUtc;
        var to = filter.ToUtc;

        var rows = await Rows()
            .Where(r => r.Id < before)
            .Where(r => dataSourceId == null || r.DataSourceId == dataSourceId)
            .Where(r => sourceEntityId == null || r.SourceEntityId == sourceEntityId)
            .Where(r => status == null || r.Status == status)
            .Where(r => from == null || r.StartedAt >= from)
            .Where(r => to == null || r.StartedAt < to)
            .OrderByDescending(r => r.Id)
            .Take(page.Limit + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var items = rows.Take(page.Limit).Select(ToView).ToList();

        return new PagedResult<CollectionRunView>(
            items, rows.Count > page.Limit ? Cursor.Encode(items[^1].Id) : null, TotalCount: null);
    }

    /// <inheritdoc />
    public async Task<CollectionRunDetail?> FindAsync(long id, CancellationToken ct)
    {
        var row = await Rows().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        var coverage = await db.CollectionCoverages
            .AsNoTracking()
            .Where(c => c.CollectionRunId == id)
            .OrderBy(c => c.CoveredFrom)
            .Take(MaxCoverage + 1)
            .Select(c => new CollectionRunCoverage(c.CoveredFrom, c.CoveredTo))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new CollectionRunDetail(
            ToView(row),
            row.ErrorMessage,
            [.. coverage.Take(MaxCoverage).Select(c => new CollectionRunCoverage(Utc(c.CoveredFrom), Utc(c.CoveredTo)))],
            coverage.Count > MaxCoverage);
    }

    /// <inheritdoc />
    public async Task<PagedResult<CoverageEventView>> ListCoverageEventsAsync(
        CoverageEventFilter filter, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);

        var decoded = Cursor.Decode(page.Cursor);
        var before = decoded == 0 ? long.MaxValue : decoded;

        var dataSourceId = filter.DataSourceId;
        var sourceEntityId = filter.SourceEntityId;
        var status = filter.Status;
        var periodKey = filter.PeriodKey;

        var rows = await (
                from c in db.CollectionCoverages.AsNoTracking()
                join e in db.SourceEntities.AsNoTracking() on c.SourceEntityId equals e.Id
                join s in db.DataSources.AsNoTracking() on e.DataSourceId equals s.Id
                select new EventRow
                {
                    Id = c.Id,
                    SourceEntityId = c.SourceEntityId,
                    SourceEntityCode = e.Code,
                    SourceEntityName = e.DisplayName,
                    DataSourceId = e.DataSourceId,
                    DataSourceCode = s.Code,
                    PeriodKey = c.PeriodKey,
                    Status = c.Status,
                    Details = c.Details,
                    At = c.CoveredFrom,
                })

            // ⛔ Only rows with a status: ordinary coverage is not an event.
            .Where(r => r.Status != null)

            // ✎ Audit 31.10 (G4): the service point-deletion mark is not an event for a person.
            .Where(r => r.Status != Ecr.Domain.Entities.Integration.CollectionCoverage.PointsRemoved)
            .Where(r => r.Id < before)
            .Where(r => dataSourceId == null || r.DataSourceId == dataSourceId)
            .Where(r => sourceEntityId == null || r.SourceEntityId == sourceEntityId)
            .Where(r => status == null || r.Status == status)
            .Where(r => periodKey == null || r.PeriodKey == periodKey)
            .OrderByDescending(r => r.Id)
            .Take(page.Limit + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var kinds = await CoveragePeriodKinds
            .ReadAsync(db, rows.Take(page.Limit).Select(r => (r.SourceEntityId, r.PeriodKey)), ct)
            .ConfigureAwait(false);

        var items = rows
            .Take(page.Limit)
            .Select(r => new CoverageEventView(
                r.Id, r.SourceEntityId, r.SourceEntityCode, r.SourceEntityName, r.DataSourceCode,
                r.PeriodKey, r.Status!, r.Details, Utc(r.At))
            {
                PeriodKinds = r.PeriodKey is { } key && kinds.TryGetValue((r.SourceEntityId, key), out var found)
                    ? [.. found.Select(k => k.ToString())]
                    : [],
            })
            .ToList();

        return new PagedResult<CoverageEventView>(
            items, rows.Count > page.Limit ? Cursor.Encode(items[^1].Id) : null, TotalCount: null);
    }

    private IQueryable<Row> Rows()
        => from r in db.CollectionRuns.AsNoTracking()
           join e in db.SourceEntities.AsNoTracking() on r.SourceEntityId equals e.Id
           join s in db.DataSources.AsNoTracking() on e.DataSourceId equals s.Id
           select new Row
           {
               Id = r.Id,
               SourceEntityId = r.SourceEntityId,
               SourceEntityCode = e.Code,
               SourceEntityName = e.DisplayName,
               DataSourceId = e.DataSourceId,
               DataSourceCode = s.Code,
               RangeFrom = r.RangeFrom,
               RangeTo = r.RangeTo,
               StartedAt = r.StartedAt,
               FinishedAt = r.FinishedAt,
               Status = r.Status,
               PointsRetrieved = r.PointsRetrieved,
               IsCatchUp = r.IsCatchUp,
               ErrorMessage = r.ErrorMessage,
               TriggeredByUserId = r.TriggeredByUserId,
           };

    private static CollectionRunView ToView(Row r)
        => new(
            r.Id, r.SourceEntityId, r.SourceEntityCode, r.SourceEntityName, r.DataSourceId, r.DataSourceCode,
            Utc(r.RangeFrom), Utc(r.RangeTo), Utc(r.StartedAt), r.FinishedAt is { } f ? Utc(f) : null,
            r.FinishedAt is { } end ? (long)(end - r.StartedAt).TotalMilliseconds : null,
            r.Status, r.PointsRetrieved, r.IsCatchUp, !string.IsNullOrEmpty(r.ErrorMessage), r.TriggeredByUserId);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>Projection of a log row; a class, not an anonymous type, so that the filters come after <c>select</c>.</summary>
    private sealed class Row
    {
        public long Id { get; init; }
        public int SourceEntityId { get; init; }
        public string SourceEntityCode { get; init; } = null!;
        public string? SourceEntityName { get; init; }
        public int DataSourceId { get; init; }
        public string DataSourceCode { get; init; } = null!;
        public DateTime RangeFrom { get; init; }
        public DateTime RangeTo { get; init; }
        public DateTime StartedAt { get; init; }
        public DateTime? FinishedAt { get; init; }
        public string Status { get; init; } = null!;
        public int PointsRetrieved { get; init; }
        public bool IsCatchUp { get; init; }
        public string? ErrorMessage { get; init; }
        public int? TriggeredByUserId { get; init; }
    }

    /// <summary>Projection of a coverage log event, for the same reason as <see cref="Row"/>.</summary>
    private sealed class EventRow
    {
        public long Id { get; init; }
        public int SourceEntityId { get; init; }
        public string SourceEntityCode { get; init; } = null!;
        public string? SourceEntityName { get; init; }
        public int DataSourceId { get; init; }
        public string DataSourceCode { get; init; } = null!;
        public int? PeriodKey { get; init; }
        public string? Status { get; init; }
        public string? Details { get; init; }
        public DateTime At { get; init; }
    }
}
