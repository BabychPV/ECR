using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-year-result-approved-month: a methodology result in a column that belongs to the whole year is shown in every month, so
/// while a month of the year is approved a calculation keeps it as it is, like a typed shared value (<see cref="DependentMonthsApiTests"/>).
/// </summary>
/// <remarks>
/// Only the product's own way: values, calculation, submission, approval and return go over HTTP, the host's worker runs the jobs.
/// The year has the months 1 to 5. The script of the shared column ZRES reads the input of May.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-year-result-approved-month")]
public sealed partial class YearResultInApprovedMonthTests(SqlServerFixture sql)
{
    private const int Year = 2099;
    private const int Months = 5;
    private static readonly int[] MonthsOfReaders = [1, 5];
    private const string Password = "Year-Result-Approved-1!";
    private const string FlagVariable = "ECR_Collection__MonthColumnRouting";
    private static readonly DateTime Now = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>Where the shared column is kept.</summary>
    public enum SharedColumn
    {
        /// <summary>In the table with a column per month, next to the inputs.</summary>
        BesideMonthColumns,

        /// <summary>In another table, kept once a year.</summary>
        InYearTable,
    }

    private sealed record World(
        TestDocumentBuilder Builder, TestDocument Doc,
        IReadOnlyDictionary<int, long> Inputs, IReadOnlyDictionary<int, long> Results,
        string Writer, string Approver)
    {
        /// <summary>Key of the row the tests edit; a test may add others.</summary>
        public string RowKey { get; init; } = string.Empty;
    }

