// src/Ecr.Infrastructure/Persistence/SourceFormulaTables.cs
using System.Text.Json;
using Ecr.Application.Common;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Which tables of a source have formulas. A formula write leaves the row versions alone, so only for these tables the source state
/// carries the versions of the table instances (<see cref="DocumentSourceIssues"/>).
/// </summary>
/// <remarks>
/// <c>cfg.FormulaDef</c> has no index by table: asked inside the state's statement it was read 72 times (589,000 pages on a copy of
/// live). So the answer is kept per table. The formulas of a published or deprecated version cannot change any more
/// (<c>TR_FormulaDef_Immutable</c>), so its answer is final; a table of a draft version is asked again each time, and only if one of the
/// documents really has it - a draft that no document uses costs a few seeks and no scan. The version's state is read before the formulas. A table
/// keeps its sheet, and a sheet its version: no code moves them; a removed table is not in the list that is asked about.
/// </remarks>
internal static class SourceFormulaTables
{
    /// <summary>Tables kept; far above the source tables of an installation. Above it the oldest answers are asked again.</summary>
    private const int MaxKnown = 4096;

    private static readonly BoundedCache<(string Database, int TableDefId), bool> Known = new(MaxKnown);

    /// <summary>
    /// The tables whose formulas matter: of a frozen version, or of a draft one that a document really has. Seeks only.
    /// </summary>
    internal const string AskedSql =
        """
        SELECT td.Id, CAST(CASE WHEN v.Status IN (1, 2) THEN 1 ELSE 0 END AS bit) AS Frozen
          FROM OPENJSON(@ids) WITH (Id int '$') AS u
         INNER LOOP JOIN cfg.TableDef AS td ON td.Id = u.Id
         INNER LOOP JOIN cfg.SheetDef AS s ON s.Id = td.SheetDefId
         INNER LOOP JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
         WHERE v.Status IN (1, 2)
            OR EXISTS (SELECT 1 FROM OPENJSON(@src) WITH (D bigint '$.d', P int '$.p') AS j
                         JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                              ON i.PeriodKey = j.P AND i.DocumentId = j.D AND i.TableDefId = td.Id)
        """;

    /// <summary>Which of the tables have a formula: one scan, there is no index by table.</summary>
    internal const string FormulasSql =
        """
        SELECT DISTINCT f.TableDefId AS Value
          FROM cfg.FormulaDef AS f
         INNER HASH JOIN (SELECT j.Id FROM OPENJSON(@ids) WITH (Id int '$') AS j) AS t ON t.Id = f.TableDefId
         WHERE f.IsDeleted = 0
        """;

    /// <summary>Those of the tables that have formulas and belong to a version the documents may stand on.</summary>
    /// <param name="db">Context.</param>
    /// <param name="tableIds">Tables.</param>
    /// <param name="documentPeriods">The asked (document, period) pairs as JSON (<c>d</c>, <c>p</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlySet<int>> OfAsync(
        EcrDbContext db, IReadOnlyCollection<int> tableIds, string documentPeriods, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var database = $"{connection.DataSource}|{connection.Database}";
        var found = new HashSet<int>();
        var unknown = new List<int>();
        foreach (var id in tableIds.Distinct())
        {
            if (!Known.TryGetValue((database, id), out var hasFormulas))
            {
                unknown.Add(id);
            }
            else if (hasFormulas)
            {
                found.Add(id);
            }
        }

        if (unknown.Count == 0)
        {
            return found;
        }

        static Microsoft.Data.SqlClient.SqlParameter Ids(IEnumerable<int> ids) => new("@ids", JsonSerializer.Serialize(ids.Order()));
        var asked = await db.Database
            .SqlQueryRaw<AskedRow>(AskedSql, Ids(unknown), new Microsoft.Data.SqlClient.SqlParameter("@src", documentPeriods))
            .ToListAsync(ct).ConfigureAwait(false);
        if (asked.Count == 0)
        {
            return found;
        }

        var withFormulas = (await db.Database
                .SqlQueryRaw<int>(FormulasSql, Ids(asked.Select(a => a.Id)))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        found.UnionWith(withFormulas);

        // A version published by a transaction that is still open can be rolled back and edited again.
        if (db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null)
        {
            foreach (var row in asked.Where(a => a.Frozen))
            {
                Known.Set((database, row.Id), withFormulas.Contains(row.Id));
            }
        }

        return found;
    }

    private sealed record AskedRow(int Id, bool Frozen);
}
