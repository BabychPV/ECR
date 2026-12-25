// src/Ecr.Infrastructure/Persistence/ApprovedBindingReads.cs
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>What the approvals of a document hold for the tables of its sheets (R4).</summary>
internal static class ApprovedBindingReads
{
    /// <summary>One table of an approved sheet month with the bindings of the approval.</summary>
    internal sealed record Held(int PeriodKey, long? SheetCopyId, int TableDefId, IReadOnlyList<ApprovedSetItem> Items);

    /// <summary>What the approved months of a year hold for the columns of the whole year of one table.</summary>
    /// <param name="Year">Year.</param>
    /// <param name="TableDefId">Table.</param>
    /// <param name="ColumnDefIds">The columns they decide, also those they hold with nothing.</param>
    /// <param name="Items">Held bindings.</param>
    internal sealed record HeldYear(int Year, int TableDefId, IReadOnlySet<int> ColumnDefIds, IReadOnlyList<ApprovedSetItem> Items);

    /// <summary>A binding of a column of the whole year in one table instance of the first month.</summary>
    /// <param name="TableInstanceId">Table instance.</param>
    /// <param name="TableDefId">Its table.</param>
    /// <param name="ColumnDefId">Column without a month.</param>
    /// <param name="MethodologyId">Methodology; 0 - the approved month holds the column with nothing.</param>
    /// <param name="OutputCode">Output.</param>
    /// <param name="MatchJson">Condition for the row.</param>
    /// <param name="Held">An approved month holds it (<c>cfg.v_YearResultBinding</c>); otherwise it is a present one.</param>
    /// <param name="Used">The output is bound to another column of the table now; for a held one also to the same column.</param>
    internal sealed record YearLine(
        long TableInstanceId, int TableDefId, int ColumnDefId, int MethodologyId, string OutputCode, string MatchJson, bool Held, bool Used);

    /// <summary>
    /// A live binding (<c>SetId</c> null), a table of an approved sheet month (<c>SetId</c> given, the binding columns empty) or a binding
    /// held for the whole year (<c>SetId</c> 0, <c>PeriodKey</c> is the year, <c>BindingId</c> 0 - held with nothing).
    /// </summary>
    private sealed record Line(
        int PeriodKey, long? SheetCopyId, int? SetId, int BindingId, int TableDefId, int ColumnDefId, int MethodologyId,
        string OutputCode, string MatchJson);

    /// <remarks>
    /// Present bindings and approvals in ONE command: a read of a month costs as many commands as before. A version without approval
    /// may still have approvals from the time before; they mean nothing there.
    /// </remarks>
    private const string Sql = """
        SELECT 0 AS PeriodKey, CAST(NULL AS bigint) AS SheetCopyId, CAST(NULL AS int) AS SetId, b.Id AS BindingId, b.TableDefId,
               b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson
        FROM   cfg.CalculationBinding AS b
        WHERE  @present = 1 AND b.IsActive = 1
          AND  b.TableDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@tables) AS j)
        UNION ALL
        SELECT a.PeriodKey, a.SheetCopyId, a.ApprovedBindingSetId, 0, t.Id, 0, 0, N'', N''
        FROM   wf.ApprovalState AS a
        JOIN   cfg.SheetDef AS s ON s.Id = a.SheetDefId
        JOIN   cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.WorkflowMode = 0
        JOIN   cfg.TableDef AS t ON t.SheetDefId = a.SheetDefId
        WHERE  a.DocumentId = @documentId AND a.Status = 2 AND a.ApprovedBindingSetId IS NOT NULL
          AND  a.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)
          AND  t.Id IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@tables) AS j)
        UNION ALL
        SELECT h.Yr, NULL, 0, ISNULL(h.BindingId, 0), h.TableDefId, h.ColumnDefId, ISNULL(h.MethodologyId, 0), ISNULL(h.OutputCode, N''),
               ISNULL(h.MatchJson, N'')
        FROM   cfg.v_YearResultBinding AS h
        WHERE  h.DocumentId = @documentId
          AND  h.Yr IN (SELECT CAST(j.[value] AS int) / 100 FROM OPENJSON(@periods) AS j)
          AND  h.TableDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@tables) AS j)
        """;

