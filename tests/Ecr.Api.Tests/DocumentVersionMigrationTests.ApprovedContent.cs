// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.ApprovedContent.cs
using Ecr.Application.Documents.VersionMigration;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>R4: the bindings a sheet was approved with move with its approval to the new version of the template.</summary>
/// <remarks>
/// Mutations: leave <c>ApprovedBindingSetSql.Translate</c> out of the workflow step, map without the month of the approval, or copy the condition
/// as it is - red.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Theory(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approved_bindings_follow_the_approval_to_the_new_version(bool intoMonthColumns)
    {
        var s = await ArrangeAsync(Target.OnlyLabels);
        var targetRows = await TargetRowDefsAsync(s);
        var month = s.Doc.PeriodKey.Value % 100;
        int[] bound;
        int oldSet;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            // C1 has a counterpart in the new version, C3 has none.
            var methodologyId = await ApprovedMonths.MethodologyIdAsync(db);
            var kept = new CalculationBinding(s.Doc.TableDefId, s.Doc.ColumnDefIds[0], methodologyId, "KEPT", $$"""{"{{s.Doc.ColumnDefIds[0]}}":"a \"b\" / c","{{s.Doc.ColumnDefIds[2]}}":"gone"}""");
            var dropped = new CalculationBinding(s.Doc.TableDefId, s.Doc.ColumnDefIds[2], methodologyId, "DROPPED", "{}");
            db.CalculationBindings.AddRange(kept, dropped);
            await db.SaveChangesAsync();
            bound = [kept.Id, dropped.Id];

            await using var tx = await db.Database.BeginTransactionAsync();
            var content = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None);
            var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, s.Doc.PeriodKey.Value);
            state.Submit(1, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
            state.Approve(1, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));
            state.HoldApprovedContent(content.BindingSetId, content.RowMark);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            oldSet = content.BindingSetId;
        }

        // Year layout: a column without month becomes one column per month; the approval takes the column of its own month.
        var other = month == 12 ? 1 : month + 1;
        var plan = new VersionMigrationPlan(
            Sheets: new Dictionary<int, int> { [s.Doc.SheetDefId] = s.TargetSheetDefId },
            Tables: new Dictionary<int, int> { [s.Doc.TableDefId] = s.TargetTableDefId },
            Columns: intoMonthColumns ? [] : [new VersionMigrationColumn(s.Doc.ColumnDefIds[0], s.TargetColumns["C1"], s.TargetTableDefId)],
            Rows: new Dictionary<int, int> { [s.Doc.RowDefIds[0]] = targetRows[0], [s.Doc.RowDefIds[1]] = targetRows[1] },
            HeaderFields: new Dictionary<int, int>(),
            NewRows: [],
            Items: [],
            TransferredValues: 0,
            LostValues: 0,
            GuardedValues: 0)
        {
            MonthColumns = !intoMonthColumns ? [] :
            [
                new VersionMigrationMonthColumn(s.Doc.ColumnDefIds[0], month, s.TargetColumns["C1"], s.TargetTableDefId),
                new VersionMigrationMonthColumn(s.Doc.ColumnDefIds[0], other, s.TargetColumns["C2"], s.TargetTableDefId),
            ],
        };

        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await new DocumentVersionMigrationStore(db).ApplyAsync(s.Doc.ProjectId, s.TargetVersionId, plan, CancellationToken.None);
            await tx.CommitAsync();
        }

        await using var check = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var moved = await check.ApprovalStates.AsNoTracking().SingleAsync(a => a.DocumentId == s.Doc.DocumentId);
        Assert.Equal(s.TargetSheetDefId, moved.SheetDefId);
        var set = await check.ApprovedBindingSets.AsNoTracking().SingleAsync(x => x.Id == moved.ApprovedBindingSetId);
        Assert.Equal(s.TargetSheetDefId, set.SheetDefId);
        var item = Assert.Single(await check.ApprovedBindingSetItems.AsNoTracking().Where(i => i.SetId == set.Id).ToListAsync());
        Assert.Equal(
            (bound[0], s.TargetTableDefId, s.TargetColumns["C1"], "KEPT"),
            (item.BindingId, item.TableDefId, item.ColumnDefId, item.OutputCode));

        // The condition names columns by id: the known one follows (in a year layout to the month's column), the gone one stays as it was.
        using (var condition = System.Text.Json.JsonDocument.Parse(item.MatchJson))
        {
            var pairs = condition.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            Assert.Equal(2, pairs.Count);
            Assert.Equal("a \"b\" / c", pairs[s.TargetColumns["C1"].ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            Assert.Equal("gone", pairs[s.Doc.ColumnDefIds[2].ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        // The set is shared: the one of the old sheet is still complete for approvals that stay on the old version.
        Assert.Equal(2, await check.ApprovedBindingSetItems.CountAsync(i => i.SetId == oldSet));
    }

    /// <summary>An approval of a sheet the new version does not have goes, and its hidden rows go before it: the key has no cascade.</summary>
    /// <remarks>Mutation: leave the hidden rows out of the workflow step - the foreign key stops the migration.</remarks>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_approval_of_a_dropped_sheet_goes_together_with_its_hidden_rows()
    {
        var s = await ArrangeAsync(Target.OnlyLabels);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
                VALUES ({s.Doc.DocumentId}, {s.Doc.SheetDefId}, {s.Doc.PeriodKey.Value}, 2, '2026-12-01');
                INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId) VALUES (SCOPE_IDENTITY(), {s.Doc.RowIds[0]});
                """);
        }

        var empty = new Dictionary<int, int>();
        var plan = new VersionMigrationPlan(
            Sheets: empty, Tables: empty, Columns: [], Rows: empty, HeaderFields: empty, NewRows: [], Items: [],
            TransferredValues: 0, LostValues: 0, GuardedValues: 0);
        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await new DocumentVersionMigrationStore(db).ApplyAsync(s.Doc.ProjectId, s.TargetVersionId, plan, CancellationToken.None);
            await tx.CommitAsync();
        }

        await using var check = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.False(await check.ApprovalStates.AnyAsync(a => a.DocumentId == s.Doc.DocumentId));
        Assert.False(await check.ApprovedHiddenRows.AnyAsync(h => h.TableRowId == s.Doc.RowIds[0]));
    }

    /// <summary>
    /// The check before a move that hides or adds a column: does an approved month show a result in it? An approval that holds its
    /// bindings answers with those, not with the present ones; one from before the update has only the present ones.
    /// </summary>
    /// <remarks>
    /// Mutations in <c>ListHiddenValuesAsync</c>: only the present bindings - red (a held result would be hidden without a refusal);
    /// held and present ones together - red.
    /// </remarks>
    [Theory(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(null, true, true, true)]
    [InlineData(null, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, true, false)]
    public Task A_column_an_approved_month_shows_a_result_in_is_found_by_the_bindings_it_holds(
        bool? boundAtApproval, bool boundNow, bool hiddenShows, bool addedShows)
        => SharedMoveAsync(
            [new(November, SharedRow, null)], [(November, true)],
            async (_, y, sheets) =>
            {
                await AddResultAsync(y, sheets.Source.Table);
                await using var db = y.Builder.CreateContext();
                var columns = await db.ColumnDefs.AsNoTracking()
                    .Where(c => (c.TableDefId == sheets.Source.Table || c.TableDefId == sheets.Target.Table) && c.DataType == CellDataType.Calculated)
                    .ToDictionaryAsync(c => c.TableDefId, c => c.Id);
                var (source, target) = (columns[sheets.Source.Table], columns[sheets.Target.Table]);
                var methodologyId = await ApprovedMonths.MethodologyIdAsync(db);
                var ofSource = new CalculationBinding(sheets.Source.Table, source, methodologyId, "E_CO2", "{}");
                var ofTarget = new CalculationBinding(sheets.Target.Table, target, methodologyId, "E_CO2", "{}");
                db.CalculationBindings.AddRange(ofSource, ofTarget);
                await db.SaveChangesAsync();

                if (boundAtApproval is { } held)
                {
                    ofSource.Update("{}", isActive: held);
                    await db.SaveChangesAsync();
                    await using var tx = await db.Database.BeginTransactionAsync();
                    var content = await new ApprovedContentStore(db).CaptureAsync(sheets.Source.Sheet, CancellationToken.None);
                    var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == y.Doc.DocumentId && a.SheetDefId == sheets.Source.Sheet);
                    state.HoldApprovedContent(content.BindingSetId, content.RowMark);
                    await db.SaveChangesAsync();
                    await tx.CommitAsync();
                }

                ofSource.Update("{}", isActive: boundNow);
                ofTarget.Update("{}", isActive: boundNow);
                await db.SaveChangesAsync();

                var store = new DocumentVersionMigrationStore(db);
                var hidden = await store.ListHiddenValuesAsync(
                    [y.Doc.DocumentId], [new VersionMigrationColumn(source, target, sheets.Target.Table)], [], YearAnchor, CancellationToken.None);
                Assert.Equal(hiddenShows ? [(target, November)] : [], hidden.Select(v => (v.ColumnDefId, v.PeriodKey)));

                // A column the target adds is in no approval of the source version.
                var added = await store.ListHiddenValuesAsync(
                    [y.Doc.DocumentId], [], [new VersionMigrationAddedColumn(target, sheets.Source.Table)], YearAnchor, CancellationToken.None);
                Assert.Equal(addedShows ? [(target, November)] : [], added.Select(v => (v.ColumnDefId, v.PeriodKey)));
            },
            methodologyColumn: true);
}
