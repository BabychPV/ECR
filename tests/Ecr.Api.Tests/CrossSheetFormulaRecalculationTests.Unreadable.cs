using System.Net;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// F132: the text of a published formula can't be read any more (the rules of reading became stricter after the publication). Its cell keeps
    /// the number and gets the mark that a division by zero gives it; the number of an approved month stays, as with any other error.
    /// </summary>
    /// <param name="broken">What is put after the published text of the formula.</param>
    /// <param name="approved">The sheet of the formula is approved before its input changes.</param>
    /// <param name="code">The mark of the cell; <c>null</c> - none.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(" * *", false, "#FORMULA")]
    [InlineData(" / 0", false, "#DIV/0")]
    [InlineData(" * *", true, null)]
    [InlineData(" / 0", true, null)]
    public async Task A_formula_that_cannot_be_read_marks_its_cell_as_any_other_error(string broken, bool approved, string? code)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using (var app = new EcrApiFactory(sql))
        {
            using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
            string Twice(int row) => $"[{s.SheetA}].[{s.TableA}].[{s.RowKeys[row]}].[{s.InputColumn}] * 2";
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out1ColumnId, Twice(0))).ConfigureAwait(true);
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, s.Out2ColumnId, Twice(1))).ConfigureAwait(true);
            await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(true);
            await PatchAsync(app, client, s, (s.RowKeys[0], 350m), (s.RowKeys[1], 1m)).ConfigureAwait(true);
            await ExpectSheetBAsync(app, client, s, out1: 700m, out2: 2m).ConfigureAwait(true);
        }

        await using (var db = s.Builder.CreateContext())
        {
            // A published formula is protected from changes; what changes in life is the reading of it.
            await db.Database.ExecuteSqlRawAsync(
                "DISABLE TRIGGER cfg.TR_FormulaDef_Immutable ON cfg.FormulaDef; "
                + "UPDATE cfg.FormulaDef SET Expression = Expression + {0} WHERE TableDefId = {1} AND ColumnDefId = {2}; "
                + "ENABLE TRIGGER cfg.TR_FormulaDef_Immutable ON cfg.FormulaDef;",
                broken, s.TableBId, s.Out1ColumnId).ConfigureAwait(true);
            if (approved)
            {
                var userId = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
                var sheetB = await db.TableDefs.Where(t => t.Id == s.TableBId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(true);
                var state = new ApprovalState(s.Document.DocumentId, sheetB, s.PeriodKey, null);
                state.Submit(userId, DateTime.UtcNow);
                state.Approve(userId, DateTime.UtcNow);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }
        }

        // A new process: it reads the template as it is stored now.
        using var restarted = new EcrApiFactory(sql);
        using var again = await SignInAsync(restarted, s.UserName).ConfigureAwait(true);
        await PatchAsync(restarted, again, s, (s.RowKeys[0], 450m), (s.RowKeys[1], 5m)).ConfigureAwait(true);

        // The other formula of the sheet shows that the calculation has run; an approved sheet marks it as "today another number".
        var marks = await MarksAsync(s, approved).ConfigureAwait(true);
        await ExpectSheetBAsync(restarted, again, s, out1: 700m, out2: approved ? 2m : 10m).ConfigureAwait(true);
        Assert.Equal(code, marks.SingleOrDefault(m => m.ColumnDefId == s.Out1ColumnId)?.ErrorCode);
        Assert.Equal(approved ? FormulaError.ApprovedCode : null, marks.SingleOrDefault(m => m.ColumnDefId == s.Out2ColumnId)?.ErrorCode);
    }

    private static async Task<List<FormulaError>> MarksAsync(Scenario s, bool approved)
    {
        var wanted = approved ? s.Out2ColumnId : s.Out1ColumnId;
        var deadline = DateTime.UtcNow + RecalcDeadline;
        while (true)
        {
            await using var db = s.Builder.CreateContext();
            var marks = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == s.Document.DocumentId).ToListAsync().ConfigureAwait(false);
            if (marks.Exists(m => m.ColumnDefId == wanted) || DateTime.UtcNow > deadline)
            {
                return marks;
            }

            await Task.Delay(200).ConfigureAwait(false);
        }
    }
}
