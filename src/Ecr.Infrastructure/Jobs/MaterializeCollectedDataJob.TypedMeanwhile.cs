// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.TypedMeanwhile.cs
using System.Data;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Sources.CellBindings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Numbers that people typed right after their cell was bound, in an API process that did not know the binding yet.</summary>
public sealed partial class MaterializeCollectedDataJob
{
    /// <summary>
    /// How far around the moment of the binding the journal is looked at: the longest life of the list of bindings in another process
    /// (<see cref="Caching.CacheLifetimes.Revision"/>), a long request and the difference between the clocks of the servers.
    /// </summary>
    private static readonly TimeSpan BoundMeanwhile = TimeSpan.FromMinutes(10);

    /// <summary>A binding older than this has been folded many times: the look costs nothing then.</summary>
    private static readonly TimeSpan NewBinding = TimeSpan.FromDays(30);

    /// <summary>The bindings whose cells have a number of a person from around their beginning and no mark of a manual value.</summary>
    /// <remarks>A range of <c>PK_CellChange (ChangedAt, Id)</c> for each moment: cells bound together are read once.</remarks>
    internal const string TypedMeanwhileSql = $"""
        SELECT DISTINCT b.Id AS Value
          FROM (SELECT DISTINCT FromAt, ToAt
                  FROM OPENJSON(@bindings) WITH (FromAt datetime2(3) '$.f', ToAt datetime2(3) '$.u')) AS w
         INNER LOOP JOIN aud.CellChange AS e
            ON e.ChangedAt >= w.FromAt AND e.ChangedAt < w.ToAt
          JOIN OPENJSON(@bindings)
               WITH (Id int '$.b', ColumnDefId int '$.c', RowKey nvarchar(100) '$.r', FromAt datetime2(3) '$.f', ToAt datetime2(3) '$.u') AS b
            ON b.ColumnDefId = e.ColumnDefId AND b.RowKey = e.RowKey AND b.FromAt = w.FromAt AND b.ToAt = w.ToAt
         WHERE e.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND DATALENGTH(e.NewValue) > 0
           AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS o
                            WHERE o.PeriodKey = e.PeriodKey AND o.TableRowId = e.TableRowId AND o.ColumnDefId = e.ColumnDefId);
        """;

    /// <summary>
    /// Marks such numbers as manual, as the binding itself does with the numbers it finds: without the mark the fold would write over them
    /// without a word. A number that is not the last one of its cell any more gets no mark (<see cref="IFieldMapConversionStore"/> decides).
    /// </summary>
    private async Task KeepNumbersTypedMeanwhileAsync(List<BoundCell> cells, CancellationToken ct)
    {
        if (typedNumbers is null || clock?.UtcNow is not { } now)
        {
            return;
        }

        var recent = cells.Select(c => c.Binding).Where(b => b.CreatedAt > now - NewBinding).ToList();
        if (recent.Count == 0)
        {
            return;
        }

        var json = new SqlParameter("@bindings", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(recent.Select(b => new
            {
                b = b.Id,
                c = b.ColumnDefId,
                r = b.RowKey,
                f = At(b.CreatedAt - BoundMeanwhile),
                u = At(b.CreatedAt + BoundMeanwhile),
            })),
        };
        var typed = await db.Database.SqlQueryRaw<int>(TypedMeanwhileSql, json).ToListAsync(ct).ConfigureAwait(false);

        // The mark names the one who bound the cell, as at the binding.
        foreach (var own in recent.Where(b => typed.Contains(b.Id)).GroupBy(b => b.CreatedByUserId))
        {
            _ = await typedNumbers
                .KeepHumanCellsAsManualAsync(
                    [.. own.Select(b => new ConvertedCellTarget(b.Id, b.TableDefId, b.ColumnDefId, b.RowKey))],
                    CreateCellBindingsHandler.ManualReason, own.Key, now, ct)
                .ConfigureAwait(false);
        }

        static string At(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }
}
