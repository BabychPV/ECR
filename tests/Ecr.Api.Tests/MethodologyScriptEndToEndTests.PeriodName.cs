// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.PeriodName.cs
using System.Net;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A refusal names the period to recalculate as the project counts its periods: "2099-11" is a month only in a project of months.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The submission, the check and the stored check write the same name. Mutation: leave <c>names</c> out of one of the calls - the row of that
    /// place is red for the two kinds that are not months.
    /// </summary>
    [Theory]
    [InlineData(PeriodKind.Monthly, "2099-11")]
    [InlineData(PeriodKind.Yearly, "2099")]
    [InlineData(PeriodKind.Custom, "2099-P11")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F82")]
    public async Task A_refusal_names_the_period_as_the_project_counts_them(PeriodKind kind, string expected)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, _) = await UnseenStandAsync(app, calculate: false).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Projects.Where(p => p.Id == s.Document.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, kind)).ConfigureAwait(true));
        }

        var submitted = await WorkflowAsync(
            author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.UnprocessableEntity, $"{(int)submitted.Status} {submitted.Body}");
        Assert.Contains($": {expected}.", submitted.Body, StringComparison.Ordinal);

        var check = await WorkflowAsync(author, s, "validate", new { periodKey = s.PeriodKey }).ConfigureAwait(true);
        Assert.Contains($": {expected}.", check.Body, StringComparison.Ordinal);
        Assert.Contains($": {expected}.", await StoredCheckAsync(author, s).ConfigureAwait(true), StringComparison.Ordinal);
    }
}
