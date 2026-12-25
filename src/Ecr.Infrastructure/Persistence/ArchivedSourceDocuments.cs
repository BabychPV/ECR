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
    internal sealed record Instance(long Id, long DocumentId, int TableDefId, int PeriodKey, bool Monthly, DateTime ModifiedAt, DateTime DocumentModifiedAt);

    /// <summary>A row of such a table.</summary>
    internal sealed record Row(long Id, int PeriodKey, long TableInstanceId, string RowKey, DateTime ModifiedAt);

    /// <summary>A number in such a row.</summary>
    internal sealed record Cell(long TableRowId, int ColumnDefId, decimal Value);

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
                       i.ModifiedAt, d.ModifiedAt AS DocumentModifiedAt
                  FROM arc.TableInstance AS i
                  JOIN doc.Document AS d ON d.Id = i.DocumentId
                  JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.ExcludeFromSources = 0
                 WHERE i.SheetCopyId IS NULL AND i.PeriodKey BETWEEN {from} AND {to}
                   AND i.TableDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({JsonSerializer.Serialize(tableDefIds)}) AS j)
                   AND ({projectId} IS NULL OR d.ProjectId = {projectId})
                   AND (NOT EXISTS (SELECT 1 FROM doc.TableInstance AS l WHERE l.PeriodKey = i.PeriodKey AND l.DocumentId = i.DocumentId)
                        OR (SELECT TOP (1) r.Direction
                              FROM itg.ArchiveRun AS r
                             WHERE r.ProjectId = p.Id AND r.Status = N'Completed' AND r.FromPeriodKey <= i.PeriodKey AND r.ToPeriodKey >= i.PeriodKey
                             ORDER BY r.StartedAt DESC, r.Id DESC) = {Domain.Entities.Integration.ArchiveRun.ToArchive})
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

    private static string Keys(IEnumerable<Instance> instances) => JsonSerializer.Serialize(instances.Select(i => new[] { i.PeriodKey, i.Id }));
}
