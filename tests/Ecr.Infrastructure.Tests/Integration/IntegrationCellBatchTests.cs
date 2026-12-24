// tests/Ecr.Infrastructure.Tests/Integration/IntegrationCellBatchTests.cs
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Integration;

/// <summary>
/// ✎ D-118 / D-603 (рішення власника 18.12): пакетний режим ЄДИНОГО шляху запису комірок
/// (<see cref="ICellPatcher.ApplyIntegrationBatchAsync"/> → <see cref="PatchCellsHandler.HandleManyAsync"/>).
/// </summary>
/// <remarks>
/// ⛔ Що доводить: (1) пакет зі змішаних екземплярів (відкритий, закритий період, правка людини, поданий аркуш,
/// значення, яке колонка не приймає) дає ТІ САМІ наслідки (записано / лишено людині / відмова з тим самим кодом), той
/// самий стан комірок і той самий журнал <c>aud.CellChange</c> (походження <c>Integration</c>), що й N поштучних викликів
/// на двійниках; відмова одного екземпляра не зупиняє решту. (2) Запис пакета — множинний: значення (MERGE), журнал,
/// «дотик» документів, захоплення рядків, читання рядків і чинних значень — по ОДНІЙ команді на пакет незалежно від N.
/// Усе справжнє й зібране контейнером, як у <c>IntegrationRowUpsertTests</c>. (3) ✎ D-603/D-118 (пакетні контексти доступу,
/// замки й читання документа): серед екземплярів пакета — таблиця «місяці в колонках» з маршрутизацією Q-17 (запис у
/// місячний стовпець іншого власника; і власник у закритому періоді) — ті самі наслідки й стан усіх екземплярів документа;
/// звернень на документ — стала частина поза перерахунком.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Decision", "D-603")]
public sealed partial class IntegrationCellBatchTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    private enum Case
    {
        Open,
        ClosedPeriod,
        ManualEdit,
        SubmittedSheet,
        InvalidValue,
        OpenSecond,

        /// <summary>Q-17: «місяці в колонках», запис у стовпець травня з перегляду березня — значення в екземплярі травня.</summary>
        Routed,

        /// <summary>Q-17: те саме, але травень закрито — стовпець пропущено (SkippedClosedPeriod), решта пишеться.</summary>
        RoutedOwnerClosed,

        /// <summary>The same, but the sheet is submitted for May: its column stays, the rest is written.</summary>
        RoutedOwnerSubmitted,

        /// <summary>The same, but the sheet is approved for May.</summary>
        RoutedOwnerApproved,
    }

    private static bool IsRouted(Case @case)
        => @case is Case.Routed or Case.RoutedOwnerClosed or Case.RoutedOwnerSubmitted or Case.RoutedOwnerApproved;

    /// <summary>Q-17: місяць перегляду (екземпляр запиту) і місяць-власник стовпця, у який пише інтеграція.</summary>
    private const int ViewPeriod = 202603;

    private const int OwnerPeriod = 202605;

    [Fact]
    public async Task Пакет_змішаних_екземплярів_дає_ті_самі_наслідки_й_стан_що_й_поштучні_виклики()
    {
        Case[] cases =
        [
            Case.Open, Case.ClosedPeriod, Case.ManualEdit, Case.SubmittedSheet, Case.InvalidValue, Case.OpenSecond,
            Case.Routed, Case.RoutedOwnerClosed,
        ];

        var singles = await ArrangeAsync(cases);
        var batched = await ArrangeAsync(cases);
        try
        {
            // A document changed less than 5 seconds ago keeps its "modified by", so on a loaded machine the result depended on speed.
            foreach (var stand in singles.Stands.Concat(batched.Stands))
            {
                await ExecuteAsync($"UPDATE doc.Document SET ModifiedAt = DATEADD(HOUR, -1, ModifiedAt) WHERE Id = {stand.Chain.DocumentId}");
            }

            await using var provider = BuildProvider();

            var one = new List<(int Applied, string Kept, string? Refusal)>();
            await using (var scope = provider.CreateAsyncScope())
            {
                using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
                var patcher = scope.ServiceProvider.GetRequiredService<ICellPatcher>();
                foreach (var stand in singles.Stands)
                {
                    try
                    {
                        var written = await patcher.ApplyIntegrationAsync(
                            stand.Chain.DocumentId, stand.Chain.TableInstanceId, stand.Chain.PeriodKey, Cells(stand), CancellationToken.None);
                        one.Add(Outcome(written, null));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        one.Add(Outcome(null, ex));
                    }
                }
            }

            List<(int Applied, string Kept, string? Refusal)> many;
            await using (var scope = provider.CreateAsyncScope())
            {
                using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
                var outcomes = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationBatchAsync(
                    [.. batched.Stands.Select(s => new IntegrationInstanceWrite(
                        s.Chain.DocumentId, s.Chain.TableInstanceId, s.Chain.PeriodKey, Cells(s)))],
                    CancellationToken.None);
                many = [.. outcomes.Select(o => Outcome(o.Written, o.Refusal))];
            }

            Assert.Equal(one, many);

            // Наслідки — ті, яких чекає кожен випадок (інакше рівність двох однаково зламаних шляхів нічого не доводить).
            var seen = string.Join(" | ", many);
            Assert.True(many[0].Applied == 2, seen);
            Assert.True(many[1].Refusal is not null, seen);
            Assert.True(many[2] is { Applied: 1, Kept: "1" }, seen);
            Assert.True(many[3] is { Applied: 2, Refusal: null }, seen); // a submitted sheet takes values of a source
            Assert.True(many[4].Refusal is not null, seen);
            Assert.True(many[5].Applied == 2, seen);
            Assert.True(many[6] is { Applied: 2, Refusal: null }, seen);
            Assert.True(many[7] is { Applied: 1, Kept: "0;closed 1", Refusal: null }, seen);

            for (var i = 0; i < cases.Length; i++)
            {
                Assert.Equal(await StateAsync(singles.Stands[i]), await StateAsync(batched.Stands[i]));
            }

            // Q-17: значення стовпця травня — в екземплярі травня (не в березневому); закритий травень — нічого.
            var routedState = await StateAsync(batched.Stands[6]);
            Assert.True(routedState.Contains($"{OwnerPeriod}@", StringComparison.Ordinal), routedState);
            var closedState = await StateAsync(batched.Stands[7]);
            Assert.False(closedState.Contains($"{OwnerPeriod}@", StringComparison.Ordinal), closedState);
        }
        finally
        {
            await RevokeAsync(singles.RoleId);
            await RevokeAsync(batched.RoleId);
        }
    }

    [Fact]
    public async Task Запис_пакета_одна_команда_значень_журналу_й_дотику_на_будь_яке_N()
    {
        var (small, smallCellReads) = await MeasureAsync(2);
        var (large, largeCellReads) = await MeasureAsync(6);

        foreach (var category in new[] { "MERGE doc.CellValue", "INSERT aud.CellChange", "UPDATE d", "UPDATE r" })
        {
            Assert.True(
                small[category] == 1 && large[category] == 1,
                $"{category}: {small[category]} (N=2) / {large[category]} (N=6)\n{large.Format()}");
        }

        // Чинні значення — однаково на будь-якому N (план патчера + попередні значення обробника).
        // Counted by what a command reads, not by its first words: the read by address starts from the asked rows
        // (FROM OPENJSON ... JOIN doc.CellValue), so the category "SELECT doc.CellValue" does not see it.
        Assert.True(
            smallCellReads > 0 && smallCellReads == largeCellReads,
            $"reads of doc.CellValue: {smallCellReads} (N=2) / {largeCellReads} (N=6)\n{large.Format()}");

        // ✎ D-603/D-118: контексти прав (знімок, умови й стан аркуша, позначки, видимість), замки аркуша, шапка й стан
        // пізньої правки — теж пакетом: звернення до даних документів (doc.*, wf.*, замки) однакові на будь-якому N.
        // Виняток — журнал правок людини (IntegrationCellPatcher.ManualCellsSql, «SELECT doc.TableRow»): по одному на
        // екземпляр із комірками НЕ під прив'язкою PI (тут усі такі; синк PI його не читає зовсім).
        Assert.True(
            large["SELECT doc.TableRow"] - small["SELECT doc.TableRow"] == 4,
            $"SELECT doc.TableRow: {small["SELECT doc.TableRow"]} / {large["SELECT doc.TableRow"]}\n{large.Format()}");
        foreach (var category in large.Categories
                     .Select(c => c.Category)
                     .Where(c => (c.StartsWith("SELECT doc.", StringComparison.Ordinal)
                                  || c.StartsWith("SELECT wf.", StringComparison.Ordinal)
                                  || c.StartsWith("EXEC", StringComparison.Ordinal)
                                  || c.StartsWith("INSERT @t", StringComparison.Ordinal))
                                 && c != "SELECT doc.TableRow"))
        {
            Assert.True(small[category] == large[category], $"{category}: {small[category]} / {large[category]}\n{large.Format()}");
        }

        // Решта — метадані: тут кожен документ зі СВОЇМ шаблоном (знімок версії — ≈ 12 читань, правила періоду версії — 1);
        // у синку PI шаблон один, і вони теж сталі.
        var perInstance = (large.Total - small.Total) / 4.0;
        Assert.True(perInstance <= 14, $"на екземпляр {perInstance}:\n{large.Format()}");
    }

    private async Task<(CommandTallySnapshot Tally, int CellReads)> MeasureAsync(int documents)
    {
        var arranged = await ArrangeAsync([.. Enumerable.Repeat(Case.Open, documents)]);
        try
        {
            await using var provider = BuildProvider();
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            var patcher = scope.ServiceProvider.GetRequiredService<ICellPatcher>();

            var cellReads = 0;
            using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
            {
                if (Measuring.Value is not { Value: true })
                {
                    return false;
                }

                if (CellRead().IsMatch(command.CommandText))
                {
                    Interlocked.Increment(ref cellReads);
                }

                return true;
            });
            var flag = new StrongBox<bool>(true);
            Measuring.Value = flag;
            IReadOnlyList<IntegrationBatchOutcome> outcomes;
            try
            {
                outcomes = await patcher.ApplyIntegrationBatchAsync(
                    [.. arranged.Stands.Select(s => new IntegrationInstanceWrite(
                        s.Chain.DocumentId, s.Chain.TableInstanceId, s.Chain.PeriodKey, Cells(s)))],
                    CancellationToken.None);
            }
            finally
            {
                flag.Value = false;
                Measuring.Value = null;
            }

            Assert.All(outcomes, o => Assert.Equal(2, o.Written?.Applied));
            counter.AssertObserved();
            return (counter.Tally.Snapshot(), cellReads);
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// An event or a row window of March writes the column of May. The sheet is submitted for May: the value is written, and the
    /// history of May says so. It is approved for May: May stays as it was and the cell is named in the answer.
    /// </summary>
    /// <param name="approved">May is approved; otherwise only submitted.</param>
    [Theory]
    [Trait("Requirement", "fx-integration-approved-month")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Column_of_a_month_is_written_from_another_month_until_it_is_approved(bool approved)
    {
        // An approved May also refuses the shared value (it is a value of May too), so there nothing is written.
        var arranged = await ArrangeAsync([approved ? Case.RoutedOwnerApproved : Case.RoutedOwnerSubmitted]);
        try
        {
            await using var provider = BuildProvider();
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            var stand = arranged.Stands[0];

            var written = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationAsync(
                stand.Chain.DocumentId, stand.Chain.TableInstanceId, stand.Chain.PeriodKey, Cells(stand), CancellationToken.None);

            Assert.Equal(approved ? 0 : 2, written.Applied);
            var month = await ScalarAsync($"SELECT Code FROM cfg.ColumnDef WHERE Id = {stand.Chain.MonthColumnDefIds[(OwnerPeriod % 100) - 1]}");
            await AssertOwnerMonthAsync(stand, written, $"{stand.RowKey}:{month}", approved);
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// The same when May gets its state after the write has read the states and before it takes its locks: the
    /// states are read again under the locks, and the write is planned anew.
    /// </summary>
    /// <param name="approved">May is approved; otherwise only submitted.</param>
    [Theory]
    [Trait("Requirement", "fx-integration-approved-month")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Month_submitted_just_before_the_locks_is_written_and_an_approved_one_is_not(bool approved)
    {
        var arranged = await ArrangeAsync([Case.Routed]);
        try
        {
            var stand = arranged.Stands[0];
            var before = await StateAsync(stand);
            var fired = 0;
            await using var provider = BuildProvider(beforeLocks: async () =>
            {
                if (Interlocked.Exchange(ref fired, 1) == 0)
                {
                    await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                    var owner = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, OwnerPeriod);
                    owner.Submit(userId: 1, Now);
                    if (approved)
                    {
                        owner.Approve(userId: 1, Now);
                    }

                    db.ApprovalStates.Add(owner);
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            });
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);

            var written = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationAsync(
                stand.Chain.DocumentId, stand.Chain.TableInstanceId, stand.Chain.PeriodKey, Cells(stand), CancellationToken.None);

            Assert.Equal(1, fired);
            Assert.Equal(approved ? 0 : 2, written.Applied);
            Assert.Null(written.WriteConflicts);
            var month = await ScalarAsync($"SELECT Code FROM cfg.ColumnDef WHERE Id = {stand.Chain.MonthColumnDefIds[(OwnerPeriod % 100) - 1]}");
            await AssertOwnerMonthAsync(stand, written, $"{stand.RowKey}:{month}", approved);
            if (approved)
            {
                Assert.Equal(before, await StateAsync(stand));
            }
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// A collection that waits behind the submission is journaled after it, so the person who approves is shown its values: the
    /// moment of a write is taken under the lock of the sheet, and is never earlier than the submission the lock shows.
    /// </summary>
    /// <param name="aheadMinutes">How far the clock of the server that took the submission is ahead.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task Write_that_waited_behind_the_submission_is_journaled_after_it(int aheadMinutes)
    {
        var arranged = await ArrangeAsync([Case.Open]);
        try
        {
            var stand = arranged.Stands[0];
            var period = stand.Chain.PeriodKey.Value;
            var fired = 0;
            await using var provider = BuildProvider(beforeLocks: async () =>
            {
                if (Interlocked.Exchange(ref fired, 1) == 0)
                {
                    await Task.Delay(20);
                    await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                    var state = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, period);
                    state.Submit(userId: 1, DateTime.UtcNow.AddMinutes(aheadMinutes));
                    db.ApprovalStates.Add(state);
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            });
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);

            var written = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationAsync(
                stand.Chain.DocumentId, stand.Chain.TableInstanceId, stand.Chain.PeriodKey, Cells(stand), CancellationToken.None);

            Assert.Equal(1, fired);
            Assert.Equal(2, written.Applied);
            var journal = await ScalarAsync(
                "SELECT CONCAT(SUM(CASE WHEN c.ChangedAt > a.SubmittedAt THEN 1 ELSE 0 END), ' of ', COUNT(*)) FROM aud.CellChange AS c "
                + "JOIN wf.ApprovalState AS a ON a.DocumentId = c.DocumentId AND a.PeriodKey = c.PeriodKey "
                + $"WHERE c.DocumentId = {stand.Chain.DocumentId} AND c.PeriodKey = {period}");
            Assert.Equal("2 of 2", $"{journal}");
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    private async Task AssertOwnerMonthAsync(Stand stand, IntegrationWriteResult written, string cell, bool approved)
    {
        var state = await StateAsync(stand);
        var noted = await ScalarAsync(
            $"SELECT COUNT(*) FROM wf.ApprovalEvent WHERE DocumentId = {stand.Chain.DocumentId} AND PeriodKey = {OwnerPeriod} "
            + "AND Action = 7 AND Reason = N'cells=1'");
        if (approved)
        {
            Assert.Contains(written.SkippedApprovedMonth ?? [], s => s.Cell == cell && s.Months == $"{OwnerPeriod}" && s.Value is not null);
            Assert.DoesNotContain($"{OwnerPeriod}@", state, StringComparison.Ordinal);
            Assert.Equal("0", $"{noted}");
        }
        else
        {
            Assert.Empty(written.SkippedApprovedMonth ?? []);
            Assert.Contains($"{OwnerPeriod}@", state, StringComparison.Ordinal);
            Assert.Equal("1", $"{noted}");
        }
    }

    /// <summary>
    /// An approval protects the rows that existed: a late correction of a row added after it is written by an integration as
    /// a person may write it. The older row of the same write keeps its value, and doesn't stop the newer one.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-integration-approved-month")]
    public async Task Row_added_after_the_approval_is_updated_by_its_source()
    {
        var arranged = await ArrangeAsync([Case.RoutedOwnerApproved]);
        try
        {
            var stand = arranged.Stands[0];
            var chain = stand.Chain;
            var newer = Convert.ToString(
                await ScalarAsync($"SELECT RowKey FROM doc.TableRow WHERE PeriodKey = {chain.PeriodKey.Value} AND Id = {chain.RowIds[1]}"),
                CultureInfo.InvariantCulture)!;
            await ExecuteAsync(
                "INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin) "
                + $"SELECT DATEADD(hour, 1, a.ApprovedAt), i.DocumentId, r.PeriodKey, i.Id, i.TableDefId, r.Id, r.RowKey, {(byte)RowChangeAction.Added}, 1, N'Integration' "
                + "FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId "
                + "JOIN wf.ApprovalState a ON a.DocumentId = i.DocumentId "
                + $"WHERE i.DocumentId = {chain.DocumentId} AND r.PeriodKey = 202601 AND r.RowKey = N'{newer}'");

            await using var provider = BuildProvider();
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            var written = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationAsync(
                chain.DocumentId, chain.TableInstanceId, chain.PeriodKey,
                [new(stand.RowKey, chain.ColumnDefIds[1], 11m), new(newer, chain.ColumnDefIds[1], 22m)], CancellationToken.None);

            var shared = await ScalarAsync($"SELECT Code FROM cfg.ColumnDef WHERE Id = {chain.ColumnDefIds[1]}");
            Assert.Equal([$"{stand.RowKey}:{shared}"], (written.SkippedApprovedMonth ?? []).Select(s => s.Cell));
            Assert.Null(written.WriteConflicts);
            Assert.Equal(1, written.Applied);
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// A collected value whose row does not exist yet, in a month that is approved: the refusal says "approved" in the detail
    /// <c>MaterializeCollectedDataJob</c> goes by (<c>IsSheetLocked</c>). Without it the job fails and no other value is written.
    /// </summary>
    /// <param name="monthColumn">The value of the approved month itself, or of the whole year.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Collected_new_row_of_an_approved_month_is_refused_as_approved(bool monthColumn)
    {
        var arranged = await ArrangeAsync([Case.Routed]);
        try
        {
            var chain = arranged.Stands[0].Chain;
            await ExecuteAsync(
                "INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedRowMark) "
                + $"VALUES ({chain.DocumentId}, {chain.SheetDefId}, {chain.PeriodKey.Value}, 2, NEXT VALUE FOR doc.TableRowSeq)");
            await ExecuteAsync($"UPDATE cfg.TableDef SET RowMode = {(byte)Ecr.Domain.Enums.TableRowMode.Mixed} WHERE Id = {chain.TableDefId}");
            var column = monthColumn ? chain.MonthColumnDefIds[(chain.PeriodKey.Value % 100) - 1] : chain.ColumnDefIds[1];

            await using var provider = BuildProvider();
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            var refused = await Assert.ThrowsAsync<Ecr.Application.Errors.AccessDeniedException>(
                () => scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationAsync(
                    chain.DocumentId, chain.TableInstanceId, chain.PeriodKey, [new("COLLECTED", column, 11m)], CancellationToken.None));

            Assert.Equal("DocumentApproved", refused.Details!.GetValueOrDefault("reason"));
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>
    /// The locks of a shared value: one call, and only the months that could get an approval. The calendar of the document has
    /// three open months, so the other nine have nothing to protect.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-integration-approved-month")]
    public async Task Shared_value_locks_only_the_months_that_could_be_approved_and_in_one_call()
    {
        var arranged = await ArrangeAsync([Case.Routed]);
        try
        {
            var stand = arranged.Stands[0];
            var held = "";
            var calls = new List<string>();
            await using var provider = BuildProvider(calls: calls);
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var written = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationAsync(
                    stand.Chain.DocumentId, stand.Chain.TableInstanceId, stand.Chain.PeriodKey,
                    [new(stand.RowKey, stand.Chain.ColumnDefIds[1], 11m)], CancellationToken.None);
                Assert.Equal(1, written.Applied);

                // Application locks are held to the end of the transaction, so they can be read here.
                held = string.Join(';', await db.Database
                    .SqlQuery<string>($"""
                        SELECT resource_description AS Value FROM sys.dm_tran_locks
                         WHERE resource_type = 'APPLICATION' AND request_session_id = @@SPID AND resource_description LIKE '%ecr:sheet-edit%'
                        """)
                    .ToListAsync());
                await transaction.RollbackAsync();
            });

            Assert.Equal(3, held.Split(';').Length);
            Assert.Single(calls);
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>The sheet gate with a step before the first lock of the write transaction (the structure lock).</summary>
#pragma warning disable CA1852 // DispatchProxy derives from this type at run time, so it can't be sealed.
    private class HookedGate : DispatchProxy
#pragma warning restore CA1852
    {
        private ISheetEditGate _inner = null!;
        private Func<Task>? _before;
        private List<string>? _calls;

        public static ISheetEditGate Over(ISheetEditGate inner, Func<Task>? before, List<string>? calls)
        {
            var proxy = Create<ISheetEditGate, HookedGate>();
            var hook = (HookedGate)(object)proxy;
            hook._inner = inner;
            hook._before = before;
            hook._calls = calls;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var structure = targetMethod!.Name.StartsWith("EnterStructure", StringComparison.Ordinal);
            if (!structure && targetMethod.Name.StartsWith("Enter", StringComparison.Ordinal))
            {
                _calls?.Add(targetMethod.Name);
            }

            if (structure && _before is not null)
            {
                Task.Run(_before).GetAwaiter().GetResult();
            }

            return targetMethod.Invoke(_inner, args);
        }
    }

    private static (int Applied, string Kept, string? Refusal) Outcome(IntegrationWriteResult? written, Exception? refusal)
        => (written?.Applied ?? -1,
            (written?.KeptManual.Count ?? -1).ToString(CultureInfo.InvariantCulture)
            + (written?.SkippedClosedPeriod is { Count: > 0 } closed
                ? string.Create(CultureInfo.InvariantCulture, $";closed {closed.Count}")
                : string.Empty),
            refusal is null ? null : $"{refusal.GetType().Name}:{(refusal as Ecr.Application.Errors.EcrException)?.ErrorCode}");

    /// <summary>
    /// Два значення в перший рядок (у випадку відмови перше не вміщається в колонку); Q-17 — звичайний стовпець і
    /// стовпець місяця-власника.
    /// </summary>
    private static IReadOnlyList<IntegrationCellValue> Cells(Stand stand)
        => IsRouted(stand.Case)
            ? [
                new(stand.RowKey, stand.Chain.ColumnDefIds[1], 11m),
                new(stand.RowKey, stand.Chain.MonthColumnDefIds[(OwnerPeriod % 100) - 1], 12m),
            ]
            : [
                new(stand.RowKey, stand.Chain.ColumnDefIds[0], 11m),
                new(stand.RowKey, stand.Chain.ColumnDefIds[1], stand.Case == Case.InvalidValue ? 1234m : 12m),
            ];

    private sealed record Stand(Case Case, TestDocument Chain, string RowKey);

    private sealed record Arranged(IReadOnlyList<Stand> Stands, int RoleId);

    /// <summary>Ланцюг на кожен випадок: відкритий період; далі — відмінність випадку.</summary>
    private async Task<Arranged> ArrangeAsync(IReadOnlyList<Case> cases)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();

        var role = new Role(
            EcrCode.Create($"B603{Guid.NewGuid():N}"[..16]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "D-603 batch human (test)" }));
        db.Roles.Add(role);
        var human = new User($"h603_{Guid.NewGuid():N}"[..20], "Test human", AuthProvider.Local);
        human.SetPassword("not-a-real-hash");
        db.Users.Add(human);
        await db.SaveChangesAsync(CancellationToken.None);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, human.Id, principalSid: null));
        await db.SaveChangesAsync(CancellationToken.None);

        var stands = new List<Stand>();
        foreach (var @case in cases)
        {
            var routed = IsRouted(@case);
            var chain = routed
                ? await builder.BuildAsync(
                    periodKey: ViewPeriod, columnCount: 2, rowCount: 2, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12)
                : await builder.BuildAsync(columnCount: 2, rowCount: 2);
            var period = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == chain.PeriodKey.Value);
            period.TransitionTo(PeriodState.Open, Now);
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, chain.ProjectId, GrantLevel.Write));
            await db.SaveChangesAsync(CancellationToken.None);

            if (routed)
            {
                // Q-17: екземпляри січня (якір року) і травня (власник стовпця M5), періоди відкриті; травень — закритий
                // для RoutedOwnerClosed.
                foreach (var month in new[] { 202601, OwnerPeriod })
                {
                    await builder.AddPeriodInstanceAsync(chain, new PeriodKey(month));
                    var other = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == month);
                    other.TransitionTo(PeriodState.Open, Now);
                    if (@case == Case.RoutedOwnerClosed && month == OwnerPeriod)
                    {
                        other.TransitionTo(PeriodState.Closed, Now);
                    }
                }

                await db.SaveChangesAsync(CancellationToken.None);
            }

            var rowKey = (await db.TableRows
                .Where(r => r.PeriodKeyValue == chain.PeriodKey.Value && r.Id == chain.RowIds[0])
                .Select(r => r.RowKey)
                .SingleAsync()).Value;
            var stand = new Stand(@case, chain, rowKey);

            switch (@case)
            {
                case Case.ManualEdit:
                    await HumanWriteAsync(stand, human.Id);
                    break;
                case Case.ClosedPeriod:
                    period.TransitionTo(PeriodState.Closed, Now);
                    await db.SaveChangesAsync(CancellationToken.None);
                    break;
                case Case.SubmittedSheet:
                    var approval = new ApprovalState(chain.DocumentId, chain.SheetDefId, chain.PeriodKey.Value);
                    approval.Submit(userId: human.Id, Now);
                    db.ApprovalStates.Add(approval);
                    await db.SaveChangesAsync(CancellationToken.None);
                    break;
                case Case.RoutedOwnerSubmitted or Case.RoutedOwnerApproved:
                    var owner = new ApprovalState(chain.DocumentId, chain.SheetDefId, OwnerPeriod);
                    owner.Submit(userId: human.Id, Now);
                    if (@case == Case.RoutedOwnerApproved)
                    {
                        owner.Approve(userId: human.Id, Now);
                    }

                    db.ApprovalStates.Add(owner);
                    await db.SaveChangesAsync(CancellationToken.None);
                    break;
                case Case.InvalidValue:
                    // Колонка на дві цифри: 1234 не вміщається — відмова обробника ECR-CELL-0422 (вердикт про дані).
                    await ExecuteAsync(
                        $"UPDATE cfg.ColumnDef SET Precision = 2, Scale = 0 WHERE Id = {chain.ColumnDefIds[1]};");
                    break;
            }

            stands.Add(stand);
        }

        return new Arranged(stands, role.Id);
    }

    /// <summary>Правка людини (UserEdit) першої колонки першого рядка через той самий обробник.</summary>
    private async Task HumanWriteAsync(Stand stand, int humanId)
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        using var author = scope.ServiceProvider.GetRequiredService<JobActorScope>()
            .Enter(new JobActor(humanId, "human", "en", [], Guid.NewGuid().ToString("N")));

        var rows = await scope.ServiceProvider.GetRequiredService<IRowStore>()
            .GetRowsAsync(stand.Chain.TableInstanceId, stand.Chain.PeriodKey, CancellationToken.None);
        var code = await ScalarAsync($"SELECT Code FROM cfg.ColumnDef WHERE Id = {stand.Chain.ColumnDefIds[0]}");

        await scope.ServiceProvider.GetRequiredService<PatchCellsHandler>().HandleAsync(
            new PatchCellsRequest(
                stand.Chain.TableInstanceId, stand.Chain.PeriodKey.Value, CellChangeOrigins.UserEdit,
                [new PatchRow(stand.RowKey, rows.Single(r => r.RowKey == stand.RowKey).RowVersion, [new PatchCell((string)code!, 42m)])]),
            CancellationToken.None);
    }

    /// <summary>
    /// Значення комірок усіх екземплярів документа (Q-17: і екземпляра-власника) і журнал документа (без часу й
    /// ідентифікаторів).
    /// </summary>
    private async Task<string> StateAsync(Stand stand)
    {
        var cells = await ScalarAsync(
            "SELECT STRING_AGG(CONCAT(r.PeriodKey, N'@', r.RowDefId, N':', c.Ordinal, N'=', v.ValueNumeric, N'/', v.ValueString), N';') "
            + "WITHIN GROUP (ORDER BY r.PeriodKey, r.RowDefId, c.Ordinal) "
            + "FROM doc.CellValue v JOIN doc.TableRow r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId "
            + "JOIN cfg.ColumnDef c ON c.Id = v.ColumnDefId "
            + "WHERE r.TableInstanceId IN (SELECT t.Id FROM doc.TableInstance t "
            + $"WHERE t.DocumentId = {stand.Chain.DocumentId})");
        var audit = await ScalarAsync(
            "SELECT STRING_AGG(CONCAT(Origin, N':', NewValue), N';') WITHIN GROUP (ORDER BY Id) "
            + $"FROM aud.CellChange WHERE DocumentId = {stand.Chain.DocumentId}");
        var touched = await ScalarAsync(
            $"SELECT CASE WHEN ModifiedByUserId = CreatedByUserId THEN 0 ELSE 1 END FROM doc.Document WHERE Id = {stand.Chain.DocumentId}");
        return $"{cells}|{audit}|{Convert.ToString(touched, CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// ✎ integ-calc-trigger-batch: черга в БД — пакет ставить ті самі задачі перерахунку формул (ціль, стан, payload з
    /// насінням і позначками, автор), що й поштучна постановка (старий шлях), але ОДНИМ зверненням на весь пакет.
    /// </summary>
    [Fact]
    public async Task Черга_в_БД_пакет_ставить_ті_самі_задачі_перерахунку_одним_зверненням()
    {
        Case[] cases = [Case.Open, Case.ClosedPeriod, Case.OpenSecond, Case.Routed, Case.RoutedOwnerClosed, Case.InvalidValue];
        var singles = await ArrangeAsync(cases);
        var batched = await ArrangeAsync(cases);
        try
        {
            var enqueues = new CommandTally();
            using var counter = new SqlClientCommandCounter(
                enqueues, c => c.CommandText.Contains("ecr:jobqueue-enqueue", StringComparison.Ordinal));

            // Старий шлях — та сама черга, поштучна постановка (EnqueuesInBatch = false); новий — пакетна.
            await WriteBatchAsync(singles, batchEnqueue: false);
            var singleEnqueues = enqueues.Snapshot().Total;
            enqueues.Reset();
            await WriteBatchAsync(batched, batchEnqueue: true);
            var batchEnqueues = enqueues.Snapshot().Total;
            var one = await QueuedFormulaJobsAsync(singles.Stands);
            var many = await QueuedFormulaJobsAsync(batched.Stands);
            Assert.True(one.SequenceEqual(many), string.Join('\n', one) + "\n≠\n" + string.Join('\n', many));
            Assert.True(one.Count >= 3, string.Join(" | ", one)); // три відкриті екземпляри ставлять задачу (інакше рівність порожніх)
            Assert.True(singleEnqueues >= one.Count, $"{singleEnqueues} < {one.Count}");
            Assert.Equal(1, batchEnqueues);
        }
        finally
        {
            await RevokeAsync(singles.RoleId);
            await RevokeAsync(batched.RoleId);
        }

        async Task WriteBatchAsync(Arranged arranged, bool batchEnqueue)
        {
            await using var provider = BuildProvider(databaseQueue: true, batchEnqueue);
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationBatchAsync(
                [.. arranged.Stands.Select(s => new IntegrationInstanceWrite(
                    s.Chain.DocumentId, s.Chain.TableInstanceId, s.Chain.PeriodKey, Cells(s)))],
                CancellationToken.None);
        }
    }

    /// <summary>
    /// Задачі перерахунку формул документів стендів: ціль, стан, автор і payload, де ідентифікатори документа,
    /// екземплярів, рядків і колонок замінено мітками стенду (два набори мають різні ідентифікатори); рядки черги прибрано.
    /// </summary>
    private async Task<List<string>> QueuedFormulaJobsAsync(IReadOnlyList<Stand> stands)
    {
        var jobs = new List<string>();
        for (var i = 0; i < stands.Count; i++)
        {
            var documentId = stands[i].Chain.DocumentId;
            var labels = new Dictionary<string, string>(StringComparer.Ordinal) { [$"d{documentId}"] = "D" };
            var instances = await ScalarAsync(
                $"SELECT STRING_AGG(CONVERT(varchar(20), Id), ',') WITHIN GROUP (ORDER BY PeriodKey, Id) FROM doc.TableInstance WHERE DocumentId = {documentId}");
            var rows = await ScalarAsync(
                "SELECT STRING_AGG(CONVERT(varchar(20), r.Id), ',') WITHIN GROUP (ORDER BY r.PeriodKey, r.RowDefId, r.Id) FROM doc.TableRow r "
                + $"WHERE r.TableInstanceId IN (SELECT Id FROM doc.TableInstance WHERE DocumentId = {documentId})");
            Label(labels, "t", instances as string, "T");
            Label(labels, "r", rows as string, "R");
            Label(labels, "c", string.Join(',', stands[i].Chain.ColumnDefIds), "C");

            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
            var lane = DbBackgroundJobScheduler.TargetKeyOf<IFormulaRecalculationJob>(string.Empty);
            var queued = await db.JobProgresses.Where(j => j.DocumentId == documentId && j.TargetKey!.StartsWith(lane))
                .OrderBy(j => j.TargetKey).Select(j => j.TargetKey + "|" + j.State + "|" + j.CreatedByUserId + "|" + j.Payload)
                .ToListAsync();
            jobs.AddRange(queued.Select(q => $"{i}:" + Ids().Replace(q, m => labels.TryGetValue(
                $"{KindOf(m.Groups["k"].Value)}{m.Groups["v"].Value}", out var label) ? m.Groups["p"].Value + label : m.Value)));
            await db.JobProgresses.Where(j => j.DocumentId == documentId && j.TargetKey!.StartsWith(lane)).ExecuteDeleteAsync();
        }

        return jobs;

        static void Label(Dictionary<string, string> labels, string kind, string? ids, string prefix)
        {
            var list = (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
            for (var n = 0; n < list.Length; n++)
            {
                labels[$"{kind}{list[n]}"] = $"{prefix}{n}";
            }
        }

        static string KindOf(string key) => key.ToUpperInvariant() switch
        {
            "DOCUMENTID" or "DOC" => "d",
            "TABLEINSTANCEID" => "t",
            "ROWID" => "r",
            _ => "c",
        };
    }

    /// <summary>A command that reads <c>doc.CellValue</c>, whatever it starts with; the target of a write is not a read.</summary>
    [GeneratedRegex(@"(?<!DELETE\s+)\b(FROM|JOIN)\s+\[?doc\]?\.\[?CellValue\b", RegexOptions.IgnoreCase)]
    private static partial Regex CellRead();

    [GeneratedRegex("(?<p>(?<k>documentId|tableInstanceId|rowId|columnDefId)\"?:|(?<k>doc))(?<v>\\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex Ids();

    /// <summary>Контейнер як у проді: застосунок + інфраструктура + обгортка автора задачі.</summary>
    private ServiceProvider BuildProvider(
        bool databaseQueue = false, bool batchEnqueue = true, Func<Task>? beforeLocks = null, List<string>? calls = null,
        Func<Task>? beforeRelease = null)
    {
        var configuration = Substitute.For<IConfiguration>();
        configuration[Arg.Any<string>()].Returns((string?)null);

        // Q-17: маршрутизація місячних стовпців (вимкнена — поведінка до Q-17; на інші випадки пакета не впливає).
        configuration["Collection:MonthColumnRouting"].Returns("true");
        var connectionStrings = Substitute.For<IConfigurationSection>();
        connectionStrings["Ecr"].Returns(sql.ConnectionString);
        configuration.GetSection("ConnectionStrings").Returns(connectionStrings);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrApplication();
        services.AddEcrInfrastructure(configuration);
        services.AddScoped<JobActorScope>();
        services.AddScoped<ICurrentUser>(sp => new JobAwareCurrentUser(new NoHttpRequestUser(), sp.GetRequiredService<JobActorScope>()));

        if (beforeLocks is not null || calls is not null)
        {
            var gate = services.Last(s => s.ServiceType == typeof(ISheetEditGate)).ImplementationType!;
            services.AddScoped<ISheetEditGate>(sp => HookedGate.Over(
                (ISheetEditGate)ActivatorUtilities.CreateInstance(sp, gate), beforeLocks, calls));
        }

        if (beforeRelease is not null)
        {
            services.AddScoped(sp => HookedWaitingStore.Over(new WaitingValueStore(sp.GetRequiredService<EcrDbContext>()), beforeRelease));
        }

        // ⚠ Черга перерахунку — підробка (див. IntegrationRowUpsertTests); databaseQueue — справжня черга в БД.
        if (databaseQueue)
        {
            services.AddScoped<IBackgroundJobScheduler>(sp =>
            {
                var db = sp.GetRequiredService<EcrDbContext>();
                return new DbBackgroundJobScheduler(
                    new DbJobQueue(db, new SystemClock()),
                    new QuartzJobScheduler(null, new JobProgressStore(db), new SystemClock()),
                    new JobQueueSignal()) { BatchEnqueue = batchEnqueue };
            });
        }
        else
        {
            services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        }
        return services.BuildServiceProvider();
    }

    private Task RevokeAsync(int roleId)
        => ExecuteAsync(
            $"DELETE FROM sec.ResourceGrant WHERE RoleId = {roleId}; "
            + $"DELETE FROM sec.RolePermission WHERE RoleId = {roleId}; "
            + $"DELETE FROM sec.RoleAssignment WHERE RoleId = {roleId}; "
            + $"DELETE FROM sec.Role WHERE Id = {roleId};");

    private async Task<object?> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class NoHttpRequestUser : ICurrentUser
    {
        public int? UserId => null;

        public string? UserName => null;

        public string CorrelationId => throw new InvalidOperationException("ICurrentUser поза запитом.");

        public string Language => "en";

        public IReadOnlyList<string> GroupSids => [];
    }
}
