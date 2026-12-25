using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// pi-binding-year: a number of PI that a year table keeps in another month than the one it is written from, checked once more before the
/// transaction ends.
/// </summary>
/// <remarks>
/// <para>
/// The write carries the version of the row of the month it is written from. A person who types over the same cell while another month is
/// open changes the row that KEEPS it and leaves that version alone. Every number typed over a bound cell leaves a mark, the same number too,
/// so the marks are read again: by then the transaction holds the rows it wrote, and a person who comes later meets their new version.
/// One gap stays: a second API process may keep the old list of bindings for the short time of its cache (D-603), so a number typed there
/// right after the cell was bound leaves no mark, and the next number of PI replaces it.
/// </para>
/// <para>
/// A number of the whole year is worked out by the jobs of all months. The later month wins: when it has stored its number meanwhile
/// (<c>ext.CellSourceValue</c>), the number of the older one is not written.
/// </para>
/// <para>
/// The refusal names ALL such tables at once and is not one of the application: the write path would blame one table of it and repeat the
/// transaction for each, or, when it has taken that table out already, give up the batch. <see cref="TakenException"/> goes through to the
/// writer, who repeats the batch without them.
/// </para>
/// <para>One command per transaction, whatever the number of documents; none for a write that has no such cell.</para>
/// </remarks>
internal sealed class OwnerCellsAtCommit : IDisposable
{
    private static readonly ConditionalWeakTable<EcrDbContext, OwnerCellsAtCommit> Active = new();

    private const string TakenSql = """
        SELECT c.N, CAST(CASE WHEN o.TableRowId IS NULL THEN 0 ELSE 1 END AS bit) AS Typed
          FROM OPENJSON(@cells)
               WITH (N int '$.n', DocumentId bigint '$.d', TableDefId int '$.t', PeriodKey int '$.p', RowKey nvarchar(100) '$.r',
                     ColumnDefId int '$.c', BindingId int '$.b', WindowStartUtc datetime2(3) '$.s') AS c
         INNER LOOP JOIN doc.TableInstance AS i
            ON i.PeriodKey = c.PeriodKey AND i.DocumentId = c.DocumentId AND i.TableDefId = c.TableDefId AND i.SheetCopyId IS NULL
         INNER LOOP JOIN doc.TableRow AS r
            ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = c.RowKey AND r.IsDeleted = 0
          LEFT LOOP JOIN doc.CellFormulaOverride AS o
            ON o.PeriodKey = r.PeriodKey AND o.TableRowId = r.Id AND o.ColumnDefId = c.ColumnDefId
          LEFT LOOP JOIN ext.CellSourceValue AS v
            ON v.TableInstanceId = i.Id AND v.PeriodKey = i.PeriodKey AND v.BindingId = c.BindingId AND v.WindowStartUtc > c.WindowStartUtc
         WHERE o.TableRowId IS NOT NULL OR v.BindingId IS NOT NULL;
        """;

    private readonly EcrDbContext _db;
    private readonly List<Cell> _cells;

    private OwnerCellsAtCommit(EcrDbContext db, List<Cell> cells) => (_db, _cells) = (db, cells);

    /// <summary>A cell of the write by the month that keeps it.</summary>
    /// <param name="WrittenFrom">Table instance of the month it is written from: the writer knows the table by it.</param>
    /// <param name="DocumentId">Document.</param>
    /// <param name="TableDefId">Table.</param>
    /// <param name="KeptIn">Month that keeps the cell.</param>
    /// <param name="RowKey">Row.</param>
    /// <param name="ColumnDefId">Column.</param>
    /// <param name="BindingId">Binding of a number of the whole year; <c>null</c> - not such a number.</param>
    /// <param name="WindowStartUtc">Start of the window that number was folded for.</param>
    public sealed record Cell(
        long WrittenFrom, long DocumentId, int TableDefId, int KeptIn, string RowKey, int ColumnDefId, int? BindingId, DateTime? WindowStartUtc);

    /// <summary>Until the result is disposed, every commit of the context looks at these cells first; <c>null</c> - there are none.</summary>
    /// <param name="db">Context of the write.</param>
    /// <param name="cells">The cells.</param>
    public static OwnerCellsAtCommit? Begin(EcrDbContext db, IEnumerable<Cell> cells)
    {
        List<Cell> asked = [.. cells];
        if (asked.Count == 0)
        {
            return null;
        }

        var check = new OwnerCellsAtCommit(db, asked);
        Active.AddOrUpdate(db, check);
        return check;
    }

    /// <summary>Before the last command of a transaction: refuses it when a cell was taken meanwhile.</summary>
    /// <param name="db">Context of the transaction.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="TakenException">Nothing is written: the writer repeats it without these tables and plans them anew.</exception>
    public static Task BeforeCommitAsync(EcrDbContext db, CancellationToken ct)
        => Active.TryGetValue(db, out var check) ? check.EnsureNotTakenAsync(ct) : Task.CompletedTask;

    /// <inheritdoc />
    public void Dispose() => Active.Remove(_db);

    private async Task EnsureNotTakenAsync(CancellationToken ct)
    {
        var json = new SqlParameter("@cells", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(_cells.Select((c, n) => new
            {
                n,
                d = c.DocumentId,
                t = c.TableDefId,
                p = c.KeptIn,
                r = c.RowKey,
                c = c.ColumnDefId,
                b = c.BindingId,
                s = c.WindowStartUtc?.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture),
            })),
        };
        var taken = await _db.Database.SqlQueryRaw<Taken>(TakenSql, json).ToListAsync(ct).ConfigureAwait(false);
        if (taken.Count > 0)
        {
            throw new TakenException([.. taken.Select(t => (_cells[t.N], t.Typed))]);
        }
    }

    /// <summary>Cells that were taken while the transaction ran.</summary>
    /// <param name="cells">The cells; <c>Typed</c> - a person holds it, otherwise a later month has stored its number of the year.</param>
    internal sealed class TakenException(IReadOnlyList<(Cell Cell, bool Typed)> cells)
        : Exception("Cells changed in the month that keeps them while they were being written.")
    {
        /// <summary>The cells.</summary>
        public IReadOnlyList<(Cell Cell, bool Typed)> Cells { get; } = cells;
    }

    /// <summary>A cell that is no longer the one the write has planned for.</summary>
    internal sealed class Taken
    {
        /// <summary>Number of the cell in the request.</summary>
        public int N { get; init; }

        /// <summary>A person holds it; otherwise a later month has stored its number of the year.</summary>
        public bool Typed { get; init; }
    }
}
