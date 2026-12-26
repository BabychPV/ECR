using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// B1: a formula of sheet A shows the name of its sheet, sheet B reads the number made from it. The sheet is renamed. If the recalculation it queued
    /// succeeds, both sheets have the number of the new name; if it fails for good, B keeps the old one and is not submitted until the month is calculated.
    /// </summary>
    /// <param name="calculatedBefore">The month was calculated once before: it has a run.</param>
    /// <param name="fails">The recalculation of the renaming fails.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-B1")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task After_a_sheet_is_renamed_what_reads_its_name_on_another_sheet_is_new_or_not_submitted(bool calculatedBefore, bool fails)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var column = await AddFormulaColumnAsync(s, "OF_NAME", 30).ConfigureAwait(true);
        await MayRenameAsync(s).ConfigureAwait(true);
        var broken = new BrokenRecalculation(s.Document.DocumentId);
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.AddScoped<IRecalculationJob>(sp => broken.IsOn
                ? broken
                : ActivatorUtilities.CreateInstance<RecalculationJob>(sp)),
        };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PutAsJsonAsync(
                    new Uri($"/api/v1/template-versions/{s.VersionId}/tables/{s.Document.TableDefId}/formulas/column/{column.Id}", UriKind.Relative),
                    new { dialect = "Template", expression = $"IF(SHEETNAME() = 'Renamed', 2, 1) * [{s.InputColumn}]" }))
            .ConfigureAwait(true);
        await SheetBReadsAsync(app, client, s, column.Code.Value).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 20m, out2: 0m).ConfigureAwait(true);
        if (calculatedBefore)
        {
            await CalculateMonthAsync(app, client, s).ConfigureAwait(true);
        }

        Assert.Equal(calculatedBefore, await HasRunAsync(s).ConfigureAwait(true));
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "precondition: nothing is out of date yet");
        broken.IsOn = fails;
        Assert.Equal(fails ? "Failed" : "Succeeded", await RenameAsync(app, client, s).ConfigureAwait(true));
        if (fails)
        {
            var (status, body) = await SubmitSheetBAsync(client, s).ConfigureAwait(true);
            var outOfDate = await IsOutOfDateAsync(s).ConfigureAwait(true);
            Assert.True(
                status == HttpStatusCode.UnprocessableEntity && outOfDate
                && body.Contains(SubmitBlockChecks.StaleSourcesMessageKey, StringComparison.Ordinal),
                $"Sheet A is renamed and sheet B still has the number of the old name. The month is out of date: {outOfDate}; "
                + $"submitted with {(int)status} {body}\n{app.ErrorsText}");
            broken.IsOn = false;
            await CalculateMonthAsync(app, client, s).ConfigureAwait(true);
        }

        await ExpectSheetBAsync(app, client, s, out1: 40m, out2: 0m).ConfigureAwait(true);
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "a calculation that succeeded takes the mark away");
        var (after, answer) = await SubmitSheetBAsync(client, s).ConfigureAwait(true);
        Assert.True(after == HttpStatusCode.NoContent, $"After a calculation that succeeded: {(int)after} {answer}\n{app.ErrorsText}");
    }

    /// <summary>
    /// No formula of sheet A shows its name, and sheet B reads a formula of it: after a renaming nothing is calculated and nothing is marked, in a month
    /// with a run too.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-B1")]
    public async Task A_sheet_whose_formulas_do_not_show_its_name_is_renamed_without_a_mark()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var column = await AddFormulaColumnAsync(s, "OF_NAME", 30).ConfigureAwait(true);
        await MayRenameAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PutAsJsonAsync(
                    new Uri($"/api/v1/template-versions/{s.VersionId}/tables/{s.Document.TableDefId}/formulas/column/{column.Id}", UriKind.Relative),
                    new { dialect = "Template", expression = $"2 * [{s.InputColumn}]" }))
            .ConfigureAwait(true);
        await SheetBReadsAsync(app, client, s, column.Code.Value).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await CalculateMonthAsync(app, client, s).ConfigureAwait(true);
        Assert.True(await HasRunAsync(s).ConfigureAwait(true), "precondition: the month has a run");
        await ExpectSheetBAsync(app, client, s, out1: 40m, out2: 0m).ConfigureAwait(true);

        var before = await JobsAsync(s).ConfigureAwait(true);
        await PutNameAsync(app, client, s).ConfigureAwait(true);

        // The mark and the job are written in the transaction of the renaming: nothing to wait for.
        Assert.Empty((await JobsAsync(s).ConfigureAwait(true)).Except(before, StringComparer.Ordinal));
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "nothing reads the name");
        await using var db = s.Builder.CreateContext();
        Assert.Equal(0, await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.RowChange WHERE DocumentId = {s.Document.DocumentId} AND Origin = N'SheetNameChanged'")
            .SingleAsync().ConfigureAwait(true));
    }

    /// <summary>Sheet A may have copies and so a name of its own in the document; the person may rename, submit and calculate.</summary>
    private static async Task MayRenameAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var sheetA = await db.SheetDefs.SingleAsync(x => x.Id == s.Document.SheetDefId).ConfigureAwait(false);
        sheetA.SetCopyable(true);
        await db.ResourceGrants
            .Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == s.Document.ProjectId)
            .ExecuteUpdateAsync(x => x.SetProperty(g => g.Level, GrantLevel.Submit)).ConfigureAwait(false);
        var role = await db.RoleAssignments
            .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName)).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role, "Calculation.Recalculate"));
        db.RolePermissions.Add(new RolePermission(role, "Document.Create"));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Both columns of sheet B are twice the column <paramref name="read"/> of sheet A.</summary>
    private static async Task SheetBReadsAsync(EcrApiFactory app, HttpClient client, Scenario s, string read)
    {
        foreach (var (output, row) in new[] { (s.Out1ColumnId, s.RowKeys[0]), (s.Out2ColumnId, s.RowKeys[1]) })
        {
            var formula = $"[{s.SheetA}].[{s.TableA}].[{row}].[{read}] * 2";
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, output, formula)).ConfigureAwait(false);
        }
    }

    private static async Task CalculateMonthAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        var accepted = await ExpectAsync(
                app, HttpStatusCode.Accepted,
                client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Document.DocumentId}/recalculate", UriKind.Relative),
                    new { periodKey = s.PeriodKey.ToString(CultureInfo.InvariantCulture) }))
            .ConfigureAwait(false);
        Assert.Equal(
            "Succeeded", await EndOfJobAsync(s, JsonDocument.Parse(accepted).RootElement.GetProperty("jobId").GetString()!).ConfigureAwait(false));
    }

    /// <summary>Renames sheet A and waits for the one recalculation that this queued.</summary>
    /// <returns>How the job ended.</returns>
    private static async Task<string> RenameAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        var before = await JobsAsync(s).ConfigureAwait(false);
        await PutNameAsync(app, client, s).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + RecalcDeadline;
        while (true)
        {
            var queued = (await JobsAsync(s).ConfigureAwait(false)).Except(before, StringComparer.Ordinal).ToList();
            if (queued.Count > 0)
            {
                return await EndOfJobAsync(s, Assert.Single(queued)).ConfigureAwait(false);
            }

            Assert.True(DateTime.UtcNow < deadline, $"The renaming queued no recalculation. {app.ErrorsText}");
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    private static Task<string> PutNameAsync(EcrApiFactory app, HttpClient client, Scenario s)
        => ExpectAsync(
            app, HttpStatusCode.NoContent,
            client.PutAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Document.DocumentId}/sheets/{s.Document.SheetDefId}/name", UriKind.Relative),
                new { nameL10n = new Dictionary<string, string> { ["en"] = "Renamed" } }));

    private static async Task<List<string>> JobsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.JobProgresses.AsNoTracking().Where(j => j.DocumentId == s.Document.DocumentId).Select(j => j.JobId)
            .ToListAsync().ConfigureAwait(false);
    }
}
