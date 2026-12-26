// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.LateColumn.cs
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Permits.Validity;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-common-column-added-mid-year: a shared entered column that the target version adds doesn't stop the move although months are
/// approved. The move writes down which approvals don't cover it; a later move carries that on.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    private const string LateColumn = "fx-common-column-added-mid-year";

    /// <summary>Three approved months and a submitted one: the approved ones are named before the move and remembered by it.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(null)]
    [InlineData("5")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateColumn)]
    public Task A_new_shared_column_moves_and_the_approved_months_are_remembered(string? defaultValue)
    {
        var added = 0;
        return SharedMoveAsync(
            [.. new[] { YearAnchor, 209902, 209909, October, November }.Select(p => new SharedCell(p, SharedRow, 55m))],
            [(209902, true), (209909, false), (October, true), (November, true)],
            async (client, y, _) =>
            {
                using var dry = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(false);
                var text = await dry.Content.ReadAsStringAsync().ConfigureAwait(false);
                var report = JsonDocument.Parse(text).RootElement;
                Assert.True(report.GetProperty("canApply").GetBoolean(), text);
                var notice = Assert.Single(
                    report.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "ColumnAfterApproval");
                Assert.Equal(
                    (SharedSheetCode + ".TSM.NSM", PermitMonthCoverage.DescribePeriods([209902, October, November])),
                    (notice.GetProperty("path").GetString(), notice.GetProperty("newValue").GetString()));

                await AssertAppliedAsync(client, y).ConfigureAwait(false);
                Assert.Equal(
                    [(SharedSheetCode, null, 209902), (SharedSheetCode, null, October), (SharedSheetCode, null, November)],
                    await LateMarksAsync(y, added).ConfigureAwait(false));
            },
            extend: (db, s, target) => added = target ? AddLateColumn(db, s.Table, defaultValue) : added);
    }

    /// <summary>A copy of the sheet has approvals of its own: only its month is remembered.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateColumn)]
    public Task An_approved_copy_of_the_sheet_is_remembered_by_itself()
    {
        var added = 0;
        return SharedMoveAsync(
            [new(YearAnchor, SharedRow, 55m), new(November, SharedRow, 55m)], [(November, true)],
            async (client, y, _) =>
            {
                await AssertAppliedAsync(client, y).ConfigureAwait(false);
                var mark = Assert.Single(await LateMarksAsync(y, added).ConfigureAwait(false));
                Assert.Equal((SharedSheetCode, November), (mark.Sheet, mark.Period));
                Assert.NotNull(mark.Copy);
            },
            approveCopy: true,
            extend: (db, s, target) => added = target ? AddLateColumn(db, s.Table, "5") : added);
    }

    /// <summary>
    /// A formula of another sheet reads the new column. The approval of that sheet protects what its formulas read, but it is older than
    /// the column: it is remembered too, otherwise nobody could enter the value in an open month.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateColumn)]
    public async Task The_approval_of_a_sheet_that_reads_the_column_is_remembered_too()
    {
        var added = 0;
        await ReaderMoveAsync(
            [new(YearAnchor, SharedRow, 55m, Calculated: 1m), new(November, SharedRow, 55m, Calculated: 1m)], ("1", "1"), refused: false,
            (db, s, target) => target ? added = AddLateColumn(db, s.Table, defaultValue: null) : s.Calculated!.Value).ConfigureAwait(true);

        await using var check = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var marks = await (
                from m in check.ApprovedLateColumns
                join a in check.ApprovalStates on m.ApprovalStateId equals a.Id
                join s in check.SheetDefs on a.SheetDefId equals s.Id
                where m.ColumnDefId == added
                select new { s.Code, a.PeriodKey }).ToListAsync().ConfigureAwait(true);
        var mark = Assert.Single(marks);
        Assert.Equal((ReaderSheetCode, November), (mark.Code, mark.PeriodKey));
    }

    /// <summary>A new column with a formula is remembered like a typed one: the approved months show it empty until they are returned.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateColumn)]
    public Task A_new_calculated_column_moves_and_the_approved_months_are_remembered()
    {
        var added = 0;
        return SharedMoveAsync(
            [.. new[] { YearAnchor, October, November }.Select(p => new SharedCell(p, SharedRow, 55m))],
            [(October, false), (November, true)],
            async (client, y, _) =>
            {
                await AssertAppliedAsync(client, y).ConfigureAwait(false);
                Assert.Equal([(SharedSheetCode, null, November)], await LateMarksAsync(y, added).ConfigureAwait(false));
            },
            extend: (db, s, target) => added = target ? AddLateFormula(db, s.Table) : added);
    }

    /// <summary>
    /// The new column on the approved sheet is the only one there that reads the shared value of another sheet. The approval is older than
    /// that column, so it doesn't start to protect the value: it can be typed in the open months as before.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateColumn)]
    public async Task A_new_calculated_column_doesnt_lock_the_value_it_reads_on_another_sheet()
    {
        var read = 0;
        SharedStructure? reader = null;
        await SharedMoveAsync(
            [new(YearAnchor, SharedRow, 55m), new(November, SharedRow, 55m)], [],
            async (client, y, _) =>
            {
                await using (var db = y.Builder.CreateContext())
                {
                    var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == y.Doc.DocumentId).ConfigureAwait(false);
                    document.IncludeSheet(reader!.Sheet);
                    db.ApprovalStates.Add(StateOf(y, reader.Sheet, November, approved: true));
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }

                await AssertAppliedAsync(client, y).ConfigureAwait(false);
                Assert.Equal([(ReaderSheetCode, null, November)], await LateMarksAsync(y, read).ConfigureAwait(false));
            },
            extend: (db, s, target) =>
            {
                var added = AddReaderSheet(db, s.Sheet);
                if (!target)
                {
                    reader = added;
                    return;
                }

                read = s.Value;
                var late = AddLateFormula(db, added.Table);
                var formula = db.FormulaDefs.Where(f => f.ColumnDefId == late).Select(f => f.Id).Single();
                db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                    formula, dependsOnKind: 0, s.Table, rowKey: null, s.Value, filterJson: null, periodOffset: null, sortOrder: 1));
                db.SaveChanges();
            }).ConfigureAwait(true);
    }

    /// <summary>
    /// The next move: a remembered column follows to its new id, one without a counterpart goes, a column added now joins. A submitted
    /// month gets none. Nothing of this depends on the cells.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateColumn)]
    public async Task A_remembered_column_follows_the_document_through_the_next_move()
    {
        var s = await ArrangeAsync(Target.OnlyLabels);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                DECLARE @approved bigint;
                INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
                VALUES ({s.Doc.DocumentId}, {s.Doc.SheetDefId}, {s.Doc.PeriodKey.Value}, 2, '2026-12-01');
                SET @approved = SCOPE_IDENTITY();
                INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status)
                VALUES ({s.Doc.DocumentId}, {s.Doc.SheetDefId}, {s.Doc.PeriodKey.Value + 1}, 1);
                INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
                VALUES (@approved, {s.Doc.ColumnDefIds[0]}), (@approved, {s.Doc.ColumnDefIds[2]});
                """);
        }

        await MoveAsync(s, new VersionMigrationPlan(
            Sheets: new Dictionary<int, int> { [s.Doc.SheetDefId] = s.TargetSheetDefId },
            Tables: new Dictionary<int, int> { [s.Doc.TableDefId] = s.TargetTableDefId },
            Columns: [new VersionMigrationColumn(s.Doc.ColumnDefIds[0], s.TargetColumns["C1"], s.TargetTableDefId)],
            Rows: new Dictionary<int, int>(), HeaderFields: new Dictionary<int, int>(), NewRows: [], Items: [],
            TransferredValues: 0, LostValues: 0, GuardedValues: 0)
        {
            LateColumns = [new VersionMigrationLateColumn(s.TargetColumns["C2"], s.TargetSheetDefId, "S.T.C2")],
        });

        await using var check = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var marks = await (
            from m in check.ApprovedLateColumns
            join a in check.ApprovalStates on m.ApprovalStateId equals a.Id
            where a.DocumentId == s.Doc.DocumentId
            orderby m.ColumnDefId
            select new { a.PeriodKey, m.ColumnDefId }).ToListAsync();
        Assert.Equal(
            new[] { s.TargetColumns["C1"], s.TargetColumns["C2"] }.Order().Select(c => (s.Doc.PeriodKey.Value, c)),
            marks.Select(m => (m.PeriodKey, m.ColumnDefId)));
    }

    /// <summary>The foreign key has no cascade: the marks of a sheet the new version doesn't have go before its approval.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateColumn)]
    public async Task The_approval_of_a_dropped_sheet_goes_together_with_its_late_columns()
    {
        var s = await ArrangeAsync(Target.OnlyLabels);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
                VALUES ({s.Doc.DocumentId}, {s.Doc.SheetDefId}, {s.Doc.PeriodKey.Value}, 2, '2026-12-01');
                INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId) VALUES (SCOPE_IDENTITY(), {s.Doc.ColumnDefIds[0]});
                """);
        }

        var empty = new Dictionary<int, int>();
        await MoveAsync(s, new VersionMigrationPlan(
            Sheets: empty, Tables: empty, Columns: [], Rows: empty, HeaderFields: empty, NewRows: [], Items: [],
            TransferredValues: 0, LostValues: 0, GuardedValues: 0));

        await using var check = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.False(await check.ApprovalStates.AnyAsync(a => a.DocumentId == s.Doc.DocumentId));
        var column = s.Doc.ColumnDefIds[0];
        Assert.False(await check.ApprovedLateColumns.AnyAsync(m => m.ColumnDefId == column));
    }

    private async Task MoveAsync(Scenario s, VersionMigrationPlan plan)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        await new DocumentVersionMigrationStore(db).ApplyAsync(s.Doc.ProjectId, s.TargetVersionId, plan, CancellationToken.None).ConfigureAwait(false);
        await tx.CommitAsync().ConfigureAwait(false);
    }

    private static int AddLateColumn(EcrDbContext db, int tableDefId, string? defaultValue)
    {
        var column = new ColumnDef(tableDefId, EcrCode.Create("NSM"), Name("New"), 9, CellDataType.Decimal);
        column.SetPresentation(defaultValue, displayFormat: null, styleId: null);
        db.ColumnDefs.Add(column);
        db.SaveChanges();
        return column.Id;
    }

    private static int AddLateFormula(EcrDbContext db, int tableDefId)
    {
        var column = new ColumnDef(tableDefId, EcrCode.Create("NSM"), Name("New"), 9, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        db.SaveChanges();
        var formula = new FormulaDef(tableDefId, FormulaScope.Column, "7", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        db.SaveChanges();
        return column.Id;
    }

    private static async Task<List<(string Sheet, long? Copy, int Period)>> LateMarksAsync(YearScenario y, int columnDefId)
    {
        await using var db = y.Builder.CreateContext();
        var rows = await (
                from m in db.ApprovedLateColumns
                join a in db.ApprovalStates on m.ApprovalStateId equals a.Id
                join s in db.SheetDefs on a.SheetDefId equals s.Id
                where a.DocumentId == y.Doc.DocumentId && m.ColumnDefId == columnDefId
                orderby a.PeriodKey
                select new { s.Code, a.SheetCopyId, a.PeriodKey }).ToListAsync().ConfigureAwait(false);
        return [.. rows.Select(r => (r.Code, r.SheetCopyId, r.PeriodKey))];
    }
}
