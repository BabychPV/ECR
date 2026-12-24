// tests/Ecr.Infrastructure.Tests/Persistence/LateRowMirrorTests.cs
using System.Runtime.CompilerServices;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// R4: the first opening of a month copies the rows of the first month of the year into it. An approved month gets only the rows
/// it was approved with, never one that was added later.
/// </summary>
/// <remarks>
/// MUTATIONS in <c>RowStore.MirrorAnchorRowsAsync</c>: without the filter by <c>LateRowRule</c> the first test is red; without the
/// lock of the sheets the test of the running approval is red.
/// </remarks>
[Collection("SqlServer")]
[Trait("Requirement", "R4-approved-rows")]
public sealed class LateRowMirrorTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Jan = 202601;
    private const int Nov = 202611;

    private static readonly DateTime Now = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>What the month is when it is opened for the first time.</summary>
    public enum Month
    {
        /// <summary>Not approved.</summary>
        Draft,

        /// <summary>Approved, the row mark is known.</summary>
        Approved,

        /// <summary>Approved before the row mark was stored.</summary>
        ApprovedWithoutMark,

        /// <summary>The state says approved, but the version has no approval.</summary>
        ApprovedInAVersionWithoutApproval,
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(Month.Draft, true)]
    [InlineData(Month.Approved, false)]
    [InlineData(Month.ApprovedWithoutMark, true)]
    [InlineData(Month.ApprovedInAVersionWithoutApproval, true)]
    public async Task First_opening_of_an_approved_month_leaves_out_the_rows_added_later(Month month, bool late)
    {
        var w = await ArrangeAsync(tables: 1, rows: 3);
        if (month != Month.Draft)
        {
            await ApproveAsync(w, withMark: month != Month.ApprovedWithoutMark);
        }

        if (month == Month.ApprovedInAVersionWithoutApproval)
        {
            await using var version = w.Builder.CreateContext();
            await version.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)WorkflowMode.None} WHERE Id = {w.First.TemplateVersionId}");
        }

        await AddRowsAsync(w, "LATE", 2);

        await OpenAsync(w);

        var before = Enumerable.Range(0, 3).Select(i => $"ROW{i}");
        Assert.Equal(late ? ["LATE0", "LATE1", .. before] : before, await KeysAsync(w, w.First, Nov));
    }

    /// <summary>
    /// A row of the template belongs to the approved month although its id is new. A row from a permit is no row of the
    /// template: the month was approved without it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task First_opening_of_an_approved_month_keeps_later_rows_of_the_template_and_leaves_out_those_of_a_permit()
    {
        var w = await ArrangeAsync(tables: 1, rows: 1);
        await ApproveAsync(w, withMark: true);
        await using (var db = w.Builder.CreateContext())
        {
            var def = new RowDef(w.First.TableDefId, RowKey.Create("NOW"), 1, new LocalizedText(new Dictionary<string, string> { ["en"] = "Now" }), RowKind.Item);
            db.RowDefs.Add(def);
            await db.SaveChangesAsync();
            var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 2, default);
            // The key the row had in an earlier version: opening the month does not make this row from the template itself.
            db.TableRows.Add(new TableRow(new PeriodKey(Jan), id, w.First.TableInstanceId, RowKey.Create("BEFORE"), 1, Now, def.Id));
            db.TableRows.Add(new TableRow(new PeriodKey(Jan), id + 1, w.First.TableInstanceId, RowKey.Create(PermitRowPlanner.RowKeyFor(77)), 2, Now));
            await db.SaveChangesAsync();
        }

        await OpenAsync(w);

        Assert.Equal(["BEFORE", "NOW", "ROW0"], (await KeysAsync(w, w.First, Nov)).Order(StringComparer.Ordinal));
    }

    /// <summary>The month is being approved: whether a row is later than the approval is known only after it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task First_opening_waits_for_a_running_approval()
    {
        var w = await ArrangeAsync(tables: 1, rows: 1);
        await using var approving = w.Builder.CreateContext();
        await using var transaction = await approving.Database.BeginTransactionAsync();
        await new SheetEditGate(approving).EnterSubmitAsync(w.First.DocumentId, w.First.SheetDefId, new PeriodKey(Nov), default);

        var refused = await Assert.ThrowsAnyAsync<EcrException>(() => OpenAsync(w, TimeSpan.FromMilliseconds(300)));

        Assert.Equal("ECR-DOC-4091", refused.ErrorCode);
        await transaction.RollbackAsync();
        await OpenAsync(w);
        Assert.Equal(["ROW0"], await KeysAsync(w, w.First, Nov));
    }

    /// <summary>The number of commands does not depend on the number of tables or rows (up to 42 new records: EF sends them in packets).</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_opening_takes_the_same_number_of_commands_for_more_tables_and_rows(bool approved)
    {
        var small = await MeasureOpeningAsync(approved, tables: 1, rows: 1);
        var large = await MeasureOpeningAsync(approved, tables: 4, rows: 7);

        output.WriteLine($"approved={approved}: 1 table x (1 + 1 late) rows = {small.Total}; 4 x (7 + 1) = {large.Total}\n{small.Format()}");
        Assert.True(small.Total == large.Total, $"{small.Total} and {large.Total}\n--- small:\n{small.Format()}\n--- large:\n{large.Format()}");
    }

    private async Task<CommandTallySnapshot> MeasureOpeningAsync(bool approved, int tables, int rows)
    {
        var w = await ArrangeAsync(tables, rows);
        if (approved)
        {
            await ApproveAsync(w, withMark: true);
        }

        await AddRowsAsync(w, "LATE", 1);

        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
        counter.Tally.Reset();
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        try
        {
            await OpenAsync(w);
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        Assert.Equal(rows + (approved ? 0 : 1), (await KeysAsync(w, w.Tables[^1], Nov)).Count(k => k.StartsWith("ROW", StringComparison.Ordinal) || k.StartsWith("LATE", StringComparison.Ordinal)));
        return counter.Tally.Snapshot();
    }

    // ------------------------------------------------------------------ helpers

    private sealed record World(TestDocumentBuilder Builder, IReadOnlyList<TestDocument> Tables)
    {
        public TestDocument First => Tables[0];
    }

    /// <summary>A document of a year version: tables with the rows of the year in January, November never opened.</summary>
    private async Task<World> ArrangeAsync(int tables, int rows)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var first = await builder.BuildAsync(
            Jan, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.PerPeriodInstance);
        await builder.AddPeriodAsync(first, new PeriodKey(Nov));
        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(first.DocumentId, first.SheetDefId));
            await db.SaveChangesAsync();
        }

        var all = new List<TestDocument> { first };
        for (var i = 1; i < tables; i++)
        {
            all.Add(await builder.AddTableAsync(first, TableLayoutKind.PerPeriodInstance, monthColumns: 0, rowCount: 1));
        }

        var world = new World(builder, all);
        await AddRowsAsync(world, "ROW", rows);
        return world;
    }

    private async Task AddRowsAsync(World w, string name, int count)
    {
        await using var db = w.Builder.CreateContext();
        var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", count * w.Tables.Count, default);
        foreach (var table in w.Tables)
        {
            for (var i = 0; i < count; i++)
            {
                db.TableRows.Add(new TableRow(new PeriodKey(Jan), id++, table.TableInstanceId, RowKey.Create($"{name}{i}"), i + 1, Now));
            }
        }

        await db.SaveChangesAsync();
    }

    private static async Task ApproveAsync(World w, bool withMark)
    {
        await using var db = w.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var state = new ApprovalState(w.First.DocumentId, w.First.SheetDefId, Nov);
        state.Submit(1, Now);
        state.Approve(1, Now);
        if (withMark)
        {
            var content = await new ApprovedContentStore(db).CaptureAsync(w.First.SheetDefId, default);
            state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        }

        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private async Task OpenAsync(World w, TimeSpan? lockTimeout = null)
    {
        await using var db = w.Builder.CreateContext();
        var registry = Substitute.For<ITemplateLayoutRegistry>();
        registry.HasAny.Returns(true);
        registry.IsYearSheet(w.First.SheetDefId).Returns(true);
        registry.IsYearVersion(w.First.TemplateVersionId).Returns(true);
        var gate = lockTimeout is { } timeout ? new SheetEditGate(db, new SheetEditGatePolicy(timeout)) : new SheetEditGate(db);
        await new RowStore(
                db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now), structureGate: gate,
                monthRouter: new MonthColumnRouter(db, new ConfigurationBuilder().Build(), registry))
            .EnsureTableInstancesAsync(w.First.DocumentId, new PeriodKey(Nov), default);
    }

    private static async Task<List<string>> KeysAsync(World w, TestDocument table, int period)
    {
        await using var db = w.Builder.CreateContext();
        return await (
                from r in db.TableRows.AsNoTracking()
                join i in db.TableInstances.AsNoTracking() on new { r.PeriodKeyValue, Id = r.TableInstanceId } equals new { i.PeriodKeyValue, i.Id }
                where i.PeriodKeyValue == period && i.DocumentId == table.DocumentId && i.TableDefId == table.TableDefId && !r.IsDeleted
                orderby r.RowKeyValue
                select r.RowKeyValue)
            .ToListAsync();
    }
}
