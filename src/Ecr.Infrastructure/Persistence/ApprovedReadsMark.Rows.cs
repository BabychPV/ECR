// src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Rows.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// Rows added or deleted since the approval in a table that the approved sheet reads: a sum or a count over the rows would be another one today,
/// and the journal of cells says nothing of it.
/// </content>
internal static partial class ApprovedReadsMark
{
    /// <summary>A table with other rows in a month than at a moment, and when the first of them changed.</summary>
    internal sealed record RowsChanged(DateTime Since, int PeriodKey, string TableCode, DateTime At);

    /// <summary>
    /// The months are counted from the index alone. Up to <see cref="WindowRows"/> records of a month are looked up and compared row by row: a row
    /// that was added and deleted again is no change. ⛔ Of a month with more records every table that has one is named, without a comparison: a
    /// mark too many, never a change that is not seen.
    /// </summary>
    private static readonly string RowsSql = $"""
        DECLARE @s TABLE (Since datetime2(7) NOT NULL PRIMARY KEY);
        INSERT INTO @s (Since) SELECT DISTINCT CAST(j.[value] AS datetime2(7)) FROM OPENJSON(@moments) AS j;

        DECLARE @m TABLE (PeriodKey int NOT NULL PRIMARY KEY, Records int NOT NULL);
        INSERT INTO @m (PeriodKey, Records)
        SELECT c.PeriodKey, COUNT(*)
          FROM aud.RowChange AS c
         WHERE c.DocumentId = @document AND c.ChangedAt > @since AND {RowOrigins("c")}
         GROUP BY c.PeriodKey
        OPTION (RECOMPILE);

        DECLARE @w TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL,
                          TableDefId int NOT NULL, Action tinyint NOT NULL, PRIMARY KEY (PeriodKey, TableRowId, ChangedAt, Id));
        INSERT INTO @w (PeriodKey, TableRowId, ChangedAt, Id, TableDefId, Action)
        SELECT x.PeriodKey, x.TableRowId, x.ChangedAt, x.Id, x.TableDefId, x.Action
          FROM @m AS m
         CROSS APPLY (SELECT TOP (@rows) k.ChangedAt, k.Id
                        FROM aud.RowChange AS k WITH (FORCESEEK, INDEX(IX_RowChange_Document))
                       WHERE k.DocumentId = @document AND k.PeriodKey = m.PeriodKey AND k.ChangedAt > @since AND {RowOrigins("k")}) AS c
          JOIN aud.RowChange AS x ON x.ChangedAt = c.ChangedAt AND x.Id = c.Id
         WHERE m.Records <= @rows AND x.TableRowId <> 0
        OPTION (RECOMPILE, LOOP JOIN);

        SELECT f.Since AS Since, f.PeriodKey AS PeriodKey, t.Code AS TableCode, MIN(f.At) AS At
          FROM (SELECT q.Since, q.PeriodKey, q.TableDefId, q.At
                  FROM (SELECT s.Since, w.PeriodKey, w.TableDefId, w.ChangedAt AS At, w.Action AS FirstAction,
                               ROW_NUMBER() OVER (PARTITION BY s.Since, w.PeriodKey, w.TableRowId ORDER BY w.ChangedAt, w.Id) AS R,
                               FIRST_VALUE(w.Action) OVER (PARTITION BY s.Since, w.PeriodKey, w.TableRowId
                                                           ORDER BY w.ChangedAt DESC, w.Id DESC) AS LastAction
                          FROM @s AS s
                          JOIN @w AS w ON w.ChangedAt > s.Since) AS q
                 -- The first record says what the row was, the last one what it is: deleted then and deleted now is a row that went.
                 WHERE q.R = 1 AND ((q.FirstAction = @deleted AND q.LastAction = @deleted)
                                    OR (q.FirstAction <> @deleted AND q.LastAction <> @deleted))
                UNION ALL
                SELECT s.Since, c.PeriodKey, c.TableDefId, c.ChangedAt
                  FROM @m AS m
                  JOIN aud.RowChange AS c ON c.DocumentId = @document AND c.PeriodKey = m.PeriodKey AND c.ChangedAt > @since
                  JOIN @s AS s ON c.ChangedAt > s.Since
                 WHERE m.Records > @rows AND {RowOrigins("c")}) AS f
          JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
         GROUP BY f.Since, f.PeriodKey, t.Code
        OPTION (RECOMPILE);
        """;

