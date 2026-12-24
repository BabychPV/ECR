using System.Text.Json;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-approved-input-changed-same-document: the methodology of sheet B sums a column of sheet A. Sheet B of the month is approved and the
/// number on sheet A is changed in the same month: the approved result stays, and the month is marked.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-input-changed-same-document")]
    public async Task An_approved_methodology_result_whose_input_on_another_sheet_changed_stays_and_the_month_is_marked()
    {
        var s = await ArrangeAsync(209907, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        var m = await CreateScriptVersionAsync(u.Author, "OS").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {b.TableCode};\ntable Src = {s.TableCode};\noutput OUT_B : t = Sum(Src.{s.ValueColumn});")
            .ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":10}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(10m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        await using (var db = s.Builder.CreateContext())
        {
            var state = new ApprovalState(s.Document.DocumentId, b.Document.SheetDefId, s.PeriodKey);
            state.Submit(1, DateTime.UtcNow);
            state.Approve(1, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);
        await PatchCellAsync(app, admin, s, rowIndex: 0, 30m).ConfigureAwait(true);

        var until = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        var card = string.Empty;
        var issues = string.Empty;
        var marked = false;
        while (!marked && DateTime.UtcNow < until)
        {
            await Task.Delay(1000).ConfigureAwait(true);
            card = (await JsonAsync(
                await admin.GetAsync(new Uri($"/api/v1/documents/{s.Document.DocumentId}?periodKey={s.PeriodKey}", UriKind.Relative))
                    .ConfigureAwait(true), System.Net.HttpStatusCode.OK).ConfigureAwait(true)).ToString();
            issues = (await JsonAsync(
                await admin.GetAsync(new Uri(
                        $"/api/v1/documents/{s.Document.DocumentId}/calculation-issues?periodKey={s.PeriodKey}", UriKind.Relative))
                    .ConfigureAwait(true), System.Net.HttpStatusCode.OK).ConfigureAwait(true)).ToString();
            using var json = JsonDocument.Parse(card);
            marked = await NoLiveAutoJobsAsync(s).ConfigureAwait(true)
                     && (json.RootElement.GetProperty("resultsStale").GetBoolean()
                         || issues.Contains(FormulaError.ApprovedCode, StringComparison.Ordinal));
        }

        Assert.Equal(10m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));
        Assert.True(marked, $"no mark: card {card}; issues {issues}; {app.ErrorsText}");
    }
}
