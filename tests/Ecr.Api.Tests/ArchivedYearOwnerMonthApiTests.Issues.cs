// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.Issues.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>The issues panel of an archived year: its cells are read from the archive.</summary>
public sealed partial class ArchivedYearOwnerMonthApiTests
{
    /// <summary>
    /// The answer of the archived year is, to the byte, the answers of its months, and a row without a rule shows the number of the month
    /// that owns the column, as before the archive.
    /// </summary>
    /// <remarks>
    /// Not red on the code before the repair of year-issues-cost: it holds the old answer. MUTATION: the year reads the live cells of an
    /// archived document as well - red.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "year-issues-cost")]
    public async Task The_issues_of_an_archived_year_are_those_of_its_months_with_the_number_of_the_owner_month()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, January, Last).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            May, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(true);
        var january = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(January)).ConfigureAwait(true);
        var userName = await UserAsync(builder, doc).ConfigureAwait(true);
        var archived = false;
        await ExecuteAsync($"""
            UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {doc.TemplateVersionId};
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({January}, {january.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 1111.25, 0, 0),
                   ({May}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 2222.25, 0, 0);
            """).ConfigureAwait(true);
        try
        {
            await AddRowsWithoutRuleAsync(builder, doc, january.RowKeys[0]).ConfigureAwait(true);
            Assert.Equal([1111.25m, 1111.25m], await ShownInIssuesAsync(doc, userName).ConfigureAwait(true));

            await ArchiveAsync(doc).ConfigureAwait(true);
            archived = true;

            Assert.Equal([1111.25m, 1111.25m], await ShownInIssuesAsync(doc, userName).ConfigureAwait(true));
        }
        finally
        {
            if (archived)
            {
                await RestoreAsync(doc).ConfigureAwait(true);
            }

            await ExecuteAsync($"""
                DELETE FROM calc.CalculationIssue WHERE DocumentId = {doc.DocumentId};
                UPDATE cfg.TemplateVersion SET Layout = 0 WHERE Id = {doc.TemplateVersionId};
                """).ConfigureAwait(true);
        }
    }

    /// <summary>Compares the year with its two months and gives the number each row shows.</summary>
    private async Task<List<decimal>> ShownInIssuesAsync(TestDocument doc, string userName)
    {
        // An application that has just started: nothing cached.
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = "false" },
        };
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        var year = await IssuesAsync($"periodKey={January}&year=true").ConfigureAwait(false);
        var months = new[]
        {
            await IssuesAsync($"periodKey={January}").ConfigureAwait(false),
            await IssuesAsync($"periodKey={May}").ConfigureAwait(false),
        };

        Assert.Equal(months.SelectMany(m => Texts(m, "items")), Texts(year, "items"));
        Assert.Equal(Texts(months[0], "tables"), Texts(year, "tables"));
        Assert.Equal(Texts(months[1], "tables"), Texts(year, "tables"));
        return
        [
            .. year.GetProperty("items").EnumerateArray()
                .Select(i => decimal.Parse(i.GetProperty("currentValues")[0].GetString()!, CultureInfo.InvariantCulture)),
        ];

        static List<string> Texts(JsonElement answer, string property)
            => [.. answer.GetProperty(property).EnumerateArray().Select(x => x.GetRawText())];

        async Task<JsonElement> IssuesAsync(string query)
        {
            using var response = await client.GetAsync(
                new Uri($"/api/v1/documents/{doc.DocumentId}/calculation-issues?{query}", UriKind.Relative)).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}\n{text}\n{app.ErrorsText}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    /// <summary>A methodology whose only rule goes by the second column, and in January and in May a row it does not fit.</summary>
    private static async Task AddRowsWithoutRuleAsync(TestDocumentBuilder builder, TestDocument doc, string rowKey)
    {
        var now = new DateTime(2026, 11, 14, 10, 0, 0, DateTimeKind.Utc);
        var code = "AYI" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = "Archived year issues" }));
        methodology.SetKind(MethodologyKind.DataDriven);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var match = JsonSerializer.Serialize(
            new Dictionary<string, string> { [doc.ColumnDefIds[1].ToString(CultureInfo.InvariantCulture)] = "5" });
        db.MethodologyRules.Add(version.AddRule(EcrCode.Create("FIVE"), match, 10));
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "issues of an archived year", new DateOnly(2026, 1, 1), testsPassed: true, now);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[^1], methodology.Id, "OUT", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(false);

        foreach (var period in new[] { January, May })
        {
            var run = new CalculationRun(doc.ProjectId, period, triggeredByUserId: null, now, doc.DocumentId);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync().ConfigureAwait(false);
            run.Complete(CalculationRun.CurrentStatus, now, null, null);
            db.CalculationIssues.Add(new CalculationIssue(
                doc.DocumentId, period, doc.TableDefId, null, rowKey, 1, methodology.Id, run.Id, now));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }
}
