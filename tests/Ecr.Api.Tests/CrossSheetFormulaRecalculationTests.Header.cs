using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    private const string HeaderField = "FACTOR";

    /// <summary>
    /// F122: formulas only, no methodology. A formula of sheet A reads the header, sheet B reads that number. The header changes and the
    /// recalculation it queued fails for good: A keeps the number of the old header. The submission of B works out the formulas of B alone, from
    /// that number, so it must be refused until the month is calculated.
    /// </summary>
    /// <remarks>
    /// Without a calculation before the change the month has no run, and no mark is written at all. With one the mark is there, and the
    /// submission does not ask for it: no table of B is bound to a methodology.
    /// </remarks>
    /// <param name="calculatedBefore">The month was calculated once before: it has a run.</param>
    /// <param name="fails">The recalculation fails; otherwise the control.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-1")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_sheet_that_reads_a_number_of_the_old_header_from_another_sheet_is_not_submitted(bool calculatedBefore, bool fails)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var column = await AddHeaderFieldAsync(s, value: 5m).ConfigureAwait(true);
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
                    new { dialect = "Template", expression = $"[{s.InputColumn}] * HDR.{HeaderField}" }))
            .ConfigureAwait(true);
        foreach (var (output, row) in new[] { (s.Out1ColumnId, s.RowKeys[0]), (s.Out2ColumnId, s.RowKeys[1]) })
        {
            var formula = $"[{s.SheetA}].[{s.TableA}].[{row}].[{column.Code}] * 2";
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, output, formula)).ConfigureAwait(true);
        }

        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 100m, out2: 0m).ConfigureAwait(true);
        if (calculatedBefore)
        {
            Assert.Equal("Succeeded", await ChangeHeaderAsync(app, client, s, 6m).ConfigureAwait(true));
            await ExpectSheetBAsync(app, client, s, out1: 120m, out2: 0m).ConfigureAwait(true);
        }

        Assert.Equal(calculatedBefore, await HasRunAsync(s).ConfigureAwait(true));
        broken.IsOn = fails;
        Assert.Equal(fails ? "Failed" : "Succeeded", await ChangeHeaderAsync(app, client, s, 7m).ConfigureAwait(true));
        if (fails)
        {
            var (status, body) = await SubmitSheetBAsync(client, s).ConfigureAwait(true);
            var outOfDate = await IsOutOfDateAsync(s).ConfigureAwait(true);
            Assert.True(
                status == HttpStatusCode.UnprocessableEntity && outOfDate
                && body.Contains(SubmitBlockChecks.StaleSourcesMessageKey, StringComparison.Ordinal), // "Calculate the document", or whom to ask.
                $"The header is 7 and sheet B still has the number of the header before. The month is out of date: {outOfDate}; "
                + $"submitted with {(int)status} {body}\n{app.ErrorsText}");

            broken.IsOn = false;
            var accepted = await ExpectAsync(
                    app, HttpStatusCode.Accepted,
                    client.PostAsJsonAsync(
                        new Uri($"/api/v1/documents/{s.Document.DocumentId}/recalculate", UriKind.Relative),
                        new { periodKey = s.PeriodKey.ToString(CultureInfo.InvariantCulture) }))
                .ConfigureAwait(true);
            var jobId = JsonDocument.Parse(accepted).RootElement.GetProperty("jobId").GetString()!;
            Assert.Equal("Succeeded", await EndOfJobAsync(s, jobId).ConfigureAwait(true));
        }

        await ExpectSheetBAsync(app, client, s, out1: 140m, out2: 0m).ConfigureAwait(true);
        // Without a methodology too the job of a month writes a run: that is what ends the mark.
        Assert.True(await HasRunAsync(s).ConfigureAwait(true), "a job of a month that succeeded leaves a run");
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "a calculation that succeeded takes the mark away");
        var (after, answer) = await SubmitSheetBAsync(client, s).ConfigureAwait(true);
        Assert.True(after == HttpStatusCode.NoContent, $"After a calculation that succeeded: {(int)after} {answer}\n{app.ErrorsText}");

        // The approver is asked nothing about old numbers. From then on the header is closed, so an approved month never gets such a mark.
        using var approver = await SignInAsync(app, await ApproverAsync(s).ConfigureAwait(true)).ConfigureAwait(true);
        var sheetB = await SheetBAsync(s).ConfigureAwait(true);
        await ExpectAsync(
                app, HttpStatusCode.NoContent,
                approver.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Document.DocumentId}/approve", UriKind.Relative),
                    new { sheetDefId = sheetB, periodKey = s.PeriodKey, approved = true }))
            .ConfigureAwait(true);
        var uri = new Uri($"/api/v1/documents/{s.Document.DocumentId}/header", UriKind.Relative);
        var header = JsonDocument.Parse(await ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(uri)).ConfigureAwait(true)).RootElement;
        var refused = await ExpectAsync(
                app, HttpStatusCode.Forbidden,
                client.PatchAsJsonAsync(
                    uri,
                    new
                    {
                        fields = new[] { new { code = HeaderField, value = "8", isEmpty = false } },
                        baseVersion = header.GetProperty("version").GetString(),
                    }))
            .ConfigureAwait(true);
        Assert.Contains("err.ECR-ACCS-0403.headerApprovedMonths", refused, StringComparison.Ordinal);
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "the approved month is not out of date");
    }

    /// <summary>
    /// The change of the header marks every sheet, whatever it reads. Sheet B reads a number of sheet A that has nothing to do with the header, so
    /// the failed calculation is no reason to refuse B, although A has another number that waits for it.
    /// </summary>
    /// <param name="calculatedBefore">The month was calculated once before: it has a run.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-1")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sheet_that_reads_no_number_of_the_header_is_submitted_although_the_other_sheet_has_the_mark(bool calculatedBefore)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var ofHeader = await AddHeaderFieldAsync(s, value: 5m).ConfigureAwait(true);
        var other = await AddFormulaColumnAsync(s, "NOT_OF_HEADER", 40).ConfigureAwait(true);
        var broken = new BrokenRecalculation(s.Document.DocumentId);
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.AddScoped<IRecalculationJob>(sp => broken.IsOn
                ? broken
                : ActivatorUtilities.CreateInstance<RecalculationJob>(sp)),
        };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        foreach (var (column, expression) in new[]
                 {
                     (ofHeader.Id, $"[{s.InputColumn}] * HDR.{HeaderField}"), (other.Id, $"[{s.InputColumn}] * 3"),
                 })
        {
            await ExpectAsync(
                    app, HttpStatusCode.OK,
                    client.PutAsJsonAsync(
                        new Uri($"/api/v1/template-versions/{s.VersionId}/tables/{s.Document.TableDefId}/formulas/column/{column}", UriKind.Relative),
                        new { dialect = "Template", expression }))
                .ConfigureAwait(true);
        }

        foreach (var (output, row) in new[] { (s.Out1ColumnId, s.RowKeys[0]), (s.Out2ColumnId, s.RowKeys[1]) })
        {
            var formula = $"[{s.SheetA}].[{s.TableA}].[{row}].[{other.Code}] * 2";
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, output, formula)).ConfigureAwait(true);
        }

        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        if (calculatedBefore)
        {
            Assert.Equal("Succeeded", await ChangeHeaderAsync(app, client, s, 6m).ConfigureAwait(true));
        }

        broken.IsOn = true;
        Assert.Equal("Failed", await ChangeHeaderAsync(app, client, s, 7m).ConfigureAwait(true));
        var (status, body) = await SubmitSheetBAsync(client, s).ConfigureAwait(true);
        Assert.True(status == HttpStatusCode.NoContent, $"Sheet B reads nothing of the header: {(int)status} {body}\n{app.ErrorsText}");
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
    }

    /// <summary>A number in the header, a formula column on sheet A for it, and the right to submit.</summary>
    private static async Task<(int Id, string Code)> AddHeaderFieldAsync(Scenario s, decimal value)
    {
        await using var db = s.Builder.CreateContext();
        var field = new HeaderFieldDef(s.VersionId, EcrCode.Create(HeaderField), Name(HeaderField), 0, CellDataType.Decimal);
        db.HeaderFieldDefs.Add(field);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.DocumentHeaderValues.Add(new DocumentHeaderValue(
            s.Document.DocumentId, field.Id, new DocumentHeaderValueData { ValueNumeric = value }));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.ResourceGrants
            .Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == s.Document.ProjectId)
            .ExecuteUpdateAsync(x => x.SetProperty(g => g.Level, GrantLevel.Submit)).ConfigureAwait(false);
        var role = await db.RoleAssignments
            .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName)).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role, "Calculation.Recalculate"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return await AddFormulaColumnAsync(s, "OF_HEADER", 30).ConfigureAwait(false);
    }

    private static async Task<(int Id, string Code)> AddFormulaColumnAsync(Scenario s, string code, int ordinal)
    {
        await using var db = s.Builder.CreateContext();
        var column = new ColumnDef(s.Document.TableDefId, EcrCode.Create(code), Name(code), ordinal, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (column.Id, column.Code);
    }

    /// <summary>Changes the header and waits for the recalculation that the change queued.</summary>
    /// <returns>How the job ended.</returns>
    private static async Task<string> ChangeHeaderAsync(EcrApiFactory app, HttpClient client, Scenario s, decimal value)
    {
        var uri = new Uri($"/api/v1/documents/{s.Document.DocumentId}/header", UriKind.Relative);
        var before = JsonDocument.Parse(await ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(uri)).ConfigureAwait(false)).RootElement;
        var after = JsonDocument.Parse(await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PatchAsJsonAsync(
                    uri,
                    new
                    {
                        fields = new[] { new { code = HeaderField, value = value.ToString(CultureInfo.InvariantCulture), isEmpty = false } },
                        baseVersion = before.GetProperty("version").GetString(),
                    }))
            .ConfigureAwait(false)).RootElement;
        var job = Assert.Single(
            after.GetProperty("recalculationJobs").EnumerateArray(), j => j.GetProperty("periodKey").GetInt32() == s.PeriodKey);
        return await EndOfJobAsync(s, job.GetProperty("jobId").GetString()!).ConfigureAwait(false);
    }

    private static async Task<string> EndOfJobAsync(Scenario s, string jobId)
    {
        var deadline = DateTime.UtcNow + RecalcDeadline;
        while (true)
        {
            await using var db = s.Builder.CreateContext();
            var state = await db.JobProgresses.AsNoTracking().Where(j => j.JobId == jobId).Select(j => j.State)
                .SingleOrDefaultAsync().ConfigureAwait(false);
            if ((state is not null and not ("Queued" or "Running")) || DateTime.UtcNow > deadline)
            {
                return state ?? "no such job";
            }

            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    private static async Task<bool> HasRunAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.CalculationRuns.AsNoTracking()
            .AnyAsync(r => r.ProjectId == s.Document.ProjectId && r.PeriodKey == s.PeriodKey && r.Status == "Current").ConfigureAwait(false);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SubmitSheetBAsync(HttpClient client, Scenario s)
    {
        var sheetB = await SheetBAsync(s).ConfigureAwait(false);
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/submit", UriKind.Relative),
            new { sheetDefId = sheetB, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static async Task<int> SheetBAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.TableDefs.Where(t => t.Id == s.TableBId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>Another person, who may approve in the project.</summary>
    private static async Task<string> ApproverAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var name = await NewUserAsync(db, s.Document.ProjectId).ConfigureAwait(false);
        await db.ResourceGrants
            .Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == s.Document.ProjectId
                        && db.RoleAssignments.Any(a => a.RoleId == g.RoleId && db.Users.Any(u => u.Id == a.UserId && u.UserName == name)))
            .ExecuteUpdateAsync(x => x.SetProperty(g => g.Level, GrantLevel.Approve)).ConfigureAwait(false);
        return name;
    }

    /// <summary>Fails for this document in a way that the queue does not repeat; a month that cannot be calculated does the same.</summary>
    private sealed class BrokenRecalculation(long documentId) : IRecalculationJob
    {
        private volatile bool _isOn;

        public bool IsOn
        {
            get => _isOn;
            set => _isOn = value;
        }

        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => payload?.ToString()?.Contains(documentId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) == true
                ? throw new BusinessRuleException(ErrorCodes.RequestInvalid, "injected: the calculation of the month fails")
                : Task.CompletedTask;
    }
}
