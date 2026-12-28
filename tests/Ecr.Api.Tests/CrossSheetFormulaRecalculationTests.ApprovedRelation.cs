// tests/Ecr.Api.Tests/CrossSheetFormulaRecalculationTests.ApprovedRelation.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// F241: a relation writes the sum of sheet A into the approved sheet B, and the open sheet C reads it. After an edit of A the calculation leaves C
    /// with the approved number. The submission of C works out the relations of the whole document again, and the approval does the same: C keeps it.
    /// </summary>
    /// <param name="step">What is done with sheet C.</param>
    [Theory]
    [InlineData("submit")]
    [InlineData("approve")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F241")]
    public async Task A_sheet_that_reads_an_approved_sum_keeps_it_when_it_is_submitted_or_approved(string step)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var ofHeader = await AddHeaderFieldAsync(s, value: 3m).ConfigureAwait(true);
        var c = await AddSheetCAsync(s).ConfigureAwait(true);
        await AddSumRelationAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await CalculateSumReadByCAsync(app, client, s, c, ofHeader.Id).ConfigureAwait(true);
        await ApproveSheetBAsync(s).ConfigureAwait(true);

        await PatchAsync(app, client, s, (s.RowKeys[0], 20m)).ConfigureAwait(true);
        await RecalculateAsync(app, client, s, sheetDefId: null).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 15m, out2: 0m).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, c.ColumnDefId, 16m).ConfigureAwait(true);

        if (step == "submit")
        {
            // The job of the edit may still be open, and while it is the submission is refused.
            await DocumentRecalculationWait.UntilSettledAsync(app, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);
            var (status, body) = await SubmitAsync(client, s, c.SheetDefId).ConfigureAwait(true);
            Assert.True(status == HttpStatusCode.NoContent, $"The submission: {(int)status} {body}\n{app.ErrorsText}");
        }
        else
        {
            // Submitted without a snapshot of its numbers: the approval calculates the sheet, as it does when something changed since.
            await using (var db = s.Builder.CreateContext())
            {
                var userId = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
                var state = new ApprovalState(s.Document.DocumentId, c.SheetDefId, s.PeriodKey, null);
                state.Submit(userId, DateTime.UtcNow);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var approver = await SignInAsync(app, await ApproverAsync(s).ConfigureAwait(true)).ConfigureAwait(true);
            await ExpectAsync(
                    app, HttpStatusCode.NoContent,
                    approver.PostAsJsonAsync(
                        new Uri($"/api/v1/documents/{s.Document.DocumentId}/approve", UriKind.Relative),
                        new { sheetDefId = c.SheetDefId, periodKey = s.PeriodKey, approved = true }))
                .ConfigureAwait(true);
        }

        await using (var db = s.Builder.CreateContext())
        {
            var stored = await db.CellValues.AsNoTracking()
                .Where(v => v.PeriodKeyValue == s.PeriodKey && v.ColumnDefId == c.ColumnDefId)
                .Select(v => v.ValueNumeric)
                .SingleAsync().ConfigureAwait(true);
            Assert.Equal(16m, stored);
        }
    }

    /// <summary>The inputs of sheet A are 10, 0 and 5: sheet B holds their sum, 15, and the open sheet C one more, 16.</summary>
    private static async Task CalculateSumReadByCAsync(
        EcrApiFactory app, HttpClient client, Scenario s, (int SheetDefId, int TableDefId, int ColumnDefId) c, int headerColumnId)
    {
        var sheetB = await PlaceOfTableBAsync(s).ConfigureAwait(false);
        foreach (var (tableDefId, columnDefId, expression) in new[]
                 {
                     (s.Document.TableDefId, headerColumnId, $"[{s.InputColumn}] * HDR.{HeaderField}"),
                     (s.TableBId, s.Out2ColumnId, $"[{s.SheetA}].[{s.TableA}].[{s.RowKeys[1]}].[{s.InputColumn}] * 2"),
                     (c.TableDefId, c.ColumnDefId, $"{sheetB}.[{s.RowB}].[{s.Out1Code}] + 1"),
                 })
        {
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s with { TableBId = tableDefId }, columnDefId, expression))
                .ConfigureAwait(false);
        }

        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(false);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m), (s.RowKeys[2], 5m)).ConfigureAwait(false);
        await ExpectSheetBAsync(app, client, s, out1: 15m, out2: 0m).ConfigureAwait(false);
        await ExpectNumberAsync(app, s, c.ColumnDefId, 16m).ConfigureAwait(false);
    }

    /// <summary>The sum of the input of sheet A goes into OUT1 of sheet B, which has no formula.</summary>
    private static async Task AddSumRelationAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var relation = new TableRelationDef(
            EcrCode.Create($"RL{Guid.NewGuid():N}"[..12].ToUpperInvariant()), s.Document.TableDefId, s.TableBId, TableRelationKind.Rollup,
            """{"keys":[]}""");
        relation.Update(
            s.Document.TableDefId, s.TableBId, TableRelationKind.Rollup, relation.MatchJson,
            $$"""{"sourceColumn":"{{s.InputColumn}}","targetColumn":"{{s.Out1Code}}","aggregate":"sum"}""",
            TableRelationDef.OnSourceChangeRecalc, isActive: true);
        db.Add(relation);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The table of sheet B as a formula of another sheet names it: <c>[sheet].[table]</c>.</summary>
    private static async Task<string> PlaceOfTableBAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var place = await db.TableDefs.AsNoTracking().Where(t => t.Id == s.TableBId)
            .Select(t => new { Table = t.Code, Sheet = db.SheetDefs.Where(x => x.Id == t.SheetDefId).Select(x => x.Code).First() })
            .SingleAsync().ConfigureAwait(false);
        return $"[{place.Sheet}].[{place.Table}]";
    }
}