    private const string YearSql = """
        SELECT i.Id AS TableInstanceId, i.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson, CAST(0 AS bit) AS Held,
               CAST(CASE WHEN EXISTS (SELECT 1 FROM cfg.CalculationBinding AS o
                                      WHERE o.TableDefId = b.TableDefId AND o.IsActive = 1 AND o.ColumnDefId <> b.ColumnDefId
                                        AND o.MethodologyId = b.MethodologyId AND o.OutputCode = b.OutputCode) THEN 1 ELSE 0 END AS bit) AS Used
        FROM   doc.TableInstance AS i
        JOIN   cfg.CalculationBinding AS b ON b.TableDefId = i.TableDefId AND b.IsActive = 1
        WHERE  i.PeriodKey = @period AND i.DocumentId = @documentId AND i.SheetCopyId IS NULL
          AND  b.ColumnDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@columns) AS j)
        UNION ALL
        SELECT i.Id, h.TableDefId, h.ColumnDefId, ISNULL(h.MethodologyId, 0), ISNULL(h.OutputCode, N''), ISNULL(h.MatchJson, N''), CAST(1 AS bit),
               CAST(CASE WHEN EXISTS (SELECT 1 FROM cfg.CalculationBinding AS o
                                      WHERE o.TableDefId = h.TableDefId AND o.IsActive = 1
                                        AND o.MethodologyId = h.MethodologyId AND o.OutputCode = h.OutputCode) THEN 1 ELSE 0 END AS bit)
        FROM   cfg.v_YearResultBinding AS h
        JOIN   doc.TableInstance AS i
          ON   i.PeriodKey = @period AND i.DocumentId = @documentId AND i.SheetCopyId IS NULL AND i.TableDefId = h.TableDefId
        WHERE  h.DocumentId = @documentId AND h.Yr = @period / 100
          AND  h.ColumnDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@columns) AS j)
        """;

    /// <summary>Present and held bindings of the columns of the whole year, for the calculation of the first month; one command.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">First month of the year.</param>
    /// <param name="columnDefIds">Columns without a month.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<List<YearLine>> OfYearColumnsAsync(
        EcrDbContext db, long documentId, int period, IReadOnlyCollection<int> columnDefIds, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<YearLine>(
                YearSql,
                new SqlParameter("@documentId", documentId),
                new SqlParameter("@period", period),
                new SqlParameter("@columns", JsonSerializer.Serialize(columnDefIds)))
            .ToListAsync(ct);

    /// <summary>Present bindings of the tables and what the approvals of the months hold.</summary>
    /// <param name="db">Context.</param>
    /// <param name="cache">Sets already read by this process; <c>null</c> - none.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="present">Whether the present bindings are wanted.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<(IReadOnlyList<ApprovedSetItem> Present, IReadOnlyList<Held> Approved, IReadOnlyList<HeldYear> OfYear)> ReadAsync(
        EcrDbContext db, ApprovedBindingSetCache? cache, long documentId, IReadOnlyCollection<int> periodKeys,
        IReadOnlyCollection<int> tableDefIds, bool present, CancellationToken ct)
    {
        var lines = await db.Database
            .SqlQueryRaw<Line>(
                Sql,
                new SqlParameter("@present", present),
                new SqlParameter("@documentId", documentId),
                new SqlParameter("@periods", JsonSerializer.Serialize(periodKeys.Distinct().Order())),
                new SqlParameter("@tables", JsonSerializer.Serialize(tableDefIds.Distinct().Order())))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var held = lines.Where(l => l.SetId is > 0).ToList();
        var sets = await SetsAsync(db, cache, [.. held.Select(l => l.SetId!.Value).Distinct()], ct).ConfigureAwait(false);

        return (
            [.. lines.Where(l => l.SetId is null).OrderBy(l => l.BindingId).Select(Item)],
            [.. held.Select(l => new Held(
                l.PeriodKey, l.SheetCopyId, l.TableDefId, [.. sets[l.SetId!.Value].Where(i => i.TableDefId == l.TableDefId)]))],
            [.. lines.Where(l => l.SetId == 0).GroupBy(l => (l.PeriodKey, l.TableDefId)).Select(g => new HeldYear(
                g.Key.PeriodKey, g.Key.TableDefId, g.Select(l => l.ColumnDefId).ToHashSet(),
                [.. g.Where(l => l.BindingId > 0).OrderBy(l => l.BindingId).Select(Item)]))]);

        static ApprovedSetItem Item(Line l)
            => new(0, l.BindingId, l.TableDefId, l.ColumnDefId, l.MethodologyId, l.OutputCode, l.MatchJson);
    }

    private static async Task<Dictionary<int, IReadOnlyList<ApprovedSetItem>>> SetsAsync(
        EcrDbContext db, ApprovedBindingSetCache? cache, List<int> setIds, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyList<ApprovedSetItem>>();
        var missing = new List<int>();
        foreach (var id in setIds)
        {
            if (cache is not null && cache.TryGet(id, out var known))
            {
                result[id] = known;
            }
            else
            {
                missing.Add(id);
            }
        }

        if (missing.Count == 0)
        {
            return result;
        }

        var read = (await IdPortions.ReadAsync(
                    missing,
                    portion => db.ApprovedBindingSetItems
                        .AsNoTracking()
                        .Where(i => portion.Contains(i.SetId))
                        .OrderBy(i => i.SetId).ThenBy(i => i.BindingId)
                        .Select(i => new ApprovedSetItem(
                            i.SetId, i.BindingId, i.TableDefId, i.ColumnDefId, i.MethodologyId, i.OutputCode, i.MatchJson)),
                    ct)
                .ConfigureAwait(false))
            .ToLookup(i => i.SetId);
        foreach (var id in missing)
        {
            // No rows is an answer: the sheet was approved without bindings.
            IReadOnlyList<ApprovedSetItem> items = [.. read[id].OrderBy(i => i.BindingId)];
            result[id] = items;
            cache?.Add(id, items);
        }

        return result;
    }
}
