// src/Ecr.Infrastructure/Persistence/MatchRuleEntryUsage.cs
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Which match rules compare with an entry of a list: those of today, those approved months were approved with and those archived months keep.
/// </summary>
/// <remarks>
/// <para>
/// A rule compares texts (<c>MethodologyRuleMatcher</c>), so <c>"5"</c> and <c>5</c> both name entry 5. The keys are numbers of columns: a
/// column with the number of the entry is no use of it. A threshold equal to the number counts: a wrong refusal is safe, a wrong
/// deletion is not.
/// </para>
/// <para>
/// Counted are the rules, not the months that keep them. A set no approval holds any more and a binding that was switched off when the month
/// was archived are shown nowhere: they do not hold the entry.
/// </para>
/// <para>
/// No index knows the entries of a rule, so each table is read once, in one command. The binary search first leaves a handful of texts
/// to take apart.
/// </para>
/// </remarks>
internal static class MatchRuleEntryUsage
{
    /// <summary>Numbers of rules, each up to the cap.</summary>
    internal sealed record Counts(int Live, int Approved, int Archived);

    // The conditions of relations are pairs of column codes, deeper than one level: they are searched as text.
    private const string Sql = """
        SELECT (SELECT COUNT(*)
                  FROM (SELECT TOP (@cap) 1 AS x
                          FROM (SELECT r.MatchJson FROM calc.MethodologyRule AS r
                                 UNION ALL
                                SELECT b.MatchJson FROM cfg.CalculationBinding AS b) AS m
                         WHERE CHARINDEX(@id, m.MatchJson COLLATE Latin1_General_BIN2) > 0
                           AND EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(m.MatchJson) = 1 THEN m.MatchJson ELSE N'[]' END) AS j
                                        WHERE j.[value] = @id)
                         UNION ALL
                        SELECT TOP (@cap) 1
                          FROM cfg.TableRelationDef AS t
                         WHERE CHARINDEX(N'"' + @id + N'"', REPLACE(t.MatchJson, N'"' + @id + N'":', N'') COLLATE Latin1_General_BIN2) > 0) AS u) AS Live,
               (SELECT COUNT(*)
                  FROM (SELECT DISTINCT TOP (@cap) i.BindingId
                          FROM cfg.ApprovedBindingSetItem AS i
                         WHERE CHARINDEX(@id, i.MatchJson COLLATE Latin1_General_BIN2) > 0
                           AND EXISTS (SELECT 1 FROM wf.ApprovalState AS a WHERE a.ApprovedBindingSetId = i.SetId)
                           AND EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(i.MatchJson) = 1 THEN i.MatchJson ELSE N'[]' END) AS j
                                        WHERE j.[value] = @id)) AS u) AS Approved,
               (SELECT COUNT(*)
                  FROM (SELECT DISTINCT TOP (@cap) s.Id
                          FROM arc.CalcSnapshotBinding AS s
                         WHERE s.IsActive = 1 AND CHARINDEX(@id, s.MatchJson COLLATE Latin1_General_BIN2) > 0
                           AND EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(s.MatchJson) = 1 THEN s.MatchJson ELSE N'[]' END) AS j
                                        WHERE j.[value] = @id)) AS u) AS Archived
        """;

    /// <summary>Counts the rules that compare with the entry.</summary>
    /// <param name="db">Context.</param>
    /// <param name="entryId">Entry.</param>
    /// <param name="cap">The largest number wanted of each kind.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<Counts> CountAsync(EcrDbContext db, long entryId, int cap, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<Counts>(
                Sql,
                new SqlParameter("@id", entryId.ToString(CultureInfo.InvariantCulture)),
                new SqlParameter("@cap", cap))
            .SingleAsync(ct);
}
