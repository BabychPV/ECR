using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Rows and tables of documents that are sought one by one, for a question that starts from something else: a registry entry or a segment.</summary>
/// <remarks>
/// ⛔ While the server took <c>doc.TableRow</c> for a small table, or did not know a new month yet, it went through the live rows of ALL documents instead, looked
/// for a cell of each, two pages a row, and kept that plan. A hint on the cells does not forbid it, as that search uses the index by entry too. A row that
/// has to be sought by every column of a key needs its cell, or its table, before it. The price: a cell costs three to five pages more, also where an entry
/// has tens of thousands of them and one reading of the month would be fewer pages (20 000 cells with their projects: 101 000 pages instead of 500, 0.2 s of processor instead of 0.06).
/// Its cells kept first by TOP alone, without the hint, do not hold: with the table said to be small, 5 cells beside 40 000 rows of others were 443 000 pages.
/// </remarks>
internal static class SoughtRows
{
    /// <summary><c>doc.TableRow</c>, each row by its id: from its cell.</summary>
    /// <param name="db">Context.</param>
    public static IQueryable<TableRow> ById(EcrDbContext db)
        => db.TableRows.FromSqlRaw("SELECT x.* FROM doc.TableRow AS x WITH (FORCESEEK (PK_TableRow (PeriodKey, Id)))").AsNoTracking();

    /// <summary><c>doc.TableRow</c>, each row by its table and its key.</summary>
    /// <param name="db">Context.</param>
    public static IQueryable<TableRow> ByRowKey(EcrDbContext db)
        => db.TableRows.FromSqlRaw(
            "SELECT x.* FROM doc.TableRow AS x WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))").AsNoTracking();

    /// <summary><c>doc.TableInstance</c>, each by its id: from its row.</summary>
    /// <param name="db">Context.</param>
    public static IQueryable<TableInstance> TablesById(EcrDbContext db)
        => db.TableInstances.FromSqlRaw("SELECT y.* FROM doc.TableInstance AS y WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id)))").AsNoTracking();
}
