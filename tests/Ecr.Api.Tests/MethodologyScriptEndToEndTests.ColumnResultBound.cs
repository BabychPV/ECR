using System.Net;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-column-shows-result: a copy of a version takes the bindings along, so the column a person gives another result to is usually bound
/// already. The choice must replace that binding, or the column goes on showing the old result.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>The column shows the chosen result only; the version before keeps its binding; the methodology can be published again.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData("OUT_B_M01")]
    [InlineData("JAN_X")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-column-shows-result")]
    public async Task Another_result_for_a_bound_column_replaces_its_binding(string column)
    {
        var s = await ArrangeAsync(209908, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        var (m, v2, v3, table) = await BoundDraftAsync(app, s, u, builder, column).ConfigureAwait(true);
        var before = await BindingsOfVersionAsync(s, v2).ConfigureAwait(true);

        await ChooseAsync(builder, v3, table, column, "OUT_C", wholeGroup: false).ConfigureAwait(true);
        await PublishTemplateAsync(app, builder, v3).ConfigureAwait(true);

        Assert.Equal([("OUT_C", true)], await OutputsOfAsync(s, v3, column).ConfigureAwait(true));
        Assert.Equal(before, await BindingsOfVersionAsync(s, v2).ConfigureAwait(true));

        var next = await NextVersionAsync(u.Author, m, "2.0").ConfigureAwait(true);
        var published = await PublishVersionRawAsync(u.Publisher, next, "2099-02-01").ConfigureAwait(true);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        Assert.Equal([("OUT_C", true)], await OutputsOfAsync(s, v3, column).ConfigureAwait(true));
    }

    /// <summary>No result is chosen any more: the column stays empty, and the publication names it.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-column-shows-result")]
    public async Task A_cleared_choice_removes_the_binding_too()
    {
        var s = await ArrangeAsync(209909, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        var (_, _, v3, table) = await BoundDraftAsync(app, s, u, builder, "JAN_X").ConfigureAwait(true);

        await ChooseAsync(builder, v3, table, "JAN_X", null, wholeGroup: false).ConfigureAwait(true);
        var answer = await PublishTemplateAsync(app, builder, v3).ConfigureAwait(true);

        Assert.Empty(await OutputsOfAsync(s, v3, "JAN_X").ConfigureAwait(true));
        Assert.Equal((0, 1), CountsOf(answer));
    }

    /// <summary>A row condition or a switched off binding is the work of a person: the choice is refused, nothing changes.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-column-shows-result")]
    public async Task A_binding_made_by_a_person_refuses_another_result(bool withCondition)
    {
        var s = await ArrangeAsync(209910, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        var (_, _, v3, table) = await BoundDraftAsync(app, s, u, builder, "JAN_X").ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var kind = await db.ColumnDefs.Where(c => c.TableDefId == table && c.Code == s.KindColumn).Select(c => c.Id).SingleAsync().ConfigureAwait(true);
            var column = await db.ColumnDefs.Where(c => c.TableDefId == table && c.Code == "JAN_X").Select(c => c.Id).SingleAsync().ConfigureAwait(true);
            var own = await db.CalculationBindings.SingleAsync(b => b.ColumnDefId == column).ConfigureAwait(true);
            own.Update(withCondition ? $$"""{"{{kind}}":"gas"}""" : "{}", isActive: withCondition);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var before = await BindingsOfVersionAsync(s, v3).ConfigureAwait(true);
        await RefusedAsync(builder, v3, table, "JAN_X", "OUT_C", "err.ECR-TMPL-0422.resultBoundByPerson").ConfigureAwait(true);

        Assert.Equal(before, await BindingsOfVersionAsync(s, v3).ConfigureAwait(true));
        Assert.Contains(("JAN_X", "OUT_B", true), ShownOf(await TableResultsAsync(builder, v3, table).ConfigureAwait(true)));
    }

    /// <summary>The other layout, a copy per month: there is no choice, and the binding stays as it is.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-column-shows-result")]
    public async Task A_copy_per_month_takes_no_choice_and_keeps_its_binding()
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "RM", ["OUT_A", "OUT_C"]).ConfigureAwait(true);
        var v2 = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(true);

        await RefusedAsync(
            builder, v2, await TableIdAsync(s, v2).ConfigureAwait(true), "OUT_A", "OUT_C", "err.ECR-TMPL-0422.resultNeedsMonthColumn").ConfigureAwait(true);

        Assert.Equal([("OUT_A", true)], await OutputsOfAsync(s, v2, "OUT_A").ConfigureAwait(true));
    }

    /// <summary>
    /// A project may use a draft. An approval that holds its bindings keeps its numbers, so the choice is free; one from before that shows
    /// the live binding, so the choice is refused.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-column-shows-result")]
    public async Task An_approved_month_on_the_draft_keeps_its_number(bool holdsBindings)
    {
        var s = await ArrangeAsync(209912, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "RA", ["OUT_A", "OUT_C"]).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        if (holdsBindings)
        {
            await ApprovedMonths.ApproveAsync(sql, s.Document.DocumentId, s.Document.SheetDefId, s.Document.PeriodKey).ConfigureAwait(true);
        }
        else
        {
            await using var db = s.Builder.CreateContext();
            var state = new ApprovalState(s.Document.DocumentId, s.Document.SheetDefId, s.PeriodKey);
            state.Submit(1, DateTime.UtcNow);
            state.Approve(1, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var draft = s.Document.TemplateVersionId;
        await BackToDraftAsync(s).ConfigureAwait(true);
        await UseMonthsInColumnsAsync(s, draft, "OUT_A").ConfigureAwait(true);

        if (holdsBindings)
        {
            await ChooseAsync(builder, draft, s.Document.TableDefId, "OUT_A", "OUT_C", wholeGroup: false).ConfigureAwait(true);
            Assert.Empty(await OutputsOfAsync(s, draft, "OUT_A").ConfigureAwait(true));
            await using var db = s.Builder.CreateContext();
            var held = await db.ApprovalStates.Where(a => a.DocumentId == s.Document.DocumentId).Select(a => a.ApprovedBindingSetId).SingleAsync().ConfigureAwait(true);
            Assert.Equal("OUT_A", await db.ApprovedBindingSetItems.Where(i => i.SetId == held).Select(i => i.OutputCode).SingleAsync().ConfigureAwait(true));
        }
        else
        {
            await RefusedAsync(builder, draft, s.Document.TableDefId, "OUT_A", "OUT_C", "err.ECR-CALC-0422.bindingChangesApproved").ConfigureAwait(true);
            Assert.Equal([("OUT_A", true)], await OutputsOfAsync(s, draft, "OUT_A").ConfigureAwait(true));
        }
    }

    /// <summary>A column may hold a second name (an import sets it); the form shows the first, so the choice replaces only that one.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-column-shows-result")]
    public async Task A_second_name_of_the_column_survives_the_choice()
    {
        var s = await ArrangeAsync(209907, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        var (v2, table) = await YearDraftAsync(s, builder).ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "JAN_X", month: 1, holds: "OUT_B").ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == table && c.Code == "JAN_X").Select(c => c.Id).SingleAsync().ConfigureAwait(true);
        db.MonthInputAliases.Add(new MonthInputAlias(table, "SECOND", 1, column));
        await db.SaveChangesAsync().ConfigureAwait(true);

        await ChooseAsync(builder, v2, table, "JAN_X", "OUT_C", wholeGroup: false).ConfigureAwait(true);

        Assert.Equal(
            ["OUT_C", "SECOND"],
            await db.MonthInputAliases.AsNoTracking().Where(a => a.ColumnDefId == column).OrderBy(a => a.Id).Select(a => a.Alias).ToListAsync().ConfigureAwait(true));
        Assert.Contains(("JAN_X", "OUT_C", true), ShownOf(await TableResultsAsync(builder, v2, table).ConfigureAwait(true)));
    }

    /// <summary>Version 2 is published with the January column bound to OUT_B; version 3 is its copy, a draft.</summary>
    private async Task<(Created Methodology, int V2, int V3, int Table)> BoundDraftAsync(
        EcrApiFactory app, Stand s, Users u, HttpClient builder, string column)
    {
        var m = await PublishedAsync(u, s, "RB", ["OUT_A", "OUT_B", "OUT_C"]).ConfigureAwait(false);
        var (v2, table) = await YearDraftAsync(s, builder).ConfigureAwait(false);
        await AddCalculatedAsync(s, v2, column, month: 1).ConfigureAwait(false);
        if (!column.StartsWith("OUT_B", StringComparison.Ordinal))
        {
            await ChooseAsync(builder, v2, table, column, "OUT_B", wholeGroup: false).ConfigureAwait(false);
        }

        await PublishTemplateAsync(app, builder, v2).ConfigureAwait(false);
        var v3 = await CloneTemplateAsync(builder, v2, "3.0.0.0").ConfigureAwait(false);
        Assert.Equal([("OUT_B", true)], await OutputsOfAsync(s, v3, column).ConfigureAwait(false));
        return (m, v2, v3, await TableIdAsync(s, v3).ConfigureAwait(false));
    }

    private static async Task<List<(string Output, bool IsActive)>> OutputsOfAsync(Stand s, int versionId, string column)
        => [.. (await BindingsOfVersionAsync(s, versionId).ConfigureAwait(false)).Where(b => b.Column == column).Select(b => (b.Output, b.IsActive))];

    private static async Task<int> TableIdAsync(Stand s, int versionId)
    {
        await using var db = s.Builder.CreateContext();
        var sheets = db.SheetDefs.Where(x => x.TemplateVersionId == versionId).Select(x => x.Id);
        return await db.TableDefs.Where(t => sheets.Contains(t.SheetDefId) && t.Code == s.TableCode).Select(t => t.Id).SingleAsync().ConfigureAwait(false);
    }
}
