// src/Ecr.Infrastructure/Persistence/ArchivedSourceDocuments.cs
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Source documents whose months lie in the archive: a project that reads another project or year gets the numbers it got before the year was
/// moved. Read-only on <c>arc.*</c>.
/// </summary>
internal static class ArchivedSourceDocuments
{
    /// <summary>A table of an original sheet of a source document in one archived month.</summary>
    /// <remarks>
    /// <c>ArchiveRunId</c> - the last completed move or return of the month: other numbers can get into the archive only through a later one.
    /// <c>HasSnapshot</c> - the archive holds the calculated numbers of the month too (<c>arc.CalcSnapshotPeriod</c>); without it they stayed live.
    /// </remarks>
    internal sealed record Instance(
        long Id, long DocumentId, int TableDefId, int PeriodKey, bool Monthly, DateTime ModifiedAt, DateTime DocumentModifiedAt,
        long? ArchiveRunId, bool HasSnapshot);

    /// <summary>A row of such a table.</summary>
    internal sealed record Row(long Id, int PeriodKey, long TableInstanceId, string RowKey, DateTime ModifiedAt);

    /// <summary>A number in such a row.</summary>
    internal sealed record Cell(long TableRowId, int ColumnDefId, decimal Value);

    /// <summary>A calculated number of a row of such a table.</summary>
    internal sealed record Result(long TableInstanceId, string RowKey, string OutputCode, decimal Value);

