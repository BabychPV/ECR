// tests/Ecr.Api.Tests/YearLayoutYearModesApiTests.Cost.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class YearLayoutYearModesApiTests
{
    /// <summary>The answer for a whole year: what a month with issues costs in SQL commands.</summary>
    /// <param name="what">Issues without a rule, step errors, or stored results of "Check".</param>
    /// <param name="tenMoreMonths">Commands of ten more months, measured before the read limits asked for the owner months: they add none.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("rule", 30)]
    [InlineData("step", 0)]
    [InlineData("check", 40)]
    public async Task Commands_of_a_year_answer_for_two_and_twelve_months(string what, int tenMoreMonths)
    {
        var two = await YearCommandsAsync(what, 2).ConfigureAwait(true);
        var twelve = await YearCommandsAsync(what, 12).ConfigureAwait(true);
        output.WriteLine($"SQL commands of a year, {what}: 2 months {two}, 12 months {twelve}");
        Assert.InRange(twelve - two, 0, tenMoreMonths);
    }

    /// <summary>
    /// fx-year-card-month-limited-role: the card of a year document for a role that sees only some months asks the database no more often than
    /// for a role that sees them all, and not more often for more months. Every month has a calculation.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-card-month-limited-role")]
    [Trait("AC", "AC-P")]
    public async Task Card_of_a_role_with_few_months_costs_no_more_commands()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                for (var month = 0; month < 12; month++)
                {
                    var run = new CalculationRun(s.Doc.ProjectId, Jan + month, triggeredByUserId: null, Now, s.Doc.DocumentId);
                    run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
                    run.MakeCurrent();
                    db.CalculationRuns.Add(run);
                }

                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = CreateApp(RequestCommands.TemplateWindow);
            var two = await CardCommandsAsync(app, s, 2).ConfigureAwait(true);
            var eleven = await CardCommandsAsync(app, s, 11).ConfigureAwait(true);
            var all = await CardCommandsAsync(app, s, 12).ConfigureAwait(true);
            output.WriteLine($"SQL commands of the card: 2 months {two}, 11 months {eleven}, the whole year {all}");
            Assert.True(two <= all && eleven <= all && eleven <= two, $"2 months {two}, 11 months {eleven}, the whole year {all}");
        }
        finally
        {
            await using (var db = s.Builder.CreateContext())
            {
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {s.Doc.ProjectId}").ConfigureAwait(true);
            }

            await CleanupAsync(s).ConfigureAwait(true);
        }
    }

    private static async Task<int> CardCommandsAsync(EcrApiFactory app, Scenario s, int months)
    {
        using var client = await SignInAsync(app, await AddUserAsync(s, Jan, Jan + months - 1).ConfigureAwait(false)).ConfigureAwait(false);
        var url = $"/api/v1/documents/{s.Doc.DocumentId}?periodKey={Jan}";
        await GetJsonAsync(app, client, url).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
        var (commands, body) = await RequestCommands.OfAsync(client, request, HttpStatusCode.OK, () => app.ErrorsText).ConfigureAwait(false);
        body.Dispose();
        return commands.Total;
    }

    private async Task<int> YearCommandsAsync(string what, int months)
    {
        var s = await ArrangeAsync().ConfigureAwait(false);
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                for (var month = 1; month <= months; month++)
                {
                    var period = Jan - 1 + month;
                    if (what == "check")
                    {
                        var message = new ValidationMessage(
                            ValidationSeverity.Error, $"COST-{month}", "cost", s.Doc.TableDefId, s.RowKey, null, false);
                        db.ValidationResults.Add(new ValidationResult(
                            s.Doc.DocumentId, period, Now, 1, 0, 0, JsonSerializer.Serialize(new[] { message })));
                        continue;
                    }

                    var run = new CalculationRun(s.Doc.ProjectId, period, triggeredByUserId: null, Now, s.Doc.DocumentId);
                    db.CalculationRuns.Add(run);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                    db.CalculationIssues.Add(what == "rule"
                        ? new CalculationIssue(s.Doc.DocumentId, period, s.Doc.TableDefId, null, s.RowKey, 1, null, run.Id, Now)
                        : new CalculationIssue(
                            s.Doc.DocumentId, period, s.Doc.TableDefId, null, s.RowKey, 1, null, run.Id, Now,
                            CalculationIssue.StepErrorKind, "OUT", "DIV0", 1));
                }

                await db.SaveChangesAsync().ConfigureAwait(false);
            }

            using var app = CreateApp(RequestCommands.TemplateWindow);
            using var client = await SignInAsync(app, await AddUserAsync(s, Jan, Jan + 11).ConfigureAwait(false)).ConfigureAwait(false);
            var url = $"/api/v1/documents/{s.Doc.DocumentId}/{(what == "check" ? "validation" : "calculation-issues")}?periodKey={Jan}&year=true";
            await GetJsonAsync(app, client, url).ConfigureAwait(false);

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
            var (commands, body) = await RequestCommands.OfAsync(client, request, HttpStatusCode.OK, () => app.ErrorsText).ConfigureAwait(false);
            using (body)
            {
                Assert.Equal(months, body.RootElement.GetProperty(what == "check" ? "messages" : "items").GetArrayLength());
            }

            return commands.Total;
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(false);
        }
    }
}
