// tests/Ecr.Api.Tests/YearLayoutYearModesApiTests.Cost.cs
using System.Diagnostics;
using System.Text.Json;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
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

            using var app = CreateApp();
            using var client = await SignInAsync(app, await AddUserAsync(s, Jan, Jan + 11).ConfigureAwait(false)).ConfigureAwait(false);
            var url = $"/api/v1/documents/{s.Doc.DocumentId}/{(what == "check" ? "validation" : "calculation-issues")}?periodKey={Jan}&year=true";
            await GetJsonAsync(app, client, url).ConfigureAwait(false);

            // The counter sees the whole process, background jobs too: count the commands of this request only, by its trace.
            var trace = ActivityTraceId.CreateRandom();
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Activity.Current?.TraceId == trace);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
            request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.True(response.IsSuccessStatusCode, $"{url}: {(int)response.StatusCode}\n{text}\n{app.ErrorsText}");
            using var answer = JsonDocument.Parse(text);
            Assert.Equal(0, counter.UnreadablePayloads);
            Assert.Equal(months, answer.RootElement.GetProperty(what == "check" ? "messages" : "items").GetArrayLength());
            counter.AssertObserved();
            return counter.Tally.Snapshot().Total;
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(false);
        }
    }
}
