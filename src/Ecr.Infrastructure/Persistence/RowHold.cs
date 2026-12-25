using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The rows a cell write takes before its first cell, in one order for every writer: period, then id. The statement goes in front
/// of the first command of the write, so it costs no command of its own.
/// </summary>
/// <remarks>
/// Why: an INSERT into <c>doc.CellValue</c> asks for its row (<c>FK_CellValue_Row</c>, a shared lock). A calculation that inserted
/// its cells first and got to the row afterwards closed a cycle with an edit, which holds the row and asks for the cells (HOLDLOCK
/// of the MERGE, also on the next key): error 1205 in the first calculation of a document.
/// <list type="bullet">
/// <item>A calculated write holds SHARED locks, and only on the rows of cells that do not exist yet: an update of a cell asks for no
/// row, so a repeated calculation takes none, and two calculations never wait for each other's rows.</item>
/// <item>An edit takes its rows by its own UPDATEs (claims, then touches). The list is needed only where these do not go
/// strictly upwards, that is claimed rows of one month and touched rows of an earlier one. Exclusive at once: an update lock
/// would let a calculation in between, and the conversion would close the cycle again.</item>
/// </list>
/// </remarks>
internal sealed class RowHold
{
    private readonly IReadOnlyList<(int Period, long RowId)> _rows;
    private readonly bool _exclusive;

    private RowHold(IReadOnlyList<(int Period, long RowId)> rows, bool exclusive)
    {
        _rows = rows;
        _exclusive = exclusive;
    }

    /// <summary>Whether the statement has gone out with a command.</summary>
    public bool Attached { get; private set; }

    /// <summary>What the write has to hold in advance; <c>null</c> - nothing, its own commands keep the order.</summary>
    /// <param name="sets">The sets of the write.</param>
    /// <param name="planned">Rows of the later writes of the same transaction.</param>
    /// <param name="plannedForEdit">The planned rows will be updated.</param>
    public static RowHold? For(
        IReadOnlyList<CellChangeSet> sets, IReadOnlyCollection<(int Period, long RowId)> planned, bool plannedForEdit)
    {
        // As the store takes them: all claims by period, then all touches by period.
        var updated = sets.SelectMany(s => s.ClaimedRows()).Order().Concat(sets.SelectMany(s => s.TouchedRows()).Order()).ToList();
        var inserted = sets.SelectMany(s => s.RowsOfInsertedCells()).ToHashSet();
        inserted.ExceptWith(updated);

        if (planned.Count == 0 && inserted.Count == 0 && Ascending(updated))
        {
            return null;
        }

        return new RowHold([.. inserted.Concat(updated).Concat(planned).Distinct().Order()], updated.Count > 0 || plannedForEdit);
    }

    /// <summary>Puts the statement in front of the command, once per write. Call it when the text of the command is complete.</summary>
    public void Attach(SqlCommand command)
    {
        if (Attached)
        {
            return;
        }

        Attached = true;
        LockOrder.Trace(() => $"hold {(_exclusive ? "X" : "S")} {string.Join(';', _rows.Select(r => $"{r.Period}/{r.RowId}"))}");

        // At most CellWriteChunkSize rows per statement: about 5,000 locks of one statement escalate to a lock of the whole table.
        // The sort decides the order of the locks; the estimate of one row keeps the join from prefetching, which could change it.
        var text = new StringBuilder("DECLARE @rowsHeld bigint;\n");
        var part = 0;
        foreach (var chunk in _rows.Chunk(NormalizedCellStore.CellWriteChunkSize))
        {
            var n = part.ToString(CultureInfo.InvariantCulture);
            text.Append(CultureInfo.InvariantCulture, $"""
                SELECT @rowsHeld = COUNT_BIG(*)
                  FROM (SELECT TOP (@holdCount{n}) j.p, j.r
                          FROM OPENJSON(@holdRows{n}) WITH (p int '$[0]', r bigint '$[1]') AS j
                         ORDER BY j.p, j.r) AS k
                 INNER LOOP JOIN doc.TableRow AS t
                       WITH ({(_exclusive ? "XLOCK" : "REPEATABLEREAD")}, ROWLOCK, FORCESEEK (PK_TableRow (PeriodKey, Id)))
                    ON t.PeriodKey = k.p AND t.Id = k.r
                OPTION (FORCE ORDER, MAXDOP 1, OPTIMIZE FOR (@holdCount{n} = 1));

                """);
            command.Parameters.Add($"@holdCount{n}", SqlDbType.Int).Value = chunk.Length;
            command.Parameters.Add($"@holdRows{n}", SqlDbType.NVarChar, -1).Value =
                JsonSerializer.Serialize(chunk.Select(r => new[] { r.Period, r.RowId }));
            part++;
        }

        command.CommandText = text.Append(command.CommandText).ToString();
    }

    private static bool Ascending(List<(int Period, long RowId)> rows)
    {
        for (var i = 1; i < rows.Count; i++)
        {
            if (rows[i - 1].CompareTo(rows[i]) >= 0)
            {
                return false;
            }
        }

        return true;
    }
}
