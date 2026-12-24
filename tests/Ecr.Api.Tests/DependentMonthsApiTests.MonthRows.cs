// tests/Ecr.Api.Tests/DependentMonthsApiTests.MonthRows.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-month-rows-two-numbers: a year sheet may hold a table whose months are ROWS. It is one table of the year: a value is the same in every
/// month (where it is kept), and the month of its row decides whether it may change (who locks it). Such a table was of the layout Static,
/// where every month has a table of its own; <c>RowMonthFill</c> gives the ones that prove their months the layout of a year table.
/// </summary>
public sealed partial class DependentMonthsApiTests
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    [InlineData(TableLayoutKind.MonthsInColumns, false, true)]
    [InlineData(TableLayoutKind.PerPeriodInstance, false, true)]
    [InlineData(TableLayoutKind.PerPeriodInstance, true, true)]
    [InlineData(TableLayoutKind.Static, false, false)]
    public async Task A_value_of_a_year_sheet_is_the_same_in_every_month(TableLayoutKind layout, bool rowMonths, bool same)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var november = await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(November)).ConfigureAwait(true);
        await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(November + 1)).ConfigureAwait(true);   // December works M12 out
        await MakeYearTableAsync(s, layout, rowMonths ? [10, 11] : []).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 3m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        // M12 = FUEL * 2: typed and calculated, as the person sees them in October and in November.
        var october = await RowTextAsync(client, s, s.Doc.TableInstanceId, 0).ConfigureAwait(true);
        Assert.Equal((3m, 6m), (NumberIn(october, s, Fuel), NumberIn(october, s, "M12")));
        var other = await RowTextAsync(client, s, november.TableInstanceId, 0).ConfigureAwait(true);
        decimal?[] expected = same ? [3m, 6m] : [null, null];
        Assert.True(
            expected.SequenceEqual([NumberIn(other, s, Fuel), NumberIn(other, s, "M12")]),
            $"typed 3 in October, opened in November: {other}");
    }

    /// <summary>October is open on the screen; January is approved: its rows are locked, the rows of December are not.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task An_approved_month_locks_its_own_rows_only()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [1, 12]).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 4m))).ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 1, (Free, 8m))).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, row: 0, (Free, 9m))).ConfigureAwait(true);

        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal(4m, NumberIn(await RowTextAsync(client, s, s.Doc.TableInstanceId, 0).ConfigureAwait(true), s, Free));
        Assert.Equal(8m, NumberIn(await RowTextAsync(client, s, s.Doc.TableInstanceId, 1).ConfigureAwait(true), s, Free));
    }

    /// <summary>
    /// Opening stocks: November takes over October, December takes over November. November is approved, then October changes: November keeps
    /// its number, and December calculates with THAT number, not with the one November would have today.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task A_later_row_reads_the_approved_number_of_the_row_before()
    {
        var s = await ArrangeAsync(rows: 3).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [10, 11, 12]).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            foreach (var row in new[] { 1, 2 })
            {
                var formula = new FormulaDef(
                    s.Doc.TableDefId, FormulaScope.Cell,
                    $"[{s.TableCode}].[{s.RowKeys[row - 1]}].[{s.ColumnCodes[Free]}]", ExpressionDialect.Template);
                formula.AssignCell(s.Doc.RowDefIds[row], s.ColumnIds[Free]);
                db.FormulaDefs.Add(formula);
                await db.SaveChangesAsync().ConfigureAwait(true);
                db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                    formula.Id, dependsOnKind: 0, s.Doc.TableDefId, s.RowKeys[row - 1], s.ColumnIds[Free],
                    filterJson: null, periodOffset: null, sortOrder: 0));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 5m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        var before = await FreeOfRowsAsync(client, s).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var errors = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == s.Doc.DocumentId)
                .Select(e => $"{e.RowKey} {e.Kind} {e.ErrorCode}").ToListAsync().ConfigureAwait(true);
            Assert.True(before.SequenceEqual([5m, 5m, 5m]), $"{string.Join(", ", before)}; {string.Join("; ", errors)}");
        }

        await SetStatusAsync(s, 11, DocumentStatus.Approved).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 7m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        Assert.Equal([7m, 5m, 5m], await FreeOfRowsAsync(client, s).ConfigureAwait(true));
    }

    /// <summary>
    /// A table of a version made before rows could have a month: a value typed in October is missing in November. The fill leaves it alone while
    /// such a value exists - it would not be seen any more - and then makes one table of the year of it, each row with its month.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task An_old_table_that_names_its_months_becomes_one_table_of_the_year()
    {
        var s = await ArrangeAsync(rows: 12).ConfigureAwait(true);
        var november = await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(November)).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.Static, []).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET RowMode = {(int)TableRowMode.Fixed} WHERE Id = {s.Doc.TableDefId}").ConfigureAwait(true);
            for (var month = 1; month <= 12; month++)
            {
                var label = JsonSerializer.Serialize(new { en = CultureInfo.GetCultureInfo("en-US").DateTimeFormat.GetMonthName(month) });
                await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET LabelL10n = {label} WHERE Id = {s.Doc.RowDefIds[month - 1]}").ConfigureAwait(true);
            }
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        var key = $"Test.RowMonths.{s.Doc.TemplateVersionId.ToString(CultureInfo.InvariantCulture)}";
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 3m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Null(NumberIn(await RowTextAsync(client, s, november.TableInstanceId, 0).ConfigureAwait(true), s, Free));

        Assert.Equal(0, await FillAsync(app, s, key).ConfigureAwait(true));
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"DELETE FROM doc.CellValue WHERE PeriodKey = {View} AND TableRowId IN (SELECT Id FROM doc.TableRow WHERE PeriodKey = {View} AND TableInstanceId = {s.Doc.TableInstanceId})")
                .ConfigureAwait(true);
        }

        Assert.Equal(1, await FillAsync(app, s, key).ConfigureAwait(true));
        Assert.Equal(0, await FillAsync(app, s, key).ConfigureAwait(true));

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 4m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal(4m, NumberIn(await RowTextAsync(client, s, november.TableInstanceId, 0).ConfigureAwait(true), s, Free));
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, row: 0, (Free, 9m))).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 1, (Free, 8m))).ConfigureAwait(true);
    }

    /// <summary>
    /// The start of this build leaves such a table alone: its fill does not compare the months yet, and an approved month could show other numbers.
    /// ⛔ Lane fx-month-rows-two-numbers brings the repaired fill: with it this test is removed or turned around.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task The_start_of_the_application_does_not_record_months_yet()
    {
        var s = await ArrangeAsync(rows: 12).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.Static, []).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET RowMode = {(int)TableRowMode.Fixed} WHERE Id = {s.Doc.TableDefId}").ConfigureAwait(true);
            for (var month = 1; month <= 12; month++)
            {
                var label = JsonSerializer.Serialize(new { en = CultureInfo.GetCultureInfo("en-US").DateTimeFormat.GetMonthName(month) });
                await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET LabelL10n = {label} WHERE Id = {s.Doc.RowDefIds[month - 1]}").ConfigureAwait(true);
            }
        }

        var before = await TableStateAsync(s).ConfigureAwait(true);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        using (var app = Boot())
        using (var started = app.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
               {
                   services.RemoveAll<IBackgroundJobScheduler>();
                   services.AddSingleton(jobs);
               })))
        using (var client = started.CreateClient())
        {
            var health = await client.GetAsync(new Uri("/health/live", UriKind.Relative)).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        // The start has queued its other jobs, so an empty list would not be an answer.
        var queued = jobs.ReceivedCalls().SelectMany(c => c.GetMethodInfo().GetGenericArguments()).ToList();
        Assert.Contains(typeof(IReportViewsJob), queued);
        Assert.DoesNotContain(typeof(IRowMonthFillJob), queued);
        Assert.Equal(before, await TableStateAsync(s).ConfigureAwait(true));
        await using var after = s.Builder.CreateContext();
        Assert.Equal(0, (await after.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys_ecr.SystemSetting WHERE [Key] = {RowMonthFill.DoneKey}")
            .ToListAsync().ConfigureAwait(true)).Single());
    }

    /// <summary>Layout of the table, months of its rows, and its cells.</summary>
    private static async Task<string> TableStateAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return (await db.Database.SqlQuery<string>($"""
            SELECT CONCAT((SELECT LayoutKind FROM cfg.TableDef WHERE Id = {s.Doc.TableDefId}), '|',
                          (SELECT COUNT(*) FROM cfg.RowDef WHERE TableDefId = {s.Doc.TableDefId} AND MonthNumber IS NOT NULL), '|',
                          COUNT(*), '|', CHECKSUM_AGG(BINARY_CHECKSUM(c.PeriodKey, c.TableRowId, c.ColumnDefId, c.ValueNumeric, c.ValueString))) AS Value
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
             WHERE i.TableDefId = {s.Doc.TableDefId}
            """).ToListAsync().ConfigureAwait(false)).Single();
    }

    private static async Task<int> FillAsync(EcrApiFactory app, Scenario s, string key)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await new RowMonthFill(
                scope.ServiceProvider.GetRequiredService<EcrDbContext>(), scope.ServiceProvider.GetRequiredService<IMetadataCache>(),
                scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>(), NullLogger.Instance)
        {
            Key = key,
            OnlyVersions = [s.Doc.TemplateVersionId],
        }.RunAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<decimal?[]> FreeOfRowsAsync(HttpClient client, Scenario s)
    {
        var numbers = new decimal?[s.RowKeys.Count];
        for (var row = 0; row < numbers.Length; row++)
        {
            numbers[row] = NumberIn(await RowTextAsync(client, s, s.Doc.TableInstanceId, row).ConfigureAwait(false), s, Free);
        }

        return numbers;
    }

    /// <summary>
    /// A year sheet with a table of this layout and the months of its rows. The field of the row does not exist before migration MR02: until then
    /// the rows have no month, and the tests fail by what the person sees, not by a missing column.
    /// </summary>
    private static async Task MakeYearTableAsync(Scenario s, TableLayoutKind layout, int[] months)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {s.Doc.TemplateVersionId}")
            .ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET LayoutKind = {(int)layout} WHERE Id = {s.Doc.TableDefId}")
            .ConfigureAwait(false);
        if (months.Length > 0)   // rows of months are rows of the template: only a fixed table lets a formula name one of them
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET RowMode = {(int)TableRowMode.Fixed} WHERE Id = {s.Doc.TableDefId}")
                .ConfigureAwait(false);
        }

        for (var row = 0; row < months.Length; row++)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET MonthNumber = {months[row]} WHERE Id = {s.Doc.RowDefIds[row]}")
                .ConfigureAwait(false);
        }
    }

    private static async Task<string> RowTextAsync(HttpClient client, Scenario s, long tableInstanceId, int row)
        => (await client.GetFromJsonAsync<JsonElement>(new Uri(
                $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/tables/{tableInstanceId.ToString(CultureInfo.InvariantCulture)}",
                UriKind.Relative)).ConfigureAwait(false))
            .GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == s.RowKeys[row]).GetRawText();
}
