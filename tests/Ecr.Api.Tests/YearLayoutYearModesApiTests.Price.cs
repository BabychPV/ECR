// tests/Ecr.Api.Tests/YearLayoutYearModesApiTests.Price.cs
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

#pragma warning disable CA2100 // Constant text of a measurement.

namespace Ecr.Api.Tests;

/// <summary>F156, measurement only, not for the branch: what one request sends and reads, statement by statement. Always red: the message is the table.</summary>
public sealed partial class YearLayoutYearModesApiTests
{
    private const int PriceSheets = 6;
    private const int PriceColumns = 40;
    private const int PriceRequests = 10;

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("up to date")]
    [InlineData("edited after the run")]
    [InlineData("registries changed after the run")]
    public async Task Price_of_the_issues(string state)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var report = new StringBuilder();
        try
        {
            await FillAsync(s, state).ConfigureAwait(true);
            using var app = CreateApp(RequestCommands.TemplateWindow);
            using var client = await SignInAsync(app, await AddUserAsync(s, Jan, Jan + 11).ConfigureAwait(true)).ConfigureAwait(true);
            foreach (var path in new[] { "validation", "calculation-issues" })
            {
                foreach (var year in new[] { "", "&year=true" })
                {
                    await MeasureAsync(app, client, $"/api/v1/documents/{s.Doc.DocumentId}/{path}?periodKey={Jan}{year}", $"{state} | {path}{year}", report)
                        .ConfigureAwait(true);
                }
            }
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(true);
        }

        Assert.Fail(report.ToString());
    }

    private async Task MeasureAsync(EcrApiFactory app, HttpClient client, string url, string name, StringBuilder report)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await RunAsync(connection, "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE").ConfigureAwait(false);
        for (var i = 0; i < 3; i++)
        {
            await GetJsonAsync(app, client, url).ConfigureAwait(false);
        }

        var before = await StatementsAsync(connection).ConfigureAwait(false);
        var times = new List<double>();
        for (var i = 0; i < PriceRequests; i++)
        {
            var clock = Stopwatch.StartNew();
            await GetJsonAsync(app, client, url).ConfigureAwait(false);
            times.Add(clock.Elapsed.TotalMilliseconds);
        }

        var after = await StatementsAsync(connection).ConfigureAwait(false);
        times.Sort();

        // The jobs of the application read this database too: what was not sent by every request is left out.
        var lines = after
            .Select(a =>
            {
                var (runs, pages, cpu, _) = before.GetValueOrDefault(a.Key);
                return (a.Value.Text, Runs: a.Value.Runs - runs, Pages: a.Value.Pages - pages, Cpu: a.Value.Cpu - cpu);
            })
            .GroupBy(l => l.Text, StringComparer.Ordinal)
            .Select(g => (Text: g.Key, Runs: g.Sum(l => l.Runs), Pages: g.Sum(l => l.Pages), Cpu: g.Sum(l => l.Cpu)))
            .Where(l => l.Runs >= PriceRequests)
            .OrderByDescending(l => l.Cpu)
            .ToList();
        report.AppendLine().AppendLine(CultureInfo.InvariantCulture,
            $"## {name}: statements {lines.Sum(l => l.Runs) / (double)PriceRequests:0.0}, pages {lines.Sum(l => l.Pages) / PriceRequests}, SQL CPU {lines.Sum(l => l.Cpu) / PriceRequests / 1000.0:0.0} ms, request median {times[times.Count / 2]:0.0} ms, fastest {times[0]:0.0} ms");
        foreach (var (text, runs, pages, cpu) in lines)
        {
            report.AppendLine(CultureInfo.InvariantCulture,
                $"{runs / (double)PriceRequests:0.0} | {pages / PriceRequests} pages | {cpu / PriceRequests} us | {text.Length} chars | {text[..Math.Min(text.Length, 130)]}");
        }
    }

    private static async Task<Dictionary<string, (long Runs, long Pages, long Cpu, string Text)>> StatementsAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = """
            SELECT CONCAT(CONVERT(varchar(130), q.plan_handle, 2), ':', CONVERT(varchar(130), q.sql_handle, 2), ':', q.statement_start_offset, ':', q.creation_time) AS Id,
                   q.execution_count, q.total_logical_reads, q.total_worker_time,
                   SUBSTRING(t.text, q.statement_start_offset / 2 + 1,
                             (CASE q.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE q.statement_end_offset END - q.statement_start_offset) / 2 + 1) AS Text
              FROM sys.dm_exec_query_stats AS q
             CROSS APPLY sys.dm_exec_plan_attributes(q.plan_handle) AS a
             CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) AS t
             WHERE a.attribute = N'dbid' AND CONVERT(int, a.value) = DB_ID() AND t.text NOT LIKE N'%dm_exec_query_stats%'
            """;
        var found = new Dictionary<string, (long Runs, long Pages, long Cpu, string Text)>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            found[reader.GetString(0)] = (
                reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                Regex.Replace(reader.IsDBNull(4) ? "" : reader.GetString(4), @"\s+", " ").Trim());
        }

        return found;
    }

    private static async Task RunAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>Six more sheets of one table each, every column with a formula that reads the sheet before and three registries; twelve calculated months.</summary>
    private async Task FillAsync(Scenario s, string state)
    {
        var tables = new List<int>();
        for (var i = 0; i < PriceSheets; i++)
        {
            var table = await s.Builder.AddTableAsync(s.Doc, TableLayoutKind.MonthsInColumns, monthColumns: 12, columnCount: PriceColumns, rowCount: 3)
                .ConfigureAwait(false);
            for (var month = 1; month < 12; month++)
            {
                await s.Builder.AddPeriodInstanceAsync(table, new PeriodKey(Jan + month)).ConfigureAwait(false);
            }

            tables.Add(table.TableDefId);
        }

        await using (var db = s.Builder.CreateContext())
        {
            for (var month = 0; month < 12; month++)
            {
                var message = new ValidationMessage(ValidationSeverity.Error, $"PRICE-{month}", "price", s.Doc.TableDefId, s.RowKey, null, false);
                db.ValidationResults.Add(new ValidationResult(
                    s.Doc.DocumentId, Jan + month, Now.AddMinutes(5), 1, 0, 0, JsonSerializer.Serialize(new[] { message })));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await RunAsync(connection, string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @doc bigint = {s.Doc.DocumentId}, @project int = {s.Doc.ProjectId}, @version int = {s.Doc.TemplateVersionId}, @first int = {Jan},
                    @run datetime2 = '{Now:yyyy-MM-dd'T'HH:mm:ss}', @tag nvarchar(20) = N'P{Guid.NewGuid():N}';
            DECLARE @changed datetime2 = {(state == "registries changed after the run" ? "DATEADD(hour, 1, @run)" : "DATEADD(day, -10, @run)")};
            DECLARE @edited int = {(state == "edited after the run" ? 1 : 0)};
            """) + PriceArrangement.Replace("/*tables*/", string.Join(',', tables), StringComparison.Ordinal)).ConfigureAwait(false);
        await RunAsync(connection, "EXEC sys.sp_updatestats").ConfigureAwait(false);
    }

    private const string PriceArrangement = """

        SET NOCOUNT ON; SET XACT_ABORT ON;
        DECLARE @name nvarchar(200) = NCHAR(123) + N'"en":"Price"' + NCHAR(125);
        DECLARE @t TABLE (n int PRIMARY KEY, id int NOT NULL, sheet int NULL);
        INSERT INTO @t (n, id) SELECT ROW_NUMBER() OVER (ORDER BY Id), Id FROM cfg.TableDef WHERE Id IN (/*tables*/);
        INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) SELECT @version, CONCAT(N'PRICE', n), @name, 100 + n FROM @t;
        UPDATE t SET sheet = s.Id FROM @t AS t JOIN cfg.SheetDef AS s ON s.TemplateVersionId = @version AND s.Code = CONCAT(N'PRICE', t.n);
        UPDATE d SET SheetDefId = t.sheet FROM cfg.TableDef AS d JOIN @t AS t ON t.id = d.Id;
        INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId) SELECT @doc, sheet FROM @t;

        INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Expression)
        SELECT c.TableDefId, 0, c.Id, N'1' FROM cfg.ColumnDef AS c JOIN @t AS t ON t.id = c.TableDefId WHERE c.IsMonthColumn = 0 AND c.Ordinal > 2;
        INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, SortOrder)
        SELECT 0, f.Id, 0, b.id, bc.Id, 1
          FROM cfg.FormulaDef AS f JOIN @t AS t ON t.id = f.TableDefId JOIN cfg.ColumnDef AS c ON c.Id = f.ColumnDefId
          JOIN @t AS b ON b.n = t.n - 1 JOIN cfg.ColumnDef AS bc ON bc.TableDefId = b.id AND bc.Ordinal = c.Ordinal AND bc.IsMonthColumn = 0;

        INSERT INTO cfg.RegistryDef (Code, NameL10n, DataChangedAt)
        SELECT TOP (60) CONCAT(@tag, N'_', ROW_NUMBER() OVER (ORDER BY (SELECT 1))), @name, @changed FROM sys.all_columns;
        INSERT INTO cfg.RegistryUse (SourceKind, SourceId, RegistryDefId)
        SELECT 0, f.Id, r.Id
          FROM (SELECT f0.Id, ROW_NUMBER() OVER (ORDER BY f0.Id) AS n FROM cfg.FormulaDef AS f0 JOIN @t AS t ON t.id = f0.TableDefId) AS f
          JOIN (SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) AS n FROM cfg.RegistryDef WHERE Code LIKE @tag + N'[_]%') AS r
            ON r.n IN (f.n % 60 + 1, (f.n + 7) % 60 + 1, (f.n + 19) % 60 + 1);

        INSERT INTO calc.Methodology (Code, NameL10n) VALUES (@tag, @name);
        DECLARE @m int = SCOPE_IDENTITY();
        INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, PublishedAt, EffectiveFrom, ChangeReason)
        VALUES (@m, N'1.0.0', 1, 1, @run, (SELECT MIN(Id) FROM sec.[User]), @run, '2099-01-01', N'price');
        DECLARE @mv int = SCOPE_IDENTITY();
        INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
        SELECT c.TableDefId, c.Id, @m, N'OUT', NCHAR(123) + NCHAR(125) FROM cfg.ColumnDef AS c JOIN @t AS t ON t.id = c.TableDefId WHERE c.IsMonthColumn = 0 AND c.Ordinal = 2;

        INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, ModulesProfileJson)
        SELECT @project, @first + v.n, @doc, N'Current', @run, DATEADD(minute, 1, @run), NCHAR(123) + N'"inputsScope":"doc"' + NCHAR(125)
          FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11)) AS v (n);
        INSERT INTO calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
        SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.Id, @mv, r.PeriodKey, @doc, w.RowKey, N'OUT', 1, (SELECT MIN(Id) FROM uom.Unit), i.Id
          FROM calc.CalculationRun AS r
          JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.DocumentId = @doc
          JOIN @t AS t ON t.id = i.TableDefId
          JOIN doc.TableRow AS w ON w.PeriodKey = i.PeriodKey AND w.TableInstanceId = i.Id
         WHERE r.DocumentId = @doc;

        INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
        SELECT DATEADD(second, n.N % 80000, DATEADD(day, -2, @run)), w.PeriodKey, @doc, w.Id, w.RowKey, c.Id, N'1', N'2', 1,
               CASE WHEN n.N % 4 = 0 THEN N'UserEdit' ELSE N'Recalculation' END
          FROM doc.TableInstance AS i
          JOIN @t AS t ON t.id = i.TableDefId
          JOIN doc.TableRow AS w ON w.PeriodKey = i.PeriodKey AND w.TableInstanceId = i.Id
          JOIN cfg.ColumnDef AS c ON c.TableDefId = t.id AND c.IsMonthColumn = 0
         CROSS JOIN (SELECT TOP (3) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns) AS n
         WHERE i.DocumentId = @doc;
        INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
        SELECT DATEADD(hour, 2, @run), w.PeriodKey, @doc, w.Id, w.RowKey, c.Id, N'2', N'3', 1, N'UserEdit'
          FROM doc.TableInstance AS i
          JOIN @t AS t ON t.id = i.TableDefId AND t.n = 1
          JOIN doc.TableRow AS w ON w.PeriodKey = i.PeriodKey AND w.TableInstanceId = i.Id
          JOIN cfg.ColumnDef AS c ON c.TableDefId = t.id AND c.Ordinal = 3
         WHERE i.DocumentId = @doc AND @edited = 1;
        """;
}
