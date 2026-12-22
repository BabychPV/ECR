// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentCompositionCacheTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// PERF-11 (аудит 21.11): склад HSE400 з документів кешується між прогонами, але ніколи не віддає застарілого значення:
/// правка комірки джерела (штатний шлях запису), новий актуальний прогін, зміна набору рядків дають інший відбиток —
/// склад читається наново; без змін — кеш, жодного читання <c>doc.CellValue</c>.
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально): (1) прибрати штамп RowVersion з відбитка (<c>rowStamp ?? []</c> → <c>[]</c> у завантажувачі) — червоний
/// <c>Правка_комірки_джерела_видна_наступному_читанню</c> (кеш віддає старе 0.81); (2) прибрати актуальні прогони з
/// відбитка — червоний <c>Новий_актуальний_прогін_перечитує_розрахункові_рядки</c>; (3) віддавати кеш без перевірки
/// відбитка — обидва червоні.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "PERF-11")]
public sealed class SourceDocumentCompositionCacheTests(SqlServerFixture sql)
{
    private const int Year = 2097;
    private const int Month = 10;
    private const int PeriodKeyValue = (Year * 100) + Month;
    private const string Stream = "FG_Internal";
    private const string RowKeyValue = "Vddg";
    private const string MonthCode = "M10";
    private const string SecondRowKey = "Ethane";

