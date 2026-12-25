using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Application.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Measurement, never merged: pages of ecr:source-month-change by the size of the journals of other documents.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class SourceMonthChangeJournalProbeTests
{
    private const int Anchor = 202601;
    private static readonly DateTime At = new(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Pages_by_the_size_of_the_journal()
    {
        var own = SqlServerFixture.WithOwnDatabase("_srcmonthjournal");
        await own.InitializeAsync();
        var report = new StringBuilder();
        try
        {
            var source = await new TestDocumentBuilder(own.ConnectionString).BuildAsync(columnCount: 40);
            await using var connection = new SqlConnection(own.ConnectionString);
            await connection.OpenAsync();
            for (var i = 0; i < 60; i++)
            {
                await ExecuteAsync(connection, $"""
                    INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                    VALUES ('2026-07-01T10:00:00', {Anchor}, {source.DocumentId}, 1, N'R1', {source.ColumnDefIds[i % 40]}, N'1', N'2', 1, N'{CellChangeOrigins.UserEdit}')
                    """);
            }

            await ForeignAsync(connection, source.DocumentId, 1, 1);
            await MeasureAsync(connection, source.DocumentId, "1 foreign record", report);
            await ForeignAsync(connection, source.DocumentId, 100_000, 18);
            await MeasureAsync(connection, source.DocumentId, "100,000 foreign, old statistics", report);
            await ExecuteAsync(connection, "UPDATE STATISTICS aud.RowChange; UPDATE STATISTICS aud.CellChange;");
            await MeasureAsync(connection, source.DocumentId, "100,000 foreign, new statistics", report);
            await ExecuteAsync(connection, "EXEC arc.usp_EnsureAuditPartitions @MonthsAhead = 36;");
            await ForeignAsync(connection, source.DocumentId, 100_000, 36);
            await MeasureAsync(connection, source.DocumentId, "200,000 foreign over 36 months", report);
        }
        finally
        {
            await own.DisposeAsync();
        }

        Assert.Fail(report.ToString());
    }

    private static Task ForeignAsync(SqlConnection connection, long document, int records, int months) => ExecuteAsync(connection, $"""
        WITH n AS (SELECT TOP ({records}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N
                     FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
        SELECT N, DATEADD(MONTH, N % {months}, CAST('2026-07-02' AS datetime2(3))) AS T INTO #n FROM n;
        INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
        SELECT T, {document} + 1 + N % 50, {Anchor}, 1, 1, N, N'R1', 1, 1, N'{CellChangeOrigins.UserEdit}' FROM #n;
        INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
        SELECT T, {Anchor}, {document} + 1 + N % 50, N, N'R1', 1, N'1', N'2', 1, N'{CellChangeOrigins.UserEdit}' FROM #n;
        DROP TABLE #n;
        """);

    private static async Task MeasureAsync(SqlConnection connection, long document, string state, StringBuilder report)
    {
        (int P, DateTime Since, long Document, int? Covering, int? Anchor)[] rows =
            [.. Enumerable.Range(1, 12).Select(m => (202600 + m, At.AddMinutes(-m), document, (int?)-2, (int?)Anchor))];
        var statement = SourceMonthChangeSql.For(rows);
        const string perMonth = "AND EXISTS (SELECT 1 FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId))) WHERE rc.DocumentId = m.D AND rc.ChangedAt >= m.Since)";
        const string once = """
            AND EXISTS (SELECT 1
                          FROM (SELECT q.D, MIN(q.Since) AS Since
                                  FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS q WHERE q.K IN (0, -2) GROUP BY q.D) AS g
                         CROSS APPLY (SELECT MAX(rc.ChangedAt) AS LastAt FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId)))
                                       WHERE rc.DocumentId = g.D AND rc.ChangedAt >= g.Since) AS l
                         WHERE g.D = m.D AND l.LastAt >= m.Since)
            """;
        const string joined = """
            AND EXISTS (SELECT 1) UNION
            SELECT m.P
              FROM (SELECT g.D, l.LastAt
                      FROM (SELECT q.D, MIN(q.Since) AS Since
                              FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS q WHERE q.K IN (0, -2) GROUP BY q.D) AS g
                     CROSS APPLY (SELECT MAX(rc.ChangedAt) AS LastAt FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId)))
                                   WHERE rc.DocumentId = g.D AND rc.ChangedAt >= g.Since) AS l) AS x
             INNER HASH JOIN OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS m ON m.D = x.D AND x.LastAt >= m.Since AND m.K IN (0, -2)
            """;
        Assert.Contains(perMonth, statement.Format, StringComparison.Ordinal);
        foreach (var (name, format) in new[]
                 {
                     ("now", statement.Format),
                     ("once per document", statement.Format.Replace(perMonth, once, StringComparison.Ordinal)),
                     ("once, joined", statement.Format.Replace(perMonth, joined.Replace("AND EXISTS (SELECT 1) UNION", "AND 1 = 0 UNION", StringComparison.Ordinal), StringComparison.Ordinal)),
                 })
        {
            var messages = new List<string>();
            void Take(object sender, SqlInfoMessageEventArgs e) => messages.Add(e.Message);
            await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Text of the product and constants of the test.
            command.CommandText = "SET STATISTICS IO ON;\n" + string.Format(CultureInfo.InvariantCulture, format, "@p0", "@p1", "@p2", "@p3", "@p4") + ";\nSET STATISTICS IO OFF;";
#pragma warning restore CA2100
            for (var i = 0; i < 5; i++)
            {
                command.Parameters.AddWithValue("@p" + i.ToString(CultureInfo.InvariantCulture), statement.GetArgument(i));
            }

            connection.InfoMessage += Take;
            await command.ExecuteNonQueryAsync();
            connection.InfoMessage -= Take;
            var tables = Regex.Matches(string.Join('\n', messages), @"Table '([^']+)'\. Scan count (\d+), logical reads (\d+)", RegexOptions.None, TimeSpan.FromSeconds(5));
            var total = tables.Sum(t => long.Parse(t.Groups[3].Value, CultureInfo.InvariantCulture));
            report.AppendLine(CultureInfo.InvariantCulture, $"{state}, {name}: {total} pages; {string.Join(", ", tables.Select(t => $"{t.Groups[1].Value} {t.Groups[3].Value} in {t.Groups[2].Value} seeks"))}");
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Constants and numbers of the test.
        command.CommandText = text;
#pragma warning restore CA2100
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }
}
