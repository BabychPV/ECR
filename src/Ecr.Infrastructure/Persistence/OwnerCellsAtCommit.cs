using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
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
/// A second API process may keep the old list of bindings for the short time of its cache (D-603), so a number typed there right after the
/// cell was bound leaves no mark: the next fold sets it from the journal before it writes (<c>MaterializeCollectedDataJob</c>), and while
/// the binding is that new the journal is asked here too.
/// </para>
/// <para>
/// F109: a mapped cell has no mark, the journal says who holds it. The entry of a person is newer than the one the plan has seen when its number
/// (<c>Id</c>) is higher; its time only limits how far back the look goes. An entry that empties the cell takes nothing: the source fills it.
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

    /// <summary>The cells of a write that were taken meanwhile.</summary>
    internal const string TakenSql = $"""
        SELECT c.N, CAST(CASE WHEN o.TableRowId IS NULL AND typed.Id IS NULL THEN 0 ELSE 1 END AS bit) AS Typed
          FROM OPENJSON(@cells)
               WITH (N int '$.n', DocumentId bigint '$.d', TableDefId int '$.t', PeriodKey int '$.p', RowKey nvarchar(100) '$.r',
                     ColumnDefId int '$.c', BindingId int '$.b', WindowStartUtc datetime2(3) '$.s', SeenEntryId bigint '$.e',
                     Marked bit '$.m') AS c
         INNER LOOP JOIN doc.TableInstance AS i
            ON i.PeriodKey = c.PeriodKey AND i.DocumentId = c.DocumentId AND i.TableDefId = c.TableDefId AND i.SheetCopyId IS NULL
         INNER LOOP JOIN doc.TableRow AS r
            ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = c.RowKey AND r.IsDeleted = 0
          LEFT LOOP JOIN doc.CellFormulaOverride AS o
            ON o.PeriodKey = r.PeriodKey AND o.TableRowId = r.Id AND o.ColumnDefId = c.ColumnDefId AND c.Marked = 1
          LEFT LOOP JOIN ext.CellSourceValue AS v
            ON v.TableInstanceId = i.Id AND v.PeriodKey = i.PeriodKey AND v.BindingId = c.BindingId AND v.WindowStartUtc > c.WindowStartUtc
         OUTER APPLY (SELECT TOP (1) e.Id, e.NewValue
                        FROM aud.CellChange AS e
                       WHERE c.SeenEntryId IS NOT NULL AND e.DocumentId = c.DocumentId AND e.TableRowId = r.Id
                         AND e.ColumnDefId = c.ColumnDefId AND e.ChangedAt > DATEADD(second, -@back, SYSUTCDATETIME())
                         AND e.PeriodKey = r.PeriodKey AND e.Id > c.SeenEntryId AND e.Origin IN ({CellChangeOrigins.HumanOriginsSql})
                       ORDER BY e.Id DESC) AS newest
         OUTER APPLY (SELECT newest.Id WHERE DATALENGTH(newest.NewValue) > 0) AS typed
         WHERE o.TableRowId IS NOT NULL OR v.BindingId IS NOT NULL OR typed.Id IS NOT NULL;
        """;

    /// <summary>
    /// How far back the look at the journal goes beyond the plan: the difference between the clocks of the servers. An entry that is older was there for the
    /// plan to see.
    /// </summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(60);

    private readonly EcrDbContext _db;
    private readonly List<Cell> _cells;
    private readonly Func<TimeSpan> _sincePlan;

    private OwnerCellsAtCommit(EcrDbContext db, List<Cell> cells, Func<TimeSpan> sincePlan) => (_db, _cells, _sincePlan) = (db, cells, sincePlan);

    /// <summary>A cell of the write by the month that keeps it.</summary>
    /// <param name="WrittenFrom">Table instance of the month it is written from: the writer knows the table by it.</param>
    /// <param name="DocumentId">Document.</param>
    /// <param name="TableDefId">Table.</param>
    /// <param name="KeptIn">Month that keeps the cell.</param>
    /// <param name="RowKey">Row.</param>
    /// <param name="ColumnDefId">Column.</param>
    /// <param name="BindingId">Binding of a number of the whole year; <c>null</c> - not such a number.</param>
    /// <param name="WindowStartUtc">Start of the window that number was folded for.</param>
    /// <param name="SeenEntryId">A mapped cell: the newest entry of a person in the journal the plan has seen, 0 - none. <c>null</c> - a bound cell.</param>
    /// <param name="Marked">A bound cell: a mark says that a person holds it. One bound a moment ago has both.</param>
    public sealed record Cell(
        long WrittenFrom, long DocumentId, int TableDefId, int KeptIn, string RowKey, int ColumnDefId, int? BindingId, DateTime? WindowStartUtc,
        long? SeenEntryId = null, bool Marked = true);

    /// <summary>Until the result is disposed, every commit of the context looks at these cells first; <c>null</c> - there are none.</summary>
    /// <param name="db">Context of the write.</param>
    /// <param name="cells">The cells.</param>
    /// <param name="sincePlan">The time since the plan began to read the journal, however long the write has waited.</param>
    public static OwnerCellsAtCommit? Begin(EcrDbContext db, IEnumerable<Cell> cells, Func<TimeSpan> sincePlan)
    {
        List<Cell> asked = [.. cells];
        if (asked.Count == 0)
        {
            return null;
        }

        var check = new OwnerCellsAtCommit(db, asked, sincePlan);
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
                e = c.SeenEntryId,
                m = c.Marked ? 1 : 0,
                s = c.WindowStartUtc?.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture),
            })),
        };
        var back = new SqlParameter("@back", SqlDbType.Int) { Value = (int)Math.Ceiling((ClockTolerance + _sincePlan()).TotalSeconds) };
        var taken = await _db.Database.SqlQueryRaw<Taken>(TakenSql, json, back).ToListAsync(ct).ConfigureAwait(false);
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