    [Fact]
    public async Task Без_змін_друге_читання_береться_з_кешу_без_читання_комірок()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.81m);
        var cache = new SourceDocumentCompositionCache();

        var first = await ReadAsync(s, cache, counter: null);
        Assert.Contains(first.Rows, r => r.Value == 0.81m && r.Month == Month);
        Assert.Equal(1, cache.Misses);

        var counter = new CellQueryCounter();
        var second = await ReadAsync(s, cache, counter);

        Assert.Equal(1, cache.Hits);
        Assert.Equal(0, counter.CellValueReads);
        Assert.Equal(first.Rows, second.Rows);
        Assert.Equal(first.Years, second.Years);
    }

    /// <summary>
    /// ✎ огляд L #1286 (MED): рядок ВВОДУ, заблокований адміністратором («лише для читання», без ролі розрахунку), лишається вводом —
    /// його значення читаються, а не відкидаються як «розрахунковий рядок без результату».
    /// </summary>
    /// <remarks>Мутація: у читачі роль замінено на <c>IsReadOnly</c> — червоний.</remarks>
    [Fact]
    public async Task Заблокований_рядок_вводу_лишає_введені_значення()
    {
        var s = await ArrangeAsync();
        await ExecAsync($"UPDATE cfg.RowDef SET IsReadOnly = 1 WHERE TableDefId = {s.TableDefId} AND RowKey = N'{SecondRowKey}';");
        await WriteRowAsync(s, s.SecondRowId, 3.5m, touch: true);

        var read = await ReadAsync(s, cache: null, counter: null);

        Assert.Contains(read.Rows, r => r.Value == 3.5m && r.Month == Month);
    }

    [Fact]
    public async Task Правка_комірки_джерела_видна_наступному_читанню()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.81m);
        var cache = new SourceDocumentCompositionCache();

        var before = await ReadAsync(s, cache, counter: null);
        Assert.Contains(before.Rows, r => r.Value == 0.81m);

        // Штатний шлях запису (як PATCH /cells): значення змінилось, версія рядка піднялась.
        await WriteAsync(s, 0.95m);

        var counter = new CellQueryCounter();
        var after = await ReadAsync(s, cache, counter);

        Assert.Equal(2, cache.Misses);
        Assert.Equal(0, cache.Hits);
        Assert.True(counter.CellValueReads > 0, "Після правки комірки склад мусить читатися наново.");
        Assert.DoesNotContain(after.Rows, r => r.Value == 0.81m);
        Assert.Contains(after.Rows, r => r.Value == 0.95m && r.Month == Month);
    }

    [Fact]
    public async Task Кеш_і_вузьке_читання_дають_той_самий_склад_що_й_без_кешу()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.77m);

        var uncached = await ReadAsync(s, cache: null, counter: null);
        var cached = await ReadAsync(s, new SourceDocumentCompositionCache(), counter: null);

        Assert.NotEmpty(uncached.Rows);
        Assert.Equal(uncached.Rows, cached.Rows);
        Assert.Equal(uncached.Years, cached.Years);
    }

    [Fact]
    public async Task Новий_актуальний_прогін_перечитує_розрахункові_рядки()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.5m);
        var cache = new SourceDocumentCompositionCache();
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CalculationResultRow>>([]));

        await ReadAsync(s, cache, counter: null, results);
        await ReadAsync(s, cache, counter: null, results);
        Assert.Equal(1, cache.Hits);
        await results.Received(1).ReadCurrentAsync(s.DocumentId, PeriodKeyValue, Arg.Any<CancellationToken>());

        // Документ отримав актуальний прогін (так з'являються нові F_<X>): інша множина прогонів — інший відбиток.
        await using (var db = s.Builder.CreateContext())
        {
            var run = new CalculationRun(s.ProjectId, PeriodKeyValue, null, DateTime.UtcNow, s.DocumentId);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE calc.CalculationRun SET Status = 'Current' WHERE Id = {run.Id}");
        }

        await ReadAsync(s, cache, counter: null, results);

        Assert.Equal(2, cache.Misses);
        Assert.Equal(1, cache.Hits);
        await results.Received(2).ReadCurrentAsync(s.DocumentId, PeriodKeyValue, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Interleaved_коміти_транзакцій_запису_не_ховають_правку_від_відбитка()
    {
        // H1: версію рядка видає UPDATE на початку транзакції, а комітяться вони в іншому порядку (RCSI).
        var s = await ArrangeAsync();
        await WriteRowAsync(s, s.RowId, 1m, touch: true);
        await WriteRowAsync(s, s.SecondRowId, 2m, touch: true);
        var cache = new SourceDocumentCompositionCache();

        await using var conn1 = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await conn1.OpenAsync();
        await using var tx1 = (Microsoft.Data.SqlClient.SqlTransaction)await conn1.BeginTransactionAsync();
        await using (var update = conn1.CreateCommand())
        {
            update.Transaction = tx1;
            // T1: бере МЕНШУ версію (раніше), але не комітить.
            update.CommandText = $"UPDATE doc.CellValue SET ValueNumeric = 9 WHERE PeriodKey = {PeriodKeyValue} AND TableRowId = {s.RowId} AND ColumnDefId = {s.MonthColumnId};"
                + $"UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {PeriodKeyValue} AND Id = {s.RowId};";
            await update.ExecuteNonQueryAsync();
        }

        // T2: бере БІЛЬШУ версію й комітить першою.
        await WriteRowAsync(s, s.SecondRowId, 3m, touch: true);

        var during = await ReadAsync(s, cache, counter: null);
        Assert.DoesNotContain(during.Rows, r => r.Value == 9m);
        Assert.Contains(during.Rows, r => r.Value == 3m);

        await tx1.CommitAsync();

        var after = await ReadAsync(s, cache, counter: null);
        Assert.Contains(after.Rows, r => r.Value == 9m);
        Assert.Equal(2, cache.Misses);
        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public async Task Запис_без_піднімання_версії_рядка_видно_коли_на_таблиці_є_формула()
    {
        // M2: перерахунок формул документа пише комірки з TouchedRowIds: [] — версія рядка не міняється.
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.1m);
        await using (var db = sql.CreateContext())
        {
            var formula = new FormulaDef(s.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(s.MonthColumnId);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
        }

        var cache = new SourceDocumentCompositionCache();
        var before = await ReadAsync(s, cache, counter: null);
        Assert.Contains(before.Rows, r => r.Value == 0.1m);

        await WriteRowAsync(s, s.RowId, 0.2m, touch: false);

        var after = await ReadAsync(s, cache, counter: null);
        Assert.Contains(after.Rows, r => r.Value == 0.2m);
        Assert.DoesNotContain(after.Rows, r => r.Value == 0.1m);
        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public async Task М_яке_й_фізичне_видалення_рядка_змінює_склад()
    {
        var s = await ArrangeAsync();
        await WriteRowAsync(s, s.RowId, 1.5m, touch: true);
        await WriteRowAsync(s, s.SecondRowId, 2.5m, touch: true);
        var cache = new SourceDocumentCompositionCache();

        var all = await ReadAsync(s, cache, counter: null);
        Assert.Contains(all.Rows, r => r.Value == 1.5m);
        Assert.Contains(all.Rows, r => r.Value == 2.5m);

        await ExecAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {PeriodKeyValue} AND Id = {s.RowId}");
        var soft = await ReadAsync(s, cache, counter: null);
        Assert.DoesNotContain(soft.Rows, r => r.Value == 1.5m);
        Assert.Contains(soft.Rows, r => r.Value == 2.5m);

        await ExecAsync($"DELETE FROM doc.CellValue WHERE PeriodKey = {PeriodKeyValue} AND TableRowId = {s.SecondRowId}; "
            + $"DELETE FROM doc.TableRow WHERE PeriodKey = {PeriodKeyValue} AND Id = {s.SecondRowId}");
        var hard = await ReadAsync(s, cache, counter: null);
        Assert.DoesNotContain(hard.Rows, r => r.Value == 2.5m);
        Assert.Equal(3, cache.Misses);
    }

    [Fact]
    public async Task Затвердження_місяця_змінює_склад_за_ApprovedOnly()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.6m);
        var cache = new SourceDocumentCompositionCache();

        var draft = await ReadAsync(s, cache, counter: null, approvedOnly: true);
        Assert.DoesNotContain(draft.Rows, r => r.Value == 0.6m);

        await using (var db = sql.CreateContext())
        {
            var state = new Ecr.Domain.Entities.Workflow.ApprovalState(s.DocumentId, s.SheetDefId, PeriodKeyValue);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            db.Entry(state).Property(x => x.Status).CurrentValue = DocumentStatus.Approved;
            db.Entry(state).Property(x => x.ApprovedAt).CurrentValue = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var approved = await ReadAsync(s, cache, counter: null, approvedOnly: true);
        Assert.Contains(approved.Rows, r => r.Value == 0.6m);
        Assert.Equal(0, cache.Hits);

        await ExecAsync($"UPDATE wf.ApprovalState SET Status = 0 WHERE DocumentId = {s.DocumentId}");
        var reopened = await ReadAsync(s, cache, counter: null, approvedOnly: true);
        Assert.DoesNotContain(reopened.Rows, r => r.Value == 0.6m);
    }

    [Fact]
    public async Task Перейменований_код_таблиці_змінює_відбиток()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.4m);
        var cache = new SourceDocumentCompositionCache();

        var before = await ReadAsync(s, cache, counter: null);
        Assert.Contains(before.Rows, r => r.Value == 0.4m);

        // Інший канонічний потік: склад мусить перерахуватись, а не лишитись під старим кодом.
        await ExecAsync($"UPDATE cfg.TableDef SET Code = 'FG_Makat' WHERE Id = {s.TableDefId}");

        var after = await ReadAsync(s, cache, counter: null);
        Assert.Equal(2, cache.Misses);
        Assert.Contains(after.Rows, r => r.Value == 0.4m && r.Stream == "FG_Makat");
    }

    /// <summary>
    /// ✎ no-hardcode-templates PR2: ім'я показника — «назва для розрахунків» рядка шаблону (дані), а не правило в коді; її
    /// зміна дає новий склад (відбиток кешу), а запасне ім'я з'являється лише коли власного рядка з таким ім'ям немає.
    /// </summary>
    /// <remarks>Мутації: ExportName поза відбитком — «після» лишається зі старим ім'ям (червоне); читач на RowKey — червоне.</remarks>
    [Fact]
    public async Task Назва_для_розрахунків_рядка_дає_ім_я_показника_і_змінює_відбиток()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.4m);
        var cache = new SourceDocumentCompositionCache();

        var before = await ReadAsync(s, cache, counter: null);
        Assert.Contains(before.Rows, r => r.Value == 0.4m && r.Indicator == RowKeyValue);

        await ExecAsync($"UPDATE cfg.RowDef SET ExportName = N'Density20', ExportAliasesJson = N'{{\"C6_C10_mass\":1}}' " +
            $"WHERE TableDefId = {s.TableDefId} AND RowKey = N'{RowKeyValue}'");

        var after = await ReadAsync(s, cache, counter: null);
        Assert.Equal(2, cache.Misses);
        Assert.Contains(after.Rows, r => r.Value == 0.4m && r.Indicator == "Density20");
        Assert.Contains(after.Rows, r => r.Value == 0.4m && r.Indicator == "C6_C10_mass");
        Assert.DoesNotContain(after.Rows, r => r.Indicator == RowKeyValue);

        await ExecAsync($"UPDATE cfg.RowDef SET ExportName = N'' WHERE TableDefId = {s.TableDefId} AND RowKey = N'{RowKeyValue}'");
        var hidden = await ReadAsync(s, cache, counter: null);
        Assert.DoesNotContain(hidden.Rows, r => r.Indicator is "Density20" or RowKeyValue);
    }

    /// <summary>
    /// ✎ debts-1216-perf: у межах однієї задачі перерахунку опис шаблону (таблиці, місячні колонки, рядки, формули) читається
    /// РАЗ — річний HSE400 читав його на кожну прив'язку × місяць. Дані (комірки, версії рядків) — як і раніше, на кожне читання.
    /// </summary>
    /// <remarks>Мутація: <c>PerJobAsync</c> завжди <c>load()</c> — друге читання в задачі знову читає опис (червоне).</remarks>
    [Fact]
    public async Task У_задачі_перерахунку_опис_шаблону_читається_раз_а_дані_щоразу()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.31m);
        var cache = new SourceDocumentCompositionCache();

        using (CalculationJobCache.Begin())
        {
            var firstCounter = new CellQueryCounter();
            var first = await ReadAsync(s, cache, firstCounter);
            Assert.Contains(first.Rows, r => r.Value == 0.31m);
            Assert.True(firstCounter.StructureReads >= 3, $"Перше читання задачі читає опис: {firstCounter.StructureReads}.");

            // Правка ДАНИХ усередині задачі (задача сама пише джерела) — видна наступному читанню.
            await WriteAsync(s, 0.32m);

            var secondCounter = new CellQueryCounter();
            var second = await ReadAsync(s, cache, secondCounter);
            Assert.Equal(0, secondCounter.StructureReads);
            Assert.True(secondCounter.CellValueReads > 0, "Після правки комірки склад мусить читатися наново.");
            Assert.Contains(second.Rows, r => r.Value == 0.32m);
            Assert.DoesNotContain(second.Rows, r => r.Value == 0.31m);
        }

        // Поза задачею — як доти: опис читається на кожне читання.
        var outside = new CellQueryCounter();
        await ReadAsync(s, cache, outside);
        Assert.True(outside.StructureReads >= 3, $"Поза задачею опис читається щоразу: {outside.StructureReads}.");
    }

    /// <summary>
    /// ✎ integ-recalc-stamp: a job for ANOTHER document (the consumer) reads the source stamp ONCE - doc 96 read it 18 times per
    /// press. The source's own job sees its edit in the middle of the job (the stamp every time).
    /// </summary>
    /// <remarks>
    /// Mutations: (1) <c>MayWrite</c> always <c>false</c> - the "source job" row goes red (the cache returns stale data); (2) the stamp always
    /// every time - the "consumer job" row goes red (the second read reads the stamp again).
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Штамп_джерела_раз_на_задачу_споживача_і_щоразу_в_задачі_джерела(bool sourceJob)
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.51m);
        var cache = new SourceDocumentCompositionCache();

        using (CalculationJobCache.Begin(sourceJob ? s.DocumentId : s.DocumentId + 1_000_000))
        {
            var first = new CellQueryCounter();
            Assert.Contains((await ReadAsync(s, cache, first)).Rows, r => r.Value == 0.51m);
            Assert.Equal(1, first.StampReads);

            await WriteAsync(s, 0.52m);

            var second = new CellQueryCounter();
            var read = await ReadAsync(s, cache, second);
            if (sourceJob)
            {
                Assert.Equal(1, second.StampReads);
                Assert.Contains(read.Rows, r => r.Value == 0.52m);
            }
            else
            {
                Assert.Equal(0, second.StampReads);
                Assert.Equal(0, second.CellValueReads);
            }
        }

        // The consumer's next job sees the edit.
        using (CalculationJobCache.Begin(s.DocumentId + 1_000_000))
        {
            Assert.Contains((await ReadAsync(s, cache, counter: null)).Rows, r => r.Value == 0.52m);
        }
    }
    /// <summary>
    /// ✎ Review L #1354 (HIGH): the consumer job parked a covered job (its reason - a new source write) - the source stamp
    /// cached by the job no longer applies: the next read of the same job sees the edit (B79).
    /// </summary>
    /// <remarks>Mutation: remove the generation from the stamp key - red (the cache returns 0.51).</remarks>
    [Fact]
    public async Task Паркування_покритої_задачі_скидає_штамп_джерела_задачі()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.51m);
        var cache = new SourceDocumentCompositionCache();

        using (CalculationJobCache.Begin(s.DocumentId + 1_000_000))
        {
            Assert.Contains((await ReadAsync(s, cache, counter: null)).Rows, r => r.Value == 0.51m);

            await WriteAsync(s, 0.52m);
            CalculationJobCache.Current!.ForgetForeignData();

            var after = new CellQueryCounter();
            Assert.Contains((await ReadAsync(s, cache, after)).Rows, r => r.Value == 0.52m);
            Assert.Equal(1, after.StampReads);
        }
    }
    /// <summary>✎ debts-1216-perf: наступна задача не бачить опису попередньої — правка шаблону між задачами видна.</summary>
    [Fact]
    public async Task Нова_задача_бачить_правку_шаблону_між_задачами()
    {
        var s = await ArrangeAsync();
        await WriteAsync(s, 0.4m);
        var cache = new SourceDocumentCompositionCache();

        using (CalculationJobCache.Begin())
        {
            var before = await ReadAsync(s, cache, counter: null);
            Assert.Contains(before.Rows, r => r.Value == 0.4m && r.Stream == Stream);
        }

        await ExecAsync($"UPDATE cfg.TableDef SET Code = 'FG_Makat' WHERE Id = {s.TableDefId}");

        using (CalculationJobCache.Begin())
        {
            var after = await ReadAsync(s, cache, counter: null);
            Assert.Contains(after.Rows, r => r.Value == 0.4m && r.Stream == "FG_Makat");
        }
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private sealed record Scene(
        TestDocumentBuilder Builder,
        long DocumentId,
        int ProjectId,
        string TemplateCode,
        long InstanceId,
        long RowId,
        int MonthColumnId,
        int TableDefId,
        long SecondRowId,
        int SheetDefId);

    private async Task<Scene> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(PeriodKeyValue, columnCount: 1, rowCount: 1);
        var now = DateTime.UtcNow;

        await using var db = builder.CreateContext();
        var table = new TableDef(
            source.SheetDefId, EcrCode.Create(Stream), Name(Stream), 50, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();

        var month = new ColumnDef(table.Id, EcrCode.Create(MonthCode), Name(MonthCode), 1, CellDataType.Decimal);
        month.SetMonth(true, (byte)Month);
        db.ColumnDefs.Add(month);
        db.RowDefs.Add(CalculatedRowFixture.Mark(new RowDef(table.Id, RowKey.Create(RowKeyValue), 1, Name(RowKeyValue), RowKind.Item)));
        db.RowDefs.Add(CalculatedRowFixture.Mark(new RowDef(table.Id, RowKey.Create(SecondRowKey), 2, Name(SecondRowKey), RowKind.Item)));
        await db.SaveChangesAsync();

        var ids = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await ids.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var row = await ids.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        var key = new PeriodKey(PeriodKeyValue);
        db.TableInstances.Add(new TableInstance(key, instance, source.DocumentId, table.Id, now));
        var row2 = await ids.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        db.TableRows.Add(new TableRow(key, row, instance, RowKey.Create(RowKeyValue), 1, now));
        db.TableRows.Add(new TableRow(key, row2, instance, RowKey.Create(SecondRowKey), 2, now));
        await db.SaveChangesAsync();

        var code = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        return new Scene(builder, source.DocumentId, source.ProjectId, code, instance, row, month.Id, table.Id, row2, source.SheetDefId);
    }

    /// <summary>Штатний запис комірки джерела (<c>NormalizedCellStore</c>, рядок «торкається» — версія піднімається).</summary>
    private static Task WriteAsync(Scene s, decimal value) => WriteRowAsync(s, s.RowId, value, touch: true);

    private static async Task WriteRowAsync(Scene s, long rowId, decimal value, bool touch)
    {
        await using var db = s.Builder.CreateContext();
        var store = new NormalizedCellStore(db, new ArchiveAwareCellReader(db));
        await store.ApplyAsync(
            new CellChangeSet(
                s.InstanceId,
                [new CellRecord(new CellAddress(new PeriodKey(PeriodKeyValue), rowId, s.MonthColumnId), s.TableDefId,
                    new CellValueData { ValueNumeric = value })],
                [],
                touch ? [rowId] : [],
                ChangedByUserId: 1,
                IsLateEdit: false),
            CancellationToken.None);
    }

    private async Task ExecAsync(string sqlText)
    {
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sqlText;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<(IReadOnlyList<Ecr.Application.Registries.SourceDocumentCompositionRow> Rows, IReadOnlyCollection<int> Years)> ReadAsync(
        Scene s, SourceDocumentCompositionCache? cache, CellQueryCounter? counter, ICalculationResultStore? results = null,
        bool approvedOnly = false)
    {
        await using var db = counter is null ? sql.CreateContext() : sql.CreateContext(counter);
        var loader = new SourceDocumentCompositionReader(db, results ?? EmptyResults(), s.TemplateCode, cache);
        return await loader.ReadDocumentsAsync(approvedOnly, CancellationToken.None);
    }

    private static ICalculationResultStore EmptyResults()
    {
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CalculationResultRow>>([]));
        return results;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Лічить команди EF, що читають <c>doc.CellValue</c>.</summary>
    private sealed class CellQueryCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private static readonly string[] StructureTables = ["[cfg].[TemplateVersion]", "[cfg].[ColumnDef]", "[cfg].[RowDef]", "[FormulaDef]"];

        public int CellValueReads { get; private set; }

        /// <summary>Читання опису шаблону: таблиці, місячні колонки, рядки, формули.</summary>
        public int StructureReads { get; private set; }

        /// <summary>✎ integ-recalc-stamp: the source row stamp (count, largest and sum of RowVersion).</summary>
        public int StampReads { get; private set; }

        public override System.Threading.Tasks.ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>>
            ReaderExecutingAsync(
                System.Data.Common.DbCommand command,
                Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
                CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[doc].[CellValue]", StringComparison.Ordinal))
            {
                CellValueReads++;
            }

            if (StructureTables.Any(t => command.CommandText.Contains(t, StringComparison.Ordinal)))
            {
                StructureReads++;
            }

            if (command.CommandText.Contains("SUM(CAST(CAST(r.RowVersion", StringComparison.Ordinal))
            {
                StampReads++;
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
