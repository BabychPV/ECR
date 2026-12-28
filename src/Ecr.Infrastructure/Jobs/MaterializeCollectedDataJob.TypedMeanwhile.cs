// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.TypedMeanwhile.cs
using System.Data;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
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

    /// <summary>
    /// Whether a save that began before the binding was known everywhere may still end after this fold has looked for typed numbers. The writer then
    /// asks the journal itself, after it has read the versions of the rows.
    /// </summary>
    private static bool IsJustBound(CellSourceBinding binding, DateTime foldStartedAt) => binding.CreatedAt > foldStartedAt - BoundMeanwhile;

    /// <summary>
    /// The bindings whose cells have a number of a person from around their beginning and no mark of a manual value, in the months and the project
    /// of the fold. A number that something else has followed, for instance the return to the source, is not that of the cell any more.
    /// </summary>
    /// <remarks>
    /// A range of <c>PK_CellChange (ChangedAt, Id)</c> for each moment: cells bound together are read once; then one seek of
    /// <c>IX_CellChange_Cell</c> for each such number.
    /// ⛔ The marks (<c>doc.CellFormulaOverride</c>) are sought by the whole key of the cell: left to choose, the server went through all marks of the month for
    /// each cell while they were few. The name of the index alone is not enough: it then seeks the partition only.
    /// </remarks>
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
           AND e.PeriodKey BETWEEN @from AND @to
           AND EXISTS (SELECT 1 FROM doc.Document AS d WHERE d.Id = e.DocumentId AND d.ProjectId = @project)
           AND NOT EXISTS (SELECT 1 FROM aud.CellChange AS later
                            WHERE later.DocumentId = e.DocumentId AND later.TableRowId = e.TableRowId AND later.ColumnDefId = e.ColumnDefId
                              AND later.Id > e.Id
                              AND (later.Origin NOT IN ({CellChangeOrigins.HumanOriginsSql}) OR later.NewValue IS NULL OR DATALENGTH(later.NewValue) = 0))
           AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS o WITH (FORCESEEK (PK_CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId)))
                            WHERE o.PeriodKey = e.PeriodKey AND o.TableRowId = e.TableRowId AND o.ColumnDefId = e.ColumnDefId);
        """;

    /// <summary>
    /// Marks such numbers as manual, as the binding itself does with the numbers it finds: without the mark the fold would write over them
    /// without a word. A number that is not the last one of its cell any more gets no mark (<see cref="IFieldMapConversionStore"/> decides).
    /// </summary>
    private async Task KeepNumbersTypedMeanwhileAsync(int projectId, List<BindingWindow> windows, CancellationToken ct)
    {
        if (typedNumbers is null || clock?.UtcNow is not { } now)
        {
            return;
        }

        var recent = windows.Select(w => w.Cell.Binding).Where(b => b.CreatedAt > now - NewBinding).DistinctBy(b => b.Id).ToList();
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

        // The months this fold writes: its own, and a neighbour whose window it touches.
        var from = windows.Min(w => Math.Min(w.Kept, w.Through.Key));
        var to = windows.Max(w => Math.Max(w.Kept, w.Through.Key));
        var typed = await db.Database
            .SqlQueryRaw<int>(
                TypedMeanwhileSql,
                json,
                new SqlParameter("@project", SqlDbType.Int) { Value = projectId },
                new SqlParameter("@from", SqlDbType.Int) { Value = from },
                new SqlParameter("@to", SqlDbType.Int) { Value = to })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (typed.Count > 0)
        {
            await typedNumbers
                .KeepHumanCellsOfFoldAsync(
                    [.. recent.Where(b => typed.Contains(b.Id)).Select(b => new ConvertedCellTarget(b.Id, b.TableDefId, b.ColumnDefId, b.RowKey))],
                    projectId, from, to, now, ct)
                .ConfigureAwait(false);
        }

        static string At(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }
}
