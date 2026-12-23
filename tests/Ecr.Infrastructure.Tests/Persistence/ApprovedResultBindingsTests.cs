// tests/Ecr.Infrastructure.Tests/Persistence/ApprovedResultBindingsTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>R4: the store gives an approved month the bindings of its approval and every other month the present ones.</summary>
/// <remarks>
/// Mutations: drop <c>a.Status = 2</c>, the workflow mode, the copy or the document from <c>ApprovedBindingReads</c> - red; read the
/// approvals in a command of their own - the count of commands is red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ApprovedResultBindingsTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private const int Period = 202603;

    [Fact]
    public async Task An_approved_month_keeps_its_bindings_and_reopening_gives_the_present_ones()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        var binding = await BindAsync(doc, "THEN");
        await ApproveAsync(doc);
        await SwitchOffAsync(binding);
        await BindAsync(doc, "NOW", column: 1);

        var cache = new ApprovedBindingSetCache();
        Assert.Equal("THEN", await OutputsAsync(cache, doc, Period));
        Assert.Equal("NOW", await OutputsAsync(cache, doc, Period + 1));

        // Another document of the same template is not approved.
        Assert.Equal("NOW", await OutputsAsync(cache, doc, Period, documentId: doc.DocumentId + 1_000_000));

        // The present ones are not wanted (an archived month): only what the approval holds.
        await using (var db = sql.CreateContext())
        {
            var held = await new MethodologyStore(db, cache)
                .GetResultBindingsAsync(doc.DocumentId, [Period, Period + 1], [doc.TableDefId], present: false, CancellationToken.None);
            Assert.Equal("THEN", Assert.Single(held.Of(Period, null, doc.TableDefId)).OutputCode);
            Assert.Empty(held.Of(Period + 1, null, doc.TableDefId));
        }

        await using (var db = sql.CreateContext())
        {
            (await db.ApprovalStates.SingleAsync(s => s.DocumentId == doc.DocumentId)).Reopen(1, "correction", Now);
            await db.SaveChangesAsync();
        }

        Assert.Equal("NOW", await OutputsAsync(cache, doc, Period));
    }

    [Fact]
    public async Task A_sheet_approved_without_bindings_shows_none_that_come_later()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        await ApproveAsync(doc);
        await BindAsync(doc, "LATER");

        Assert.Equal("", await OutputsAsync(null, doc, Period));
        Assert.Equal("LATER", await OutputsAsync(null, doc, Period + 1));
    }

    [Fact]
    public async Task A_version_without_approval_follows_the_present_bindings()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        var binding = await BindAsync(doc, "THEN");
        await ApproveAsync(doc);
        await SwitchOffAsync(binding);
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET WorkflowMode = 1 WHERE Id = {doc.TemplateVersionId}");
        }

        Assert.Equal("", await OutputsAsync(null, doc, Period));
    }

    [Fact]
    public async Task An_approved_month_costs_no_more_commands_than_an_open_one()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        await BindAsync(doc, "A");
        var cache = new ApprovedBindingSetCache();

        var open = await CommandsAsync(cache, doc);
        await ApproveAsync(doc);
        var first = await CommandsAsync(cache, doc);
        var next = await CommandsAsync(cache, doc);

        Assert.Equal(2, open);
        Assert.Equal(open + 1, first);
        Assert.Equal(open, next);
    }

    /// <remarks>
    /// Mutation: empty the whole memory at the limit - set 1, asked for all the time, is gone; do not move a set that was asked for -
    /// the same.
    /// </remarks>
    [Fact]
    public void Above_the_limit_the_set_unused_the_longest_goes_and_not_all()
    {
        var cache = new ApprovedBindingSetCache(maxItems: 40);
        IReadOnlyList<ApprovedSetItem> items = [.. Enumerable.Range(1, 9).Select(i => new ApprovedSetItem(1, i, 1, i, 1, "O", "{}"))];
        for (var set = 1; set <= 20; set++)
        {
            cache.Add(set, items);
            Assert.True(cache.TryGet(1, out _), $"set 1 is gone after {set}");
        }

        Assert.Equal(40, cache.Count);
        Assert.Equal([1, 18, 19, 20], Enumerable.Range(1, 20).Where(set => cache.TryGet(set, out _)));

        // Larger than the limit: not kept, and it pushes nothing out.
        cache.Add(21, [.. Enumerable.Range(1, 40).Select(i => new ApprovedSetItem(21, i, 1, i, 1, "O", "{}"))]);
        Assert.False(cache.TryGet(21, out _));
        Assert.Equal(40, cache.Count);
    }

    [Fact]
    public void The_memory_of_the_sets_has_a_limit()
    {
        var cache = new ApprovedBindingSetCache(maxItems: 100_000);
        IReadOnlyList<ApprovedSetItem> items = [.. Enumerable.Range(1, 999).Select(i => new ApprovedSetItem(1, i, 1, i, 1, "O", "{}"))];
        for (var set = 1; set <= 250; set++)
        {
            cache.Add(set, items);
            Assert.True(cache.Count <= 100_000, $"{cache.Count} after {set} sets");
        }

        Assert.True(cache.TryGet(250, out var last));
        Assert.Equal(999, last.Count);
    }

    private async Task<int> CommandsAsync(ApprovedBindingSetCache cache, TestDocument doc)
    {
        var counter = new CommandCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await ResultBindings.ReadAsync(new MethodologyStore(db, cache), doc.DocumentId, [Period], [doc.TableDefId], CancellationToken.None);
        return counter.Count;
    }

    private async Task<string> OutputsAsync(ApprovedBindingSetCache? cache, TestDocument doc, int period, long? documentId = null)
    {
        await using var db = sql.CreateContext();
        var store = cache is null ? new MethodologyStore(db) : new MethodologyStore(db, cache);
        var read = await ResultBindings.ReadAsync(store, documentId ?? doc.DocumentId, [period], [doc.TableDefId], CancellationToken.None);
        return string.Join(',', read.Of(period, null, doc.TableDefId).Select(b => b.OutputCode));
    }

    private async Task<int> BindAsync(TestDocument doc, string output, int column = 0)
    {
        await using var db = sql.CreateContext();
        var binding = new CalculationBinding(
            doc.TableDefId, doc.ColumnDefIds[column], await ApprovedMonths.MethodologyIdAsync(db), output, "{}");
        db.CalculationBindings.Add(binding);
        await db.SaveChangesAsync();
        return binding.Id;
    }

    private async Task SwitchOffAsync(int bindingId)
    {
        await using var db = sql.CreateContext();
        (await db.CalculationBindings.SingleAsync(b => b.Id == bindingId)).Update("{}", isActive: false);
        await db.SaveChangesAsync();
    }

    private async Task ApproveAsync(TestDocument doc)
    {
        await using var db = sql.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var content = await new ApprovedContentStore(db).CaptureAsync(doc.SheetDefId, CancellationToken.None);
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, Period);
        state.Submit(1, Now);
        state.Approve(1, Now);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private sealed class CommandCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
