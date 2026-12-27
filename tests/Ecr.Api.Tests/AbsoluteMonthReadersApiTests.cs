// tests/Ecr.Api.Tests/AbsoluteMonthReadersApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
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
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// Formulas read a fixed month, <c>[Period:#1]</c> to <c>[Period:#12]</c>, in a table whose columns are kept once a year: by the layout of the version, or by
/// the setting <c>Collection:MonthColumnRouting</c>. After an edit each month that reads the value holds the new number, whatever page it was made on.
/// </summary>
/// <remarks>
/// A document holds a formula for each of the twelve months. The edits come one by one, and the next one waits until the jobs of the one before are over,
/// so a number that is new was calculated for its own edit.
/// </remarks>
[Collection("SqlServer")]
public sealed class AbsoluteMonthReadersApiTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string Password = "Absolute-Month-26!";
    private const int May = 5;
    private const int OwnPage = 0;
    private const decimal Old = 5m;
    private const decimal New = 7m;

    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly int[] AllMonths = [.. Enumerable.Range(1, 12)];

    /// <summary>What <c>[Period:#k]</c> reads.</summary>
    public enum Reads
    {
        /// <summary>A column of no month.</summary>
        Common,

        /// <summary>The column of the month k.</summary>
        OwnMonth,

        /// <summary>The column of the month after k.</summary>
        OtherMonth,
    }

    /// <param name="reads">What the formulas read.</param>
    /// <param name="layout">In a year the formulas are in columns of the year and of months; with a page per month in one column of each page.</param>
    /// <param name="setting"><c>Collection:MonthColumnRouting</c>.</param>
    /// <param name="page">The month whose page is edited; 0 - the page of the month k.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "absolute-month-reads-column-of-year")]
    [InlineData(Reads.Common, TemplateLayout.YearWithMonthColumns, false, 1)]
    [InlineData(Reads.Common, TemplateLayout.YearWithMonthColumns, true, 1)]
    [InlineData(Reads.Common, TemplateLayout.PerMonthCopies, true, 1)]
    [InlineData(Reads.Common, TemplateLayout.PerMonthCopies, true, 10)]
    [InlineData(Reads.OwnMonth, TemplateLayout.YearWithMonthColumns, false, 1)]
    [InlineData(Reads.OwnMonth, TemplateLayout.YearWithMonthColumns, true, 1)]
    [InlineData(Reads.OwnMonth, TemplateLayout.PerMonthCopies, true, 1)]
    [InlineData(Reads.OwnMonth, TemplateLayout.PerMonthCopies, true, 10)]
    [InlineData(Reads.OwnMonth, TemplateLayout.PerMonthCopies, true, OwnPage)]
    [InlineData(Reads.OtherMonth, TemplateLayout.YearWithMonthColumns, false, 1)]
    [InlineData(Reads.OtherMonth, TemplateLayout.YearWithMonthColumns, true, 1)]
    [InlineData(Reads.OtherMonth, TemplateLayout.PerMonthCopies, true, 1)]
    [InlineData(Reads.OtherMonth, TemplateLayout.PerMonthCopies, true, 10)]
    public async Task An_edit_reaches_every_formula_that_reads_the_column_in_a_fixed_month(Reads reads, TemplateLayout layout, bool setting, int page)
    {
        var seen = await EditAsync(reads, layout, setting, page, AllMonths, approved: null).ConfigureAwait(true);

        Assert.True(seen.Status.Values.All(s => s == HttpStatusCode.OK), seen.Text);
        Assert.True(seen.Cells.All(c => c.Value == New), seen.Text);
    }

    /// <summary>
    /// The same with May approved. Its numbers stay, and an edit it doesn't allow changes nothing. The other months hold the new number. A number of the
    /// whole year is only written down, and so is what the page calls out of date: other rules decide about them.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "absolute-month-reads-column-of-year")]
    [InlineData(Reads.Common, TemplateLayout.YearWithMonthColumns, false)]
    [InlineData(Reads.Common, TemplateLayout.PerMonthCopies, true)]
    [InlineData(Reads.OwnMonth, TemplateLayout.YearWithMonthColumns, false)]
    [InlineData(Reads.OwnMonth, TemplateLayout.PerMonthCopies, true)]
    [InlineData(Reads.OtherMonth, TemplateLayout.YearWithMonthColumns, false)]
    [InlineData(Reads.OtherMonth, TemplateLayout.PerMonthCopies, true)]
    public async Task An_approved_month_that_reads_a_fixed_month_keeps_its_number(Reads reads, TemplateLayout layout, bool setting)
    {
        // In a year May itself has the formulas of 5 and of 11.
        int[] months = [1, May, 10, 11];
        var seen = await EditAsync(reads, layout, setting, 1, months, approved: May).ConfigureAwait(true);

        Assert.True(seen.Status.Values.All(s => s is HttpStatusCode.OK or HttpStatusCode.Forbidden), seen.Text);
        Assert.True(seen.Cells.Where(c => c.Month == May).All(c => c.Value == Old), seen.Text);
        Assert.True(
            seen.Cells.Where(c => c.Month != May && !c.OfYear)
                .All(c => c.Value == (months.Contains(c.K) && seen.Status[c.K] == HttpStatusCode.OK ? New : Old)),
            seen.Text);
    }

    /// <summary>A stored number of the formula that reads the month <paramref name="K"/>.</summary>
    private sealed record Cell(string Column, int K, int Month, bool OfYear, decimal? Value);

    /// <summary>A formula column; <paramref name="Month"/>: its month, <c>null</c> - it has none.</summary>
    private sealed record Reader(string Code, int K, int? Month);

    private sealed record Seen(Dictionary<int, HttpStatusCode> Status, List<Cell> Cells, string Text);

    private sealed record World(
        TestDocumentBuilder Builder, TestDocument Doc, string UserName, string RowKey, Dictionary<int, long> InstanceIds,
        (int Id, string Code) Common, (int Id, string Code)[] OfMonth, List<Reader> Readers, bool IsYear);

    private async Task<Seen> EditAsync(Reads reads, TemplateLayout layout, bool setting, int page, int[] months, int? approved)
    {
        var w = await ArrangeAsync(reads, layout).ConfigureAwait(false);
        try
        {
            using var app = new EcrApiFactory(sql)
            {
                Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = setting ? "true" : "false" },
            };
            using var client = app.CreateClient();
            using (var login = await client.PostAsJsonAsync(
                       new Uri("/api/v1/login/local", UriKind.Relative), new { userName = w.UserName, password = Password }).ConfigureAwait(false))
            {
                Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
            }

            // A person calculates the whole project: this is where the old number of every formula comes from.
            await CalculateProjectAsync(w, client, app).ConfigureAwait(false);
            var before = await CellsAsync(w).ConfigureAwait(false);
            Assert.True(
                before.All(c => c.Value == Old),
                $"The calculation of the project has to give {Old} to every formula.\n{Table(before)}"
                + $"\n{await StateAsync(w).ConfigureAwait(false)}\n{app.ErrorsText}");
            if (approved is { } month)
            {
                await ApproveAsync(w, month).ConfigureAwait(false);
            }

            var status = new Dictionary<int, HttpStatusCode>();
            var answers = new StringBuilder();
            if (reads == Reads.Common)
            {
                var (code, answer) = await PatchAsync(w, client, page == OwnPage ? 1 : page, w.Common.Code).ConfigureAwait(false);
                answers.AppendLine(CultureInfo.InvariantCulture, $"  common column: {(int)code} {answer}");
                foreach (var k in AllMonths)
                {
                    status[k] = code;
                }

                months = AllMonths;
                await QuietAsync(w, polls: 10).ConfigureAwait(false);
            }
            else
            {
                foreach (var k in months)
                {
                    var (code, answer) = await PatchAsync(w, client, page == OwnPage ? k : page, ColumnOf(w, reads, k).Code).ConfigureAwait(false);
                    status[k] = code;
                    answers.AppendLine(CultureInfo.InvariantCulture, $"  column that #{k} reads: {(int)code} {answer}");
                    await QuietAsync(w, polls: 10).ConfigureAwait(false);
                }
            }

            // A job that comes late: fifteen quiet seconds, unless every number is new already.
            var after = await CellsAsync(w).ConfigureAwait(false);
            if (!after.All(c => c.Value == New))
            {
                await QuietAsync(w, polls: 75).ConfigureAwait(false);
                after = await CellsAsync(w).ConfigureAwait(false);
            }

            var outOfDate = await OutOfDateAsync(w, client).ConfigureAwait(false);
            var onPage = page == OwnPage ? "of the month k" : page.ToString(CultureInfo.InvariantCulture);
            var withApproved = approved is { } a ? $", month {a} is approved" : string.Empty;
            var text = $"""
                {reads}, {layout}, setting {setting}, page {onPage}{withApproved}: {Old} becomes {New}.
                {answers}
                Numbers by formula (T: a column without a month, O and X: a column of a month), as month=number:
                {Table(after)}
                Out of date by the page: {outOfDate}
                {await StateAsync(w).ConfigureAwait(false)}
                server: {app.ErrorsText}
                """;
            output.WriteLine(text);
            return new Seen(status, after, text);
        }
        finally
        {
            await using var db = w.Builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [w.Doc.TemplateVersionId]).ConfigureAwait(false);
        }
    }

    private static (int Id, string Code) ColumnOf(World w, Reads reads, int k)
        => reads switch
        {
            Reads.Common => w.Common,
            Reads.OwnMonth => w.OfMonth[k - 1],
            _ => w.OfMonth[k % 12],
        };

    /// <summary>A document of twelve open months. Every column that can be typed holds the old number in the month that keeps it.</summary>
    private async Task<World> ArrangeAsync(Reads reads, TemplateLayout layout)
    {
        const int Year = 2026;
        var ofYear = layout == TemplateLayout.YearWithMonthColumns;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            (Year * 100) + 1, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);
        var instances = new Dictionary<int, long> { [1] = doc.TableInstanceId };
        var rows = new Dictionary<int, long> { [1] = doc.RowIds[0] };

        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        foreach (var month in AllMonths)
        {
            var key = (Year * 100) + month;
            var period = month == 1
                ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == key).ConfigureAwait(false)
                : db.Periods.Add(new Period(
                    doc.ProjectId, new PeriodKey(key), (byte)month,
                    new DateOnly(Year, month, 1), new DateOnly(Year, month, DateTime.DaysInMonth(Year, month)))).Entity;
            period.AdvanceTo(PeriodState.Open, Now);
        }

        var userName = $"abs_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"ABS{Guid.NewGuid():N}"[..14]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Fixed months" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, "Calculation.Recalculate"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Submit));
        await db.SaveChangesAsync().ConfigureAwait(false);

        foreach (var month in AllMonths.Skip(1))
        {
            var other = await builder.AddPeriodInstanceAsync(doc, new PeriodKey((Year * 100) + month)).ConfigureAwait(false);
            instances[month] = other.TableInstanceId;
        }

        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        var instanceIds = instances.Values.ToList();
        foreach (var row in await db.TableRows.AsNoTracking()
                     .Where(r => instanceIds.Contains(r.TableInstanceId) && r.RowKeyValue == rowKey)
                     .Select(r => new { r.PeriodKeyValue, r.Id }).ToListAsync().ConfigureAwait(false))
        {
            rows[row.PeriodKeyValue % 100] = row.Id;
        }

        var codes = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId)
            .ToDictionaryAsync(c => c.Id, c => c.Code).ConfigureAwait(false);
        var common = (doc.ColumnDefIds[1], codes[doc.ColumnDefIds[1]]);
        var ofMonth = AllMonths.Select(m => (Id: doc.MonthColumnDefIds[m - 1], Code: codes[doc.MonthColumnDefIds[m - 1]])).ToArray();
        db.CellValues.Add(ValueOf(1, common.Item1));
        foreach (var month in AllMonths)
        {
            db.CellValues.Add(ValueOf(month, ofMonth[month - 1].Id));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        // In a year: a column of the year, one of the month k itself and one of another month. Otherwise one column, and every page shows it.
        List<Reader> readers =
        [
            .. AllMonths.SelectMany(k => ofYear
                ? new Reader[] { new($"T_{k:00}", k, null), new($"O_{k:00}", k, k), new($"X_{k:00}", k, ((k + 5) % 12) + 1) }
                : [new Reader($"T_{k:00}", k, null)]),
        ];
        var world = new World(builder, doc, userName, rowKey, instances, common, ofMonth, readers, ofYear);
        var order = 100;
        foreach (var reader in readers)
        {
            var column = new ColumnDef(
                doc.TableDefId, EcrCode.Create(reader.Code), new LocalizedText(new Dictionary<string, string> { ["en"] = reader.Code }), order++,
                CellDataType.Formula);
            if (reader.Month is { } month)
            {
                column.SetMonth(true, (byte)month);
            }

            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var read = ColumnOf(world, reads, reader.K);
            var formula = new FormulaDef(
                doc.TableDefId, FormulaScope.Column, string.Create(CultureInfo.InvariantCulture, $"[Period:#{reader.K}].[{read.Code}]"),
                ExpressionDialect.Template);
            formula.AssignColumn(column.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 5, doc.TableDefId, rowKey: null, read.Id, filterJson: null, periodOffset: (short)reader.K, sortOrder: 0));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, layout)).ConfigureAwait(false);
        return world;

        CellValue ValueOf(int month, int columnId)
            => new(
                new CellAddress(new PeriodKey((Year * 100) + month), rows[month], columnId), doc.TableDefId, new CellValueData { ValueNumeric = Old });
    }

    /// <summary>The number of each formula in each month that has it; a formula of the year has one, in the first month.</summary>
    private static async Task<List<Cell>> CellsAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var stored = (await (
                    from cell in db.CellValues.AsNoTracking()
                    join column in db.ColumnDefs.AsNoTracking() on cell.ColumnDefId equals column.Id
                    join row in db.TableRows.AsNoTracking()
                        on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = row.PeriodKeyValue, R = row.Id }
                    where column.TableDefId == w.Doc.TableDefId && cell.IsCalculated && row.RowKeyValue == w.RowKey
                    select new { column.Code, Month = cell.PeriodKeyValue % 100, cell.ValueNumeric })
                .ToListAsync().ConfigureAwait(false))
            .ToDictionary(c => (c.Code, c.Month), c => c.ValueNumeric);
        return
        [
            .. from reader in w.Readers
               from month in reader.Month is { } own ? [own] : w.IsYear ? [1] : AllMonths
               select new Cell(reader.Code, reader.K, month, w.IsYear && reader.Month is null, stored.GetValueOrDefault((reader.Code, month))),
        ];
    }

    private static string Table(IEnumerable<Cell> cells)
    {
        return string.Join('\n', cells.GroupBy(c => c.Column).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"  {g.Key}: {string.Join(", ", g.Select(Line))}"));

        static string Line(Cell c)
            => string.Create(CultureInfo.InvariantCulture, $"{c.Month}={c.Value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "none"}");
    }

    private static async Task<(HttpStatusCode Status, string Answer)> PatchAsync(World w, HttpClient client, int page, string columnCode)
    {
        var instanceId = w.InstanceIds[page];
        var slice = await ReadAsync(client, $"/api/v1/documents/{w.Doc.DocumentId}/tables/{instanceId}").ConfigureAwait(false);
        using var parsed = JsonDocument.Parse(slice);
        var version = parsed.RootElement.GetProperty("rows").EnumerateArray()
            .First(r => r.GetProperty("rowKey").GetString() == w.RowKey).GetProperty("rowVersion").GetString()!;
        using var answer = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{w.Doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = instanceId,
                periodKey = 202600 + page,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = w.RowKey,
                        baseVersion = version,
                        cells = new[]
                        {
                            new
                            {
                                columnCode,
                                value = (object)New.ToString(CultureInfo.InvariantCulture),
                                expected = SeenCell.Of(slice, w.RowKey, columnCode),
                            },
                        },
                    },
                },
            }).ConfigureAwait(false);
        var text = await answer.Content.ReadAsStringAsync().ConfigureAwait(false);
        return (answer.StatusCode, answer.IsSuccessStatusCode ? "saved" : text);
    }

    /// <summary>Waits until no job of the document was seen for so many questions, five a second; two minutes at the most.</summary>
    private static async Task QuietAsync(World w, int polls)
    {
        var id = w.Doc.DocumentId;
        await using var db = w.Builder.CreateContext();
        var quiet = 0;
        for (var i = 0; i < 600 && quiet < polls; i++)
        {
            await Task.Delay(200).ConfigureAwait(false);
            var live = (await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM itg.JobProgress
                 WHERE (DocumentId = {id} OR TargetKey LIKE CONCAT('%doc', {id}, '-%')) AND State IN ('Queued', 'Running')
                """).ToListAsync().ConfigureAwait(false)).Single();
            quiet = live == 0 ? quiet + 1 : 0;
        }

        Assert.True(quiet >= polls, $"The jobs of the document do not end. {await StateAsync(w).ConfigureAwait(false)}");
    }

    private static async Task CalculateProjectAsync(World w, HttpClient client, EcrApiFactory app)
    {
        using var answer = await client.PostAsJsonAsync(
            new Uri($"/api/v1/projects/{w.Doc.ProjectId}/recalculate", UriKind.Relative), new { periodKey = (int?)null }).ConfigureAwait(false);
        var text = await answer.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(answer.StatusCode == HttpStatusCode.Accepted, $"{(int)answer.StatusCode}: {text}\n{app.ErrorsText}");
        using var parsed = JsonDocument.Parse(text);
        var job = parsed.RootElement.GetProperty("jobId").GetString()!;

        // This job does not carry the document.
        var state = "not found";
        await using var db = w.Builder.CreateContext();
        for (var i = 0; i < 600 && state is "not found" or "Queued" or "Running"; i++)
        {
            await Task.Delay(200).ConfigureAwait(false);
            state = (await db.Database.SqlQuery<string>($"SELECT State AS [Value] FROM itg.JobProgress WHERE JobId = {job}")
                .ToListAsync().ConfigureAwait(false)).SingleOrDefault() ?? "not found";
        }

        Assert.True(state == "Succeeded", $"The calculation of the project is {state}. {app.ErrorsText}");
        await QuietAsync(w, polls: 5).ConfigureAwait(false);
    }

    private static async Task ApproveAsync(World w, int month)
    {
        await using var db = w.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        var state = new ApprovalState(w.Doc.DocumentId, w.Doc.SheetDefId, 202600 + month);
        state.Submit(userId: 1, DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        var content = await new ApprovedContentStore(db).CaptureAsync(w.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(false);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
    }

    /// <summary>The months the card of the document calls out of date.</summary>
    private static async Task<string> OutOfDateAsync(World w, HttpClient client)
    {
        using var status = JsonDocument.Parse(
            await ReadAsync(client, $"/api/v1/documents/{w.Doc.DocumentId}/calc-status?periodKey=202601").ConfigureAwait(false));
        return $"resultsStale {status.RootElement.GetProperty("resultsStale")}, staleMonths {status.RootElement.GetProperty("staleMonths")}";
    }

    private static async Task<string> StateAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var id = w.Doc.DocumentId;
        var jobs = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(JobCode, ' ', State, ' ', TargetKey, ' ', Error, ' ', LEFT(Payload, 300)) AS Value
              FROM itg.JobProgress WHERE DocumentId = {id} OR TargetKey LIKE CONCAT('%doc', {id}, '-%')
            """).ToListAsync().ConfigureAwait(false);
        var errors = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == id)
            .Select(e => $"{e.RowKey} {e.Kind} {e.ErrorCode}").ToListAsync().ConfigureAwait(false);
        return $"jobs: {string.Join("\n      ", jobs)}\nerrors: {string.Join("; ", errors)}";
    }

    private static async Task<string> ReadAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode}\n{text}");
        return text;
    }
}