    [Theory]
    [InlineData(SharedColumn.BesideMonthColumns)]
    [InlineData(SharedColumn.InYearTable)]
    public async Task An_approved_month_keeps_the_result_of_the_year_until_it_is_reopened(SharedColumn place)
    {
        var w = await ArrangeAsync(place);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);

        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((20m, 30m), (await ShownAsync(writer, w, 3), await MonthResultAsync(writer, w)));

        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), acknowledgeWarnings = true });
        await WorkflowAsync(app, approver, w, "approve", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), approved = true });

        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        var approved = (March: await ShownAsync(writer, w, 3), May: await ShownAsync(writer, w, 5), MonthResult: await MonthResultAsync(writer, w));

        // The shared result stays in every month; the result of May itself is new.
        Assert.Equal((20m, 20m, 90m), approved);

        await WorkflowAsync(app, approver, w, "reopen", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), reason = "correction" });
        await RecalculateAsync(app, writer, w);
        Assert.Equal((60m, 60m), (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 5)));
    }

    /// <summary>As for a typed shared value: a month that is only submitted does not hold the result.</summary>
    [Fact]
    public async Task A_submitted_month_does_not_hold_the_result_of_the_year()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);

        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await WorkflowAsync(app, writer, w, "submit", new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), acknowledgeWarnings = true });
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(60m, await ShownAsync(writer, w, 5));
    }

    // -- the product's own way ----------------------------------------------

    private static async Task PatchMayAsync(EcrApiFactory app, HttpClient client, World w, decimal? value)
    {
        await SendMayAsync(app, client, w, value);
        await DrainAsync(app, w);
    }

    /// <summary>The edit alone: a calculation may be running.</summary>
    private static async Task SendMayAsync(EcrApiFactory app, HttpClient client, World w, decimal? value)
    {
        var row = await RowAsync(client, w, w.Inputs[5], w.RowKey);
        var seen = Value(row, "IN_M05");
        using var response = await client.PatchAsJsonAsync(Uri(w, "cells"), new
        {
            tableInstanceId = w.Inputs[5],
            periodKey = Period(5),
            origin = "UserEdit",
            rows = new[]
            {
                new
                {
                    rowKey = row.GetProperty("rowKey").GetString(),
                    baseVersion = row.GetProperty("rowVersion").GetString(),
                    cells = new[]
                    {
                        new { columnCode = "IN_M05", value = (object?)value?.ToString(CultureInfo.InvariantCulture), expected = new { value = seen } },
                    },
                },
            },
        });
        await AssertOkAsync(app, "PATCH", response);
    }

    private static async Task RecalculateAsync(EcrApiFactory app, HttpClient client, World w)
    {
        var job = await QueueAsync(app, client, w);
        await DrainAsync(app, w);
        await AssertSucceededAsync(app, w, job);
    }

    private static async Task<string?> QueueAsync(EcrApiFactory app, HttpClient client, World w)
    {
        using var response = await client.PostAsJsonAsync(Uri(w, "recalculate"), new { periodKey = Period(5) });
        await AssertOkAsync(app, "recalculate", response);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("jobId").GetString();
    }

    private static async Task AssertSucceededAsync(EcrApiFactory app, World w, string? job)
    {
        await using var db = w.Builder.CreateContext();
        var state = await db.JobProgresses.AsNoTracking().Where(j => j.JobId == job).Select(j => j.State).SingleAsync();
        Assert.True(state == "Succeeded", $"{job}: {state}\n{app.ErrorsText}");
    }

    private static async Task WorkflowAsync(EcrApiFactory app, HttpClient client, World w, string action, object body)
    {
        using var response = await client.PostAsJsonAsync(Uri(w, action), body);
        await AssertOkAsync(app, action, response);
        await DrainAsync(app, w);
    }

    /// <summary>F440: what the queue, the stored intents and the locks of the database look like when a job does not end.</summary>
    private static async Task<string> QueueStateAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var parts = await db.Database.SqlQueryRaw<string>(
            """
            SET NOCOUNT ON;
            DECLARE @own TABLE (session_id smallint, blocking_session_id smallint, wait_type nvarchar(60), wait_time int, sql_handle varbinary(64));
            INSERT INTO @own SELECT r.session_id, r.blocking_session_id, r.wait_type, r.wait_time, r.sql_handle FROM sys.dm_exec_requests AS r
             WHERE r.database_id = DB_ID() AND r.session_id <> @@SPID AND r.sql_handle IS NOT NULL;
            SELECT CONCAT('now: ', CONVERT(varchar(33), SYSUTCDATETIME(), 126)) AS Value
            UNION ALL
            SELECT CONCAT('jobs: ', (SELECT TOP (20) * FROM itg.JobProgress WHERE State IN ('Queued', 'Running') FOR JSON PATH))
            UNION ALL
            SELECT CONCAT('intents: ', (SELECT TOP (20) * FROM itg.RecalcOutbox WHERE DispatchedAt IS NULL FOR JSON PATH))
            UNION ALL
            SELECT CONCAT('application locks: ', (SELECT TOP (40) l.request_session_id AS session, l.resource_description AS resource,
                       l.request_mode AS mode, l.request_status AS state, s.status AS sessionState, s.last_request_end_time AS lastRequest
                  FROM sys.dm_tran_locks AS l JOIN sys.dm_exec_sessions AS s ON s.session_id = l.request_session_id
                 WHERE l.resource_type = 'APPLICATION' AND l.resource_database_id = DB_ID() FOR JSON PATH))
            UNION ALL
            SELECT CONCAT('waiting: ', (SELECT TOP (20) r.session_id AS session, r.blocking_session_id AS blockedBy, r.wait_type AS wait, r.wait_time AS ms,
                       LEFT(q.text, 300) AS text
                  FROM @own AS r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS q FOR JSON PATH))
            """).ToListAsync();
        return string.Join('\n', parts);
    }

    /// <summary>Waits for the document's jobs and the intents that become jobs.</summary>
    private static async Task DrainAsync(EcrApiFactory app, World w)
    {
        var id = w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture);
        var (job, intent) = ($"~doc{id}-", $"doc{id}:");
        var until = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            await using var db = w.Builder.CreateContext();
            var open = await db.JobProgresses.AsNoTracking()
                .Where(j => (j.TargetKey!.Contains(job) || j.JobId.Contains(job)) && (j.State == "Queued" || j.State == "Running"))
                .Select(j => j.JobId).ToListAsync();
            open.AddRange(await db.RecalcOutbox.AsNoTracking()
                .Where(i => i.DedupKey.StartsWith(intent) && i.DispatchedAt == null).Select(i => i.DedupKey).ToListAsync());
            if (open.Count == 0)
            {
                break;
            }

            if (DateTime.UtcNow >= until)
            {
                Assert.Fail($"Not finished: {string.Join(", ", open)}\n{await QueueStateAsync(w)}\n{app.ErrorsText}");
            }

            await Task.Delay(150);
        }

        for (var m = 1; m <= Months; m++)
        {
            await DocumentRecalculationWait.UntilSettledAsync(app, w.Doc.DocumentId, Period(m));
        }
    }

    private static async Task<decimal?> ShownAsync(HttpClient client, World w, int month)
        => Value(await RowAsync(client, w, w.Results[month], w.Results[month] == w.Inputs[month] ? w.RowKey : null), "ZRES");

    private static async Task<decimal?> MonthResultAsync(HttpClient client, World w)
        => Value(await RowAsync(client, w, w.Inputs[5]), "X_M05");

    private static async Task<decimal?> ResultAsync(HttpClient client, World w, int month, string column)
        => Value(await RowAsync(client, w, w.Results[month]), column);

    private static async Task<JsonElement> RowAsync(HttpClient client, World w, long tableInstanceId, string? rowKey = null)
    {
        using var response = await client.GetAsync(Uri(w, "tables/" + tableInstanceId.ToString(CultureInfo.InvariantCulture)));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return Assert.Single(
            JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray(),
            r => rowKey is null || r.GetProperty("rowKey").GetString() == rowKey).Clone();
    }

    private static decimal? Value(JsonElement row, string column)
        => row.GetProperty("cells").TryGetProperty(column, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.Number => value.GetDecimal(),
                JsonValueKind.String => decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture),
                _ => null,
            }
            : null;

    private static Uri Uri(World w, string tail)
        => new($"/api/v1/documents/{w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/{tail}", UriKind.Relative);

    private static async Task AssertOkAsync(EcrApiFactory app, string what, HttpResponseMessage response)
        => Assert.True(
            response.IsSuccessStatusCode,
            $"{what}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

    /// <param name="services">Replaced services.</param>
    /// <param name="keepRuns">Replaced runs stay in the table, so that runs can be counted; otherwise they are removed at once.</param>
    /// <param name="revisionWindow">How long revisions are kept in memory; not given - the setting of the product.</param>
    private EcrApiFactory Boot(Action<IServiceCollection>? services = null, bool keepRuns = false, TimeSpan? revisionWindow = null)
    {
        Environment.SetEnvironmentVariable(FlagVariable, "true");
        try
        {
            var app = new EcrApiFactory(sql, revisionWindow: revisionWindow)
            {
                ExtraServices = services,
                Settings = keepRuns
                    ? new Dictionary<string, string> { [SupersededPurgeOptions.EnabledKey] = "false" }
                    : new Dictionary<string, string>(),
            };
            using var warm = app.CreateClient();
            return app;
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        await AssertOkAsync(app, "login", login);
        return client;
    }

    // -- arrange ------------------------------------------------------------

    /// <param name="place">Where the column of the whole year is.</param>
    /// <param name="withReader">Another methodology reads the shared result: in the run of January and in the run of May.</param>
    /// <param name="rowMode">Whether people add rows.</param>
    /// <param name="withStatus">The table has a STATUS, and the result of the year counts only its rows with ON.</param>
    private async Task<World> ArrangeAsync(SharedColumn place, bool withReader = false, TableRowMode rowMode = TableRowMode.Fixed, bool withStatus = false)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Period(1), columnCount: 1, rowCount: 1, rowMode: rowMode, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 0);
        var home = place == SharedColumn.InYearTable
            ? await builder.AddTableAsync(doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 1, rowCount: 1)
            : doc;

        var inputs = new Dictionary<int, long> { [1] = doc.TableInstanceId };
        var results = new Dictionary<int, long> { [1] = home.TableInstanceId };
        for (var m = 2; m <= Months; m++)
        {
            inputs[m] = (await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Period(m)))).TableInstanceId;
            results[m] = ReferenceEquals(home, doc)
                ? inputs[m]
                : (await builder.AddPeriodInstanceAsync(home, new PeriodKey(Period(m)))).TableInstanceId;
        }

        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        var input = new ColumnDef(doc.TableDefId, EcrCode.Create("IN_M05"), Name("IN"), 15, CellDataType.Decimal);
        input.SetMonth(true, 5);
        var ofMay = new ColumnDef(doc.TableDefId, EcrCode.Create("X_M05"), Name("X"), 35, CellDataType.Calculated);
        ofMay.SetMonth(true, 5);
        var shared = new ColumnDef(home.TableDefId, EcrCode.Create("ZRES"), Name("ZRES"), 99, CellDataType.Calculated);
        var readers = MonthsOfReaders.Select(m =>
        {
            var column = new ColumnDef(home.TableDefId, EcrCode.Create($"Y_M0{m}"), Name("Y"), 50 + m, CellDataType.Calculated);
            column.SetMonth(true, (byte)m);
            return column;
        }).ToArray();
        db.ColumnDefs.AddRange(input, ofMay, shared);
        if (withReader)
        {
            db.ColumnDefs.AddRange(readers);
        }

        if (withStatus)
        {
            db.ColumnDefs.Add(new ColumnDef(doc.TableDefId, EcrCode.Create("STATUS"), Name("STATUS"), 5, CellDataType.String));
        }

        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {doc.TemplateVersionId}");

        var source = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var target = await db.TableDefs.Where(t => t.Id == home.TableDefId).Select(t => t.Code).SingleAsync();
        await PublishAsync(db, $"rows from {source};\noutput X: kg = row.IN[5] * 3;", "X", ofMay);
        var yearMethodology = await PublishAsync(
            db,
            place == SharedColumn.InYearTable
                ? $"rows from {target};\ntable Src = {source};\noutput Z: kg = Sum(Src.IN[5]) * 2;"
                : $"rows from {source}{(withStatus ? " active when row.STATUS == \"ON\"" : string.Empty)};\noutput Z: kg = row.IN[5] * 2;",
            "Z", shared);
        if (withReader)
        {
            var reader = await PublishAsync(db, $"rows from {target};\noutput Y: kg = row.ZRES + 1;", "Y", readers);
            db.MethodologyDependencies.Add(new MethodologyDependency(reader, yearMethodology));
            await db.SaveChangesAsync();
        }

        return new World(
            builder, doc, inputs, results,
            await AddUserAsync(db, doc.ProjectId, GrantLevel.Submit),
            await AddUserAsync(db, doc.ProjectId, GrantLevel.Approve, "Document.Reopen"))
        {
            RowKey = await db.TableRows.Where(r => r.TableInstanceId == doc.TableInstanceId).Select(r => r.RowKeyValue).SingleAsync(),
        };
    }

    private static async Task<int> PublishAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, string text, string output, params ColumnDef[] columns)
    {
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));

        var methodology = new Methodology(EcrCode.Create("YR" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()), Name("script"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var row = new MethodologyOutput(version.Id, EcrCode.Create(output), unit, 1);
        row.SetPerSubstance(false);
        db.MethodologyOutputs.Add(row);
        db.CalculationBindings.AddRange(columns.Select(c => new CalculationBinding(c.TableDefId, c.Id, methodology.Id, output, "{}")));
        db.MethodologyReadTables.AddRange(compiled.Script!.ReadTables.Select(code => new MethodologyReadTable(version.Id, code)));
        await db.SaveChangesAsync();
        return methodology.Id;
    }

    private static async Task<string> AddUserAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, int projectId, GrantLevel level, params string[] permissions)
    {
        var name = $"yr_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        var role = new Role(EcrCode.Create($"YR{Guid.NewGuid():N}"[..14]), Name("year result"));
        db.Users.Add(user);
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        db.RolePermissions.AddRange(permissions.Append("Document.View").Select(p => new RolePermission(role.Id, p)));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, level));
        await db.SaveChangesAsync();
        return name;
    }

    private static int Period(int month) => (Year * 100) + month;

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