    /// <summary>The tables of the documents in the months that are the archive's; no project or no years means all of them.</summary>
    /// <remarks>
    /// A month may be on both sides: while a year is being given back its live part is incomplete, and a move that failed leaves an old copy in the
    /// archive. The last completed run of the project tells, as for the page of a table; a month without a live table needs no run.
    /// </remarks>
    public static async Task<List<Instance>> InstancesAsync(
        EcrDbContext db, IReadOnlyCollection<int> tableDefIds, int? projectId, (int From, int To)? years, CancellationToken ct)
    {
        var (from, to) = years is { } y ? (y.From * 100, (y.To * 100) + 99) : (0, int.MaxValue);
        var instances = await db.Database
            .SqlQuery<Instance>($"""
                SELECT i.Id, i.DocumentId, i.TableDefId, i.PeriodKey, CAST(CASE WHEN p.PeriodKind = {(byte)Domain.Enums.PeriodKind.Monthly} THEN 1 ELSE 0 END AS bit) AS Monthly,
                       i.ModifiedAt, d.ModifiedAt AS DocumentModifiedAt, moved.Id AS ArchiveRunId,
                       CAST(CASE WHEN EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS s WHERE s.PeriodKey = i.PeriodKey) THEN 1 ELSE 0 END AS bit) AS HasSnapshot
                  FROM arc.TableInstance AS i
                  JOIN doc.Document AS d ON d.Id = i.DocumentId
                  JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.ExcludeFromSources = 0
                 OUTER APPLY (SELECT TOP (1) r.Id, r.Direction
                                FROM itg.ArchiveRun AS r
                               WHERE r.ProjectId = p.Id AND r.Status = N'Completed' AND r.FromPeriodKey <= i.PeriodKey AND r.ToPeriodKey >= i.PeriodKey
                               ORDER BY r.StartedAt DESC, r.Id DESC) AS moved
                 WHERE i.SheetCopyId IS NULL AND i.PeriodKey BETWEEN {from} AND {to}
                   AND i.TableDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({JsonSerializer.Serialize(tableDefIds)}) AS j)
                   AND ({projectId} IS NULL OR d.ProjectId = {projectId})
                   AND (NOT EXISTS (SELECT 1 FROM doc.TableInstance AS l WHERE l.PeriodKey = i.PeriodKey AND l.DocumentId = i.DocumentId)
                        OR moved.Direction = {Domain.Entities.Integration.ArchiveRun.ToArchive})
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        return instances.ConvertAll(i => i with
        {
            ModifiedAt = DateTime.SpecifyKind(i.ModifiedAt, DateTimeKind.Utc),
            DocumentModifiedAt = DateTime.SpecifyKind(i.DocumentModifiedAt, DateTimeKind.Utc),
        });
    }

    /// <summary>The rows of the tables that are not deleted.</summary>
    public static async Task<List<Row>> RowsAsync(EcrDbContext db, IReadOnlyCollection<Instance> instances, CancellationToken ct)
        => (await db.Database
            .SqlQuery<Row>($"""
                SELECT r.Id, r.PeriodKey, r.TableInstanceId, r.RowKey, r.ModifiedAt
                  FROM OPENJSON({Keys(instances)}) WITH (PeriodKey int '$[0]', Id bigint '$[1]') AS k
                  JOIN arc.TableRow AS r ON r.PeriodKey = k.PeriodKey AND r.TableInstanceId = k.Id
                 WHERE r.IsDeleted = 0
                """)
            .ToListAsync(ct).ConfigureAwait(false))
            .ConvertAll(r => r with { ModifiedAt = DateTime.SpecifyKind(r.ModifiedAt, DateTimeKind.Utc) });

    /// <summary>The numbers of the columns in the rows of the tables.</summary>
    /// <remarks>
    /// The cells are scanned, as in the fill of an archived month: a seek by row with a lookup for each cell costs many times more, and the
    /// server sometimes chose it by itself.
    /// </remarks>
    public static Task<List<Cell>> CellsAsync(
        EcrDbContext db, IReadOnlyCollection<Instance> instances, IReadOnlyCollection<int> columnDefIds, CancellationToken ct)
        => db.Database
            .SqlQuery<Cell>($"""
                SELECT c.TableRowId, c.ColumnDefId, c.ValueNumeric AS Value
                  FROM (SELECT r.PeriodKey, r.Id
                          FROM OPENJSON({Keys(instances)}) WITH (PeriodKey int '$[0]', Id bigint '$[1]') AS k
                          JOIN arc.TableRow AS r ON r.PeriodKey = k.PeriodKey AND r.TableInstanceId = k.Id
                         WHERE r.IsDeleted = 0) AS r
                 INNER HASH JOIN arc.CellValue AS c WITH (INDEX (1)) ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                 WHERE c.ColumnDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({JsonSerializer.Serialize(columnDefIds)}) AS j)
                   AND c.PeriodKey BETWEEN {instances.Min(i => i.PeriodKey)} AND {instances.Max(i => i.PeriodKey)}
                   AND c.ValueNumeric IS NOT NULL AND c.IsEmpty = 0
                """)
            .ToListAsync(ct);

    /// <summary>
    /// The calculated numbers of the tables from the archive's copy, for months that have one (<see cref="Instance.HasSnapshot"/>): the move deletes
    /// them from the live results. The run of a month is chosen by the rule of the live ones, the order is that of the live read.
    /// </summary>
    /// <remarks>One statement for the runs and one for the numbers, however many documents (a year of a source is one) and months there are.</remarks>
    public static async Task<List<Result>> ResultsAsync(EcrDbContext db, IReadOnlyCollection<Instance> instances, CancellationToken ct)
    {
        var months = instances.Select(i => new[] { i.PeriodKey, i.DocumentId }).DistinctBy(m => (m[0], m[1])).ToList();
        var ofMonths = (await db.Database
            .SqlQuery<MonthRun>($"""
                SELECT k.PeriodKey, k.DocumentId, sr.Id AS RunId, sr.DocumentId AS RunDocumentId
                  FROM OPENJSON({JsonSerializer.Serialize(months)}) WITH (PeriodKey int '$[0]', DocumentId bigint '$[1]') AS k
                  JOIN doc.Document AS d ON d.Id = k.DocumentId
                  JOIN arc.CalcSnapshotRun AS sr ON sr.PeriodKey = k.PeriodKey AND sr.ProjectId = d.ProjectId
                 WHERE sr.Status = N'Current' AND (sr.DocumentId = k.DocumentId OR sr.DocumentId IS NULL)
                """)
            .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(r => (r.PeriodKey, r.DocumentId));
        var runs = ofMonths.SelectMany(month => CurrentRunSelection
                .Effective([.. month.Select(r => new CurrentRunRow(r.RunId, r.RunDocumentId, r.PeriodKey, null))], month.Key.DocumentId, month.Key.PeriodKey)
                .Select(r => new[] { month.Key.PeriodKey, month.Key.DocumentId, r.Id }))
            .ToList();
        return runs.Count == 0
            ? []
            : await db.Database
                .SqlQuery<Result>($"""
                    SELECT r.TableInstanceId, r.SourceRowKey AS RowKey, r.OutputCode, r.Value
                      FROM OPENJSON({JsonSerializer.Serialize(runs)}) WITH (PeriodKey int '$[0]', DocumentId bigint '$[1]', RunId bigint '$[2]') AS k
                      JOIN arc.CalculationResult AS r ON r.PeriodKey = k.PeriodKey AND r.DocumentId = k.DocumentId AND r.CalculationRunId = k.RunId
                     WHERE r.PeriodKey BETWEEN {instances.Min(i => i.PeriodKey)} AND {instances.Max(i => i.PeriodKey)}
                       AND r.TableInstanceId IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON({JsonSerializer.Serialize(instances.Select(i => i.Id))}) AS j)
                       AND r.SourceRowKey IS NOT NULL
                     ORDER BY r.PeriodKey, r.SourceRowKey, r.OutputCode, r.TableInstanceId, r.SubstanceEntryId
                    """)
                .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A run of the snapshot that may be the current one of the month of the document: its own or one of the whole project.</summary>
    private sealed record MonthRun(int PeriodKey, long DocumentId, long RunId, long? RunDocumentId);

    private static string Keys(IEnumerable<Instance> instances) => JsonSerializer.Serialize(instances.Select(i => new[] { i.PeriodKey, i.Id }));
}
