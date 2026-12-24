// tests/Ecr.Api.Tests/DependentMonthsApiTests.MonthRows.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-month-rows-two-numbers: a year sheet may hold a table whose months are ROWS (layout Static): one table of the year, the same in every
/// month. A value typed while October is open, and the number a formula makes of it, must be there when November is opened.
/// </summary>
public sealed partial class DependentMonthsApiTests
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    [InlineData(TableLayoutKind.MonthsInColumns)]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    [InlineData(TableLayoutKind.Static)]
    public async Task A_shared_value_of_a_year_sheet_is_the_same_in_every_month(TableLayoutKind layout)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var november = await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(November)).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {s.Doc.TemplateVersionId}")
                .ConfigureAwait(true);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TableDef SET LayoutKind = {(int)layout} WHERE Id = {s.Doc.TableDefId}").ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 3m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        // M12 = FUEL * 2: typed and calculated, as the person sees them in October and in November.
        var october = await FirstRowAsync(client, s, s.Doc.TableInstanceId).ConfigureAwait(true);
        Assert.Equal(3m, NumberIn(october, s, Fuel));
        var other = await FirstRowAsync(client, s, november.TableInstanceId).ConfigureAwait(true);
        Assert.True(NumberIn(other, s, Fuel) == 3m, $"typed 3 in October, opened in November: {other}");
        Assert.Equal(NumberIn(october, s, "M12"), NumberIn(other, s, "M12"));
    }

    private static async Task<string> FirstRowAsync(HttpClient client, Scenario s, long tableInstanceId)
        => (await client.GetFromJsonAsync<JsonElement>(new Uri(
                $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/tables/{tableInstanceId.ToString(CultureInfo.InvariantCulture)}",
                UriKind.Relative)).ConfigureAwait(false))
            .GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == s.RowKeys[0]).GetRawText();
}