    /// <summary>
    /// Records of rows, not the entries "out of date" without a row. A migration writes both kinds under one name; those without a row are left
    /// out when the records are looked up.
    /// </summary>
    private static string RowOrigins(string alias)
        => $"{alias}.Origin NOT IN ({CellChangeOrigins.NotInputOriginsSql}, "
           + string.Join(", ", OutOfDateMarks.Origins.Where(o => o != CellChangeOrigins.VersionMigration).Select(o => $"N'{o}'")) + ")";

    private static Task<List<RowsChanged>> RowsAsync(EcrDbContext db, long documentId, List<Target> targets, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<RowsChanged>(
                RowsSql,
                new SqlParameter("@document", documentId),
                new SqlParameter("@moments", JsonSerializer.Serialize(targets.Select(t => t.Since).Distinct())),
                new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = targets.Min(t => t.Since) },
                new SqlParameter("@rows", WindowRows),
                new SqlParameter("@deleted", (byte)RowChangeAction.Deleted))
            .ToListAsync(ct);

    /// <summary>
    /// When the first row that the approved sheet may read was added or deleted; <c>null</c> - none. A changed row counts as a change of every column of
    /// its table, so the same rule as for a value says who reads it and from which months.
    /// </summary>
    /// <remarks>A table is known by its code: after a migration the journal still names the table of the version of before.</remarks>
    private static async Task<DateTime?> RowsReadAsync(
        EcrDbContext db, ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, Target target,
        List<RowsChanged> rows, Dictionary<(int Version, int Sheet, int Table), bool> known, CancellationToken ct)
    {
        DateTime? first = null;
        var year = target.PeriodKey / 100;
        foreach (var change in rows.Where(r => r.Since == target.Since && r.PeriodKey / 100 == year && !(r.At >= first)))
        {
            var table = version.Tables.Find(t => t.Code == change.TableCode);
            if (table is null || (change.PeriodKey == target.PeriodKey && table.SheetDefId == target.SheetDefId)
                || (change.PeriodKey > target.PeriodKey && !target.OtherMonths))
            {
                continue;
            }

            var key = (target.TemplateVersionId, target.SheetDefId, table.Id);
            if (!known.TryGetValue(key, out var reads))
            {
                known[key] = reads = await ReadsChangedAsync(
                        runtime, edges, version, target.SheetDefId, [.. version.Columns.Where(c => c.TableDefId == table.Id).Select(c => c.Id)], ct)
                    .ConfigureAwait(false);
            }

            if (reads && (change.PeriodKey <= target.PeriodKey || await ReadsRowsLaterAsync(table.Id, change.PeriodKey).ConfigureAwait(false)))
            {
                first = change.At;
            }
        }

        return first;

        async Task<bool> ReadsRowsLaterAsync(int tableDefId, int periodKey)
        {
            var month = new PeriodKey(periodKey).Sequence;
            version.Indexes ??= await IndexesAsync(db, [.. version.Bound.Select(b => b.MethodologyId).Distinct()], ct).ConfigureAwait(false);
            return await ReadsLaterAsync(
                    runtime, edges, version, target.SheetDefId, new PeriodKey(target.PeriodKey).Sequence,
                    [.. version.Columns.Where(c => c.TableDefId == tableDefId && c.IsMonthColumn && c.MonthNumber == month).Select(c => c.Id)], ct)
                .ConfigureAwait(false);
        }
    }
}
