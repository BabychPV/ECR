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

    /// <summary>
    /// A live binding (<c>SetId</c> null) or a table of an approved sheet month (<c>SetId</c> given, the binding columns empty).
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
        """;

    /// <summary>Present bindings of the tables and what the approvals of the months hold.</summary>
    /// <param name="db">Context.</param>
    /// <param name="cache">Sets already read by this process; <c>null</c> - none.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="present">Whether the present bindings are wanted.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<(IReadOnlyList<ApprovedSetItem> Present, IReadOnlyList<Held> Approved)> ReadAsync(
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

        var held = lines.Where(l => l.SetId is not null).ToList();
        var sets = await SetsAsync(db, cache, [.. held.Select(l => l.SetId!.Value).Distinct()], ct).ConfigureAwait(false);

        return (
            [.. lines.Where(l => l.SetId is null).OrderBy(l => l.BindingId).Select(l => new ApprovedSetItem(
                0, l.BindingId, l.TableDefId, l.ColumnDefId, l.MethodologyId, l.OutputCode, l.MatchJson))],
            [.. held.Select(l => new Held(
                l.PeriodKey, l.SheetCopyId, l.TableDefId, [.. sets[l.SetId!.Value].Where(i => i.TableDefId == l.TableDefId)]))]);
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
