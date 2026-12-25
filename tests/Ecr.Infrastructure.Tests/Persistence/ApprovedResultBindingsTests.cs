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

    /// <summary>
    /// The binding itself is changed (another output, or another condition) and one is added: the approved month has the old one, the open
    /// month and, after its return to work, the same month have the present ones.
    /// </summary>
    [Theory]
    [InlineData("OutputCode", "NOW")]
    [InlineData("MatchJson", """{"1": "x"}""")]
    [Trait("Requirement", "integ-approved-bindings-copy")]
    [Trait("AC", "AC-0")]
    public async Task A_changed_and_an_added_binding_reach_the_open_month_only(string field, string value)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        var binding = await BindAsync(doc, "THEN");
        await ApproveAsync(doc);
        await using (var db = sql.CreateContext())
        {
            var output = field == "OutputCode" ? value : null;
            var match = field == "OutputCode" ? null : value;
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE cfg.CalculationBinding SET OutputCode = ISNULL({output}, OutputCode), MatchJson = ISNULL({match}, MatchJson) WHERE Id = {binding}
                """));
        }

        await BindAsync(doc, "ADDED", column: 1);
        var changed = field == "OutputCode" ? "NOW {}" : "THEN " + value;
        var cache = new ApprovedBindingSetCache();

        Assert.Equal(["THEN {}"], await FullAsync(cache, doc, Period));
        Assert.Equal(["ADDED {}", changed], await FullAsync(cache, doc, Period + 1));

        await using (var db = sql.CreateContext())
        {
            (await db.ApprovalStates.SingleAsync(s => s.DocumentId == doc.DocumentId)).Reopen(1, "correction", Now);
            await db.SaveChangesAsync();
        }

        Assert.Equal(["ADDED {}", changed], await FullAsync(cache, doc, Period));
    }

    /// <summary>
    /// The approval of a sheet with 9,000 bindings stores every one of them and takes as many commands as that of a sheet with one; a second
    /// approval with the same bindings stores nothing.
    /// </summary>
    [Fact]
    [Trait("Requirement", "integ-approved-bindings-copy")]
    [Trait("AC", "AC-P")]
    public async Task Approval_of_nine_thousand_bindings_takes_the_commands_of_one()
    {
        const int bindings = 9000;
        var small = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        await BindAsync(small, "ONE");
        var one = await CaptureAsync(small);

        var large = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        await using (var db = sql.CreateContext())
        {
            var methodology = await ApprovedMonths.MethodologyIdAsync(db);
            await db.Database.ExecuteSqlAsync($"""
                INSERT cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
                SELECT {large.TableDefId}, {large.ColumnDefIds[1]}, {methodology}, CONCAT(N'OUT', n.N), CONCAT(NCHAR(123), N'"1": "', n.N, N'"', NCHAR(125)), 1
                  FROM (SELECT TOP ({bindings}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
                """);
        }

        try
        {
            var first = await CaptureAsync(large);
            var second = await CaptureAsync(large);

            Assert.Equal((one.Commands, one.Commands), (first.Commands, second.Commands));
            Assert.Equal((1, bindings, bindings), (one.Items, first.Items, second.Items));
            Assert.Equal(first.SetId, second.SetId);
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.Database.ExecuteSqlAsync($"DELETE cfg.CalculationBinding WHERE TableDefId = {large.TableDefId}");
        }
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

    /// <summary>Two templates, the same month: the approval of one keeps its binding, the document of the other follows its own present one.</summary>
    [Fact]
    [Trait("Requirement", "integ-approved-bindings-copy")]
    [Trait("AC", "AC-U")]
    public async Task An_approval_does_not_reach_the_document_of_another_template()
    {
        var first = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        var second = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1);
        Assert.NotEqual(first.TableDefId, second.TableDefId);
        var ofFirst = await BindAsync(first, "THEN");
        var ofSecond = await BindAsync(second, "OTHER-THEN");
        await ApproveAsync(first);
        await SwitchOffAsync(ofFirst);
        await SwitchOffAsync(ofSecond);
        await BindAsync(first, "NOW", column: 1);
        var present = await BindAsync(second, "OTHER-NOW", column: 1);

        var cache = new ApprovedBindingSetCache();
        Assert.Equal("THEN", await OutputsAsync(cache, first, Period));
        Assert.Equal("OTHER-NOW", await OutputsAsync(cache, second, Period));

        await ApproveAsync(second);
        await SwitchOffAsync(present);
        Assert.Equal("OTHER-NOW", await OutputsAsync(cache, second, Period));
        Assert.Equal("THEN", await OutputsAsync(cache, first, Period));
    }

    /// <summary>The bindings of the sheet are stored as an approval does it: the set, how many bindings it has, and the commands.</summary>
    private async Task<(int SetId, int Items, int Commands)> CaptureAsync(TestDocument doc)
    {
        var counter = new CommandCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await using var tx = await db.Database.BeginTransactionAsync();
        var set = (await new ApprovedContentStore(db).CaptureAsync(doc.SheetDefId, CancellationToken.None)).BindingSetId;
        var commands = counter.Count;
        await tx.CommitAsync();
        var items = await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM cfg.ApprovedBindingSetItem WHERE SetId = {set}").SingleAsync();
        return (set, items, commands);
    }

    /// <summary>Output and condition of the bindings of the table in the month.</summary>
    private async Task<List<string>> FullAsync(ApprovedBindingSetCache cache, TestDocument doc, int period)
    {
        await using var db = sql.CreateContext();
        var read = await ResultBindings.ReadAsync(new MethodologyStore(db, cache), doc.DocumentId, [period], [doc.TableDefId], CancellationToken.None);
        return [.. read.Of(period, null, doc.TableDefId).Select(b => $"{b.OutputCode} {b.MatchJson}").Order(StringComparer.Ordinal)];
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
