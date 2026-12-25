// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.ApproveFacts.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What the approval of an out-of-date sheet says must be true: whose change it was, and a changed registry too.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// One person edits the column of the year that May reads, then another one a column of March that nothing reads. The dialog of May names
    /// the first, also when its mark was written late, after both edits. A second edit of the read column is another fact with another mark.
    /// </summary>
    /// <param name="lateMark">The mark of May was written after the edit of March, as the job of an edit does.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task The_approval_names_the_person_who_changed_what_the_sheet_reads(bool lateMark)
    {
        var (w, common, second) = await ApprovalStandAsync();
        using var app = WithoutAutoRecalculation();
        var first = await RecalculatorAsync(w);
        var other = await RecalculatorAsync(w);
        using var reader = await SignInAsync(app, first);
        using var stranger = await SignInAsync(app, other);
        using var approver = await SignInAsync(app, w.Approver);
        await SubmitBothAsync(app, reader, w, common, second);

        await PatchCommonAsync(app, reader, w, common, 5m);
        await PatchMarchAsync(app, stranger, w, 7m);
        if (lateMark)
        {
            await MarkMayAsync(w);
        }

        var one = await FactsOfMayAsync(approver, w, w.Doc.SheetDefId);
        var change = Assert.Single(one.GetProperty("changes").EnumerateArray());
        Assert.Equal(
            (await UserNameAsync(w, first), Period(1), w.Doc.SheetDefId),
            (change.GetProperty("changedBy").GetString(), change.GetProperty("periodKey").GetInt32(), change.GetProperty("sheetDefId").GetInt32()));

        await PatchCommonAsync(app, stranger, w, common, 6m);
        var two = await FactsOfMayAsync(approver, w, w.Doc.SheetDefId);
        Assert.NotEqual(one.GetProperty("hash").GetString(), two.GetProperty("hash").GetString());
        Assert.Equal(await UserNameAsync(w, other), Assert.Single(two.GetProperty("changes").EnumerateArray()).GetProperty("changedBy").GetString());
    }

    /// <summary>The edit behind the mark is not found: "another month", and nobody is named.</summary>
    [Fact]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task A_change_of_another_month_that_is_not_found_names_nobody()
    {
        var (w, common, second) = await ApprovalStandAsync();
        using var app = WithoutAutoRecalculation();
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        await SubmitBothAsync(app, worker, w, common, second);
        await PatchMarchAsync(app, worker, w, 7m);
        await MarkMayAsync(w);

        var change = Assert.Single((await FactsOfMayAsync(approver, w, w.Doc.SheetDefId)).GetProperty("changes").EnumerateArray());
        Assert.False(change.TryGetProperty("periodKey", out var month) && month.ValueKind == JsonValueKind.Number, change.GetRawText());
        Assert.False(change.TryGetProperty("changedBy", out var by) && by.ValueKind == JsonValueKind.String, change.GetRawText());
    }

    /// <summary>
    /// The numbers are old because a registry changed: the approval asks and names it, for the sheet that reads it and for the one that reads
    /// that sheet, not for a sheet that has nothing to do with it. A second change of the registry is another fact.
    /// </summary>
    /// <param name="byFormula">A formula of the template reads the registry, not a methodology.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task A_changed_registry_is_named_to_the_person_who_approves(bool byFormula)
    {
        var (w, common, second) = await ApprovalStandAsync();
        using var app = WithoutAutoRecalculation();
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        var ofFirst = await AddRegistryAsync(w, w.Doc.SheetDefId, byFormula);
        var ofSecond = await AddRegistryAsync(w, second, byFormula);
        await SubmitBothAsync(app, worker, w, common, second);

        await ChangeRegistryAsync(w, ofSecond.Id);
        var facts = await FactsOfMayAsync(approver, w, second);
        Assert.Equal(ofSecond.Code, Assert.Single(facts.GetProperty("registries").EnumerateArray()).GetProperty("code").GetString());

        await ChangeRegistryAsync(w, ofSecond.Id);
        var changed = await ApproveMayAsync(approver, w, second, facts.GetProperty("hash").GetString());
        Assert.True(changed.Status == HttpStatusCode.Conflict, $"{(int)changed.Status} {changed.Body}");

        // The first sheet reads another registry: it is up to date until that one changes, and then the second is old with it.
        await using (var db = w.Builder.CreateContext())
        {
            Assert.Equal(0, await db.ApprovalStates.CountAsync(a => a.DocumentId == w.Doc.DocumentId && a.Status == DocumentStatus.Approved));
        }

        await ChangeRegistryAsync(w, ofFirst.Id);
        var both = (await FactsOfMayAsync(approver, w, second)).GetProperty("registries").EnumerateArray().Select(r => r.GetProperty("code").GetString()).Order();
        Assert.Equal(new[] { ofFirst.Code, ofSecond.Code }.Order(), both);
        var own = await FactsOfMayAsync(approver, w, w.Doc.SheetDefId);
        Assert.Equal(ofFirst.Code, Assert.Single(own.GetProperty("registries").EnumerateArray()).GetProperty("code").GetString());

        var approved = await ApproveMayAsync(approver, w, w.Doc.SheetDefId, own.GetProperty("hash").GetString());
        Assert.True(approved.Status == HttpStatusCode.NoContent, $"{(int)approved.Status} {approved.Body}");
        await using var after = w.Builder.CreateContext();
        var reason = await after.ApprovalEvents.AsNoTracking()
            .Where(e => e.DocumentId == w.Doc.DocumentId && e.SheetDefId == w.Doc.SheetDefId && e.Action == Ecr.Domain.Entities.Workflow.ApprovalAction.Approve)
            .Select(e => e.Reason).SingleAsync();
        Assert.Contains(ofFirst.Code, reason!, StringComparison.Ordinal);
    }

    /// <summary>A registry that only another sheet reads asks nothing.</summary>
    [Fact]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task A_registry_that_only_another_sheet_reads_asks_nothing()
    {
        var (w, common, second) = await ApprovalStandAsync();
        using var app = WithoutAutoRecalculation();
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        var ofSecond = await AddRegistryAsync(w, second, byFormula: false);
        await SubmitBothAsync(app, worker, w, common, second);
        await ChangeRegistryAsync(w, ofSecond.Id);

        var approved = await ApproveMayAsync(approver, w, w.Doc.SheetDefId, null);
        Assert.True(approved.Status == HttpStatusCode.NoContent, $"{(int)approved.Status} {approved.Body}");
    }

    private EcrApiFactory WithoutAutoRecalculation()
        => new(sql) { Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = "false" } };

    /// <summary>The stand of the common column, with an input of March that nothing reads.</summary>
    private async Task<(World World, string Common, int Second)> ApprovalStandAsync()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        await using (var db = w.Builder.CreateContext())
        {
            var march = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("NOTE_M03"), Name("NOTE"), 16, CellDataType.Decimal);
            march.SetMonth(true, 3);
            db.ColumnDefs.Add(march);
            await db.SaveChangesAsync();
        }

        return (w, await AddCommonColumnAsync(w), await AddReaderSheetAsync(w));
    }

    private static async Task SubmitBothAsync(EcrApiFactory app, HttpClient worker, World w, string common, int second)
    {
        await PatchCommonAsync(app, worker, w, common, 1m);
        await RecalculateSheetAsync(app, worker, w, null);
        foreach (var sheet in new[] { w.Doc.SheetDefId, second })
        {
            var submitted = await SubmitMayAsync(worker, w, sheet);
            Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
        }
    }

    private static async Task PatchMarchAsync(EcrApiFactory app, HttpClient client, World w, decimal value)
    {
        var row = await RowAsync(client, w, w.Inputs[3], w.RowKey);
        using var response = await client.PatchAsJsonAsync(Uri(w, "cells"), new
        {
            tableInstanceId = w.Inputs[3],
            periodKey = Period(3),
            origin = "UserEdit",
            rows = new[]
            {
                new
                {
                    rowKey = w.RowKey,
                    baseVersion = row.GetProperty("rowVersion").GetString(),
                    cells = new[]
                    {
                        new { columnCode = "NOTE_M03", value = (object)value.ToString(CultureInfo.InvariantCulture), expected = new { value = Value(row, "NOTE_M03") } },
                    },
                },
            },
        });
        await AssertOkAsync(app, "PATCH March", response);
        await DrainAsync(app, w);
    }

    /// <summary>The facts of the refusal without a confirmation.</summary>
    private static async Task<JsonElement> FactsOfMayAsync(HttpClient approver, World w, int sheetDefId)
    {
        var refused = await ApproveMayAsync(approver, w, sheetDefId, null);
        Assert.True(refused.Status == HttpStatusCode.Conflict, $"{(int)refused.Status} {refused.Body}");
        return JsonDocument.Parse(refused.Body).RootElement.GetProperty("outOfDate").Clone();
    }

    private static async Task<string> UserNameAsync(World w, string login)
    {
        await using var db = w.Builder.CreateContext();
        return await db.Users.Where(u => u.UserName == login).Select(u => u.DisplayName).SingleAsync();
    }

    /// <summary>The mark of the job of an edit: it says that a value of another month changed, not which.</summary>
    private static async Task MarkMayAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        Assert.Equal(1, await OutOfDateMarks.MarkAsync(
            db, new Ecr.Infrastructure.SystemClock(), w.Doc.ProjectId,
            [new OutOfDateMarks.SheetMonth(w.Doc.DocumentId, Period(5), w.Doc.SheetDefId)], CellChangeOrigins.ReadByOtherMonth, CancellationToken.None));
    }

    /// <summary>A registry read by the May result of the sheet, or by a formula of its table.</summary>
    private static async Task<(int Id, string Code)> AddRegistryAsync(World w, int sheetDefId, bool byFormula)
    {
        await using var db = w.Builder.CreateContext();
        var code = "RG" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create(code), Name(code), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var table = await db.TableDefs.Where(t => t.SheetDefId == sheetDefId).OrderBy(t => t.Id).Select(t => t.Id).FirstAsync();
        if (byFormula)
        {
            var column = new ColumnDef(table, EcrCode.Create("F_M05"), Name("F"), 40, CellDataType.Decimal);
            column.SetMonth(true, 5);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
            var formula = new FormulaDef(table, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(column.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));

            // As the publication leaves it. Without the graph the numbers count as made of the whole document.
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(formula.Id, Ecr.Expressions.Binding.DependencyExtractor.KindRegistry, null, null, null, null, null, 0));
        }
        else
        {
            var output = sheetDefId == w.Doc.SheetDefId ? "P" : "Q";
            var version = await (
                from b in db.CalculationBindings
                join v in db.MethodologyVersions on b.MethodologyId equals v.MethodologyId
                where b.TableDefId == table && b.OutputCode == output
                select v.Id).SingleAsync();
            db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version, "F1", registry.Id, null));
        }

        await db.SaveChangesAsync();
        return (registry.Id, code);
    }

    private static async Task ChangeRegistryAsync(World w, int registryId)
    {
        await using var db = w.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET DataChangedAt = SYSUTCDATETIME() WHERE Id = {registryId}"));
    }
}
