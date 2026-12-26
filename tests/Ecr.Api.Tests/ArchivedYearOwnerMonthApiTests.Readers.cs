// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.Readers.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    /// <summary>
    /// The approved first month answers the same before and after its year has gone to the archive: what is still required, how much is
    /// filled in, and the values a submission is compared with. A row added after the approval is in none of them.
    /// </summary>
    [Theory]
    [InlineData("required inputs")]
    [InlineData("fill")]
    [InlineData("current values of the comparison")]
    public Task An_approved_first_month_answers_the_same_from_the_archive(string reader)
        => WithApprovedJanuaryAsync(RequireThirdColumnAsync, async january =>
        {
            Func<Task<string>> read = reader switch
            {
                "required inputs" => () => RequiredInputsAsync(january),
                "fill" => () => FillAsync(january),
                _ => () => CurrentValuesAsync(january),
            };
            var approved = await read().ConfigureAwait(true);
            Assert.NotEqual(string.Empty, approved);

            await january.AddLateRowAsync().ConfigureAwait(true);
            Assert.Equal(approved, await read().ConfigureAwait(true));

            await january.ArchiveAsync().ConfigureAwait(true);
            Assert.Equal(approved, await read().ConfigureAwait(true));
        });

    /// <summary>
    /// What the open table and the check of the document say is still to be filled in: the cell of the approved row, not that of a row
    /// added later. One application that goes on running, so what it remembers of the table counts too.
    /// </summary>
    /// <remarks>
    /// MUTATIONS: in <c>GetRequiredInputsHandler.ScanAsync</c> take no late rows; in <c>ValidateDocumentHandler</c> do not take the rows
    /// of <c>LateRows.ContentAsync</c> for the tables without rules (<c>extraRows</c>) - the late row is in the answer.
    /// </remarks>
    [Theory]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData("table")]
    [InlineData("check")]
    public Task What_an_approved_first_month_still_requires_leaves_out_a_row_added_later(string reader)
        => WithApprovedJanuaryAsync(RequireThirdColumnAsync, async january =>
        {
            using var app = MonthRoutedApp();
            using var client = app.CreateClient();
            using var login = await client.PostAsJsonAsync(
                new Uri("/api/v1/login/local", UriKind.Relative), new { userName = january.UserName, password = Password }).ConfigureAwait(true);
            Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
            var approved = await MissingAsync().ConfigureAwait(true);
            Assert.NotEmpty(approved);

            await january.AddLateRowAsync().ConfigureAwait(true);
            Assert.Equal(approved, await MissingAsync().ConfigureAwait(true));

            // The month is open again: the row is one of its rows, and its cell is empty too.
            await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {january.Doc.DocumentId}").ConfigureAwait(true);
            Assert.Contains(await MissingAsync().ConfigureAwait(true), cell => cell.StartsWith("LATER:", StringComparison.Ordinal));

            async Task<List<string>> MissingAsync()
            {
                var document = string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{january.Doc.DocumentId}");
                using var response = reader == "table"
                    ? await client.GetAsync(new Uri(
                        string.Create(CultureInfo.InvariantCulture, $"{document}/tables/{january.Doc.TableInstanceId}/required-inputs"),
                        UriKind.Relative)).ConfigureAwait(true)
                    : await client.PostAsJsonAsync(
                        new Uri($"{document}/validate", UriKind.Relative), new { periodKey = January }).ConfigureAwait(true);
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
                Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}\n{text}\n{app.ErrorsText}");
                using var answer = JsonDocument.Parse(text);
                return [.. answer.RootElement.GetProperty(reader == "table" ? "cells" : "messages").EnumerateArray()
                    .Where(c => c.GetProperty("rowKey").GetString() is not null)
                    .Select(c => $"{c.GetProperty("rowKey").GetString()}:{c.GetProperty("columnCode").GetString()}")
                    .Distinct().Order(StringComparer.Ordinal)];
            }
        });

    /// <summary>
    /// The same with month routing off, where the values are read by a command of their own. No row is late there: both rows are compared.
    /// </summary>
    [Fact]
    public Task Without_month_routing_the_comparison_reads_the_same_values_from_the_archive()
        => WithApprovedJanuaryAsync((_, _) => Task.CompletedTask, async january =>
        {
            await january.AddLateRowAsync().ConfigureAwait(true);
            var live = await CurrentValuesAsync(january, allVersions: false).ConfigureAwait(true);
            Assert.Contains("1111.25", live, StringComparison.Ordinal);
            Assert.Contains("3333.25", live, StringComparison.Ordinal);

            await january.ArchiveAsync().ConfigureAwait(true);
            Assert.Equal(live, await CurrentValuesAsync(january, allVersions: false).ConfigureAwait(true));
        });

    /// <summary>
    /// The number of May in a column of May is counted on the page of January too: also when both months lie in the archive.
    /// </summary>
    [Fact]
    public Task The_fill_of_an_archived_month_counts_the_columns_of_other_months()
        => WithApprovedJanuaryAsync((_, _) => Task.CompletedTask, async january =>
        {
            await EnterMayAsync(january.Doc).ConfigureAwait(true);
            await january.AddLateRowAsync().ConfigureAwait(true);
            Assert.Equal("rows 1, filled 2", await FillAsync(january).ConfigureAwait(true));

            await january.ArchiveAsync().ConfigureAwait(true);
            Assert.Equal("rows 1, filled 2", await FillAsync(january).ConfigureAwait(true));
        });

    /// <summary>A number in the column of May, in the rows May has.</summary>
    private Task EnterMayAsync(TestDocument doc)
        => ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT {May}, r.Id, {doc.MonthColumnDefIds[4]}, {doc.TableDefId}, 5555.25, 0, 0
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE r.PeriodKey = {May} AND i.DocumentId = {doc.DocumentId};
            """);

    /// <summary>The third column has to be filled in for the methodology bound to the first one; nobody fills it in.</summary>
    private static async Task RequireThirdColumnAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await using var db = builder.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create($"AYR_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, at, MethodologyEngine.Formulas);
        version.Publish(2, "archived year", new DateOnly(2026, 1, 1), testsPassed: true, at);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.MethodologyRules.Add(new MethodologyRule(version.Id, EcrCode.Create("ALL"), "{}", 100));
        db.MethodologyRequiredInputs.Add(
            new MethodologyRequiredInput(version.Id, doc.ColumnDefIds[2], RequiredInputSeverity.Block, hint: null));
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[0], methodology.Id, "tons", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<string> RequiredInputsAsync(ApprovedJanuary january)
    {
        using var app = MonthRoutedApp();
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = january.UserName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        using var response = await client.GetAsync(new Uri(
            string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{january.Doc.DocumentId}/required-inputs?periodKey={January}"),
            UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}\n{text}\n{app.ErrorsText}");
        return string.Join('\n', JsonDocument.Parse(text).RootElement.GetProperty("tables").EnumerateArray()
            .Where(t => t.GetProperty("total").GetInt32() > 0).Select(t => t.GetRawText()));
    }

    private async Task<string> FillAsync(ApprovedJanuary january)
    {
        using var app = MonthRoutedApp();
        using var scope = app.Services.CreateScope();
        var counts = await scope.ServiceProvider.GetRequiredService<ITableFillStore>()
            .GetFillCountsAsync(january.Doc.DocumentId, new PeriodKey(January), [], CancellationToken.None).ConfigureAwait(false);
        return string.Join('\n', counts.Select(c => $"rows {c.RowCount}, filled {c.FilledCells}"));
    }

    private async Task<string> CurrentValuesAsync(ApprovedJanuary january, bool allVersions = true)
    {
        using var app = MonthRoutedApp(allVersions);
        using var scope = app.Services.CreateScope();
        var versions = scope.ServiceProvider.GetRequiredService<IDocumentVersionStore>();
        var cells = await versions
            .ReadCurrentAsync(january.Doc.DocumentId, new PeriodKey(January), CancellationToken.None).ConfigureAwait(false);
        var rows = await versions
            .DescribeRowsAsync(january.Doc.DocumentId, new PeriodKey(January), [.. cells.Select(c => c.Row)], CancellationToken.None).ConfigureAwait(false);
        return string.Join('\n', cells.OrderBy(c => c.Row).ThenBy(c => c.Column).Select(c => $"{rows.GetValueOrDefault(c.Row)}, column {c.Column}: {c.Value}"));
    }

    /// <summary>An application that has just started: nothing cached. A table per month; month routing for all versions or off.</summary>
    private EcrApiFactory MonthRoutedApp(bool allVersions = true)
        => new(sql) { Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = allVersions ? "true" : "false" } };
}
