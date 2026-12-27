// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.TemplateConnects.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-publish-connects-columns: publishing a TEMPLATE version connects its new result columns to the published methodologies — through
/// HTTP and SQL Server. Before, a new column stayed empty until somebody published the methodology once more.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>The new column of a new version is connected; nothing else changes; publishing a copy adds nothing twice.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-connects-columns")]
    public async Task Template_connects_a_new_result_column_and_a_copy_adds_nothing()
    {
        var s = await ArrangeAsync(209901, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        var m = await PublishedAsync(u, s, "TC", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        var before = await BindingsOfVersionAsync(s, s.Document.TemplateVersionId).ConfigureAwait(true);

        var v2 = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "OUT_B").ConfigureAwait(true);
        var preview = await ConnectionsAsync(builder, v2).ConfigureAwait(true);
        var answer = await PublishTemplateAsync(app, builder, v2).ConfigureAwait(true);

        var connected = await BindingsOfVersionAsync(s, v2).ConfigureAwait(true);
        Assert.Equal(
            [("OUT_A", m.MethodologyId, "OUT_A", true, "{}"), ("OUT_B", m.MethodologyId, "OUT_B", true, "{}")],
            connected.Select(b => (b.Column, b.Methodology, b.Output, b.IsActive, b.Match)));
        Assert.Equal(before, await BindingsOfVersionAsync(s, s.Document.TemplateVersionId).ConfigureAwait(true));

        var v3 = await CloneTemplateAsync(builder, v2, "3.0.0.0").ConfigureAwait(true);
        var again = await PublishTemplateAsync(app, builder, v3).ConfigureAwait(true);
        Assert.Equal(2, (await BindingsOfVersionAsync(s, v3).ConfigureAwait(true)).Count);

        // The dialog says it before, the publication says what it did.
        Assert.Equal((1, 0), CountsOf(preview));
        Assert.Equal((1, 0), CountsOf(answer));
        Assert.Equal((0, 0), CountsOf(again));
    }

    /// <summary>
    /// A document that already uses the version: its calculated month becomes out of date by the publication, the queue calculates it, and
    /// the new column shows the number. An approved month keeps the bindings it was approved with and stays empty in the new column.
    /// </summary>
    [Theory]
    [InlineData(209903, false)]
    [InlineData(209904, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-connects-columns")]
    public async Task Template_marks_and_recalculates_the_open_months_of_its_documents(int periodKey, bool approved)
    {
        var s = await ArrangeAsync(periodKey, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "TR", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await BackToDraftAsync(s).ConfigureAwait(true);
        await AddCalculatedAsync(s, s.Document.TemplateVersionId, "OUT_B").ConfigureAwait(true);
        if (approved)
        {
            await using var db = s.Builder.CreateContext();
            var sheet = await db.TableDefs.Where(t => t.Id == s.Document.TableDefId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(true);
            await ApprovedMonths.ApproveAsync(sql, s.Document.DocumentId, sheet, new PeriodKey(periodKey)).ConfigureAwait(true);
        }

        await PublishTemplateAsync(app, builder, s.Document.TemplateVersionId).ConfigureAwait(true);

        Assert.Equal(["OUT_A", "OUT_B"], (await BindingsOfVersionAsync(s, s.Document.TemplateVersionId).ConfigureAwait(true)).Select(b => b.Output));
        if (approved)
        {
            await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
            Assert.Equal(20m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));
            Assert.Null(await SliceValueAsync(u.Worker, s, 0, "OUT_B").ConfigureAwait(true));
            return;
        }

        Assert.True(await CascadePendingAsync(app, s, periodKey).ConfigureAwait(true), "the calculated month must be out of date until it is calculated");
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.False(await CascadePendingAsync(app, s, periodKey).ConfigureAwait(true), "submit gate not released after the calculation");
        Assert.Equal(20m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));
        Assert.Equal(30m, await SliceValueAsync(u.Worker, s, 0, "OUT_B").ConfigureAwait(true));
    }

    /// <summary>
    /// The project moved to a newer version from the next year on, its calculated month stays on the old one. The month belongs to the
    /// version it runs on: connecting a column of that version marks it, connecting a column of the newer version does not touch it.
    /// </summary>
    [Theory]
    [InlineData(209908, false)]
    [InlineData(209909, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-connects-columns")]
    public async Task Template_marks_a_month_by_the_version_it_runs_on(int periodKey, bool publishNewer)
    {
        var s = await ArrangeAsync(periodKey, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "TV", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        var older = s.Document.TemplateVersionId;
        var newer = await CloneTemplateAsync(builder, older, "2.0.0.0").ConfigureAwait(true);
        await MoveProjectFromNextYearAsync(s, newer).ConfigureAwait(true);
        Assert.False(await CascadePendingAsync(app, s, periodKey).ConfigureAwait(true), "nothing is published yet");

        var published = publishNewer ? newer : older;
        if (!publishNewer)
        {
            await BackToDraftAsync(s).ConfigureAwait(true);
        }

        await AddCalculatedAsync(s, published, "OUT_B").ConfigureAwait(true);
        await PublishTemplateAsync(app, builder, published).ConfigureAwait(true);

        Assert.Equal(["OUT_A", "OUT_B"], (await BindingsOfVersionAsync(s, published).ConfigureAwait(true)).Select(b => b.Output));
        Assert.Equal(!publishNewer, await CascadePendingAsync(app, s, periodKey).ConfigureAwait(true));
    }

    /// <summary>
    /// The first calculation of a month goes on while the version is published: it has read the bindings from before, so it ends without the new column.
    /// The month has no numbers yet, so it is not among the calculated ones: nothing said that its column is empty, and nobody calculated it again.
    /// </summary>
    /// <remarks>Mutation: mark the month without queueing it - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B23-14")]
    public async Task Template_marks_a_month_whose_first_calculation_goes_on_during_the_publication()
    {
        const int periodKey = 209902;
        var s = await ArrangeAsync(periodKey, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "TF", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await BackToDraftAsync(s).ConfigureAwait(true);
        await AddCalculatedAsync(s, s.Document.TemplateVersionId, "OUT_B").ConfigureAwait(true);

        await using var db = s.Builder.CreateContext();
        var run = new CalculationRun(s.Document.ProjectId, periodKey, triggeredByUserId: null, DateTime.UtcNow, s.Document.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync().ConfigureAwait(true);
        Assert.False(await CascadePendingAsync(app, s, periodKey).ConfigureAwait(true), "nothing is published yet");

        await PublishTemplateAsync(app, builder, s.Document.TemplateVersionId).ConfigureAwait(true);

        // The mark itself: the queued calculation holds the month too, but it may fail.
        var marks = await db.Database
            .SqlQuery<DateTime>($"SELECT ChangedAt AS Value FROM aud.RowChange WHERE DocumentId = {s.Document.DocumentId} AND PeriodKey = {periodKey} AND TableRowId = 0 AND Origin = {CellChangeOrigins.CalculationSettings}")
            .ToListAsync().ConfigureAwait(true);
        Assert.Contains(marks, m => m > run.StartedAt);

        // Nobody presses: the publication has queued the month although it had no numbers yet.
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.False(await CascadePendingAsync(app, s, periodKey).ConfigureAwait(true), "submit gate not released after the calculation");
        Assert.Equal(30m, await SliceValueAsync(u.Worker, s, 0, "OUT_B").ConfigureAwait(true));
    }

    /// <summary>Two methodologies give the same result to the column: nothing is connected, the answer names both, and the version is published.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-connects-columns")]
    public async Task Template_connects_nothing_when_two_methodologies_fit()
    {
        var s = await ArrangeAsync(209905, ["OUT_A", "OUT_C"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "T1", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        await PublishedAsync(u, s, "T2", ["OUT_C", "OUT_B"]).ConfigureAwait(true);

        var v2 = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "OUT_B").ConfigureAwait(true);
        var answer = await PublishTemplateAsync(app, builder, v2).ConfigureAwait(true);

        Assert.Equal(["OUT_A", "OUT_C"], (await BindingsOfVersionAsync(s, v2).ConfigureAwait(true)).Select(b => b.Column));
        var left = Assert.Single(answer.GetProperty("left").EnumerateArray());
        Assert.Equal("SeveralResults", left.GetProperty("reason").GetString());
        Assert.Equal(2, left.GetProperty("methodologies").GetArrayLength());
        Assert.Equal((0, 1), CountsOf(answer));
    }

    /// <summary>
    /// A person's choice stays: a binding switched off in the draft, and a binding with a condition the copy could not take over (the column of
    /// the condition is gone) — connecting the whole table there would widen it without a word, now and in every later copy.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-connects-columns")]
    public async Task Template_leaves_a_choice_of_a_person()
    {
        var s = await ArrangeAsync(209906, ["OUT_A", "OUT_B"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        var m = await PublishedAsync(u, s, "TP", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var own = await db.CalculationBindings.Where(b => b.MethodologyId == m.MethodologyId).ToListAsync().ConfigureAwait(true);
            own.Single(b => b.OutputCode == "OUT_A").Update("{}", isActive: false);
            own.Single(b => b.OutputCode == "OUT_B").Update("{\"2147483000\":\"gas\"}", isActive: true);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var v2 = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(true);
        var copied = await BindingsOfVersionAsync(s, v2).ConfigureAwait(true);
        Assert.Equal([("OUT_A", false)], copied.Select(b => (b.Column, b.IsActive)));
        var answer = await PublishTemplateAsync(app, builder, v2).ConfigureAwait(true);
        var v3 = await CloneTemplateAsync(builder, v2, "3.0.0.0").ConfigureAwait(true);
        await PublishTemplateAsync(app, builder, v3).ConfigureAwait(true);

        Assert.Equal(copied, await BindingsOfVersionAsync(s, v2).ConfigureAwait(true));
        Assert.Equal([("OUT_A", false)], (await BindingsOfVersionAsync(s, v3).ConfigureAwait(true)).Select(b => (b.Column, b.IsActive)));
        Assert.Equal((0, 2), CountsOf(answer));
        Assert.Equal(
            ["ChangedByPerson", "SwitchedOff"],
            answer.GetProperty("left").EnumerateArray().Select(l => l.GetProperty("reason").GetString()!).Order(StringComparer.Ordinal));
    }

    /// <summary>Month columns with codes of their own are connected by the links of the template, not by their codes.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-connects-columns")]
    public async Task Template_connects_month_columns_by_their_links()
    {
        var s = await ArrangeAsync(209907, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "TM", ["OUT_A", "OUT_B"]).ConfigureAwait(true);

        var v2 = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(true);
        await UseMonthsInColumnsAsync(s, v2, "OUT_A").ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "JAN_X", month: 1, holds: "OUT_B").ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "FEB_X", month: 2, holds: "OUT_B").ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "MAR_X", month: 3).ConfigureAwait(true);
        var answer = await PublishTemplateAsync(app, builder, v2).ConfigureAwait(true);

        Assert.Equal(
            [("FEB_X", "OUT_B"), ("JAN_X", "OUT_B"), ("OUT_A", "OUT_A")],
            (await BindingsOfVersionAsync(s, v2).ConfigureAwait(true)).Select(b => (b.Column, b.Output)));
        Assert.Equal((2, 1), CountsOf(answer));
        Assert.Equal("NoResult", Assert.Single(answer.GetProperty("left").EnumerateArray()).GetProperty("reason").GetString());
    }

    private static (int Connected, int Left) CountsOf(JsonElement answer)
        => (answer.GetProperty("connectedColumns").GetInt32(), answer.GetProperty("leftColumns").GetInt32());

    private Task<HttpClient> TemplateAuthorAsync(EcrApiFactory app, Stand s)
        => SignInAsync(app, ["Template.View", "Template.Edit", "Template.Publish"], s, grant: null);

    private static async Task<int> CloneTemplateAsync(HttpClient client, int versionId, string newVersion)
        => (await JsonAsync(
            await client.PostAsJsonAsync(
                new Uri($"/api/v1/template-versions/{versionId}/clone", UriKind.Relative), new { newVersion }).ConfigureAwait(false),
            HttpStatusCode.Created).ConfigureAwait(false)).GetProperty("versionId").GetInt32();

    /// <summary>What the dialog asks before the press; an empty object where the server does not answer.</summary>
    private static async Task<JsonElement> ConnectionsAsync(HttpClient client, int versionId)
        => await AnswerAsync(await client.GetAsync(
            new Uri($"/api/v1/template-versions/{versionId}/publish-connections", UriKind.Relative)).ConfigureAwait(false)).ConfigureAwait(false);

    private static async Task<JsonElement> PublishTemplateAsync(EcrApiFactory app, HttpClient client, int versionId)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/template-versions/{versionId}/publish", UriKind.Relative), new { reason = "connect" }).ConfigureAwait(false);
        Assert.True(
            response.IsSuccessStatusCode,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
        return await AnswerAsync(response).ConfigureAwait(false);
    }

    private static async Task<JsonElement> AnswerAsync(HttpResponseMessage response)
    {
        var body = response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
        return JsonDocument.Parse(body.Length == 0 ? "{}" : body).RootElement.Clone();
    }

    /// <summary>A calculated column in a draft; <paramref name="holds"/> links a month column to a result.</summary>
    private static async Task AddCalculatedAsync(Stand s, int versionId, string code, byte? month = null, string? holds = null)
    {
        await using var db = s.Builder.CreateContext();
        var tableId = await (
                from table in db.TableDefs
                join sheet in db.SheetDefs on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == versionId && table.Code == s.TableCode
                select table.Id)
            .SingleAsync().ConfigureAwait(false);
        var ordinal = await db.ColumnDefs.Where(c => c.TableDefId == tableId).MaxAsync(c => c.Ordinal).ConfigureAwait(false) + 1;
        var column = new ColumnDef(tableId, EcrCode.Create(code), Name(code), ordinal, CellDataType.Calculated);
        column.SetMonth(month is not null, month);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (month is { } number && holds is not null)
        {
            db.MonthInputAliases.Add(new MonthInputAlias(tableId, holds, number, column.Id));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Links of month columns belong to the year layout; there a result column needs a month, so the copied one gets December.</summary>
    private static async Task UseMonthsInColumnsAsync(Stand s, int versionId, string calculated)
    {
        await using var db = s.Builder.CreateContext();
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == versionId).ConfigureAwait(false);
        version.SetLayout(TemplateLayout.YearWithMonthColumns);
        var sheets = db.SheetDefs.Where(x => x.TemplateVersionId == versionId).Select(x => x.Id);
        var table = await db.TableDefs.SingleAsync(t => sheets.Contains(t.SheetDefId) && t.Code == s.TableCode).ConfigureAwait(false);
        table.SetLayout(TableLayoutKind.MonthsInColumns);
        (await db.ColumnDefs.SingleAsync(c => c.TableDefId == table.Id && c.Code == calculated).ConfigureAwait(false)).SetMonth(true, 12);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The API lets a project use a draft; here the published version of the stand becomes one again.</summary>
    private static async Task BackToDraftAsync(Stand s)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 0, PublishedAt = NULL, PublishedByUserId = NULL WHERE Id = {s.Document.TemplateVersionId}")
            .ConfigureAwait(false);
    }

    /// <summary>The project uses <paramref name="newer"/> from January of the next year; its months before keep their version.</summary>
    private static async Task MoveProjectFromNextYearAsync(Stand s, int newer)
    {
        await using var db = s.Builder.CreateContext();
        var document = s.Document;
        db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(document.ProjectId, document.TemplateId, 200001, document.TemplateVersionId));
        db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(document.ProjectId, document.TemplateId, 210001, newer));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET TemplateVersionId = {newer} WHERE Id = {document.ProjectId}").ConfigureAwait(false);
    }

    private sealed record VersionBinding(int Id, string Column, int Methodology, string Output, bool IsActive, string Match);

    /// <summary>All bindings of a template version, by column.</summary>
    private static async Task<List<VersionBinding>> BindingsOfVersionAsync(Stand s, int versionId)
    {
        await using var db = s.Builder.CreateContext();
        var rows = await (
                from binding in db.CalculationBindings.AsNoTracking()
                join column in db.ColumnDefs.AsNoTracking() on binding.ColumnDefId equals column.Id
                join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == versionId
                select new VersionBinding(
                    binding.Id, column.Code, binding.MethodologyId, binding.OutputCode, binding.IsActive, binding.MatchJson))
            .ToListAsync().ConfigureAwait(false);
        return [.. rows.OrderBy(r => r.Column, StringComparer.Ordinal).ThenBy(r => r.Output, StringComparer.Ordinal)];
    }
}
