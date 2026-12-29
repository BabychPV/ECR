using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A calculation takes its moment before it writes and commits later. An approval that is given in between has not seen it, and the entry looks older
/// than the approval: nothing said that the approved month reads an old number. The approval here is the real one, the calculation writes with the
/// real journal; every step begins when the one before it is reached, no test waits for a time.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string ApprovalOrdered = "calculation-open-at-the-approval";

    /// <summary>A calculation has written another number of February and is not committed when a person approves March.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovalOrdered)]
    public async Task A_calculation_that_is_open_at_the_approval_and_commits_after_it_marks_the_month()
    {
        var world = await ArrangeSubmittedAsync(3);
        await using (var db = world.Builder.CreateContext())
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await new AuditWriter(db).WriteCellChangesAsync([CalculatedNumber(world, "10", "12", minutes: 15)], default);
            await ApproveByPersonAsync(world, 3, minutes: 20);
            Assert.Empty(await MarkedAsync(world));
            await transaction.CommitAsync();
        }

        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>The other order: the calculation writes and commits while the approval, which has judged the numbers already, is open.</summary>
    /// <param name="ofMethodology">A run of February that changes the number of a methodology; otherwise a cell that a calculation writes.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovalOrdered)]
    public async Task A_calculation_that_commits_while_the_approval_is_open_marks_the_month(bool ofMethodology)
    {
        var world = await ArrangeSubmittedAsync(3);
        await ApproveByPersonAsync(
            world, 3, minutes: 20, () => ofMethodology ? CalculateFebruaryAsync(world) : WriteCalculatedAsync(world, "10", "12", minutes: 15));

        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>
    /// The clock of the approver is far ahead of the database. What a calculation commits while the approval is open is written with a moment right after the
    /// approval, not with one of the database, which would be before it, and not with one far away.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovalOrdered)]
    public async Task A_calculation_that_saw_an_approval_ahead_of_the_database_is_right_after_it()
    {
        var world = await ArrangeSubmittedAsync(3);
        await using var db = world.Builder.CreateContext();
        Assert.True(await db.Database.SqlQuery<int>($"SELECT DATEDIFF(DAY, SYSUTCDATETIME(), {Now}) AS Value").SingleAsync() > 1);
        await ApproveByPersonAsync(world, 3, minutes: 20, () => WriteCalculatedAsync(world, "10", "12", minutes: 15));

        var written = await db.Database
            .SqlQuery<int>(
                $"""
                 SELECT DATEDIFF(SECOND, {Now.AddMinutes(20)}, MAX(c.ChangedAt)) AS Value
                   FROM aud.CellChange AS c
                  WHERE c.DocumentId = {world.Doc.DocumentId} AND c.Origin = {CellChangeOrigins.Recalculation}
                 """)
            .SingleAsync();
        Assert.InRange(written, 0, 300);
        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>A calculation took its moment, March is approved and committed, and only then the calculation writes what it has found.</summary>
    /// <param name="ofMethodology">As in <see cref="A_calculation_that_commits_while_the_approval_is_open_marks_the_month"/>.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovalOrdered)]
    public async Task A_calculation_begun_before_the_approval_that_writes_after_it_marks_the_month(bool ofMethodology)
    {
        var world = await ArrangeSubmittedAsync(3);
        await ApproveByPersonAsync(world, 3, minutes: 20);
        Assert.Empty(await MarkedAsync(world));

        await (ofMethodology ? CalculateFebruaryAsync(world) : WriteCalculatedAsync(world, "10", "12", minutes: 15));

        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>The approval is taken back at its last step while a calculation has seen it: March stays submitted and nothing is marked.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovalOrdered)]
    public async Task An_approval_that_is_rolled_back_leaves_no_mark()
    {
        var world = await ArrangeSubmittedAsync(3);
        var stopped = await Assert.ThrowsAsync<InvalidOperationException>(() => ApproveByPersonAsync(
            world, 3, minutes: 20,
            async () =>
            {
                await WriteCalculatedAsync(world, "10", "12", minutes: 15);
                throw new InvalidOperationException("stopped by the test");
            }));

        Assert.Equal("stopped by the test", stopped.Message);
        await using var db = world.Builder.CreateContext();
        Assert.Equal(
            DocumentStatus.Submitted,
            await db.ApprovalStates.AsNoTracking().Where(a => a.DocumentId == world.Doc.DocumentId).Select(a => a.Status).SingleAsync());
        Assert.Empty(await ApprovalRecordsAsync(world));
        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>Two calculations write at the same time and nobody approves: the approval after both has seen them, so there is nothing to mark.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovalOrdered)]
    public async Task Two_calculations_at_once_before_the_approval_mark_nothing()
    {
        var world = await ArrangeSubmittedAsync(3);
        await using (var first = world.Builder.CreateContext())
        await using (var second = world.Builder.CreateContext())
        await using (var one = await first.Database.BeginTransactionAsync())
        await using (var two = await second.Database.BeginTransactionAsync())
        {
            await new AuditWriter(first).WriteCellChangesAsync([CalculatedNumber(world, "10", "12", minutes: 5)], default);
            await new AuditWriter(second).WriteCellChangesAsync([CalculatedNumber(world, "12", "14", minutes: 6)], default);
            await two.CommitAsync();
            await one.CommitAsync();
        }

        await ApproveByPersonAsync(world, 3, minutes: 20);

        Assert.Empty(await MarkedAsync(world));
        Assert.DoesNotContain("calculationsSince", Assert.Single(await ApprovalRecordsAsync(world)), StringComparison.Ordinal);
    }

    /// <summary>Twelve months are approved one after the other, with no calculation open: every record is the one of today, and no month is marked.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovalOrdered)]
    public async Task Twelve_months_approved_one_after_the_other_mark_nothing()
    {
        var world = await ArrangeSubmittedAsync([.. Enumerable.Range(1, 12)]);
        for (var month = 1; month <= 12; month++)
        {
            await ApproveByPersonAsync(world, month, minutes: 20 + month);
        }

        var records = await ApprovalRecordsAsync(world);
        Assert.Equal(12, records.Count);
        Assert.All(records, json => Assert.DoesNotContain("calculationsSince", json, StringComparison.Ordinal));
        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>The year is calculated at 9:00 and the months are submitted at 9:03.</summary>
    private async Task<World> ArrangeSubmittedAsync(params int[] months)
    {
        var world = await ArrangeAsync();
        await RecordReadsAsync(world);
        foreach (var month in months.Where(m => m > 3))
        {
            world.Rows[month] = (await world.Builder.AddPeriodInstanceAsync(world.Doc, Key(month))).RowIds[0];
        }

        await using (var db = world.Builder.CreateContext())
        {
            foreach (var period in await db.Periods.Where(p => p.ProjectId == world.Doc.ProjectId && p.PeriodKeyValue > Period(3)).ToListAsync())
            {
                period.AdvanceTo(PeriodState.Open, Now);
            }

            await db.SaveChangesAsync();
        }

        await CalculateYearAsync(world);
        await SubmitAsync(world, months, minutes: 3);
        Assert.Empty(await MarkedAsync(world));
        return world;
    }

    private static async Task SubmitAsync(World world, int[] months, int minutes)
    {
        await using var db = world.Builder.CreateContext();
        foreach (var month in months)
        {
            var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, Period(month));
            state.Submit(userId: 5, Now.AddMinutes(minutes));
            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync();
    }

    /// <summary>What the page of the approver sends; only the rights and the steps of the route are given.</summary>
    /// <param name="world">Stand.</param>
    /// <param name="month">Month.</param>
    /// <param name="minutes">When, after 9:00.</param>
    /// <param name="judged">Done in the transaction of the approval, after it has judged the numbers and before it is committed.</param>
    private async Task ApproveByPersonAsync(World world, int month, int minutes, Func<Task>? judged = null)
    {
        const int person = 6;
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(person);
        user.Language.Returns("en");
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(person, Arg.Any<CancellationToken>()).Returns(new AccessProfile
        {
            CacheKey = "approver",
            UserId = person,
            SecurityStamp = "s",
            Permissions = new HashSet<string> { AccessProfile.AdministerAllPermission },
            Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(),
            RoleIds = new HashSet<int>(),
            OwnerScopedProjectIds = new HashSet<int>(),
        });
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanApproveAsync(
                Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        access.CurrentApprovalStepAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (judged is not null)
                {
                    await judged();
                }

                return (ApprovalStepView?)null;
            });

        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(minutes));
        await harness.RefreshRegistryAsync();
        await harness.UseAsync(async services =>
        {
            await ActivatorUtilities.CreateInstance<ApproveSheetHandler>(services, access, user)
                .HandleAsync(world.Doc.DocumentId, world.Doc.SheetDefId, Period(month), approved: true, reason: null, CancellationToken.None);
            return true;
        });
    }

    /// <summary>A number of February that a calculation writes into the journal of cells.</summary>
    private static CellChangeRecord CalculatedNumber(World world, string before, string after, int minutes)
        => new(
            Now.AddMinutes(minutes), new CellAddress(Key(2), world.Rows[2], world.InputColumns[2]), world.Doc.DocumentId, "r", before, after,
            ChangedByUserId: 0, CellChangeOrigins.Recalculation, IsLateEdit: false, CorrelationId: null);

    private static async Task WriteCalculatedAsync(World world, string before, string after, int minutes)
    {
        await using var db = world.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await new AuditWriter(db).WriteCellChangesAsync([CalculatedNumber(world, before, after, minutes)], default);
        await transaction.CommitAsync();
    }

    /// <summary>February is calculated with another input that the journal does not have, so only the numbers of the run tell of it; it began at 9:15.</summary>
    private async Task CalculateFebruaryAsync(World world)
    {
        await SetInputAsync(world, month: 2, 50m);
        await using var run = new Harness(sql.ConnectionString, Now.AddMinutes(15));
        await run.RefreshRegistryAsync();
        await run.RunAsync(world, periodKey: Period(2));
        Assert.Equal("M02|100", await ReaderValueAsync(world, 2, "M02"));
    }

    /// <summary>What the approvals of the document have written down, as it lies in the journal.</summary>
    private static async Task<List<string>> ApprovalRecordsAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        return await db.Database
            .SqlQuery<string>(
                $"""
                 SELECT c.NewJson AS Value
                   FROM wf.ApprovalState AS a
                   JOIN aud.StructureChange AS c ON c.CorrelationId = CONCAT(N'sheet-approval:', a.Id)
                  WHERE a.DocumentId = {world.Doc.DocumentId} AND c.Operation = N'ApprovedNumbers'
                 """)
            .ToListAsync();
    }

    /// <summary>
    /// The price of the order, in commands: an edit of a person is journalled by the statement of before, a calculation by one command too, which holds
    /// the lock and both looks. An approval has one command more for each signature.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovalOrdered)]
    public async Task An_edit_of_a_person_pays_nothing_for_the_order_and_a_calculation_no_command_more()
    {
        var world = await ArrangeAsync();
        var number = CalculatedNumber(world, "10", "12", minutes: 5);

        var edit = await JournalledByAsync(world, number with { Origin = CellChangeOrigins.UserEdit });
        var calculation = await JournalledByAsync(world, number);

        Assert.DoesNotContain("approval-order", Assert.Single(edit), StringComparison.Ordinal);
        Assert.Contains("approval-order", Assert.Single(calculation), StringComparison.Ordinal);
    }

    /// <summary>
    /// The pages a calculation reads for the order: the approvals of its own document, found by its index. Twelve approved months cost a lookup each, with
    /// statistics from before them and with fresh ones.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovalOrdered)]
    public async Task The_pages_of_the_order_grow_by_a_lookup_for_each_approved_month()
    {
        var world = await ArrangeAsync();
        var none = await PagesOfOneNumberAsync(world);
        await ApproveAsync(world, 1);
        var one = await PagesOfOneNumberAsync(world);
        for (var month = 2; month <= 12; month++)
        {
            await ApproveAsync(world, month);
        }

        var twelve = await PagesOfOneNumberAsync(world);
        await using (var db = world.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS wf.ApprovalState WITH FULLSCAN;");
        }

        var fresh = await PagesOfOneNumberAsync(world);
        output.WriteLine($"pages of the approvals for one calculated number: no approval {none}, one month {one}, twelve {twelve}, with fresh statistics {fresh}");
        Assert.True(one - none <= 10, $"{none} -> {one}");
        Assert.True(twelve - one <= 11 * 4, $"{one} -> {twelve}");
        Assert.True(fresh - one <= 11 * 4, $"{one} -> {fresh}");
    }

    /// <summary>The commands that write one entry into the journal, in a transaction.</summary>
    private static async Task<List<string>> JournalledByAsync(World world, CellChangeRecord change)
    {
        await using var db = world.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var connection = db.Database.GetDbConnection();
        var texts = new List<string>();
        using (var counter = new SqlClientCommandCounter(new CommandTally(), command =>
               {
                   if (!ReferenceEquals(command.Connection, connection))
                   {
                       return false;
                   }

                   texts.Add(command.CommandText);
                   return true;
               }))
        {
            await new AuditWriter(db).WriteCellChangesAsync([change], default);
            counter.AssertObserved();
        }

        await transaction.CommitAsync();
        return texts;
    }

    /// <summary>The pages of <c>wf.ApprovalState</c> that one entry of a calculation reads.</summary>
    /// <remarks>
    /// Of this table alone: the counter of the session has some 300 pages for one entry, and those of the journal and of tempdb in it do not stay the same
    /// from one entry to the next. The look-up of the first approval costs two pages here.
    /// </remarks>
    private static async Task<long> PagesOfOneNumberAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.OpenConnectionAsync();
        var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        ((Microsoft.Data.SqlClient.SqlConnection)db.Database.GetDbConnection()).InfoMessage += (_, e) => messages.Enqueue(e.Message);
        await db.Database.ExecuteSqlRawAsync("SET LANGUAGE us_english; SET STATISTICS IO ON;");
        await using var transaction = await db.Database.BeginTransactionAsync();
        await new AuditWriter(db).WriteCellChangesAsync([CalculatedNumber(world, "10", "12", minutes: 5)], default);
        await transaction.CommitAsync();
        var read = System.Text.RegularExpressions.Regex.Matches(
            string.Join('\n', messages), @"Table 'ApprovalState'\. Scan count \d+, logical reads (\d+)");
        Assert.NotEmpty(read);
        return read.Sum(m => long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    }
}
