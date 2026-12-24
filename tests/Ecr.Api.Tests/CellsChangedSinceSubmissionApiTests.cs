// tests/Ecr.Api.Tests/CellsChangedSinceSubmissionApiTests.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-source-changed-cells-in-grid: <c>GET …/sheets/{sheetDefId}/cells-changed-since-submission</c> - the cells of the opened sheet
/// whose value isn't the submitted one any more, stored values and results of methodologies alike.
/// </summary>
/// <remarks>
/// A year sheet is the case that tells the rule: January and November are submitted at different moments, May is a draft. A cell is
/// compared with the submission of ITS month. The real path: HTTP, access, journal, runs.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CellsChangedSinceSubmissionApiTests(SqlServerFixture sql)
{
    private const string Password = "Changed-Since-Submission-1!";
    private const string Output = "OUT_CSS";
    private const int Jan = 209901;
    private const int May = 209905;
    private const int Nov = 209911;

    private static readonly DateTime Now = new(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime JanSubmitted = new(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime NovSubmitted = new(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_year_sheet_compares_every_cell_with_the_submission_of_its_own_month()
    {
        var s = await ArrangeAsync();
        try
        {
            using var app = Boot();
            var all = await AddUserAsync(s, Jan, Nov);
            var janOnly = await AddUserAsync(s, Jan, Jan);

            var seen = await ReadAsync(app, s, all);

            // January: M1 changed, its result changed; the second row's result is the same number. November: only what came after
            // ITS submission and isn't the submitted number again. May is a draft: nothing.
            string[] expected =
            [
                $"{Jan} {s.Rows[0]} {s.Codes["M1"]} 10 SRC-A",
                $"{Jan} {s.Rows[0]} {s.Codes["CC1"]} 100 result",
                $"{Nov} {s.Rows[1]} {s.Codes["M11"]} 5 SRC-A",
            ];
            Assert.Equal(expected.Order(StringComparer.Ordinal), Cells(seen).Order(StringComparer.Ordinal));
            Assert.False(seen.GetProperty("moreCells").GetBoolean());

            // November's results were computed again and the run of its submission is gone: said, not guessed.
            Assert.Equal(1, seen.GetProperty("resultsNotCompared").GetInt32());

            // Who doesn't see November gets neither its cells nor its count.
            var narrow = await ReadAsync(app, s, janOnly);
            Assert.Equal(2, Cells(narrow).Count);
            Assert.All(Cells(narrow), c => Assert.StartsWith($"{Jan} ", c, StringComparison.Ordinal));
            Assert.Equal(0, narrow.GetProperty("resultsNotCompared").GetInt32());

            // November is returned: its marks go, January keeps its own.
            await using (var db = s.Builder.CreateContext())
            {
                var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == Nov);
                state.Reject(1, "again", NovSubmitted.AddDays(1));
                await db.SaveChangesAsync();
            }

            Assert.All(Cells(await ReadAsync(app, s, all)), c => Assert.StartsWith($"{Jan} ", c, StringComparison.Ordinal));

            // Submitted again: what is there now is the submitted value.
            await using (var db = s.Builder.CreateContext())
            {
                var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == Nov);
                state.Submit(1, NovSubmitted.AddDays(5));
                await db.SaveChangesAsync();
            }

            var again = await ReadAsync(app, s, all);
            Assert.All(Cells(again), c => Assert.StartsWith($"{Jan} ", c, StringComparison.Ordinal));
            Assert.Equal(0, again.GetProperty("resultsNotCompared").GetInt32());
        }
        finally
        {
            await CleanAsync(s);
        }
    }

    /// <summary>Another layout: one month, one copy per month; a sheet that isn't submitted answers with nothing.</summary>
    [Theory]
    [InlineData(DocumentStatus.Submitted, 1)]
    [InlineData(DocumentStatus.Draft, 0)]
    [InlineData(DocumentStatus.Approved, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_monthly_sheet_marks_only_while_it_is_submitted(DocumentStatus status, int expected)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202604, columnCount: 2, rowCount: 1);
        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
            if (status != DocumentStatus.Draft)
            {
                state.Submit(1, JanSubmitted);
            }

            if (status == DocumentStatus.Approved)
            {
                state.Approve(1, JanSubmitted.AddDays(2));
            }

            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var row = await RowKeysAsync(builder, doc.RowIds);
        await JournalAsync(builder, doc.DocumentId, Change(202604, doc.RowIds[0], row[0], doc.ColumnDefIds[1], JanSubmitted.AddHours(1), "3", "4"));
        var s = new Scenario(builder, doc, row, []);

        using var app = Boot();
        var seen = await ReadAsync(app, s, await AddUserAsync(s, 202604, 202604));

        Assert.Equal(expected, Cells(seen).Count);
    }

    private sealed record Scenario(TestDocumentBuilder Builder, TestDocument Doc, IReadOnlyList<string> Rows, Dictionary<string, string> Codes)
    {
        public int VersionId { get; init; }

        public Dictionary<int, long> Instances { get; init; } = [];
    }

    /// <summary>A year layout switches the routing on for every host that starts later.</summary>
    private static async Task CleanAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalculationRun SET Status = 'Superseded' WHERE ProjectId = {s.Doc.ProjectId} AND Status <> 'Superseded'");
    }

    private EcrApiFactory Boot()
    {
        const string flag = "ECR_Collection__MonthColumnRouting";
        Environment.SetEnvironmentVariable(flag, "false");
        try
        {
            return new EcrApiFactory(sql);
        }
        finally
        {
            Environment.SetEnvironmentVariable(flag, null);
        }
    }

    private static List<string> Cells(JsonElement answer)
        => [.. answer.GetProperty("cells").EnumerateArray().Select(c => string.Join(
            ' ',
            c.GetProperty("periodKey").GetInt32().ToString(CultureInfo.InvariantCulture),
            c.GetProperty("rowKey").GetString(),
            c.GetProperty("columnCode").GetString(),
            c.GetProperty("submittedValue").GetString() is { } number ? decimal.Parse(number, CultureInfo.InvariantCulture).ToString("0.####", CultureInfo.InvariantCulture) : "-",
            c.GetProperty("isResult").GetBoolean() ? "result" : c.GetProperty("source").GetString()))];

    private static async Task<JsonElement> ReadAsync(EcrApiFactory app, Scenario s, string userName, long? copy = null, int? opened = null)
    {
        using var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"login {userName}: {login.StatusCode}: {app.ErrorsText}");

        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/sheets/{s.Doc.SheetDefId}/cells-changed-since-submission?periodKey={opened ?? s.Doc.PeriodKey.Value}"
            + (copy is { } id ? $"&sheetCopyId={id}" : string.Empty),
            UriKind.Relative));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}\n{text}\n{app.ErrorsText}");

        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Jan, columnCount: 2, rowCount: 2, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        var codes = new Dictionary<string, string>();
        int versionId;
        await using (var db = builder.CreateContext())
        {
            var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var methodology = new Methodology(EcrCode.Create($"CSS{tag}"), Name("Changed since submission"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
            db.MethodologyVersions.Add(version);
            foreach (var m in new[] { 1, 5, 11 })
            {
                var column = new ColumnDef(
                    doc.TableDefId, EcrCode.Create($"CC{m}_{doc.TableDefId}"), Name($"CC{m}"), 100 + m, CellDataType.Calculated);
                column.SetMonth(true, (byte)m);
                db.ColumnDefs.Add(column);
                await db.SaveChangesAsync();
                codes[$"CC{m}"] = column.Code;
                db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, column.Id, methodology.Id, Output, m == 5 ? "{}" : RuleOf(doc, "A")));
            }

            var template = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
            db.Entry(template).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = 209900 + m;
                var period = key == Jan
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Jan)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m, new DateOnly(2099, m, 1),
                        new DateOnly(2099, m, DateTime.DaysInMonth(2099, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            await db.SaveChangesAsync();
            versionId = version.Id;

            // The rule of the bindings asks for an entered column that isn't a month column: the year keeps it in January alone.
            foreach (var row in doc.RowIds)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, IsCalculated, IsEmpty)
                    VALUES ({Jan}, {row}, {doc.ColumnDefIds[0]}, {doc.TableDefId}, {"A"}, 0, 0)
                    """);
            }

            foreach (var m in new[] { 1, 5, 11 })
            {
                var id = doc.MonthColumnDefIds[m - 1];
                codes[$"M{m}"] = await db.ColumnDefs.Where(c => c.Id == id).Select(c => c.Code).SingleAsync();
            }
        }

        var may = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(May));
        var nov = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov));
        var rows = await RowKeysAsync(builder, doc.RowIds);
        var (m1, m5, m11) = (doc.MonthColumnDefIds[0], doc.MonthColumnDefIds[4], doc.MonthColumnDefIds[10]);

        // Part of what November submits. Written first: the writer stamps nothing on a submitted sheet earlier than its submission.
        await JournalAsync(builder, doc.DocumentId, Change(Nov, nov.RowIds[0], rows[0], m11, JanSubmitted.AddDays(2), "1", "2"));
        await using (var db = builder.CreateContext())
        {
            var january = new ApprovalState(doc.DocumentId, doc.SheetDefId, Jan);
            january.Submit(1, JanSubmitted);
            var november = new ApprovalState(doc.DocumentId, doc.SheetDefId, Nov);
            november.Submit(1, NovSubmitted);
            db.ApprovalStates.AddRange(january, november);
            await db.SaveChangesAsync();
        }

        await JournalAsync(
            builder, doc.DocumentId,
            Change(Jan, doc.RowIds[0], rows[0], m1, JanSubmitted.AddDays(1), "10", "11"),
            Change(May, may.RowIds[0], rows[0], m5, JanSubmitted.AddDays(1), "1", "2"),
            Change(Nov, nov.RowIds[0], rows[0], m11, NovSubmitted.AddHours(1), "2", "9"),
            Change(Nov, nov.RowIds[0], rows[0], m11, NovSubmitted.AddHours(2), "9", "2"), // the submitted number again
            Change(Nov, nov.RowIds[1], rows[1], m11, NovSubmitted.AddHours(1), "5", "6"));

        // January: the run of the submission (100 and 7) and today's (120 and 7). November: only today's, made after its submission.
        await RunAsync(builder, doc, versionId, Jan, JanSubmitted.AddHours(-1), current: false, (doc.TableInstanceId, rows[0], 100m), (doc.TableInstanceId, rows[1], 7m));
        await RunAsync(builder, doc, versionId, Jan, JanSubmitted.AddDays(3), current: true, (doc.TableInstanceId, rows[0], 120m), (doc.TableInstanceId, rows[1], 7m));
        await RunAsync(builder, doc, versionId, Nov, NovSubmitted.AddDays(3), current: true, (nov.TableInstanceId, rows[0], 55m));

        return new Scenario(builder, doc, rows, codes)
        {
            VersionId = versionId,
            Instances = new Dictionary<int, long> { [Jan] = doc.TableInstanceId, [May] = may.TableInstanceId, [Nov] = nov.TableInstanceId },
        };
    }

    private static async Task RunAsync(
        TestDocumentBuilder builder, TestDocument doc, int versionId, int period, DateTime finished, bool current,
        params (long Instance, string Row, decimal Value)[] numbers)
        => await RunAsync(
            builder, doc, period, finished, current, wholeProject: false,
            [.. numbers.Select(n => new Number(versionId, n.Instance, n.Row, Output, n.Value))]);

    private static string RuleOf(TestDocument doc, string text)
        => $"{{\"{doc.ColumnDefIds[0].ToString(CultureInfo.InvariantCulture)}\":\"{text}\"}}";

    private sealed record Number(int VersionId, long Instance, string Row, string Code, decimal Value);

    private static async Task RunAsync(
        TestDocumentBuilder builder, TestDocument doc, int period, DateTime finished, bool current, bool wholeProject, params Number[] numbers)
    {
        await using var db = builder.CreateContext();
        var run = new CalculationRun(
            doc.ProjectId, period, triggeredByUserId: null, finished.AddMinutes(-1), wholeProject ? null : doc.DocumentId);
        run.Complete("Succeeded", finished, "{}", errorMessage: null);
        if (current)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE calc.CalculationRun SET Status = {CalculationRun.SupersededStatus}
                 WHERE ProjectId = {doc.ProjectId} AND PeriodKey = {period} AND DocumentId = {doc.DocumentId} AND Status = {CalculationRun.CurrentStatus}
                """);
            run.MakeCurrent();
        }

        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        if (!current)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalculationRun SET Status = {CalculationRun.SupersededStatus} WHERE Id = {run.Id}");
        }

        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        foreach (var n in numbers)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO calc.CalculationResult
                    (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {n.VersionId}, {period}, {doc.DocumentId},
                        {n.Row}, {n.Code}, {n.Value}, {unit}, {n.Instance})
                """);
        }
    }

    private static async Task<IReadOnlyList<string>> RowKeysAsync(TestDocumentBuilder builder, IReadOnlyList<long> ids)
    {
        await using var db = builder.CreateContext();
        return await db.TableRows.AsNoTracking().Where(r => ids.Contains(r.Id)).OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync();
    }

    private static async Task JournalAsync(TestDocumentBuilder builder, long documentId, params CellChangeRecord[] records)
    {
        await using var db = builder.CreateContext();
        await new AuditWriter(db).WriteCellChangesAsync([.. records.Select(r => r with { DocumentId = documentId })], CancellationToken.None);
    }

    private static CellChangeRecord Change(int period, long rowId, string rowKey, int column, DateTime at, string? old, string? now)
        => new(
            at, new CellAddress(new PeriodKey(period), rowId, column), DocumentId: 0, rowKey, old, now, ChangedByUserId: 1,
            CellChangeOrigins.Integration, IsLateEdit: false, CorrelationId: null, Reason: "SRC-A");

    private static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

    private static async Task<string> AddUserAsync(Scenario s, int from, int to)
    {
        var userName = $"css_{Guid.NewGuid():N}"[..20];
        await using var db = s.Builder.CreateContext();
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"CSS{Guid.NewGuid():N}"[..14]), Name("Changed since submission"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(RoleAssignmentScope.Create([s.Doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Submit));
        await db.SaveChangesAsync();

        return userName;
    }
}
