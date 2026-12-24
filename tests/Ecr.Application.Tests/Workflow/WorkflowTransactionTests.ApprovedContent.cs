// tests/Ecr.Application.Tests/Workflow/WorkflowTransactionTests.ApprovedContent.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>R4: the final approval stores the result bindings of the sheet; reopening lets go of them.</summary>
/// <remarks>
/// Mutations: capture at every step - <see cref="A_step_that_is_not_the_last_stores_nothing"/>; take all bindings of the table
/// of any sheet or inactive ones - <see cref="The_final_step_stores_the_active_bindings_of_the_sheet_only"/>; do not clear on
/// reopening - <see cref="Reopening_lets_go_and_the_next_approval_takes_the_present_bindings"/>; no range lock -
/// <see cref="Two_approvals_with_the_same_new_content_at_the_same_time_share_one_set"/>.
/// </remarks>
public sealed partial class WorkflowTransactionTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_final_step_stores_the_active_bindings_of_the_sheet_only()
    {
        var world = await ArrangeAsync(submitted: true);
        var bound = await AddBindingsAsync(world, "A", "B", "OFF");
        await SwitchOffAsync(bound["OFF"]);

        // Another sheet of the same version has a binding of its own.
        var other = await ArrangeAsync();
        await AddBindingsAsync(other, "A");

        await ApproveWithContentAsync(world, step: null);

        var (setId, mark) = await ContentAsync(world);
        await using var db = CreateContext();
        var items = await db.ApprovedBindingSetItems.AsNoTracking().Where(i => i.SetId == setId).OrderBy(i => i.BindingId).ToListAsync();
        Assert.Equal([bound["A"], bound["B"]], items.Select(i => i.BindingId));
        Assert.Equal(["A", "B"], items.Select(i => i.OutputCode));
        Assert.All(items, i => Assert.Equal("""{"rowKey":"$row"}""", i.MatchJson));
        Assert.Equal(world.SheetDefId, (await db.ApprovedBindingSets.AsNoTracking().SingleAsync(s => s.Id == setId)).SheetDefId);

        // The next row of the database is later than the approval.
        var next = await db.Database.SqlQueryRaw<long>("SELECT NEXT VALUE FOR doc.TableRowSeq AS Value").ToListAsync();
        Assert.True(next[0] > mark, $"{next[0]} is not above the mark {mark}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_sheet_without_bindings_gets_an_empty_set_not_nothing()
    {
        var world = await ArrangeAsync(submitted: true);

        await ApproveWithContentAsync(world, step: null);

        var (setId, _) = await ContentAsync(world);
        await using var db = CreateContext();
        Assert.False(await db.ApprovedBindingSetItems.AnyAsync(i => i.SetId == setId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_step_that_is_not_the_last_stores_nothing()
    {
        var world = await ArrangeAsync(submitted: true);
        await AddBindingsAsync(world, "A");

        await ApproveWithContentAsync(world, Step(ordinal: 1, next: 2));

        await using var db = CreateContext();
        var state = await db.ApprovalStates.AsNoTracking().SingleAsync(s => s.DocumentId == world.DocumentId);
        Assert.Equal((DocumentStatus.Submitted, (int?)null, (long?)null), (state.Status, state.ApprovedBindingSetId, state.ApprovedRowMark));
        Assert.False(await db.ApprovedBindingSets.AnyAsync(s => s.SheetDefId == world.SheetDefId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Reopening_lets_go_and_the_next_approval_takes_the_present_bindings()
    {
        var world = await ArrangeAsync(submitted: true);
        var bound = await AddBindingsAsync(world, "A", "B");
        await ApproveWithContentAsync(world, step: null);
        var (first, _) = await ContentAsync(world);

        await ReopenAsync(world, "correction");

        await using (var db = CreateContext())
        {
            var state = await db.ApprovalStates.AsNoTracking().SingleAsync(s => s.DocumentId == world.DocumentId);
            Assert.Equal((DocumentStatus.Draft, (int?)null, (long?)null), (state.Status, state.ApprovedBindingSetId, state.ApprovedRowMark));
        }

        await SwitchOffAsync(bound["B"]);
        await SubmitAgainAsync(world);
        await ApproveWithContentAsync(world, step: null);

        var (second, _) = await ContentAsync(world);
        await using var check = CreateContext();
        Assert.NotEqual(first, second);
        Assert.Equal(
            [bound["A"]],
            await check.ApprovedBindingSetItems.AsNoTracking().Where(i => i.SetId == second).Select(i => i.BindingId).ToListAsync());

        // The set of the first approval is still the same: nobody edits a set.
        Assert.Equal(2, await check.ApprovedBindingSetItems.CountAsync(i => i.SetId == first));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_same_content_is_stored_once()
    {
        var world = await ArrangeAsync(submitted: true);
        await AddBindingsAsync(world, "A", "B");
        await ApproveWithContentAsync(world, step: null);
        var (first, _) = await ContentAsync(world);

        await ReopenAsync(world, "correction");
        await SubmitAgainAsync(world);
        await ApproveWithContentAsync(world, step: null);

        Assert.Equal(first, (await ContentAsync(world)).SetId);
        await using var db = CreateContext();
        Assert.Equal(1, await db.ApprovedBindingSets.CountAsync(s => s.SheetDefId == world.SheetDefId));
    }

    /// <summary>The row condition is a part of the content: a set that differs in nothing else is another set.</summary>
    /// <remarks>Mutation: leave <c>i.MatchJson</c> out of the hash in <c>ApprovedBindingSetSql.Save</c> - the second approval gets the first set.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Content_that_differs_only_in_the_row_condition_is_another_set()
    {
        const string Changed = """{"rowKey":"R1"}""";
        var world = await ArrangeAsync(submitted: true);
        var bound = await AddBindingsAsync(world, "A");
        await ApproveWithContentAsync(world, step: null);
        var (first, _) = await ContentAsync(world);

        await ReopenAsync(world, "correction");
        await using (var db = CreateContext())
        {
            (await db.CalculationBindings.SingleAsync(b => b.Id == bound["A"])).Update(Changed, isActive: true);
            await db.SaveChangesAsync();
        }

        await SubmitAgainAsync(world);
        await ApproveWithContentAsync(world, step: null);

        var (second, _) = await ContentAsync(world);
        Assert.NotEqual(first, second);
        await using var check = CreateContext();
        Assert.Equal(Changed, (await check.ApprovedBindingSetItems.AsNoTracking().SingleAsync(i => i.SetId == second)).MatchJson);
        Assert.Equal("""{"rowKey":"$row"}""", (await check.ApprovedBindingSetItems.AsNoTracking().SingleAsync(i => i.SetId == first)).MatchJson);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Two_approvals_with_the_same_new_content_at_the_same_time_share_one_set()
    {
        var world = await ArrangeAsync();
        await AddBindingsAsync(world, "A", "B");

        await using var first = CreateContext();
        await using var second = CreateContext();
        await using var firstTx = await first.Database.BeginTransactionAsync();
        await using var secondTx = await second.Database.BeginTransactionAsync();

        // The first has stored its set and is not committed yet, so the second cannot see it and has to wait.
        var one = await new ApprovedContentStore(first).CaptureAsync(world.SheetDefId, CancellationToken.None);
        var firstSession = (await first.Database.SqlQueryRaw<short>("SELECT @@SPID AS Value").ToListAsync())[0];
        var waiting = new ApprovedContentStore(second).CaptureAsync(world.SheetDefId, CancellationToken.None);
        await using (var watch = CreateContext())
        {
            for (var i = 0; i < 100 && !await IsBlockingAsync(watch, firstSession); i++)
            {
                await Task.Delay(100);
            }

            Assert.True(await IsBlockingAsync(watch, firstSession), "The second approval does not wait for the first one.");
        }

        await firstTx.CommitAsync();
        var two = await waiting;
        await secondTx.CommitAsync();

        Assert.Equal(one.BindingSetId, two.BindingSetId);
        await using var db = CreateContext();
        Assert.Equal(2, await db.ApprovedBindingSetItems.CountAsync(i => i.SetId == one.BindingSetId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_approval_that_fails_takes_its_new_set_with_it_and_the_waiting_one_stores_its_own()
    {
        var world = await ArrangeAsync();
        await AddBindingsAsync(world, "A", "B");

        await using var first = CreateContext();
        await using var second = CreateContext();
        await using var firstTx = await first.Database.BeginTransactionAsync();
        await using var secondTx = await second.Database.BeginTransactionAsync();
        await new ApprovedContentStore(first).CaptureAsync(world.SheetDefId, CancellationToken.None);
        var waiting = new ApprovedContentStore(second).CaptureAsync(world.SheetDefId, CancellationToken.None);
        await firstTx.RollbackAsync();
        var two = await waiting;
        await secondTx.CommitAsync();

        await using var db = CreateContext();
        Assert.Equal(two.BindingSetId, (await db.ApprovedBindingSets.AsNoTracking().SingleAsync(s => s.SheetDefId == world.SheetDefId)).Id);
        Assert.Equal(2, await db.ApprovedBindingSetItems.CountAsync(i => i.SetId == two.BindingSetId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_sheet_copy_holds_its_own_content_and_leaves_the_original_alone()
    {
        var world = await ArrangeAsync(submitted: true);
        await AddBindingsAsync(world, "A");
        var copyId = await AddSheetCopyAsync(world);
        await using (var db = CreateContext())
        {
            var copy = new ApprovalState(world.DocumentId, world.SheetDefId, PeriodKeyValue, copyId);
            copy.Submit(UserId, Now);
            db.ApprovalStates.Add(copy);
            await db.SaveChangesAsync();
        }

        await using (var db = CreateContext())
        {
            await new ApproveSheetHandler(
                    new WorkflowStore(db), CopyAccess(copyId, nextStepId: null), new UnitOfWork(db), Approver(), new TestClock(Now),
                    new AuditWriter(db), CopyDocuments(world, copyId), approvedContent: new ApprovedContentStore(db))
                .HandleAsync(world.DocumentId, world.SheetDefId, PeriodKeyValue, approved: true, reason: null, copyId, CancellationToken.None);
        }

        await using var check = CreateContext();
        var states = await check.ApprovalStates.AsNoTracking().Where(s => s.DocumentId == world.DocumentId).ToListAsync();
        Assert.NotNull(states.Single(s => s.SheetCopyId == copyId).ApprovedBindingSetId);
        Assert.Null(states.Single(s => s.SheetCopyId is null).ApprovedBindingSetId);
    }

    private static async Task<bool> IsBlockingAsync(EcrDbContext db, short session)
        => (await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = {session}")
            .ToListAsync())[0] > 0;

    private async Task ApproveWithContentAsync(World world, ApprovalStepView? step)
    {
        await using var db = CreateContext();
        await new ApproveSheetHandler(
                new WorkflowStore(db), AccessAt(step), new UnitOfWork(db), Approver(), new TestClock(Now), new AuditWriter(db),
                Documents(world), approvedContent: new ApprovedContentStore(db))
            .HandleAsync(world.DocumentId, world.SheetDefId, PeriodKeyValue, approved: true, reason: null, CancellationToken.None);
    }

    private async Task SubmitAgainAsync(World world)
    {
        await using var db = CreateContext();
        var state = await db.ApprovalStates.SingleAsync(s => s.DocumentId == world.DocumentId);
        state.Submit(UserId, Now);
        await db.SaveChangesAsync();
    }

    private async Task<(int SetId, long Mark)> ContentAsync(World world)
    {
        await using var db = CreateContext();
        var state = await db.ApprovalStates.AsNoTracking().SingleAsync(s => s.DocumentId == world.DocumentId);
        Assert.Equal(DocumentStatus.Approved, state.Status);
        return (Assert.NotNull(state.ApprovedBindingSetId), Assert.NotNull(state.ApprovedRowMark));
    }

    /// <summary>One table with a column and an active binding per output; output → binding id.</summary>
    private async Task<Dictionary<string, int>> AddBindingsAsync(World world, params string[] outputs)
    {
        await using var db = CreateContext();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Results" });
        var table = new TableDef(world.SheetDefId, EcrCode.Create("T1"), name, 1, TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();

        var columns = outputs.Select((o, i) => new ColumnDef(table.Id, EcrCode.Create($"C{i}"), name, i + 1, CellDataType.Calculated)).ToList();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();

        var methodologyId = await ApprovedMonths.MethodologyIdAsync(db);
        var bindings = outputs.Select((o, i) => new CalculationBinding(table.Id, columns[i].Id, methodologyId, o, """{"rowKey":"$row"}""")).ToList();
        db.CalculationBindings.AddRange(bindings);
        await db.SaveChangesAsync();
        return bindings.ToDictionary(b => b.OutputCode, b => b.Id);
    }

    private async Task SwitchOffAsync(int bindingId)
    {
        await using var db = CreateContext();
        var binding = await db.CalculationBindings.SingleAsync(b => b.Id == bindingId);
        binding.Update(binding.MatchJson, isActive: false);
        await db.SaveChangesAsync();
    }
}
