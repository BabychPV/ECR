// tests/Ecr.Api.Tests/YearLayoutYearModesApiTests.Cost.cs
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
    /// <param name="tenMoreMonths">Measured ceiling for ten more months; the read limits of a month add nothing to it.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("rule", 35)]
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

            // The counter sees the whole process, background jobs too: the smallest of several requests is the request itself.
            var least = int.MaxValue;
            for (var i = 0; i < 7; i++)
            {
                using var counter = new SqlClientCommandCounter();
                var answer = await GetJsonAsync(app, client, url).ConfigureAwait(false);
                Assert.Equal(0, counter.UnreadablePayloads);
                Assert.Equal(months, answer.GetProperty(what == "check" ? "messages" : "items").GetArrayLength());
                least = Math.Min(least, counter.Tally.Snapshot().Total);
            }

            return least;
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(false);
        }
    }
}
