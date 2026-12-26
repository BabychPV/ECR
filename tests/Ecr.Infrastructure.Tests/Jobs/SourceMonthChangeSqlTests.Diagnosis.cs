// tests/Ecr.Infrastructure.Tests/Jobs/SourceMonthChangeSqlTests.Diagnosis.cs
// TEMP, never merged: what the statement reads in the shared database of a whole run, by operator, with its plan.
using System.Data;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Ecr.Application.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class SourceMonthChangeSqlTests
{
    private const string RedRun = """
        /* ecr:source-month-change */
        SELECT m.P AS Value
          FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS m
          JOIN doc.Document AS sd ON sd.Id = m.D
         WHERE m.K NOT IN (0, -1, -2)
           AND EXISTS (SELECT 1 FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                        WHERE c.DocumentId = m.D AND c.PeriodKey = m.K AND c.ChangedAt >= m.Since AND c.Origin NOT IN ({0}, {1}, {2})
                       UNION ALL
                       SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                        WHERE r.ProjectId = sd.ProjectId AND r.PeriodKey = m.K AND r.DocumentId = m.D
                          AND r.Status = N'Current' AND COALESCE(r.FinishedAt, r.StartedAt) >= m.Since
                       UNION ALL
                       SELECT 1 FROM wf.ApprovalEvent AS e WITH (FORCESEEK)
                        WHERE e.DocumentId = m.D AND e.PeriodKey = m.K AND e.At >= m.Since AND e.Action <> {4})
        UNION
        SELECT m.P
          FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS m
          JOIN doc.Document AS sd ON sd.Id = m.D
         WHERE m.K = -1
           AND EXISTS (SELECT 1 FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId)))
                        WHERE c.DocumentId = m.D AND c.ChangedAt >= m.Since AND c.Origin NOT IN ({0}, {1}, {2})
                       UNION ALL
                       SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId)))
                        WHERE r.ProjectId = sd.ProjectId AND r.DocumentId = m.D
                          AND r.Status = N'Current' AND COALESCE(r.FinishedAt, r.StartedAt) >= m.Since
                       UNION ALL
                       SELECT 1 FROM wf.ApprovalEvent AS e WITH (FORCESEEK) WHERE e.DocumentId = m.D AND e.At >= m.Since AND e.Action <> {4})
        UNION
        SELECT m.P
          FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS m
          JOIN doc.Document AS sd ON sd.Id = m.D
         WHERE m.K IN (0, -2)
           AND EXISTS (SELECT 1 FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId))) WHERE rc.DocumentId = m.D AND rc.ChangedAt >= m.Since)
        UNION
        SELECT m.P
          FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS m
          JOIN (SELECT g.D, g.K, g.A, t.LastAt
                  FROM (SELECT v.D, v.K, v.A, MIN(v.Since) AS Since
                          FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS v
                          JOIN doc.Document AS sd ON sd.Id = v.D
                         WHERE v.K IN (0, -2)
                         GROUP BY v.D, v.K, v.A) AS g
                 CROSS APPLY (SELECT cd.TableDefId, MAX(c.LastAt) AS LastAt
                                FROM (SELECT a.ColumnDefId, MAX(a.ChangedAt) AS LastAt
                                        FROM aud.CellChange AS a WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                                       WHERE a.DocumentId = g.D AND a.PeriodKey = g.A AND a.ChangedAt >= g.Since
                                         AND a.Origin NOT IN ({1}, {2}) AND (g.K = -2 OR a.Origin <> {0})
                                       GROUP BY a.ColumnDefId) AS c
                                JOIN cfg.ColumnDef AS cd WITH (FORCESEEK) ON cd.Id = c.ColumnDefId
                               WHERE cd.IsMonthColumn = 0
                               GROUP BY cd.TableDefId) AS t
                 WHERE EXISTS (SELECT 1 FROM cfg.ColumnDef AS mc WITH (FORCESEEK)
                                WHERE mc.TableDefId = t.TableDefId AND mc.IsMonthColumn = 1 AND mc.IsDeleted = 0)) AS x
            ON x.D = m.D AND x.K = m.K AND x.A = m.A AND x.LastAt >= m.Since
        """;

    private const string Setting = """
        SELECT CONCAT('server ', CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(40)), '; level ', d.compatibility_level, '; auto stats ', d.is_auto_update_stats_on, '; async ',
                      d.is_auto_update_stats_async_on, '; parameterization ', d.is_parameterization_forced, '; legacy ',
                      (SELECT CAST(value AS int) FROM sys.database_scoped_configurations WHERE name = 'LEGACY_CARDINALITY_ESTIMATION'),
                      '; partitions ', (SELECT fanout FROM sys.partition_functions WHERE name = 'pf_AuditByMonth'))
          FROM sys.databases AS d WHERE d.name = DB_NAME()
        """;

    private const string Statistics = """
        SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(o.name, '.', s.name, ' rows ', p.rows, ' sampled ', p.rows_sampled, ' changed ', p.modification_counter, ' at ',
                                                        CONVERT(varchar(19), p.last_updated, 126))), CHAR(10))
          FROM sys.stats AS s JOIN sys.objects AS o ON o.object_id = s.object_id CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) AS p
         WHERE o.name IN ('CellChange', 'RowChange', 'ColumnDef', 'Document') AND SCHEMA_NAME(o.schema_id) IN ('aud', 'cfg', 'doc')
        """;

    private const string Sizes = """
        SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(t.name, '.', t.ix, ' partitions with rows ', t.filled, ', rows ', t.n, ', pages ', t.pages, ', levels ', t.depth)), CHAR(10))
          FROM (SELECT o.name, i.name AS ix, SUM(CASE WHEN s.row_count > 0 THEN 1 ELSE 0 END) AS filled, SUM(s.row_count) AS n, SUM(s.used_page_count) AS pages,
                       INDEXPROPERTY(o.object_id, i.name, 'IndexDepth') AS depth
                  FROM sys.dm_db_partition_stats AS s JOIN sys.objects AS o ON o.object_id = s.object_id
                  JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id
                 WHERE o.name IN ('CellChange', 'RowChange', 'ColumnDef', 'Document') AND SCHEMA_NAME(o.schema_id) IN ('aud', 'cfg', 'doc')
                 GROUP BY o.name, o.object_id, i.name) AS t
        """;

    [Fact]
    public async Task ZZ_What_the_statement_reads_in_the_shared_database()
    {
        var ct = CancellationToken.None;
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 40, ct: ct);
        await using var db = sql.CreateContext();
        await CellChangesAsync(
            db, source.DocumentId, Anchor, [.. Enumerable.Range(0, 60).Select(i => source.ColumnDefIds[i % 40])], CellChangeOrigins.UserEdit, At, ct);
        (int P, DateTime Since, long Document, int? Covering, int? Anchor)[] rows =
            [.. Enumerable.Range(1, 12).Select(m => (202600 + m, At.AddMinutes(-m), source.DocumentId, (int?)-2, (int?)Anchor))];
        var asked = SourceMonthChangeSql.For(rows);
        var log = new StringBuilder("DIAGNOSIS\n");
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync(ct);
        log.AppendLine(await TextAsync(Setting)).AppendLine(await TextAsync(Statistics)).AppendLine(await TextAsync(Sizes));
        foreach (var (name, format) in new[] { ("RED RUN", RedRun), ("NOW", asked.Format) })
        {
            foreach (var hint in new[] { string.Empty, " OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))" })
            {
                var text = "SELECT TOP(@p) [s].[Value] FROM (\n" + format + "\n) AS [s] ORDER BY [s].[Value]" + hint;
                for (var i = 0; i < 5; i++)
                {
                    text = text.Replace(string.Create(CultureInfo.InvariantCulture, $"{{{i}}}"), string.Create(CultureInfo.InvariantCulture, $"@p{i}"), StringComparison.Ordinal);
                }

                log.Append(name).Append(hint).Append(": session pages of ten reads");
                for (var i = 0; i < 10; i++)
                {
                    var start = await PagesOfSessionAsync();
                    await ReadAsync(text);
                    log.Append(' ').Append(await PagesOfSessionAsync() - start);
                }

                log.AppendLine();
                await ExecuteAsync("SET STATISTICS XML ON");
                var plan = await ReadAsync(text);
                await ExecuteAsync("SET STATISTICS XML OFF");
                Tell(log, XDocument.Parse(plan!));
            }
        }

        Assert.Fail(log.ToString());

        async Task<string?> ReadAsync(string text)
        {
            string? plan = null;
            await using var command = new SqlCommand(text, connection);
            command.Parameters.AddWithValue("@p", 12);
            for (var i = 0; i < 4; i++)
            {
                command.Parameters.Add(string.Create(CultureInfo.InvariantCulture, $"@p{i}"), SqlDbType.NVarChar, 4000).Value = asked.GetArgument(i)!;
            }

            command.Parameters.Add("@p4", SqlDbType.TinyInt).Value = asked.GetArgument(4)!;
            await using var reader = await command.ExecuteReaderAsync(ct);
            do
            {
                while (await reader.ReadAsync(ct))
                {
                    if (reader.GetName(0).Contains("Showplan", StringComparison.OrdinalIgnoreCase))
                    {
                        plan = reader.GetString(0);
                    }
                }
            }
            while (await reader.NextResultAsync(ct));
            return plan;
        }

        async Task ExecuteAsync(string text)
        {
            await using var command = new SqlCommand(text, connection);
            await command.ExecuteNonQueryAsync(ct);
        }

        async Task<string> TextAsync(string text)
        {
            await using var command = new SqlCommand(text, connection);
            return Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? string.Empty;
        }

        async Task<long> PagesOfSessionAsync()
            => long.Parse(await TextAsync("SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID"), CultureInfo.InvariantCulture);
    }

    private static void Tell(StringBuilder log, XDocument plan)
    {
        var ns = plan.Root!.Name.Namespace;
        foreach (var op in plan.Descendants(ns + "RelOp"))
        {
            var run = op.Element(ns + "RunTimeInformation")?.Elements(ns + "RunTimeCountersPerThread").ToList() ?? [];
            long Sum(string attribute) => run.Sum(r => long.Parse(r.Attribute(attribute)?.Value ?? "0", CultureInfo.InvariantCulture));
            var target = op.Elements().SelectMany(e => e.Elements(ns + "Object")).FirstOrDefault();
            log.AppendLine(CultureInfo.InvariantCulture,
                $"{op.Ancestors(ns + "RelOp").Count()} {op.Attribute("PhysicalOp")?.Value} {target?.Attribute("Table")?.Value}{target?.Attribute("Index")?.Value} {target?.Attribute("Alias")?.Value} estimated {op.Attribute("EstimateRows")?.Value} rows {Sum("ActualRows")} executed {Sum("ActualExecutions")} pages {Sum("ActualLogicalReads")}");
        }
    }
}
