using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICellStyleStore"/> over <see cref="EcrDbContext"/>.</summary>
public sealed class CellStyleStore(EcrDbContext db) : ICellStyleStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<CellStyle>> ReadInstanceAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var key = periodKey.Value;

        // ⚠ Equality by PeriodKey on BOTH tables is partition elimination (as in NormalizedCellStore).
        return await db.CellStyles.AsNoTracking()
            .Where(s => s.PeriodKeyValue == key
                        && db.TableRows.Any(r => r.PeriodKeyValue == key
                                                 && r.Id == s.TableRowId
                                                 && r.TableInstanceId == tableInstanceId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>One plan for a page of any size: the ids are one JSON parameter, each a seek on <c>PK_CellStyle</c>.</remarks>
    public async Task<IReadOnlyList<CellStyle>> ReadRowsAsync(
        PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        if (rowIds.Count == 0)
        {
            return [];
        }

        var ids = System.Text.Json.JsonSerializer.Serialize(rowIds);
        return await db.CellStyles
            .FromSql($"""
                SELECT s.*
                  FROM OPENJSON({ids}) WITH (Id bigint '$') AS j
                 INNER LOOP JOIN doc.CellStyle AS s WITH (FORCESEEK (PK_CellStyle (PeriodKey, TableRowId)))
                    ON s.PeriodKey = {periodKey.Value} AND s.TableRowId = j.Id
                """)
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellStyle>>> ReadInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        var result = new Dictionary<long, IReadOnlyList<CellStyle>>();
        if (tableInstanceIds.Count == 0)
        {
            return result;
        }

        var key = periodKey.Value;
        var ids = tableInstanceIds.ToList();

        var pairs = await db.CellStyles.AsNoTracking()
            .Join(
                db.TableRows.Where(r => r.PeriodKeyValue == key && ids.Contains(r.TableInstanceId)),
                s => new { s.PeriodKeyValue, s.TableRowId },
                r => new { r.PeriodKeyValue, TableRowId = r.Id },
                (s, r) => new { r.TableInstanceId, Style = s })
            .Where(p => p.Style.PeriodKeyValue == key)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var group in pairs.GroupBy(p => p.TableInstanceId))
        {
            result[group.Key] = [.. group.Select(p => p.Style)];
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellStyle>> LoadForUpdateAsync(
        PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);

        if (rowIds.Count == 0)
        {
            return [];
        }

        var key = periodKey.Value;
        var result = new List<CellStyle>();

        // ⚠ Chunks of 1000: EF expands the collection into separate parameters here (one per element), and the SQL Server limit is
        // 2100 parameters per query; 2000 rows plus the period key would fit only with a margin of 99.
        foreach (var chunk in rowIds.Distinct().Chunk(1000))
        {
            var ids = chunk.ToList();
            result.AddRange(await db.CellStyles
                .Where(s => s.PeriodKeyValue == key && ids.Contains(s.TableRowId))
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        return result;
    }

    /// <inheritdoc />
    public void Add(CellStyle style) => db.CellStyles.Add(style);

    /// <inheritdoc />
    public void Remove(CellStyle style) => db.CellStyles.Remove(style);
}
