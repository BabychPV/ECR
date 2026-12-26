// tests/Ecr.Api.Tests/OpenCostOfLargeDocumentProbeTests.cs
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F05, a measurement only: SQL commands and pages of opening a large document. It ends red on purpose, its message is the table.</summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class OpenCostOfLargeDocumentProbeTests
{
    private const string OutputCode = "OUT_F05";
    private static readonly DateTime Now = new(2026, 11, 14, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>A month and a year table of 300 and 1,000 rows, the year also with ten approved months.</summary>
    [Fact]
    public async Task Commands_and_pages_of_an_opening()
    {
        var database = SqlServerFixture.WithOwnDatabase("_f05open");
        await database.InitializeAsync().ConfigureAwait(true);
        var report = new StringBuilder("document | request | status | commands | pages (commands not replayed) | KB | most pages\n");
        try
        {
            var builder = new TestDocumentBuilder(database.ConnectionString);
            var documents = new List<(string Name, TestDocument Document)>();
            foreach (var rows in new[] { 300, 1000 })
            {
                documents.Add(($"month {rows}", await PagedOpenLoadKit.SeedDocumentAsync(builder, rows, 62).ConfigureAwait(true)));
                documents.Add(($"year {rows}", await SeedYearAsync(database, builder, rows, approved: false).ConfigureAwait(true)));
                documents.Add(($"year {rows} approved", await SeedYearAsync(database, builder, rows, approved: true).ConfigureAwait(true)));
            }

            var user = (await PagedOpenLoadKit.NewUsersAsync(builder, documents.Select(d => d.Document), 1).ConfigureAwait(true))[0];
            await AllowCalculationsAsync(builder, user).ConfigureAwait(true);
            using var app = PagedOpenLoadKit.NewHost(database);
            using var client = await PagedOpenLoadKit.SignInAsync(app, user).ConfigureAwait(true);
            foreach (var (name, document) in documents)
            {
                foreach (var (what, url) in Requests(document))
                {
                    report.AppendLine(CultureInfo.InvariantCulture, $"{name} | {what} | {await MeasureAsync(database, client, url).ConfigureAwait(true)}");
                }
            }
        }
        finally
        {
            await database.DisposeAsync().ConfigureAwait(true);
            await PagedOpenLoadKit.DropAsync(database).ConfigureAwait(true);
        }

        Assert.Fail(report.ToString());
    }

    private static IEnumerable<(string What, string Url)> Requests(TestDocument document)
    {
        var d = $"/api/v1/documents/{document.DocumentId}";
        var period = $"periodKey={document.PeriodKey.Value}";
        var t = $"{d}/tables/{document.TableInstanceId}";
        return
        [
            ("card", $"{d}?{period}"),
            ("tables", $"{d}/tables?{period}"),
            ("tables/status", $"{d}/tables/status?{period}"),
            ("header", $"{d}/header"),
            ("validation", $"{d}/validation?{period}"),
            ("calc-status", $"{d}/calc-status?{period}"),
            ("calculation-issues", $"{d}/calculation-issues?{period}"),
            ("required-inputs", $"{d}/required-inputs?{period}"),
            ("table required-inputs", $"{t}/required-inputs"),
            ("changed cells", $"{d}/sheets/{document.SheetDefId}/cells-changed-since-submission?{period}"),
            ("table: open, 100 rows", $"{t}/compact?rows=100"),
            ("table: next page", $"{t}/rows?from=100&count=100"),
            ("table: totals", $"{t}/totals"),
            ("table: whole, as before", $"{t}/compact"),
        ];
    }

    /// <summary>A warm request: the first of four is thrown away, the one with the fewest commands counts.</summary>
    private static async Task<string> MeasureAsync(SqlServerFixture database, HttpClient client, string url)
    {
        (HttpStatusCode Status, int Bytes, List<SqlCommand> Commands)? best = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var run = await OnceAsync(client, url).ConfigureAwait(false);
            if (attempt > 0 && (best is null || run.Commands.Count < best.Value.Commands.Count))
            {
                best = run;
            }
        }

        var (status, bytes, commands) = best!.Value;
        var (pages, failed) = await PagesAsync(database.ConnectionString, commands).ConfigureAwait(false);
        var most = string.Join(", ", pages.OrderByDescending(p => p.Value).Take(4).Select(p => $"{p.Key} {p.Value}"));
        return string.Create(
            CultureInfo.InvariantCulture, $"{(int)status} | {commands.Count} | {pages.Values.Sum()} ({failed}) | {bytes / 1024} | {most}");
    }

    private static async Task<(HttpStatusCode Status, int Bytes, List<SqlCommand> Commands)> OnceAsync(HttpClient client, string url)
    {
        var commands = new List<SqlCommand>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (PagedOpenLoadKit.Measuring.Value is not { Value: true })
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(((SqlCommand)command).Clone());
            }

            return true;
        });
        var flag = new StrongBox<bool>(true);
        PagedOpenLoadKit.Measuring.Value = flag;
        try
        {
            using var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return (response.StatusCode, body.Length, commands);
        }
        finally
        {
            flag.Value = false;
            PagedOpenLoadKit.Measuring.Value = null;
        }
    }

    /// <summary>Every command again, also one that fills a table variable, each in a transaction that is rolled back.</summary>
    private static async Task<(Dictionary<string, long> Pages, int Failed)> PagesAsync(string connectionString, List<SqlCommand> commands)
    {
        var pages = new Dictionary<string, long>(StringComparer.Ordinal);
        var failed = 0;
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        connection.InfoMessage += (_, e) =>
        {
            foreach (Match line in ReadsLine().Matches(e.Message))
            {
                var table = line.Groups[1].Value.StartsWith('#') ? "#" : line.Groups[1].Value;
                pages[table] = pages.GetValueOrDefault(table) + long.Parse(line.Groups[2].Value, CultureInfo.InvariantCulture);
            }
        };
        await using (var on = new SqlCommand("SET STATISTICS IO ON", connection))
        {
            await on.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        foreach (var command in commands)
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync().ConfigureAwait(false);
            command.Connection = connection;
            command.Transaction = transaction;
            try
            {
                await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
                do
                {
                    while (await reader.ReadAsync().ConfigureAwait(false))
                    {
                    }
                }
                while (await reader.NextResultAsync().ConfigureAwait(false));
            }
            catch (SqlException)
            {
                failed++;
            }

            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync().ConfigureAwait(false);
            }
        }

        return (pages, failed);
    }

    /// <summary>A table of a year: 10 entered columns and 12 of months, ten months opened, one column of a methodology.</summary>
    private static async Task<TestDocument> SeedYearAsync(SqlServerFixture database, TestDocumentBuilder builder, int rows, bool approved)
    {
        const int year = 2099;
        var document = await builder.BuildAsync(
            (year * 100) + 1, columnCount: 10, rowCount: rows, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.MonthsInColumns,
            monthColumns: 12).ConfigureAwait(false);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        int methodologyVersionId;
        await using (var db = builder.CreateContext())
        {
            var column = new ColumnDef(
                document.TableDefId, EcrCode.Create($"CC_{document.TableDefId}"), Name("Result"), 100, CellDataType.Calculated);
            column.SetMonth(true, 1);
            db.ColumnDefs.Add(column);
            var methodology = new Methodology(EcrCode.Create($"F05{tag}"), Name("Open cost"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
            version.Publish(1, "measurement", new DateOnly(2026, 1, 1), testsPassed: true, Now);
            db.MethodologyVersions.Add(version);
            db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, column.Id, methodology.Id, OutputCode, "{}"));
            var template = await db.TemplateVersions.SingleAsync(v => v.Id == document.TemplateVersionId).ConfigureAwait(false);
            db.Entry(template).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;
            db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = (year * 100) + m;
                var period = m == 1
                    ? await db.Periods.SingleAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == key).ConfigureAwait(false)
                    : db.Periods.Add(new Period(
                        document.ProjectId, new PeriodKey(key), (byte)m, new DateOnly(year, m, 1),
                        new DateOnly(year, m, DateTime.DaysInMonth(year, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            methodologyVersionId = version.Id;
        }

        for (var m = 2; m <= 10; m++)
        {
            await builder.AddPeriodInstanceAsync(document, new PeriodKey((year * 100) + m)).ConfigureAwait(false);
        }

        await using (var db = builder.CreateContext())
        {
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString)
                SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId,
                       CASE WHEN c.DataType = {(byte)CellDataType.String} THEN NULL ELSE r.Ordinal END,
                       CASE WHEN c.DataType = {(byte)CellDataType.String} THEN CONCAT(N'item ', r.Ordinal) END
                  FROM doc.TableInstance AS i
                  JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
                  JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId AND c.DataType <> {(byte)CellDataType.Calculated}
                                         AND ISNULL(c.MonthNumber, 1) = i.PeriodKey % 100
                 WHERE i.DocumentId = {document.DocumentId};
                """).ConfigureAwait(false);
            var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, triggeredByUserId: null, Now);
            run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync().ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO calc.CalculationResult
                    (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                SELECT NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {methodologyVersionId}, r.PeriodKey, {document.DocumentId}, r.RowKey,
                       {OutputCode}, CAST(9 AS decimal(34,16)), (SELECT MIN(Id) FROM uom.Unit), r.TableInstanceId
                  FROM doc.TableRow AS r
                 WHERE r.PeriodKey = {document.PeriodKey.Value} AND r.TableInstanceId = {document.TableInstanceId};
                """).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Status = {(byte)TemplateVersionStatus.Published}, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}")
                .ConfigureAwait(false);
        }

        for (var m = 1; approved && m <= 10; m++)
        {
            await ApprovedMonths.ApproveAsync(database, document.DocumentId, document.SheetDefId, new PeriodKey((year * 100) + m)).ConfigureAwait(false);
        }

        return document;
    }

    private static async Task AllowCalculationsAsync(TestDocumentBuilder builder, string userName)
    {
        await using var db = builder.CreateContext();
        var role = await db.RoleAssignments
            .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == userName))
            .Select(a => a.RoleId)
            .SingleAsync()
            .ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role, "Calculation.View"));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    [GeneratedRegex(@"Table '([^']+)'\. Scan count \d+, logical reads (\d+)")]
    private static partial Regex ReadsLine();
}
