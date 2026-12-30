// tests/Ecr.Infrastructure.Tests/Jobs/CrossPeriodRecalculationSqlTests.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// WW-03, наскрізно на справжньому SQL: 7.0 періоду m читає колонку місяця k з періоду k того ж документа
/// через <c>[Period:#k]</c>; правка періоду k перераховує період-читач; закритий період і поданий аркуш
/// (знімок) не перераховуються.
/// </summary>
/// <remarks>
/// ⛔ Що було: документ-місяць ізольований — 7.0 періоду m бачила лише свій екземпляр Water Report (інші місяці
/// порожні), а правка періоду k не перераховувала читачів (G2). Формула тут — <c>[Period:#3].[IN]</c> у
/// колонці OUT: періоди 3 (власний), 5 і 7 читають IN періоду 3.
/// </remarks>
[Collection("SqlServer")]
public sealed class CrossPeriodRecalculationSqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);
    private const int FormulaId = 920_301;
    private const int May = 202605;
    private const int July = 202607;
    private const decimal StaleOutput = -1m;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "WW-03")]
    public async Task Період_5_читає_колонку_періоду_3_а_правка_періоду_3_перераховує_5_і_7()
    {
        var world = await ArrangeAsync();

        // 1. Повний перерахунок періоду 5: OUT = IN періоду 3 (30), а НЕ IN власного (50).
        await using (var db = world.Builder.CreateContext())
        {
            await Formulas(db, world).RecalculateAllAsync(
                world.Doc.DocumentId, new PeriodKey(May), CancellationToken.None);
        }

        Assert.Equal(30m, await OutputAsync(world, May));

        // 2. Правка IN у періоді 3 (PATCH → задача каскаду). Читачі 5 і 7 ставляться coalesced.
        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 33 WHERE PeriodKey = 202603 AND TableRowId = {world.Doc.RowIds[0]} " +
            $"AND ColumnDefId = {world.Doc.ColumnDefIds[1]}");

        var enqueued = new List<(string Target, string Payload)>();
        var progress = await RunJobAsync(
            world, enqueued,
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, 202603, [new DirtyCell(world.Doc.RowIds[0], world.Doc.ColumnDefIds[1])]));

        // Власний період (3): абсолютне посилання на себе йде через звичайний план.
        Assert.Equal(33m, await OutputAsync(world, 202603));

        // L2: читачі НЕ ставляться окремими задачами — той самий прохід дораховує 5 і 7 під тим самим локом.
        Assert.Empty(enqueued);
        Assert.Equal(33m, await OutputAsync(world, May));
        Assert.Equal(33m, await OutputAsync(world, July));

        // Підсумок: по одній комірці в кожному з трьох періодів, періоди названі (для клієнта, L3).
        Assert.Equal(3, progress.Written);
        Assert.Equal([202603, May, July], progress.Periods);
    }

    /// <summary>
    /// Somebody has written the same number into May since the pass worked it out: the pass writes nothing there, and still names
    /// the month as changed - the documents that read it hear of it from nobody else.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "WW-03")]
    public async Task A_month_with_the_same_number_written_meanwhile_is_told_and_not_written_again()
    {
        var world = await ArrangeAsync();
        var progress = await RunJobAsync(
            world, [],
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, 202603, [new DirtyCell(world.Doc.RowIds[0], world.Doc.ColumnDefIds[1])]),
            period => period != May
                ? Task.CompletedTask
                : ExecuteAsync(
                    $"UPDATE doc.CellValue SET ValueNumeric = 30 WHERE PeriodKey = {May} AND ColumnDefId = {world.Doc.ColumnDefIds[2]} "
                    + $"AND TableDefId = {world.Doc.TableDefId}"));

        Assert.Equal(30m, await OutputAsync(world, May));
        Assert.Equal(2, progress.Written);
        Assert.Equal([202603, May, July], progress.Periods);
    }

    /// <summary>
    /// The document lock is lost when May is about to be written and July still waits for its turn. March is committed, so the
    /// repeated job of the edit finds it unchanged and leads nowhere: both months have to be queued, each once, and a lost lock
    /// is no failure of May, whose chain must not get shorter by it.
    /// </summary>
    /// <remarks>Mutation: no <c>catch (JobDeferredException)</c> in the job - May is queued with one more hop.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "WW-03")]
    public async Task A_lock_lost_before_the_second_month_queues_it_and_every_later_one()
    {
        var world = await ArrangeAsync();
        var asked = new List<int>();
        var enqueued = new List<(string Target, string Payload)>();
        await Assert.ThrowsAsync<JobDeferredException>(() => RunJobAsync(
            world, enqueued,
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, 202603, [new DirtyCell(world.Doc.RowIds[0], world.Doc.ColumnDefIds[1])]),
            period =>
            {
                asked.Add(period);
                return period == May
                    ? LockSessions.EndAsync(sql.ConnectionString, RecalculationDocumentLock.Resource(world.Doc.DocumentId))
                    : Task.CompletedTask;
            }));

        Assert.Equal([202603, May], asked);
        Assert.Equal(
            (30m, StaleOutput, StaleOutput),
            (await OutputAsync(world, 202603), await OutputAsync(world, May), await OutputAsync(world, July)));
        Assert.Equal([(May, 1), (July, 1)], enqueued.Select(e => MonthAndHops(e.Payload)).Order());

        static (int Month, int Hops) MonthAndHops(string payload)
        {
            using var job = JsonDocument.Parse(payload);
            var source = Assert.Single(job.RootElement.GetProperty("Cells").EnumerateArray());
            return (job.RootElement.GetProperty("PeriodKey").GetInt32(), source.GetProperty("Hops").GetInt32());
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "WW-03")]
    public async Task Закритий_період_читач_не_ставиться_і_не_перераховується()
    {
        var world = await ArrangeAsync();
        await using (var setup = world.Builder.CreateContext())
        {
            var july = await setup.Periods.SingleAsync(
                p => p.ProjectId == world.Doc.ProjectId && p.PeriodKeyValue == July);
            july.AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
            await setup.SaveChangesAsync();
        }

        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 33 WHERE PeriodKey = 202603 AND TableRowId = {world.Doc.RowIds[0]} " +
            $"AND ColumnDefId = {world.Doc.ColumnDefIds[1]}");

        var enqueued = new List<(string Target, string Payload)>();
        await RunJobAsync(
            world, enqueued,
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, 202603, [new DirtyCell(world.Doc.RowIds[0], world.Doc.ColumnDefIds[1])]));

        // «Закриті періоди автоматично не перераховуються ніколи»: 5 дораховано, закритий 7 — ні.
        Assert.Empty(enqueued);
        Assert.Equal(33m, await OutputAsync(world, May));
        Assert.Equal(StaleOutput, await OutputAsync(world, July));
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 1 і 4): проєкт активний, вікно відкрите —
    /// каскад залежних даних перераховує читача й у місяці, ЗАКРИТОМУ ДЛЯ ВВОДУ (липень), а його чернетка отримує запис
    /// «перераховано після закриття вводу»; відкритий травень — без запису.
    /// </summary>
    /// <remarks>⛔ Червоне без зміни: закритий липень каскад обминав (OUT лишався −1). Контроль поза вікном — тест вище.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Вікно_каскад_перераховує_читача_в_місяці_закритому_для_вводу_з_позначкою_чернетки()
    {
        var world = await ArrangeAsync();
        await using (var setup = world.Builder.CreateContext())
        {
            var project = await setup.Projects.Include(p => p.Periods).SingleAsync(p => p.Id == world.Doc.ProjectId);
            project.Activate(Now.AddDays(-1));
            project.Periods.Single(p => p.PeriodKeyValue == July).AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
            await setup.SaveChangesAsync();
        }

        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 33 WHERE PeriodKey = 202603 AND TableRowId = {world.Doc.RowIds[0]} " +
            $"AND ColumnDefId = {world.Doc.ColumnDefIds[1]}");

        await RunJobAsync(
            world, [],
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, 202603, [new DirtyCell(world.Doc.RowIds[0], world.Doc.ColumnDefIds[1])]));

        Assert.Equal(33m, await OutputAsync(world, May));
        Assert.Equal(33m, await OutputAsync(world, July));
        Assert.Equal(1, await InputClosedMarksAsync(world, July));
        Assert.Equal(0, await InputClosedMarksAsync(world, May));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "WW-03")]
    public async Task Поданий_аркуш_періоду_читача_перераховується_з_позначкою_а_чернетка_без_неї()
    {
        var world = await ArrangeAsync();
        await using (var setup = world.Builder.CreateContext())
        {
            var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, May);
            state.Submit(userId: 5, DateTime.UtcNow);
            setup.ApprovalStates.Add(state);
            await setup.SaveChangesAsync();
        }

        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 33 WHERE PeriodKey = 202603 AND TableRowId = {world.Doc.RowIds[0]} " +
            $"AND ColumnDefId = {world.Doc.ColumnDefIds[1]}");

        var enqueued = new List<(string Target, string Payload)>();
        await RunJobAsync(
            world, enqueued,
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, 202603, [new DirtyCell(world.Doc.RowIds[0], world.Doc.ColumnDefIds[1])]));

        Assert.Empty(enqueued);

        // ✎ B79 (Q10; правило людини 07.11 «пропускати лише погоджені; подані — з позначкою») замінює колишнє «подана
        // цифра змінюється лише Reopen» (ФВ-9.17) для каскаду: поданий травень перераховано й позначено «перераховано
        // після подання»; липень (чернетка) оновився без позначки.
        Assert.Equal(33m, await OutputAsync(world, May));
        Assert.Equal(1, await SubmittedMarksAsync(world, May));
        Assert.Equal(33m, await OutputAsync(world, July));
        Assert.Equal(0, await SubmittedMarksAsync(world, July));
    }

    /// <summary>
    /// ✎ D-442 (борг AN-129): правка погоджувача поточного кроку на ПОДАНОМУ аркуші — каскад перераховує формули
    /// саме цього аркуша одразу, а не лише на затвердженні. Справжній <c>SheetEditGate</c> читає <c>Submitted</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація: у <c>RecalculationService.EnterSheetsAsync</c> прибрати гілку <c>approverEditSheets</c> — OUT
    /// лишається −1, тест червоний. Насіння — з JSON (<c>approverSheetDefId</c>), тієї самої форми, яку ставить
    /// <c>PatchCellsHandler</c>: розійдеться ім'я поля — позначка загубиться, і тест так само червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-442")]
    public async Task D442_правка_погоджувача_перераховує_формули_поданого_аркуша_до_затвердження()
    {
        var world = await ArrangeAsync();
        await SetSheetStateAsync(world, approved: false);

        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 33 WHERE PeriodKey = 202603 AND TableRowId = {world.Doc.RowIds[0]} " +
            $"AND ColumnDefId = {world.Doc.ColumnDefIds[1]}");

        var request = JsonSerializer.Deserialize<FormulaRecalculationRequest>(
            $$"""
            {"tableInstanceId":{{world.Doc.TableInstanceId}},"periodKey":202603,
             "cells":[{"rowId":{{world.Doc.RowIds[0]}},"columnDefId":{{world.Doc.ColumnDefIds[1]}},"approverSheetDefId":{{world.Doc.SheetDefId}}}]}
            """,
            WebOptions)!;

        await RunJobAsync(world, [], request);

        Assert.Equal(33m, await OutputAsync(world, 202603));

        // ✎ B79 (Q10): правка самого погоджувача позначки «перераховано після подання» не ставить.
        Assert.Equal(0, await SubmittedMarksAsync(world, 202603));
    }

    /// <summary>
    /// ✎ B79 (Q10; правило людини 07.11) змінює D-442 для звичайної правки: поданий аркуш, який погоджувач НЕ правив
    /// (насіння без позначки погоджувача), каскад тепер перераховує — з позначкою «перераховано після подання».
    /// Затверджений не пишеться навіть із позначкою погоджувача (затвердження вже перерахувало його під своїм
    /// блокуванням) і позначки не отримує.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутації: у <c>RecalculationService.RecalculateAsync</c> передати <c>writeSubmitted: false</c> — червоніє рядок
    /// «поданий»; у <c>EnterSheetsAsync</c> дозволити <c>Approved</c> — рядок «затверджений».
    /// </remarks>
    [Theory]
    [InlineData(false, false, 33, 1)]
    [InlineData(true, true, -1, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-442")]
    public async Task D442_поданий_без_правки_погоджувача_перераховується_з_позначкою_а_затверджений_каскад_пропускає(
        bool approved, bool marked, int expectedOutput, int expectedMarks)
    {
        var world = await ArrangeAsync();
        await SetSheetStateAsync(world, approved);

        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 33 WHERE PeriodKey = 202603 AND TableRowId = {world.Doc.RowIds[0]} " +
            $"AND ColumnDefId = {world.Doc.ColumnDefIds[1]}");

        await RunJobAsync(
            world, [],
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, 202603,
                [new DirtyCell(
                    world.Doc.RowIds[0], world.Doc.ColumnDefIds[1],
                    ApproverSheetDefId: marked ? world.Doc.SheetDefId : null)]));

        Assert.Equal((decimal)expectedOutput, await OutputAsync(world, 202603));
        Assert.Equal(expectedMarks, await SubmittedMarksAsync(world, 202603));
    }

    /// <summary>✎ B79: скільки записів «перераховано після подання» має аркуш документа за період.</summary>
    private async Task<int> SubmittedMarksAsync(World world, int period)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'SheetRecalc' " +
            "AND Operation = N'RecalculatedAfterSubmission' " +
            $"AND CorrelationId = N'sheet-recalc:{world.Doc.DocumentId}:{world.Doc.SheetDefId}:{period}'";
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>✎ recalc-window: скільки записів «перераховано після закриття вводу» має аркуш документа за період.</summary>
    private async Task<int> InputClosedMarksAsync(World world, int period)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'SheetRecalc' " +
            "AND Operation = N'RecalculatedAfterInputClosed' " +
            $"AND CorrelationId = N'sheet-recalc:{world.Doc.DocumentId}:{world.Doc.SheetDefId}:{period}'";
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Аркуш документа за березень — поданий (або затверджений).</summary>
    private static async Task SetSheetStateAsync(World world, bool approved)
    {
        await using var setup = world.Builder.CreateContext();
        var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, 202603);
        state.Submit(userId: 5, DateTime.UtcNow);
        if (approved)
        {
            state.Approve(userId: 5, DateTime.UtcNow);
        }

        setup.ApprovalStates.Add(state);
        await setup.SaveChangesAsync();
    }

    /// <summary>
    /// The five writers of formula cells when the month is closed (project window ended) or the project archived AFTER the run
    /// checked it: an archive refuses all of them; a closed month refuses the recalculation and a reader of another month, and
    /// lets through the user's own edit and the submit lock (their rule is their own, see <c>RecalculationService</c>).
    /// </summary>
    /// <param name="writer">Entry point.</param>
    /// <param name="closedMayWrite">Whether it writes into a closed month.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("all", false)]
    [InlineData("reader", false)]
    [InlineData("edit", true)]
    [InlineData("submitLock", true)]
    [InlineData("submit", true)]
    public async Task Every_formula_writer_re_checks_the_month_in_its_transaction(string writer, bool closedMayWrite)
    {
        var world = await ArrangeAsync();
        var key = writer == "reader" ? July : 202603;
        var before = await OutputAsync(world, key);
        await using (var setup = world.Builder.CreateContext())
        {
            (await setup.Periods.SingleAsync(p => p.ProjectId == world.Doc.ProjectId && p.PeriodKeyValue == key))
                .AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
            await setup.SaveChangesAsync();
        }

        await ExecuteAsync($"UPDATE doc.Project SET IsArchiving = 1 WHERE Id = {world.Doc.ProjectId}");
        var archived = await Assert.ThrowsAsync<BusinessRuleException>(() => WriteAsync(world, writer, key));
        Assert.Equal("err.ECR-CALC-4221.projectArchived", archived.Details?["messageKey"]);
        Assert.Equal(before, await OutputAsync(world, key));

        await ExecuteAsync($"UPDATE doc.Project SET IsArchiving = 0 WHERE Id = {world.Doc.ProjectId}");
        if (closedMayWrite)
        {
            await WriteAsync(world, writer, key);
            Assert.Equal(30m, await OutputAsync(world, key));
        }
        else
        {
            await Assert.ThrowsAsync<ConcurrencyConflictException>(() => WriteAsync(world, writer, key));
            Assert.Equal(before, await OutputAsync(world, key));
        }
    }

    private static DirtySet Dirty(TestDocument doc, PeriodKey period)
    {
        var dirty = new DirtySet();
        dirty.Add(new CellAddress(period, doc.RowIds[0], doc.ColumnDefIds[1]));
        return dirty;
    }

    private static async Task WriteAsync(World world, string writer, int key)
    {
        await using var db = world.Builder.CreateContext();
        var formulas = Formulas(db, world);
        var (doc, period, ct) = (world.Doc, new PeriodKey(key), CancellationToken.None);
        _ = writer switch
        {
            "all" => await formulas.RecalculateAllAsync(doc.DocumentId, period, ct),
            "reader" => await formulas.RecalculateFromOtherPeriodsAsync(
                doc.DocumentId, period, [new CrossPeriodSource(3, doc.TableDefId, doc.ColumnDefIds[1])], ct),
            "edit" => await formulas.RecalculateAsync(
                doc.TableInstanceId, Dirty(doc, period), ct),
            "submitLock" => await formulas.RecalculateSheetUnderSubmitLockAsync(doc.DocumentId, doc.SheetDefId, period, ct),
            _ => (await formulas.RecalculateSheetForSubmitAsync(doc.DocumentId, doc.SheetDefId, period, ct)).Count,
        };
    }

    private async Task<CapturingJobProgress> RunJobAsync(
        World world, List<(string Target, string Payload)> enqueued, FormulaRecalculationRequest request,
        Func<int, Task>? beforeWrite = null)
    {
        await using var db = world.Builder.CreateContext();

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(call =>
            {
                enqueued.Add((call.ArgAt<string>(0), JsonSerializer.Serialize(call.ArgAt<object?>(1))));
                return "job";
            });

        var bulk = new BulkCellLoader(sql.ConnectionString, 1000);
        var periods = Periods(world);
        var versions = Versions(world);
        var fanOut = new CrossPeriodFanOut(
            new RowStore(db, bulk, new TestClock(Now)), versions, periods, jobs, db);

        // ✎ B79: журнал і годинник — як у DI (позначка «перераховано після подання»).
        var job = new FormulaRecalculationJob(
            Formulas(db, world, beforeWrite), db, fanOut, periods, logger: null, audit: new AuditWriter(db), clock: new TestClock(Now));
        var progress = new CapturingJobProgress();
        await job.ExecuteAsync(request, progress, CancellationToken.None);

        return progress;
    }

    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202603, columnCount: 3, rowCount: 1, rowMode: TableRowMode.Dynamic);
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);

        await using (var setup = builder.CreateContext())
        {
            var rowKey = (await setup.TableRows.SingleAsync(
                r => r.Id == doc.RowIds[0] && r.PeriodKeyValue == 202603)).RowKeyValue;

            var march = await setup.Periods.SingleAsync(
                p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == 202603);
            march.AdvanceTo(PeriodState.Open, DateTime.UtcNow);

            foreach (var period in new[] { May, July })
            {
                var key = new PeriodKey(period);
                var entity = new Period(
                    doc.ProjectId, key, (byte)key.Sequence,
                    new DateOnly(key.Year, key.Sequence, 1), new DateOnly(key.Year, key.Sequence, 28));
                entity.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
                setup.Periods.Add(entity);

                var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
                var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
                setup.TableInstances.Add(new TableInstance(key, instanceId, doc.DocumentId, doc.TableDefId, Now));
                setup.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create(rowKey), 1, Now));
                await setup.SaveChangesAsync();

                // Вхід IN = період × 10 / 1000 · 10; число для кожного періоду своє: 30, 50, 70.
                var input = (period % 100) * 10;
                await ExecuteAsync(
                    "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
                    $"({period}, {rowId}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, {input}, 0, 0), " +
                    $"({period}, {rowId}, {doc.ColumnDefIds[2]}, {doc.TableDefId}, {StaleOutput.ToString(CultureInfo.InvariantCulture)}, 1, 0);");
            }

            await setup.SaveChangesAsync();
        }

        await ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
            $"(202603, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 30, 0, 0), " +
            $"(202603, {doc.RowIds[0]}, {doc.ColumnDefIds[2]}, {doc.TableDefId}, {StaleOutput.ToString(CultureInfo.InvariantCulture)}, 1, 0);");

        return new World(builder, doc);
    }

    private static IPeriodStore Periods(World world, EcrDbContext? writeCheck = null, Func<int, Task>? beforeWrite = null)
    {
        var periods = Substitute.For<IPeriodStore>();
        if (writeCheck is not null)
        {
            // The check of the write transaction - the real store on the writer's own context.
            var real = new PeriodStore(writeCheck, new TestClock(Now));
            periods.HoldForRecalculationAsync(world.Doc.DocumentId, Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    if (beforeWrite is not null)
                    {
                        await beforeWrite(call.ArgAt<int>(1));
                    }

                    return await real.HoldForRecalculationAsync(
                        world.Doc.DocumentId, call.ArgAt<int>(1), call.ArgAt<bool>(2), call.ArgAt<CancellationToken>(3));
                });
        }
        periods.FindPeriodBoundsAsync(world.Doc.DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        // Стан береться з бази: закритий липень має бути видно й задачі, і fan-out.
        periods.FindPeriodStateAsync(world.Doc.DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await using var db = world.Builder.CreateContext();
                var key = call.ArgAt<int>(1);
                var state = await db.Periods
                    .Where(p => p.ProjectId == world.Doc.ProjectId && p.PeriodKeyValue == key)
                    .Select(p => (PeriodState?)p.State)
                    .FirstOrDefaultAsync();

                return state;
            });

        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): вікно — теж із бази, тим самим правилом, що
        // справжнє сховище: відкрите лише в АКТИВНОГО проєкту (проєкт тестів — чернетка, доки тест його не активує), тож
        // «закритий період не перераховується» тут — «закритий, вікна немає».
        periods.FindRecalculationWindowAsync(world.Doc.DocumentId, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await using var db = world.Builder.CreateContext();
                var status = await db.Projects
                    .Where(p => p.Id == world.Doc.ProjectId)
                    .Select(p => p.Status)
                    .SingleAsync();
                return status == ProjectStatus.Active
                    ? Ecr.Application.Calculations.RecalculationWindowState.Open
                    : Ecr.Application.Calculations.RecalculationWindowState.Ended;
            });

        return periods;
    }

    private static ITemplateVersionStore Versions(World world)
    {
        var versions = Substitute.For<ITemplateVersionStore>();
        versions.ListFormulaDependenciesAsync(world.Doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(
        [
            // [Period:#3].[IN]: вид 5 (абсолютний період), k = 3 у PeriodOffset.
            FormulaDependency.ForFormula(
                FormulaId, dependsOnKind: 5, world.Doc.TableDefId, rowKey: null, world.Doc.ColumnDefIds[1],
                filterJson: null, periodOffset: 3, sortOrder: 0),
        ]);

        return versions;
    }

    private static RecalculationService Formulas(EcrDbContext db, World world, Func<int, Task>? beforeWrite = null)
    {
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var clock = new TestClock(Now);

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new RecalculationService(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), Periods(world, db, beforeWrite), Metadata(world.Doc),
            Versions(world), new RealFormulaEngine(), units, Substitute.For<IRegistryStore>(), headers,
            new AuditWriter(db), clock, new UnitOfWork(db), new SheetEditGate(db));
    }

    private static IMetadataCache Metadata(TestDocument doc)
    {
        var text = ColumnDefFor(doc, 1, "TXT", CellDataType.String);
        var input = ColumnDefFor(doc, 2, "IN", CellDataType.Decimal);
        var output = ColumnDefFor(doc, 3, "OUT", CellDataType.Decimal);

        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"SH{doc.SheetDefId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Sheet" }), 1);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(sheet, doc.SheetDefId);
        var table = new TableDef(doc.SheetDefId, EcrCode.Create($"TB{doc.TableDefId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Table" }), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(table, doc.TableDefId);
        table.AddColumn(text);
        table.AddColumn(input);
        table.AddColumn(output);

        var formula = new FormulaDef(
            table.Id, FormulaScope.Column, "[Period:#3].[IN]", ExpressionDialect.Template);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(formula, FormulaId);
        formula.AssignColumn(output.Id);
        table.AddFormula(formula);

        sheet.AddTable(table);

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: doc.TemplateVersionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef>
            {
                [text.Id] = text,
                [input.Id] = input,
                [output.Id] = output,
            },
            RowsByKey: new Dictionary<(int, string), RowDef>());

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);
        return metadata;
    }

    private static ColumnDef ColumnDefFor(TestDocument doc, int ordinal, string code, CellDataType type)
    {
        var column = new ColumnDef(doc.TableDefId, EcrCode.Create(code),
            new LocalizedText(new Dictionary<string, string> { ["en"] = code }), ordinal, type);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(column, doc.ColumnDefIds[ordinal - 1]);
        return column;
    }

    private async Task<decimal?> OutputAsync(World world, int period)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT cv.ValueNumeric FROM doc.CellValue cv JOIN doc.TableRow r " +
            $"ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId " +
            $"WHERE cv.PeriodKey = {period} AND cv.ColumnDefId = {world.Doc.ColumnDefIds[2]} " +
            $"AND r.TableInstanceId IN (SELECT Id FROM doc.TableInstance WHERE DocumentId = {world.Doc.DocumentId})";
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? null : (decimal)result;
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record World(TestDocumentBuilder Builder, TestDocument Doc);

}
