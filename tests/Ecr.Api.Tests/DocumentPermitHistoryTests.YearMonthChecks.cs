// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.YearMonthChecks.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F334: a permit that misses September refuses September, not January, although January shows the numbers of the whole year.</summary>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>
    /// January and September have a number each. The check of a month and its submission say the same. MUTATION: do not leave the other months
    /// out in <c>PermitCoverageIssues</c> (rows, header, divided numbers, rows of a month) or do not pass the router on - January is red.
    /// </summary>
    /// <param name="where">Where the permit is that misses September; "split" - the permit changes in September and its number is not divided.</param>
    /// <param name="rule">The finding of September.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F334")]
    [InlineData("row", "PERMIT-VALIDITY")]
    [InlineData("header", "ECR-HDR-0422")]
    [InlineData("split", "PERMIT-SPLIT")]
    [InlineData("rowOfSeptember", "PERMIT-VALIDITY")]
    public async Task A_permit_that_misses_a_month_of_the_year_refuses_that_month_only(string where, string rule)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            // The scenario gives the person the level Write; a submission needs Submit.
            Assert.Equal(1, await db.ResourceGrants
                .Where(g => g.ResourceKind == ResourceKind.Project
                            && db.RoleAssignments.Any(a => a.RoleId == g.RoleId && db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName)))
                .ExecuteUpdateAsync(u => u.SetProperty(g => g.Level, GrantLevel.Submit)).ConfigureAwait(true));
            if (where == "rowOfSeptember")
            {
                await KeepOnceAYearAsync(s, rowMonth: 9).ConfigureAwait(true);
            }
            else
            {
                await NumbersInJanuaryAndSeptemberAsync(db, s).ConfigureAwait(true);
            }

            var permitId = await FirstPermitAsync(s).ConfigureAwait(true);
            if (where != "split")
            {
                // A row of September says nothing about January, so there the permit misses January too.
                var from = where == "rowOfSeptember" ? new DateOnly(2099, 2, 1) : new DateOnly(2099, 1, 1);
                Assert.Equal(1, await db.RegistryEntries.Where(e => e.Id == permitId)
                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.ValidFrom, (DateOnly?)from).SetProperty(e => e.ValidTo, (DateOnly?)new DateOnly(2099, 9, 1)))
                    .ConfigureAwait(true));
            }

            if (where == "header")
            {
                await MoveThePermitToTheHeaderAsync(db, s, permitId).ConfigureAwait(true);
            }

            using var app = BootWithoutSetting();
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            if (where == "split")
            {
                await ChangePermitInSeptemberAsync(client, s).ConfigureAwait(true);
            }

            var sheetId = await db.DocumentSheets.Where(d => d.DocumentId == s.DocumentId).Select(d => d.SheetDefId).SingleAsync().ConfigureAwait(true);
            Assert.Equal([rule], await ErrorsAsync(client, s, "validate", new { periodKey = YearSeptember }, HttpStatusCode.OK).ConfigureAwait(true));
            Assert.Equal([rule], await ErrorsAsync(client, s, "submit", Of(sheetId, YearSeptember), HttpStatusCode.UnprocessableEntity).ConfigureAwait(true));
            Assert.Empty(await ErrorsAsync(client, s, "validate", new { periodKey = YearAnchor }, HttpStatusCode.OK).ConfigureAwait(true));
            Assert.Empty(await ErrorsAsync(client, s, "submit", Of(sheetId, YearAnchor), HttpStatusCode.NoContent).ConfigureAwait(true));
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [s.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    private static object Of(int sheetDefId, int periodKey) => new { sheetDefId, periodKey, acknowledgeWarnings = true };

    private static async Task<List<string?>> ErrorsAsync(HttpClient client, YearScenario s, string action, object body, HttpStatusCode expected)
    {
        using var answer = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/{action}", UriKind.Relative), body).ConfigureAwait(false);
        var text = await answer.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(answer.StatusCode == expected, $"{action}: {answer.StatusCode}: {text}");
        return text.Length == 0
            ? []
            : [.. JsonDocument.Parse(text).RootElement.GetProperty("messages").EnumerateArray()
                // The refusal of a submission lists only what stops it and has no severity.
                .Where(m => !m.TryGetProperty("severity", out var severity) || severity.GetString() == "Error")
                .Select(m => m.GetProperty("ruleCode").GetString())];
    }

    private static async Task NumbersInJanuaryAndSeptemberAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, YearScenario s)
    {
        var tableDefId = await db.ColumnDefs.Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var january = await db.ColumnDefs.Where(c => c.TableDefId == tableDefId && c.MonthNumber == 1).Select(c => c.Id).SingleAsync().ConfigureAwait(false);
        foreach (var (period, instance, column) in new[] { (YearAnchor, s.AnchorInstanceId, january), (YearSeptember, s.SeptemberInstanceId, s.SepColumnId) })
        {
            var row = await db.TableRows.Where(r => r.PeriodKeyValue == period && r.TableInstanceId == instance).Select(r => r.Id)
                .SingleAsync().ConfigureAwait(false);
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(period), row, column), tableDefId, new CellValueData { ValueNumeric = 12m }));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The table has no permit column any more, so its rows rely on the permit of the document.</summary>
    private static async Task MoveThePermitToTheHeaderAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, YearScenario s, long permitId)
    {
        var registry = await db.RegistryEntries.Where(e => e.Id == permitId).Select(e => e.RegistryDefId).SingleAsync().ConfigureAwait(false);
        var tableDefId = await db.ColumnDefs.Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        Assert.Equal(1, await db.ColumnDefs.Where(c => c.TableDefId == tableDefId && c.Code == s.PermitColumnCode)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.IsDeleted, true)).ConfigureAwait(false));
        var field = new HeaderFieldDef(s.TemplateVersionId, EcrCode.Create("PERMIT"), Text("Permit"), 0, CellDataType.Lookup);
        field.SetLookup(registry);
        db.HeaderFieldDefs.Add(field);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.DocumentHeaderValues.Add(new DocumentHeaderValue(
            s.DocumentId, field.Id, new DocumentHeaderValueData { ValueRegistryEntryId = permitId }));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
