using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F200, step 2: the number a methodology gives is divided too. A part names the result it divides, so parts of an earlier number, or of another
/// result with the same sum, are never counted as parts of the present one.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>The parts give the result to the last of its 16 decimals, also a negative one; the report adds up to it.</summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    [InlineData("12.3456789012345678", "5.1234567890123456", "7.2222221122222222")]
    [InlineData("0.0000000000000003", "0.0000000000000001", "0.0000000000000002")]
    [InlineData("-12.2500000000000001", "3.5000000000000000", "-15.7500000000000001")]
    public async Task Parts_of_a_result_give_it_to_the_last_digit(string value, string a, string b)
    {
        var (s, methodologyId, versionId) = await ArrangeResultAsync().ConfigureAwait(true);
        await ResultsAsync(s, versionId, placed: true, (Exact(value), s.FebId)).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);
        Assert.Equal((false, true, "null,null"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        Assert.Equal([$"{value}|MIDJAN|None"], await ReportedAsync(s).ConfigureAwait(true));

        using (var wrong = await SplitAsync(client, s, Exact(a), Exact(b) + 0.0000000000000001m).ConfigureAwait(true))
        {
            await AssertRefusedAsync(wrong, "err.ECR-REQ-0422.permitPartsSum", app).ConfigureAwait(true);
        }

        await DivideAsync(client, s, Exact(a), Exact(b), app).ConfigureAwait(true);

        Assert.True((await HistoryCellAsync(client, s).ConfigureAwait(true)).IsSplit);
        Assert.Equal(Entered(Exact(a), Exact(b)), await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal([$"{methodologyId}|OUT|{s.FebId}"], await OriginsAsync(s).ConfigureAwait(true));
        Assert.Equal([$"{a}|YEAR|Valid", $"{b}|MIDJAN|Valid"], await ReportedAsync(s).ConfigureAwait(true));
        Assert.Equal(
            [value],
            await TextLinesAsync("SELECT CONVERT(nvarchar(60), SUM(Value)) FROM rpt.v_CalculationResultByPermit WHERE DocumentId = @id;", s.DocumentId)
                .ConfigureAwait(true));
        Assert.DoesNotContain(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Column == s.DataColumnCode);
    }

    /// <summary>
    /// A new calculation: the parts of the earlier number are not counted by the page, the check or the report, also when another result happens to
    /// have the same sum. The next division replaces them, number and origin together.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task Parts_of_an_earlier_result_are_not_parts_of_the_new_one()
    {
        var (s, methodologyId, versionId) = await ArrangeResultAsync().ConfigureAwait(true);
        await ResultsAsync(s, versionId, placed: true, (12m, s.FebId)).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);
        await DivideAsync(client, s, 5m, 7m, app).ConfigureAwait(true);

        await ResultsAsync(s, versionId, placed: true, (14m, s.FebId)).ConfigureAwait(true);
        await AssertOutOfDateAsync("14.0000000000000000|MIDJAN|OutOfDate").ConfigureAwait(true);

        await ResultsAsync(s, versionId, placed: true, (12m, s.MidJanId)).ConfigureAwait(true);
        await AssertOutOfDateAsync("12.0000000000000000|MIDJAN|None").ConfigureAwait(true);

        await DivideAsync(client, s, 8m, 4m, app).ConfigureAwait(true);
        Assert.Equal((true, true, "8,4"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        Assert.Equal(Entered(8m, 4m), await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal([$"{methodologyId}|OUT|{s.MidJanId}"], await OriginsAsync(s).ConfigureAwait(true));
        Assert.Equal(
            ["8.0000000000000000|YEAR|Valid", "4.0000000000000000|MIDJAN|Valid"], await ReportedAsync(s).ConfigureAwait(true));
        Assert.DoesNotContain(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Column == s.DataColumnCode);

        async Task AssertOutOfDateAsync(string reported)
        {
            Assert.Equal((false, true, "5,7"), await HistoryCellAsync(client, s).ConfigureAwait(true));
            Assert.Equal([reported], await ReportedAsync(s).ConfigureAwait(true));
            var finding = Assert.Single(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Column == s.DataColumnCode);
            Assert.Equal((PartsRule, "Warning"), (finding.Rule, finding.Severity));
        }
    }

    /// <summary>
    /// The check tells of parts that are out of date also where the row holds no number but that of the methodology: under a permit of the row, and in a row
    /// without any stored cell under the permit of the header.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    [InlineData("year")]
    [InlineData(null)]
    public async Task Parts_out_of_date_are_found_in_a_row_without_stored_numbers(string? rowBase)
    {
        var (s, _, versionId) = await ArrangeResultAsync(rowBase, typed: false).ConfigureAwait(true);
        await ResultsAsync(s, versionId, placed: true, (12m, s.FebId)).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await (rowBase is null ? ShareByHeaderAsync(client, s, app) : ShareJanuaryAsync(client, s, app)).ConfigureAwait(true);
        await DivideAsync(client, s, 5m, 7m, app).ConfigureAwait(true);
        Assert.DoesNotContain(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Column == s.DataColumnCode);

        await ResultsAsync(s, versionId, placed: true, (14m, s.FebId)).ConfigureAwait(true);

        var finding = Assert.Single(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Column == s.DataColumnCode);
        Assert.Equal((PartsRule, "Warning"), (finding.Rule, finding.Severity));
    }

    /// <summary>
    /// F05: a year sheet keeps the table once, in January, and a methodology gives the number of a row of September there. September divides it, January does
    /// not; the parts lie under September, and the report finds them at the result of January. A number of a row without a month is one of January.
    /// </summary>
    /// <param name="rowMonth">The month of the row.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    [Trait("Finding", "F05")]
    [InlineData(9)]
    [InlineData(null)]
    public async Task A_result_kept_once_a_year_is_divided_in_the_month_of_its_row(int? rowMonth)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            await KeepOnceAYearAsync(s, rowMonth).ConfigureAwait(true);
            (int Project, int Table) of;
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                of = (await db.Documents.Where(d => d.Id == s.DocumentId).Select(d => d.ProjectId).SingleAsync().ConfigureAwait(true),
                    await db.ColumnDefs.Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(true));
            }

            var (column, _, versionId) = await AddResultColumnAsync(of.Table, ordinal: 61).ConfigureAwait(true);
            await ResultsAsync((of.Project, s.DocumentId, s.AnchorInstanceId, YearAnchor), versionId, placed: true, (12m, null)).ConfigureAwait(true);
            using var app = BootWithoutSetting();
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var (month, instance, other, otherInstance) = rowMonth is null
                ? (YearAnchor, s.AnchorInstanceId, YearSeptember, s.SeptemberInstanceId)
                : (YearSeptember, s.SeptemberInstanceId, YearAnchor, s.AnchorInstanceId);
            await ChangePermitAsync(client, s, rowMonth is null ? "2099-01-15" : "2099-09-15").ConfigureAwait(true);
            var first = await FirstPermitAsync(s).ConfigureAwait(true);
            Assert.Equal([$"12|{s.PermitBId}|None"], await ReportedYearAsync().ConfigureAwait(true));

            using (var refused = await DivideYearAsync(other, otherInstance).ConfigureAwait(true))
            {
                await AssertRefusedAsync(refused, "err.ECR-REQ-0422.permitSplitInvalid", app).ConfigureAwait(true);
            }

            Assert.Empty(await PartMonthsAsync().ConfigureAwait(true));
            using (var saved = await DivideYearAsync(month, instance).ConfigureAwait(true))
            {
                Assert.True(
                    saved.StatusCode == HttpStatusCode.OK, $"{saved.StatusCode}: {await saved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
            }

            Assert.Equal([$"{month}|1|5", $"{month}|2|7"], await PartMonthsAsync().ConfigureAwait(true));
            Assert.Equal([$"5|{first}|Valid", $"7|{s.PermitBId}|Valid"], await ReportedYearAsync().ConfigureAwait(true));
            Assert.Equal((0, 0), (await OutOfDateAsync(month).ConfigureAwait(true), await OutOfDateAsync(other).ConfigureAwait(true)));

            // A new number: the month of the row says that the parts are old, no other one; the report has the number whole, with the permit of that month.
            await ResultsAsync((of.Project, s.DocumentId, s.AnchorInstanceId, YearAnchor), versionId, placed: true, (14m, null)).ConfigureAwait(true);
            Assert.Equal((1, 0), (await OutOfDateAsync(month).ConfigureAwait(true), await OutOfDateAsync(other).ConfigureAwait(true)));
            Assert.Equal([$"14|{s.PermitBId}|OutOfDate"], await ReportedYearAsync().ConfigureAwait(true));

            async Task<HttpResponseMessage> DivideYearAsync(int periodKey, long instanceId)
            {
                var row = await SliceRowAsync(app, client, s, instanceId).ConfigureAwait(false);
                return await client.PutAsJsonAsync(
                    new Uri($"{Base(s.DocumentId)}/splits", UriKind.Relative),
                    new
                    {
                        periodKey,
                        items = new[]
                        {
                            new
                            {
                                tableInstanceId = instanceId,
                                rowKey = s.RowKey,
                                columnCode = column.Code,
                                baseVersion = row.GetProperty("rowVersion").GetString(),
                                parts = new decimal?[] { 5m, 7m },
                                expectedParts = new decimal?[] { null, null },
                            },
                        },
                    }).ConfigureAwait(false);
            }

            async Task<int> OutOfDateAsync(int periodKey)
            {
                using var check = await client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/validate", UriKind.Relative), new { periodKey })
                    .ConfigureAwait(false);
                var text = await check.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.True(check.StatusCode == HttpStatusCode.OK, $"check: {check.StatusCode}: {text}\n{app.ErrorsText}");
                return JsonDocument.Parse(text).RootElement.GetProperty("messages").EnumerateArray()
                    .Count(m => m.GetProperty("ruleCode").GetString() == PartsRule);
            }
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }

        Task<List<string>> ReportedYearAsync()
            => TextLinesAsync(
                """
                SELECT CONCAT(FORMAT(Value, N'0.##', N'en-US'), N'|', PermitId, N'|', PartState)
                  FROM rpt.v_CalculationResultByPermit WHERE DocumentId = @id ORDER BY PartNo;
                """,
                s.DocumentId);

        Task<List<string>> PartMonthsAsync()
            => TextLinesAsync(
                """
                SELECT CONCAT(PeriodKey, N'|', PartNo, N'|', FORMAT(ValueNumeric, N'0.##', N'en-US'))
                  FROM doc.CellPermitPart WHERE DocumentId = @id ORDER BY PeriodKey, PartNo;
                """,
                s.DocumentId);
    }

    /// <summary>A number that is not one result, or whose row a report cannot find, stays whole; the page and the refusal say why.</summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    [InlineData(true, "severalResults", "err.ECR-REQ-0422.permitPartsSeveralResults")]
    [InlineData(false, "placeUnknown", "err.ECR-REQ-0422.permitPartsPlaceUnknown")]
    public async Task A_number_that_cannot_be_divided_says_why(bool several, string because, string messageKey)
    {
        var (s, _, versionId) = await ArrangeResultAsync().ConfigureAwait(true);
        await ResultsAsync(s, versionId, placed: several, several ? [(5m, s.FebId), (7m, s.MidJanId)] : [(12m, null)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);

        var history = await client.GetStringAsync(new Uri($"{Base(s)}?periodKey=202601", UriKind.Relative)).ConfigureAwait(true);
        var cell = Assert.Single(
            JsonDocument.Parse(history).RootElement.GetProperty("rows")[0].GetProperty("splitMonths")[0].GetProperty("cells").EnumerateArray(),
            c => c.GetProperty("columnCode").GetString() == s.DataColumnCode);
        Assert.Equal(because, cell.GetProperty("wholeBecause").GetString());
        using var response = await SplitAsync(client, s, 5m, 7m).ConfigureAwait(true);
        var problem = await AssertRefusedAsync(response, messageKey, app).ConfigureAwait(true);

        Assert.DoesNotContain("{", problem.GetProperty("detail").GetString() ?? "{", StringComparison.Ordinal);
        Assert.Empty(await StoredPartsAsync(s).ConfigureAwait(true));
    }

    /// <summary>The division of an approved month stays as it was approved, on the page and in the report, and is not changed any more.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task An_approved_month_keeps_the_parts_of_a_result()
    {
        var (s, methodologyId, versionId) = await ArrangeResultAsync().ConfigureAwait(true);
        await ResultsAsync(s, versionId, placed: true, (12m, s.FebId)).ConfigureAwait(true);
        using (var app = new EcrApiFactory(sql))
        {
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await ShareJanuaryAsync(client, s, app).ConfigureAwait(true);
            await DivideAsync(client, s, 5m, 7m, app).ConfigureAwait(true);
        }

        await ApproveAsync(s, 202601).ConfigureAwait(true);

        // A second application: nothing remembered from before the approval.
        using var later = new EcrApiFactory(sql);
        using var reader = await SignedInAsync(later, s.UserName).ConfigureAwait(true);
        using var refused = await SplitAsync(reader, s, 6m, 6m).ConfigureAwait(true);
        Assert.True(
            refused.StatusCode == HttpStatusCode.Forbidden,
            $"{refused.StatusCode}: {await refused.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{later.ErrorsText}");
        Assert.Equal((true, true, "5,7"), await HistoryCellAsync(reader, s).ConfigureAwait(true));
        Assert.Equal(Entered(5m, 7m), await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal([$"{methodologyId}|OUT|{s.FebId}"], await OriginsAsync(s).ConfigureAwait(true));
        Assert.Equal(["5.0000000000000000|YEAR|Valid", "7.0000000000000000|MIDJAN|Valid"], await ReportedAsync(s).ConfigureAwait(true));
    }

    /// <summary>A table without permits of its own: the row that holds nothing but the number of a methodology is offered under the header permit.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task A_result_is_divided_between_the_permits_of_the_header()
    {
        var (s, _, versionId) = await ArrangeResultAsync(rowBase: null, typed: false).ConfigureAwait(true);
        await ResultsAsync(s, versionId, placed: true, (12m, null)).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ShareByHeaderAsync(client, s, app).ConfigureAwait(true);

        await DivideAsync(client, s, 5m, 7m, app).ConfigureAwait(true);

        Assert.Equal((true, true, "5,7"), await HistoryCellAsync(client, s).ConfigureAwait(true));
        Assert.Equal(["5.0000000000000000|YEAR|Valid", "7.0000000000000000|MIDJAN|Valid"], await ReportedAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// The price: the same number of commands for one row and for 301, and that of the readings of the numbers more than for a formula. One reading is five commands
    /// (measured by <c>Numbers_of_methodologies_take_the_same_commands_for_any_number_of_rows</c>). Saving reads three times: under the lock, for the check it runs
    /// again, for the history it answers with.
    /// </summary>
    /// <remarks>
    /// The check asks five commands more of any sheet with a methodology, divided or not, and a sheet of formulas has nothing to ask there. Whether the inputs a
    /// methodology requires are filled in (<c>RequiredInputsScanner</c>): the days of the period and the published versions. Whether its numbers are out of date
    /// (<c>SubmitBlockChecks.FreshnessOfSheetAsync</c>): the methodologies whose results it reads, the tables it reads, the state of the calculation.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task Numbers_of_methodologies_are_read_with_the_same_commands_for_any_number_of_rows()
    {
        const int reading = 5;
        const int checkOfMethodology = 5;
        var allowed = new Dictionary<string, int>
        {
            ["save"] = (3 * reading) + checkOfMethodology,
            ["history"] = reading,
            ["check"] = reading + checkOfMethodology,
        };
        var (small, _, smallVersion) = await ArrangeResultAsync(rowBase: null).ConfigureAwait(true);
        var (large, _, largeVersion) = await ArrangeResultAsync(rowBase: null).ConfigureAwait(true);
        await AddRowsAsync(large, 202601).ConfigureAwait(true);
        await ResultsAsync(small, smallVersion, placed: true, (12m, small.FebId)).ConfigureAwait(true);
        await ResultsAsync(large, largeVersion, placed: true, (12m, large.FebId)).ConfigureAwait(true);
        var formula = await ArrangeCalculatedAsync(rowBase: null).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql, revisionWindow: RequestCommands.TemplateWindow);

        var one = await DividedCommandsAsync(app, small).ConfigureAwait(true);
        var many = await DividedCommandsAsync(app, large).ConfigureAwait(true);
        var plain = await DividedCommandsAsync(app, formula).ConfigureAwait(true);

        foreach (var (action, commands) in one)
        {
            Assert.True(
                commands.Total == many[action].Total && commands.Total <= plain[action].Total + allowed[action],
                $"{action}: {commands.Total} commands for one row, {many[action].Total} for {ManyRows + 1}, {plain[action].Total} for a formula.\n"
                + $"One:\n{commands.Format()}\nMany:\n{many[action].Format()}\nFormula:\n{plain[action].Format()}");
        }
    }

    /// <summary>
    /// The cheaper one of the second and the third round: the first fills the caches, and what a cache of 30 seconds or the server's setting of ten minutes
    /// reads again when its time is over falls into one round, not into two that follow each other.
    /// </summary>
    private async Task<Dictionary<string, CommandTallySnapshot>> DividedCommandsAsync(EcrApiFactory app, Scenario s)
    {
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(false);
        await ShareByHeaderAsync(client, s, app).ConfigureAwait(false);
        var result = new Dictionary<string, CommandTallySnapshot>();
        for (var round = 0; round < 3; round++)
        {
            Keep("save", round, await OneAsync(HttpMethod.Put, $"{Base(s)}/splits", new
            {
                periodKey = 202601,
                items = new[]
                {
                    new
                    {
                        tableInstanceId = s.TableInstanceId,
                        rowKey = s.RowKey,
                        columnCode = s.DataColumnCode,
                        baseVersion = await RowVersionAsync(s).ConfigureAwait(false),
                        parts = new[] { 5m + round, 7m - round },
                        expectedParts = (await StoredPartsAsync(s).ConfigureAwait(false)).Select(p => p.Value).ToArray(),
                    },
                },
            }).ConfigureAwait(false));
            Keep("history", round, await OneAsync(HttpMethod.Get, $"{Base(s)}?periodKey=202601", null).ConfigureAwait(false));
            Keep("check", round, await OneAsync(
                HttpMethod.Post, $"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/validate", new { periodKey = 202601 })
                .ConfigureAwait(false));
        }

        Assert.Equal(Entered(7m, 5m), await StoredPartsAsync(s).ConfigureAwait(false));
        return result;

        void Keep(string action, int round, CommandTallySnapshot commands)
        {
            if (round > 0 && (!result.TryGetValue(action, out var kept) || commands.Total < kept.Total))
            {
                result[action] = commands;
            }
        }

        async Task<CommandTallySnapshot> OneAsync(HttpMethod method, string path, object? body)
        {
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
            var (commands, answer) = await RequestCommands.OfAsync(client, request, HttpStatusCode.OK, () => app.ErrorsText).ConfigureAwait(false);
            answer.Dispose();
            return commands;
        }
    }

    /// <summary>The scenario on a column a methodology fills in, without a result yet, beside the typed column (<paramref name="typed"/>).</summary>
    private async Task<(Scenario S, int MethodologyId, int VersionId)> ArrangeResultAsync(string? rowBase = "year", bool typed = true)
    {
        var s = await ArrangeAsync(rowBase).ConfigureAwait(false);
        var (column, methodologyId, versionId) = await AddResultColumnAsync(s.Document!.TableDefId, ordinal: 11).ConfigureAwait(false);
        if (!typed)
        {
            await ExecAsync($"DELETE FROM doc.CellValue WHERE ColumnDefId = {s.DataColumnId.ToString(CultureInfo.InvariantCulture)} AND TableRowId = @id;", s.RowId)
                .ConfigureAwait(false);
        }

        return (s with { DataColumnCode = column.Code, DataColumnId = column.Id }, methodologyId, versionId);
    }

    /// <summary>A column a methodology fills in, without a result yet.</summary>
    private async Task<((int Id, string Code) Column, int MethodologyId, int VersionId)> AddResultColumnAsync(int tableDefId, int ordinal)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var methodology = new Methodology(EcrCode.Create($"RS{tag}"), Text("Results"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        db.MethodologyVersions.Add(version);
        var column = new ColumnDef(tableDefId, EcrCode.Create($"RES{tag}"), Text("Result"), ordinal, CellDataType.Calculated);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.CalculationBindings.Add(new CalculationBinding(tableDefId, column.Id, methodology.Id, "OUT", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return ((column.Id, $"RES{tag}"), methodology.Id, version.Id);
    }

    /// <summary>A new calculation of January takes the place of the earlier one: every row gets these results.</summary>
    /// <param name="s">Document.</param>
    /// <param name="versionId">Version of the methodology.</param>
    /// <param name="placed"><c>false</c> - as before the table was stored with a result.</param>
    /// <param name="results">Values with their substances.</param>
    private Task ResultsAsync(Scenario s, int versionId, bool placed, params (decimal Value, long? Substance)[] results)
        => ResultsAsync((s.Document!.ProjectId, s.DocumentId, s.TableInstanceId, 202601), versionId, placed, results);

    private async Task ResultsAsync(
        (int ProjectId, long DocumentId, long InstanceId, int PeriodKey) of, int versionId, bool placed, params (decimal Value, long? Substance)[] results)
    {
        var at = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.CalculationRuns.Where(r => r.ProjectId == of.ProjectId).ExecuteUpdateAsync(
            u => u.SetProperty(r => r.Status, CalculationRun.SupersededStatus)).ConfigureAwait(false);
        var run = new CalculationRun(of.ProjectId, of.PeriodKey, triggeredByUserId: null, at);
        run.Complete("Succeeded", at.AddMinutes(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        foreach (var (value, substance) in results)
        {
            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO calc.CalculationResult
                    (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, SubstanceEntryId, TableInstanceId)
                SELECT NEXT VALUE FOR calc.CalculationResultSeq, @run, @version, @period, @document, r.RowKey, N'OUT', CONVERT(decimal(34,16), @value), @unit,
                       @substance, CASE WHEN @placed = 1 THEN r.TableInstanceId END
                  FROM doc.TableRow AS r WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance;
                """;
            command.Parameters.AddWithValue("@run", run.Id);
            command.Parameters.AddWithValue("@version", versionId);
            command.Parameters.AddWithValue("@period", of.PeriodKey);
            command.Parameters.AddWithValue("@document", of.DocumentId);
            command.Parameters.AddWithValue("@value", value.ToString(CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("@unit", unit);
            command.Parameters.AddWithValue("@substance", (object?)substance ?? DBNull.Value);
            command.Parameters.AddWithValue("@placed", placed);
            command.Parameters.AddWithValue("@instance", of.InstanceId);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }

    private static async Task ShareByHeaderAsync(HttpClient client, Scenario s, EcrApiFactory app)
    {
        using var added = await AddHeaderAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(false);
        Assert.True(added.StatusCode == HttpStatusCode.OK, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    private async Task DivideAsync(HttpClient client, Scenario s, decimal a, decimal b, EcrApiFactory app)
    {
        using var saved = await SplitAsync(client, s, a, b).ConfigureAwait(false);
        Assert.True(saved.StatusCode == HttpStatusCode.OK, $"{saved.StatusCode}: {await saved.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    private static async Task<JsonElement> AssertRefusedAsync(HttpResponseMessage response, string messageKey, EcrApiFactory app)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal(messageKey, problem.GetProperty("messageKey").GetString());
        return problem;
    }

    private static decimal Exact(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    /// <summary>What a report by permit gets: value, permit, state of the parts.</summary>
    private Task<List<string>> ReportedAsync(Scenario s)
        => TextLinesAsync(
            """
            SELECT CONCAT(CONVERT(nvarchar(60), Value), N'|', PermitEntryCode, N'|', PartState)
              FROM rpt.v_CalculationResultByPermit WHERE DocumentId = @id ORDER BY PartNo;
            """,
            s.DocumentId);

    /// <summary>The results the stored parts name.</summary>
    private Task<List<string>> OriginsAsync(Scenario s)
        => TextLinesAsync(
            "SELECT DISTINCT CONCAT(MethodologyId, N'|', OutputCode, N'|', SubstanceEntryId) FROM doc.CellPermitPart WHERE DocumentId = @id;", s.DocumentId);

    private async Task<List<string>> TextLinesAsync(string text, long id)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var lines = new List<string>();
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            lines.Add(reader.GetString(0));
        }

        return lines;
    }
}
