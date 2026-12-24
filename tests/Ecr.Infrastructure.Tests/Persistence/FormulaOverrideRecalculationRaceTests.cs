using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ D-461 на справжньому SQL Server: перерахунок НІКОЛИ не перезаписує ручне значення замість формули — ні наявне
/// (позначка прочитана на старті прогону), ні поставлене ПАРАЛЕЛЬНО з прогоном (позначки адрес запису блокуються
/// перед MERGE: <c>IFormulaOverrideStore.LockKeysAsync</c>; правка пише позначку ДО значення).
/// </summary>
/// <remarks>
/// Мутації (локально, не комітяться): у <c>RecalculationService.IsManualTarget</c> не дивитися на <c>overridden</c> —
/// червоніє перший тест (OUT = 20 замість 999); у <c>WriteBatchAsync</c> прибрати <c>LockKeysAsync</c> — червоніє
/// детермінована гонка (прогін, що прочитав позначки до правки, пише обчислене поверх щойно закоміченого ручного).
/// Випадкова гонка (20 ітерацій) таку мутацію ловить не завжди — вікно вузьке; вона стереже відсутність дедлоків і
/// загублених значень у реальному паралелізмі.
/// </remarks>
[Collection("SqlServer")]
public sealed class FormulaOverrideRecalculationRaceTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc);
    private const int FormulaId = 920_461;
    private const decimal Manual = 999m;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-461")]
    public async Task Повний_прогін_не_перезаписує_ручне_значення_а_решту_рядків_рахує()
    {
        var doc = await ArrangeAsync();
        await SetManualAsync(doc, doc.RowIds[0], useLockingOrder: false);

        await using (var db = CreateContext())
        {
            await Service(db, doc).RecalculateAllAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
        }

        Assert.Equal(Manual, await OutputAsync(doc, doc.RowIds[0]));
        Assert.Equal(40m, await OutputAsync(doc, doc.RowIds[1]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-461")]
    public async Task Ручне_значення_паралельне_з_перерахунком_не_перезаписується()
    {
        var doc = await ArrangeAsync();

        for (var i = 0; i < 20; i++)
        {
            await ResetAsync(doc);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recalc = Task.Run(async () =>
            {
                await start.Task;
                await using var db = CreateContext();
                await Service(db, doc).RecalculateAllAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
            });
            var edit = Task.Run(async () =>
            {
                await start.Task;
                await SetManualAsync(doc, doc.RowIds[0], useLockingOrder: true);
            });

            start.SetResult();
            await Task.WhenAll(recalc, edit);

            Assert.True(
                await OutputAsync(doc, doc.RowIds[0]) == Manual,
                $"Ітерація {i}: перерахунок перезаписав ручне значення ({await OutputAsync(doc, doc.RowIds[0])}).");
            Assert.Equal(40m, await OutputAsync(doc, doc.RowIds[1]));
        }
    }

    /// <summary>
    /// Детермінована гонка: прогін уже прочитав позначки (ручного значення ще немає), правка ставить ручне значення й
    /// КОМІТИТЬСЯ, і лише тоді прогін пише. Без блокування позначок перед MERGE прогін перезаписав би ручне обчисленим.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-461")]
    public async Task Ручне_значення_між_читанням_позначок_і_записом_прогону_не_перезаписується()
    {
        var doc = await ArrangeAsync();
        var gate = new GatedStore();

        var recalc = Task.Run(async () =>
        {
            await using var db = CreateContext();
            gate.Inner = new FormulaOverrideStore(db);
            await Service(db, doc, gate).RecalculateAllAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
        });

        await gate.ReadDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await SetManualAsync(doc, doc.RowIds[0], useLockingOrder: true);
        gate.Proceed.SetResult();
        await recalc.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(Manual, await OutputAsync(doc, doc.RowIds[0]));
        Assert.Equal(40m, await OutputAsync(doc, doc.RowIds[1]));
    }

    /// <summary>
    /// ✎ Аудит 31.10 (F3): прогін, що НЕ знає про ручні значення (знімок іншого процесу з прапорцем «вимкнено» у вікні
    /// ревізії, кешоване «позначок немає», прогін, що почався до перемикача): позначок не читає й не блокує. Ручне
    /// значення, що вже стоїть, однаково не перезаписується — сторож у самому MERGE запису комірок.
    /// </summary>
    /// <remarks>Мутаційний доказ: прибрати умову позначки з MERGE <c>NormalizedCellStore.UpsertAsync</c> — OUT = 20.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-461")]
    public async Task Прогін_без_знання_про_позначки_не_перезаписує_ручне_значення()
    {
        var doc = await ArrangeAsync();
        await SetManualAsync(doc, doc.RowIds[0], useLockingOrder: true);

        await using (var db = CreateContext())
        {
            await Service(db, doc, unaware: true).RecalculateAllAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
        }

        Assert.Equal(Manual, await OutputAsync(doc, doc.RowIds[0]));
        Assert.Equal(40m, await OutputAsync(doc, doc.RowIds[1]));
    }

    /// <summary>
    /// ✎ Аудит 31.10 (F3): нова позначка перечитує прапорець формули з БАЗИ (не зі знімка): вимкнений — нічого не
    /// записано, сховище каже «відмова».
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-461")]
    public async Task Нова_позначка_при_вимкненому_в_базі_прапорці_не_ставиться()
    {
        var doc = await ArrangeAsync();
        var formulaId = await InsertFormulaAsync(doc, allow: false);
        var address = new CellAddress(doc.PeriodKey, doc.RowIds[0], doc.ColumnDefIds[2]);
        var mark = new CellFormulaOverride(address, doc.TableInstanceId, "stale", 1, Now);

        await using (var db = CreateContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.False(await new FormulaOverrideStore(db).ApplyAsync([mark], [], CancellationToken.None, [formulaId]));
            await tx.RollbackAsync();
        }

        await ExecuteAsync($"UPDATE cfg.FormulaDef SET AllowManualOverride = 1 WHERE Id = {formulaId}");

        await using (var db = CreateContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.True(await new FormulaOverrideStore(db).ApplyAsync([mark], [], CancellationToken.None, [formulaId]));
            await tx.CommitAsync();
        }

        await using (var db = CreateContext())
        {
            Assert.Single(await new FormulaOverrideStore(db).ReadAsync([address], CancellationToken.None));
        }
    }

    private async Task<int> InsertFormulaAsync(TestDocument doc, bool allow)
    {
        await using var db = CreateContext();
        var formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(doc.ColumnDefIds[2]);
        formula.SetAllowManualOverride(allow);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        return formula.Id;
    }

    /// <summary>Temporary: 20 runs in a row.</summary>
    public static IEnumerable<object[]> Repeats() => Enumerable.Range(1, 20).Select(i => new object[] { i });

    /// <summary>
    /// Two formula passes written in one transaction (the switch of a period), and a manual value set in a table of the SECOND pass while
    /// the first is already written. Nobody loses a deadlock: the marks of every pass come before the rows and the cells of the first.
    /// </summary>
    [Theory]
    [MemberData(nameof(Repeats))]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-461")]
    public async Task A_manual_value_in_the_second_pass_of_a_switch_does_not_deadlock_with_it(int repeat)
    {
        Assert.InRange(repeat, 1, 20);
        var first = await ArrangeAsync();

        // A manual value that stands between the two in the key of the marks: the range lock of the first pass ends at it. Without it the
        // lock covers the place of the new mark as well, and the edit waits with nothing in its hands.
        var between = await ArrangeAsync();
        await SetManualAsync(between, between.RowIds[0], useLockingOrder: true);
        var second = await ArrangeAsync();
        await using var db = CreateContext();
        var locks = new GatedStore { Inner = new FormulaOverrideStore(db) };
        locks.Proceed.SetResult();
        var service = Service(db, first, locks);
        using var deferral = service.BeginDeferredWrites();
        await service.RecalculateAllAsync(first.DocumentId, first.PeriodKey, CancellationToken.None);
        await Service(db, second, locks).RecalculateAllAsync(second.DocumentId, second.PeriodKey, CancellationToken.None);

        var attempts = 0;
        var passes = 0;
        Task<Exception?>? edit = null;
        var error = await Record.ExceptionAsync(() => new UnitOfWork(db).ExecuteInTransactionAsync(
            async token =>
            {
                attempts++;
                await service.ApplyDeferredAsync(
                    deferral, first.PeriodKey.Value, new FormulaWriteOutputs(), token,
                    async _ =>
                    {
                        if (++passes == 2)
                        {
                            edit = Task.Run(() => Record.ExceptionAsync(() => EditAsync(second)));
                            await WaitUntilBlockedAsync(edit);
                        }
                    });
            },
            CancellationToken.None));

        Assert.NotNull(edit);
        var editError = await edit;
        Assert.True(
            error is null && editError is null && attempts == 1,
            $"calculation: {error?.Message}; edit: {editError?.Message}; attempts {attempts}");
        Assert.Equal(Manual, await OutputAsync(second, second.RowIds[0]));
        Assert.Equal(40m, await OutputAsync(second, second.RowIds[1]));
        Assert.Equal(20m, await OutputAsync(first, first.RowIds[0]));
        Assert.Equal(1, locks.LockCommands); // for both passes together

        // As PatchCellsHandler: the mark, then the row and the cell, one transaction.
        async Task EditAsync(TestDocument doc)
        {
            await using var other = CreateContext();
            await using var tx = await other.Database.BeginTransactionAsync();
            var address = new CellAddress(doc.PeriodKey, doc.RowIds[0], doc.ColumnDefIds[2]);
            await new FormulaOverrideStore(other).ApplyAsync(
                [new CellFormulaOverride(address, doc.TableInstanceId, "race", 1, Now)], [], CancellationToken.None);
            await new NormalizedCellStore(other).ApplyAsync(
                new CellChangeSet(
                    doc.TableInstanceId, [new CellRecord(address, doc.TableDefId, new CellValueData { ValueNumeric = Manual })],
                    [], [doc.RowIds[0]], 1, false),
                CancellationToken.None);
            await tx.CommitAsync();
        }

        async Task WaitUntilBlockedAsync(Task writer)
        {
            await using var watch = new SqlConnection(sql.ConnectionString);
            await watch.OpenAsync();
            for (var i = 0; i < 200 && !writer.IsCompleted; i++)
            {
                await using var command = watch.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id <> 0 AND database_id = DB_ID()";
                if ((int)(await command.ExecuteScalarAsync())! > 0)
                {
                    return;
                }

                await Task.Delay(50);
            }
        }
    }

    /// <summary>
    /// A switch that writes 6,200 cells between 6,200 manual values (every second row) locks as many marks. At about 5,000 locks of one
    /// statement the server locks the whole table instead, and then no other document can set a manual value until the switch commits.
    /// </summary>
    /// <param name="passes">One document with all the rows, or two documents with half of them each (one switch, two passes).</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-461")]
    public async Task A_switch_over_many_manual_values_does_not_lock_the_marks_of_other_documents(int passes)
    {
        const int calculated = 6_200;
        var documents = new List<TestDocument>();
        for (var i = 0; i < passes; i++)
        {
            documents.Add(await ArrangeEverySecondManualAsync(rows: 2 * calculated / passes));
        }

        // The last row of each document has a manual value, so the range locks of the switch end inside its own documents.
        var stranger = await ArrangeAsync();
        await using var db = CreateContext();
        var service = Service(db, documents[0]);
        using var deferral = service.BeginDeferredWrites();
        foreach (var doc in documents)
        {
            await (doc == documents[0] ? service : Service(db, doc)).RecalculateAllAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
        }

        var written = 0;
        var locks = "";
        Exception? editError = null;
        await new UnitOfWork(db).ExecuteInTransactionAsync(
            async token =>
            {
                written = await service.ApplyDeferredAsync(
                    deferral, stranger.PeriodKey.Value, new FormulaWriteOutputs(), token, _ => Task.CompletedTask);
                locks = await LocksOnMarksAsync();
                editError = await Record.ExceptionAsync(EditStrangerAsync);
            },
            CancellationToken.None);

        Assert.Equal(calculated, written);
        Assert.True(editError is null, $"Edit of another document: {editError?.Message}\nLocks on the marks: {locks}");
        Assert.DoesNotContain("OBJECT", locks, StringComparison.Ordinal);
        Assert.Equal(Manual, await OutputAsync(stranger, stranger.RowIds[0]));

        async Task EditStrangerAsync()
        {
            await using var other = CreateContext();
            await other.Database.OpenConnectionAsync();
            await other.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 3000");
            await using var tx = await other.Database.BeginTransactionAsync();
            var address = new CellAddress(stranger.PeriodKey, stranger.RowIds[0], stranger.ColumnDefIds[2]);
            await new FormulaOverrideStore(other).ApplyAsync(
                [new CellFormulaOverride(address, stranger.TableInstanceId, "race", 1, Now)], [], CancellationToken.None);
            await new NormalizedCellStore(other).ApplyAsync(
                new CellChangeSet(
                    stranger.TableInstanceId,
                    [new CellRecord(address, stranger.TableDefId, new CellValueData { ValueNumeric = Manual })],
                    [], [stranger.RowIds[0]], 1, false),
                CancellationToken.None);
            await tx.CommitAsync();
        }

        // The locks of the table of marks by kind; an OBJECT lock other than an intent lock is a lock of the whole table.
        async Task<string> LocksOnMarksAsync()
        {
            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COALESCE(STRING_AGG(CONCAT(x.resource_type, ' ', x.request_mode, ' ', x.n), '; '), '')
                  FROM (SELECT l.resource_type, l.request_mode, COUNT(*) AS n
                          FROM sys.dm_tran_locks AS l
                          LEFT JOIN sys.partitions AS p ON p.hobt_id = l.resource_associated_entity_id AND l.resource_type = 'KEY'
                         WHERE l.resource_database_id = DB_ID()
                           AND ((l.resource_type = 'KEY' AND p.object_id = OBJECT_ID('doc.CellFormulaOverride'))
                             OR (l.resource_type = 'OBJECT' AND l.request_mode NOT IN ('IS', 'IU', 'IX', 'Sch-S')
                                 AND l.resource_associated_entity_id = OBJECT_ID('doc.CellFormulaOverride')))
                         GROUP BY l.resource_type, l.request_mode) AS x
                """;
            return (string)(await command.ExecuteScalarAsync())!;
        }
    }

    private async Task<TestDocument> ArrangeEverySecondManualAsync(int rows)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(columnCount: 3, rowCount: rows, rowMode: TableRowMode.Dynamic, ct: CancellationToken.None);
        await ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) " +
            $"SELECT PeriodKey, Id, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 10, 0, 0 FROM doc.TableRow " +
            $"WHERE PeriodKey = {doc.PeriodKey.Value} AND TableInstanceId = {doc.TableInstanceId}; " +
            "INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetAt, SetByUserId, SourceKind) " +
            $"SELECT r.PeriodKey, r.Id, {doc.ColumnDefIds[2]}, r.TableInstanceId, N'race', '2026-02-01', 1, 0 " +
            "FROM (SELECT PeriodKey, Id, TableInstanceId, ROW_NUMBER() OVER (ORDER BY Id) AS n FROM doc.TableRow " +
            $"WHERE PeriodKey = {doc.PeriodKey.Value} AND TableInstanceId = {doc.TableInstanceId}) AS r WHERE r.n % 2 = 0;");
        return doc;
    }

    /// <summary>Сховище, що зупиняє прогін одразу після читання позначок на старті.</summary>
    private sealed class GatedStore : IFormulaOverrideStore
    {
        public FormulaOverrideStore Inner { get; set; } = null!;
        public TaskCompletionSource ReadDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int LockCommands { get; private set; }
        public TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlySet<CellAddress>> ReadKeysAsync(
            IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct)
        {
            var keys = await Inner.ReadKeysAsync(tableInstanceIds, periodKey, ct);
            ReadDone.TrySetResult();
            await Proceed.Task.WaitAsync(ct);
            return keys;
        }

        public Task<bool> AnyForVersionAsync(int templateVersionId, CancellationToken ct)
            => Inner.AnyForVersionAsync(templateVersionId, ct);

        public Task<IReadOnlySet<CellAddress>> LockKeysAsync(IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
        {
            LockCommands++;
            return Inner.LockKeysAsync(addresses, ct);
        }

        public Task<FormulaOverrideTarget?> FindFormulaAsync(int templateVersionId, int formulaId, CancellationToken ct)
            => Inner.FindFormulaAsync(templateVersionId, formulaId, ct);

        public Task SetAllowManualOverrideAsync(int formulaId, bool allow, CancellationToken ct)
            => Inner.SetAllowManualOverrideAsync(formulaId, allow, ct);

        public Task<FormulaOverrideCounts> CountAsync(FormulaOverrideTarget target, CancellationToken ct)
            => Inner.CountAsync(target, ct);

        public Task<IReadOnlyList<FormulaOverrideMark>> ReadInstanceAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
            => Inner.ReadInstanceAsync(tableInstanceId, periodKey, ct);

        public Task<IReadOnlyList<(long RowId, int ColumnId)>> ReadInstanceCellsAsync(
            long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
            => Inner.ReadInstanceCellsAsync(tableInstanceId, periodKey, ct);

        public Task<IReadOnlyList<(string RowKey, int ColumnId)>> ReadRoutedInstanceCellsAsync(
            long tableInstanceId, long documentId, int tableDefId, PeriodKey periodKey,
            IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct)
            => Inner.ReadRoutedInstanceCellsAsync(tableInstanceId, documentId, tableDefId, periodKey, ownerPeriods, ct);

        public Task<IReadOnlyDictionary<CellAddress, CellFormulaOverride>> ReadAsync(
            IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
            => Inner.ReadAsync(addresses, ct);

        public Task<IReadOnlyList<RoutedOverrideMark>> ReadRoutedInstanceAsync(
            long tableInstanceId, long documentId, int tableDefId, PeriodKey periodKey,
            IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct)
            => Inner.ReadRoutedInstanceAsync(tableInstanceId, documentId, tableDefId, periodKey, ownerPeriods, ct);

        public Task<IReadOnlyList<ProjectFormulaOverride>> ReadProjectAsync(int projectId, CancellationToken ct)
            => Inner.ReadProjectAsync(projectId, ct);

        public Task ReleaseAsync(IReadOnlyList<CellAddress> addresses, CancellationToken ct)
            => Inner.ReleaseAsync(addresses, ct);

        public Task<bool> ApplyAsync(
            IReadOnlyList<CellFormulaOverride> upserts, IReadOnlyList<CellAddress> removals, CancellationToken ct,
            IReadOnlyCollection<int>? allowingFormulaIds = null)
            => Inner.ApplyAsync(upserts, removals, ct, allowingFormulaIds);
    }

    private async Task<TestDocument> ArrangeAsync()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(columnCount: 3, rowCount: 2, rowMode: TableRowMode.Dynamic, ct: CancellationToken.None);
        await ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
            $"({doc.PeriodKey.Value}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 10, 0, 0), " +
            $"({doc.PeriodKey.Value}, {doc.RowIds[1]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 20, 0, 0);");
        return doc;
    }

    private Task ResetAsync(TestDocument doc)
        => ExecuteAsync(
            $"DELETE FROM doc.CellFormulaOverride WHERE TableInstanceId = {doc.TableInstanceId}; " +
            $"DELETE FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} AND ColumnDefId = {doc.ColumnDefIds[2]} " +
            $"AND TableRowId IN ({doc.RowIds[0]}, {doc.RowIds[1]});");

    /// <summary>
    /// Те, що робить <c>PatchCellsHandler</c>: позначка (через сховище) і ручне значення — однією транзакцією; з
    /// <paramref name="useLockingOrder"/> — у бойовому порядку (позначка ПЕРЕД значенням).
    /// </summary>
    private async Task SetManualAsync(TestDocument doc, long rowId, bool useLockingOrder)
    {
        await using var db = CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var address = new CellAddress(doc.PeriodKey, rowId, doc.ColumnDefIds[2]);
        var store = new FormulaOverrideStore(db);
        var mark = new CellFormulaOverride(address, doc.TableInstanceId, "race", 1, Now);

        if (useLockingOrder)
        {
            await store.ApplyAsync([mark], [], CancellationToken.None);
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             MERGE doc.CellValue WITH (HOLDLOCK) AS t
             USING (SELECT {doc.PeriodKey.Value} AS p, {rowId} AS r, {doc.ColumnDefIds[2]} AS c) AS s
                ON t.PeriodKey = s.p AND t.TableRowId = s.r AND t.ColumnDefId = s.c
             WHEN MATCHED THEN UPDATE SET ValueNumeric = {Manual}, IsCalculated = 0, IsEmpty = 0
             WHEN NOT MATCHED THEN INSERT (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                  VALUES (s.p, s.r, s.c, {doc.TableDefId}, {Manual}, 0, 0);
             """);

        if (!useLockingOrder)
        {
            await store.ApplyAsync([mark], [], CancellationToken.None);
        }

        await tx.CommitAsync();
    }

    private static RecalculationService Service(
        EcrDbContext db, TestDocument doc, IFormulaOverrideStore? store = null, bool unaware = false)
    {
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var clock = new TestClock(Now);

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(doc.DocumentId, doc.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        periods.FindPeriodStateAsync(doc.DocumentId, doc.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns((PeriodState?)PeriodState.Open);

        var versions = Substitute.For<ITemplateVersionStore>();
        versions.ListFormulaDependenciesAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(
        [
            FormulaDependency.ForFormula(
                FormulaId, dependsOnKind: 0, doc.TableDefId, rowKey: null, doc.ColumnDefIds[1],
                filterJson: null, periodOffset: null, sortOrder: 0),
        ]);

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<string, ExpressionValue>());

        return new RecalculationService(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), periods, Metadata(doc), versions,
            new RealFormulaEngine(), units, Substitute.For<IRegistryStore>(), headers,
            new AuditWriter(db), clock, new UnitOfWork(db), new SheetEditGate(db),
            formulaOverrides: unaware ? null : store ?? new FormulaOverrideStore(db));
    }

    /// <summary>Знімок: OUT (Formula) = [IN] * 2 з «Дозволити ручне значення».</summary>
    private static IMetadataCache Metadata(TestDocument doc)
    {
        var text = Column(doc, 1, "TXT", CellDataType.String);
        var input = Column(doc, 2, "IN", CellDataType.Decimal);
        var output = Column(doc, 3, "OUT", CellDataType.Formula);

        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"SH{doc.SheetDefId}"), Name("Sheet"), 1);
        SetId(sheet, doc.SheetDefId);
        var table = new TableDef(doc.SheetDefId, EcrCode.Create($"TB{doc.TableDefId}"), Name("Table"), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
        SetId(table, doc.TableDefId);
        table.AddColumn(text);
        table.AddColumn(input);
        table.AddColumn(output);

        var formula = new FormulaDef(table.Id, FormulaScope.Column, "[IN] * 2", ExpressionDialect.Template);
        SetId(formula, FormulaId);
        formula.AssignColumn(output.Id);
        formula.SetAllowManualOverride(true);
        table.AddFormula(formula);
        sheet.AddTable(table);

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: doc.TemplateVersionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef> { [text.Id] = text, [input.Id] = input, [output.Id] = output },
            RowsByKey: new Dictionary<(int, string), RowDef>());

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);
        return metadata;
    }

    private static ColumnDef Column(TestDocument doc, int ordinal, string code, CellDataType type)
    {
        var column = new ColumnDef(doc.TableDefId, EcrCode.Create(code), Name(code), ordinal, type);
        SetId(column, doc.ColumnDefIds[ordinal - 1]);
        return column;
    }

    private static void SetId(object entity, int id) => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private EcrDbContext CreateContext() => new TestDocumentBuilder(sql.ConnectionString).CreateContext();

    private async Task<decimal?> OutputAsync(TestDocument doc, long rowId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} " +
            $"AND TableRowId = {rowId} AND ColumnDefId = {doc.ColumnDefIds[2]}";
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
}
