// tests/Ecr.Infrastructure.Tests/Persistence/OtherPeoplesDataCostTests.Same.cs
using System.Data;
using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The statements that were written anew say what the former ones said; these are kept here word for word.</summary>
public sealed partial class OtherPeoplesDataCostTests
{
    private static readonly string[] Statuses = ["Running", "Current", "Superseded"];

    private static readonly int[] Begun = [-5, 5];

    private static readonly int?[] Ended = [null, 1, 9];

    private const string FormerOverlap = """
        SELECT CASE WHEN EXISTS (
                 SELECT 1
                   FROM calc.CalculationRun AS r
                  WHERE r.Status IN (N'Running', N'Current')
                    AND (r.StartedAt >= {0} OR ({1} = CAST(1 AS bit) AND r.Status = N'Running'))
                    AND EXISTS (SELECT 1
                                  FROM doc.Document AS d
                                  JOIN doc.TableInstance AS ti
                                    ON ti.DocumentId = d.Id
                                   AND ti.PeriodKey BETWEEN COALESCE(r.PeriodKey / 100 * 100 + 1, 0) AND COALESCE(r.PeriodKey / 100 * 100 + 99, 999999)
                                   AND ti.TableDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({2}) AS j)
                                 WHERE d.ProjectId = r.ProjectId AND (r.DocumentId IS NULL OR r.DocumentId = d.Id)))
               THEN 1 ELSE 0 END AS Value
        """;

    private const string FormerCounts = """
        SELECT (SELECT COUNT_BIG(*) FROM aud.CellChange AS c
                 WHERE c.DocumentId = @documentId AND c.ChangedAt > @since
                   AND c.PeriodKey IN (SELECT CAST([value] AS int) FROM OPENJSON(@periods))) AS OfMonths,
               (SELECT COUNT_BIG(*) FROM aud.CellChange AS c
                 WHERE c.DocumentId = @documentId AND c.ChangedAt > @since
                   AND c.PeriodKey IN (SELECT m.p / 100 * 100 + n.v
                                         FROM OPENJSON(@months) WITH (p int) AS m
                                        CROSS JOIN (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS n (v))) AS OfYear;
        """;

    /// <summary>One run of every kind: going on, finished or replaced, begun and ended before or after, of a month, a year, a document, a project.</summary>
    [Fact]
    [Trait("Finding", "I27")]
    public async Task A_run_overlaps_exactly_when_it_did()
    {
        await using var w = await WorldAsync();
        await w.Db.Database.ExecuteSqlRawAsync("ALTER TABLE calc.CalculationRun NOCHECK CONSTRAINT ALL;");
        var store = new BindingMonthStore(w.Db);
        var differ = new List<string>();
        var yes = 0;
        var own = w.Doc.PeriodKey.Value;
        var runs =
            from status in Statuses
            from begun in Begun
            from ended in Ended
            from period in new int?[] { null, own, own + 300 }
            from document in new long?[] { null, w.Doc.DocumentId, w.Doc.DocumentId + 1 }
            select (status, begun, ended, period, document);
        foreach (var (status, begun, ended, period, document) in runs)
        {
            await w.Db.Database.ExecuteSqlAsync($"""
                DELETE FROM calc.CalculationRun WHERE ProjectId = {w.Doc.ProjectId};
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                VALUES ({w.Doc.ProjectId}, {period}, {document}, {status}, {At.AddMinutes(begun)}, {(ended is { } m ? At.AddMinutes(begun + m) : (DateTime?)null)});
                """);
            foreach (var alsoRunning in new[] { false, true })
            {
                var former = await w.Db.Database
                    .SqlQueryRaw<int>(FormerOverlap, At.AddMilliseconds(-1), alsoRunning, Json(new[] { w.Doc.TableDefId })).SingleAsync() == 1;
                yes += former ? 1 : 0;
                if (await store.RunOverlapsAsync([w.Doc.TableDefId], At, alsoRunning, CancellationToken.None) != former)
                {
                    differ.Add($"{status} {begun} {ended} {period} {document} {alsoRunning}: was {former}");
                }
            }
        }

        Assert.Empty(differ);
        Assert.InRange(yes, 20, 200);
    }

    /// <summary>The counts of the marks, over two years and two documents, months named twice included.</summary>
    [Fact]
    [Trait("Finding", "I07")]
    public async Task The_marks_count_what_they_counted()
    {
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        var methodology = (await ReaderMonthMarksTests.AddMethodologyAsync(w.Db)).MethodologyId;
        w.Db.CalculationBindings.Add(new CalculationBinding(w.Doc.TableDefId, w.Doc.ColumnDefIds[^1], methodology, "OUT", """{"A":"1"}"""));
        await w.Db.SaveChangesAsync();
        for (var n = 0; n < 48; n++)
        {
            await JournalAsync(
                w.Db, w.Doc.DocumentId + (n % 2), (n % 4 < 2 ? 202600 : 202700) + 1 + (n % 12), 1 + (n % 5), At.AddDays((n * 7 % 60) - 30), 3600);
        }

        int[][] asked = [[202601], [202601, 202601], [202603, 202604, 202705], [202612, 202701], [202801]];
        var seen = 0L;
        var questions =
            from m in asked
            from s in new[] { At.AddDays(-60), At, At.AddDays(20).AddSeconds(3600), At.AddDays(90) }
            select (Months: m, Since: s);
        foreach (var (months, since) in questions)
        {
            // Each command declares variables of its own under names the others take as parameters.
            SqlParameter[] OfRecords() =>
            [
                new("@documentId", w.Doc.DocumentId), Moment("@since", since), new("@periods", Json(months)),
                new("@months", Json(months.Select(p => new { p, s = since.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture), c = w.Doc.ColumnDefIds }))),
            ];
            SqlParameter[] OfSheet() =>
            [
                new("@documentId", w.Doc.DocumentId), new("@copy", SqlDbType.BigInt) { Value = DBNull.Value }, Moment("@since", since),
                new("@columns", Json(w.Doc.ColumnDefIds.Select(c => new { p = months[0], c }))), new("@sheet", w.Doc.SheetDefId), new("@period", months[0]),
                new("@known", SqlDbType.BigInt) { Value = 0L }, new("@action", SqlDbType.TinyInt) { Value = (byte)0 }, new("@periods", Json(months)),
            ];
            SqlParameter[] OfMonths() => [.. OfRecords().Where(p => p.ParameterName != "@periods"), new("@copy", SqlDbType.BigInt) { Value = DBNull.Value }];

            var ofMonths = await FirstAsync(w.Db, FormerCounts, column: 0, OfRecords());
            seen += ofMonths;
            Assert.Equal(ofMonths, await FirstAsync(w.Db, AuditReader.SubmittedMarkSql, column: 0, OfSheet()));
            Assert.Equal(
                await FirstAsync(w.Db, FormerCounts, column: 1, OfRecords()),
                await FirstAsync(w.Db, AuditReader.ChangedMarkSql, column: 2, OfMonths(), result: 1));
        }

        Assert.True(seen > 0);
    }
}
