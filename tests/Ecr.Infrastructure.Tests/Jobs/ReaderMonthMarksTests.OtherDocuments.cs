// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.OtherDocuments.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Pages of an edit with few and with many other documents in the project (<see cref="ReaderMonthMarksPagesTests"/>).</summary>
public sealed partial class ReaderMonthMarksTests
{
    private const int FewOthers = 10;
    private const int ManyOthers = 1_000;

    /// <summary>Four seeks a month may get one level of the index more each; nothing else may grow.</summary>
    private const long PageSlack = 16;

    /// <summary>The same question asked with the document in the key: the months one by one, the runs of the document and of the project.</summary>
    private const string ByKey =
        """
        SELECT m.PeriodKey, MAX(r.StartedAt) AS StartedAt
          FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS n (Month)
         CROSS APPLY (SELECT @year * 100 + n.Month AS PeriodKey) AS m
         CROSS APPLY (SELECT o.StartedAt
                        FROM calc.CalculationRun AS o WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                       WHERE o.ProjectId = @project AND o.PeriodKey = m.PeriodKey AND o.DocumentId = @document AND o.Status = N'Current'
                      UNION ALL
                      SELECT p.StartedAt
                        FROM calc.CalculationRun AS p WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                       WHERE p.ProjectId = @project AND p.PeriodKey = m.PeriodKey AND p.DocumentId IS NULL AND p.Status = N'Current') AS r
         GROUP BY m.PeriodKey
        """;

    /// <summary>
    /// The statement of the product is taken as an edit sends it, and run again with <c>STATISTICS IO</c> at both sizes. Pages, not time.
    /// </summary>
    internal async Task PagesWithOtherDocumentsAsync()
    {
        var s = await ArrangeAsync();
        var recorder = new MonthsStatement();
        await using (var db = new EcrDbContext(
                         new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options))
        {
            await using var edit = await db.Database.BeginTransactionAsync();
            await WriteAsync(db, s, s.Common, CellChangeOrigins.UserEdit, EditAt, marks: true);
            await edit.RollbackAsync();
        }

        var asked = Assert.Single(recorder.Found);
        var byKey = (Text: ByKey, Parameters: (IReadOnlyList<DbParameter>)
        [
            new SqlParameter("@year", Jan / 100),
            new SqlParameter("@project", s.Doc.ProjectId),
            new SqlParameter("@document", s.Doc.DocumentId),
        ]);

        await AddOthersAsync(s, 0, FewOthers);
        var (few, fewByKey) = (await RunPagesAsync(asked), await RunPagesAsync(byKey));
        await AddOthersAsync(s, FewOthers, ManyOthers - FewOthers);
        var (many, manyByKey) = (await RunPagesAsync(asked), await RunPagesAsync(byKey));
        var numbers =
            $"Pages of CalculationRun that one edit of a common column reads for its own document (3 calculated months): {few.Runs} with {FewOthers} "
            + $"other documents in the project, {many.Runs} with {ManyOthers}. Asked by the key of the document: {fewByKey.Runs} and {manyByKey.Runs}. "
            + $"All tables: {few.Text} -> {many.Text}.";
        output.WriteLine(numbers);

        // Both questions find the same months: January is the month of the edit, the statement leaves it out.
        Assert.Equal((2, 2), (few.Rows, many.Rows));
        Assert.Equal((3, 3), (fewByKey.Rows, manyByKey.Rows));
        Assert.True(few.Runs > 0 && fewByKey.Runs > 0, numbers);
        Assert.True(manyByKey.Runs <= fewByKey.Runs + PageSlack, "The control grows, so the measurement is wrong. " + numbers);
        Assert.True(many.Runs <= few.Runs + PageSlack, numbers);
    }

    /// <summary>Documents of the same project with a current run in each of the twelve months.</summary>
    private async Task AddOthersAsync(Scenario s, int from, int count)
    {
        await using var db = s.Builder.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             SELECT d.ProjectId, CONCAT(N'OTHER', FORMAT(n.i + {from}, N'00000')), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId,
                    d.TemplateId
               FROM doc.Document AS d
              CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                            FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              WHERE d.Id = {s.Doc.DocumentId};
             INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
             SELECT d.ProjectId, {Jan - 1} + m.Month, d.Id, {CalculationRun.CurrentStatus}, {RunAt}, {RunAt}
               FROM doc.Document AS d
              CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m (Month)
              WHERE d.ProjectId = {s.Doc.ProjectId} AND d.BusinessKey LIKE N'OTHER%'
                AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS r WHERE r.DocumentId = d.Id);
             UPDATE STATISTICS doc.Document;
             UPDATE STATISTICS calc.CalculationRun;
             """);
        var runs = await db.CalculationRuns.CountAsync(r => r.ProjectId == s.Doc.ProjectId && r.DocumentId != s.Doc.DocumentId);
        Assert.Equal((from + count) * 12, runs);
    }

    /// <summary>Pages as STATISTICS IO counts them, with a plan compiled for the present size, and the number of rows of the answer.</summary>
    private async Task<(long Runs, int Rows, string Text)> RunPagesAsync((string Text, IReadOnlyList<DbParameter> Parameters) statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using (var fresh = connection.CreateCommand())
        {
            fresh.CommandText = "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE; SET LANGUAGE us_english; SET STATISTICS IO ON;";
            await fresh.ExecuteNonQueryAsync();
        }

        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await using var command = connection.CreateCommand();
        command.CommandText = statement.Text;
        command.CommandTimeout = 300;
        foreach (var parameter in statement.Parameters)
        {
            command.Parameters.Add(((ICloneable)parameter).Clone());
        }

        var rows = 0;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    rows++;
                }
            }
            while (await reader.NextResultAsync());
        }

        var tables = Regex.Matches(string.Join('\n', messages), @"Table '(?<t>[^']+)'\. Scan count \d+, logical reads (?<n>\d+)")
            .Select(t => (Name: t.Groups["t"].Value, Pages: long.Parse(t.Groups["n"].Value, CultureInfo.InvariantCulture)))
            .ToList();
        Assert.NotEmpty(tables);
        return (
            tables.Where(t => t.Name == "CalculationRun").Sum(t => t.Pages), rows, string.Join(", ", tables.Select(t => $"{t.Name} {t.Pages}")));
    }

    /// <summary>The statement that finds the months without a mark, with its parameters.</summary>
    private sealed class MonthsStatement : DbCommandInterceptor
    {
        public List<(string Text, IReadOnlyList<DbParameter> Parameters)> Found { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("jobs.Waiting = 0", StringComparison.Ordinal))
            {
                Found.Add((command.CommandText, [.. command.Parameters.Cast<DbParameter>().Select(p => (DbParameter)((ICloneable)p).Clone())]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
