// tests/Ecr.Infrastructure.Tests/Persistence/SheetNameRecalculationTests.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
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

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// <c>SHEETNAME()</c> на <b>реальному</b> SQL Server: копія аркуша рахує «&lt;Назва&gt; 2», оригінал «&lt;Назва&gt; 1»,
/// а перейменування групи ставить перерахунок формул аркуша (задача <c>IRecalculationJob</c>, той самий шлях, що правка
/// шапки), після якого значення — нова назва.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не комітяться): прибрати постановку з <c>DocumentSheetCopyHandler.RenameGroupAsync</c> —
/// червоніє <see cref="Перейменування_групи_ставить_перерахунок_і_формула_дає_нову_назву"/> (задачі немає); не
/// передавати назви документа в контекст (<c>RecalculationService</c>, <c>sheetNames</c>) — червоніють обидва тести
/// (копія й оригінал дають назву шаблону без номера).
/// </remarks>
[Collection("SqlServer")]
public sealed class SheetNameRecalculationTests(SqlServerFixture sql)
{
    private const int UserId = 1;
    private const int FormulaId = 930_001;

    /// <summary>A month column of the year layout; only the structure has it.</summary>
    private const int MonthColumnId = 930_000_002;
    private const int CommonColumnId = MonthColumnId + 1;
    private static readonly DateTime Now = new(2026, 3, 20, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "SHEETNAME-1109")]
    public async Task Копія_рахує_свою_назву_з_номером_а_оригінал_номер_1()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);

        await world.RecalculateSheetAsync();

        Assert.Equal("Vessel 1", await TextAsync(world.Doc, world.Doc.RowIds[0]));
        Assert.Equal("Vessel 2", await TextAsync(world.Doc, copyRow));
    }

    /// <remarks>
    /// Борг 09.11: новий рядок у копії показував порожній SHEETNAME() до ручного перерахунку — порожній рядок не
    /// дає насіння каскаду, а перегляд рядка SHEETNAME пропускає. Мутація (локально): прибрати постановку з
    /// <c>CreateRowHandler.CreateAsync</c> — задачі немає, тест червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "SHEETNAME-1109")]
    public async Task Новий_рядок_у_копії_ставить_задачу_формул_і_SHEETNAME_дає_назву_копії()
    {
        var world = await ArrangeAsync(rowMode: TableRowMode.Dynamic);
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        var copyInstance = Assert.Single(await CopyInstanceIdsAsync(world.Doc, copy.SheetCopyId));
        world.Jobs.ClearReceivedCalls();

        var created = await world.CreateRowAsync(copyInstance);

        var call = Assert.Single(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == "EnqueueCoalescedAsync");
        Assert.Equal(typeof(IFormulaRecalculationJob), call.GetMethodInfo().GetGenericArguments()[0]);
        Assert.NotNull(created.RecalculationJobId);
        var newRow = await RowIdAsync(world.Doc, copyInstance, created.RowKey.Value);
        Assert.Null(await TextAsync(world.Doc, newRow));

        // Що зробить задача: каскад формул від насіння «новий рядок × колонка SHEETNAME» у виді копії.
        await world.RunFormulaJobAsync(call.GetArguments()[1]);

        Assert.Equal("Vessel 2", await TextAsync(world.Doc, newRow));
    }

    /// <remarks>
    /// Борг 09.11: перелік «пропущено затверджені» після перерахунку не називав затверджених копій
    /// (<c>OriginalOnly()</c> у <c>WorkflowStore.ListApprovedSheetsAsync</c>), хоча прогін пропускає їх окремо.
    /// Мутація (локально): повернути <c>OriginalOnly()</c> — копії в переліку немає, тест червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "SHEETNAME-1109")]
    public async Task Перелік_пропущених_затверджених_називає_копію_з_номером()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        await ApproveOriginalAsync(world.Doc);
        await ApproveCopyAsync(world.Doc, copy.SheetCopyId);

        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var rows = await new WorkflowStore(db).ListApprovedSheetsAsync(
            projectId: null, world.Doc.DocumentId, world.Doc.PeriodKey.Value, 10, CancellationToken.None);

        // Назва аркуша в базі — від TestDocumentBuilder («Sheet <tag>»); знімок метаданих тут не читається.
        var baseName = $"Sheet {world.Doc.SheetCode["SHEET".Length..]}";
        Assert.Collection(
            rows,
            original =>
            {
                Assert.Null(original.SheetCopyId);
                Assert.Equal($"{baseName} 1", original.SheetDisplayName!.Values["en"]);
            },
            copied =>
            {
                Assert.Equal(copy.SheetCopyId, copied.SheetCopyId);
                Assert.Equal($"{baseName} 2", copied.SheetDisplayName!.Values["en"]);
                Assert.Equal(world.Doc.SheetDefId, copied.SheetDefId);
            });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "SHEETNAME-1109")]
    public async Task Новий_рядок_без_SHEETNAME_задачі_не_ставить()
    {
        var world = await ArrangeAsync(expression: "'fixed'", rowMode: TableRowMode.Dynamic);

        var created = await world.CreateRowAsync(world.Doc.TableInstanceId);

        Assert.Null(created.RecalculationJobId);
        Assert.DoesNotContain(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name.StartsWith("Enqueue", StringComparison.Ordinal));
    }

    /// <summary>
    /// A new row with nothing in it, in a table without defaults: in a year layout another month may count the rows, and only the job of the formulas tells it.
    /// A formula column that is filled for a new row (the name of the sheet) does not tell them: it is no input. Mutations: no cell of the row is named when it
    /// has no default - no job, red; the month column named only when nothing else is - the case with the name of the sheet is red.
    /// A table without month columns is named by its common column; mutation: only month columns are named - its case is red.
    /// The row of a copy of the sheet is told as one of the original: once too often, never once too few.
    /// </summary>
    /// <param name="expression">Formula of the computed column.</param>
    /// <param name="named">The formula column is named for the new row as well.</param>
    /// <param name="months">The table has a month column.</param>
    /// <param name="ofCopy">The row is added to a copy of the sheet.</param>
    [Theory]
    [InlineData("'fixed'", false, true, false)]
    [InlineData("SHEETNAME()", true, true, false)]
    [InlineData("'fixed'", false, false, false)]
    [InlineData("'fixed'", false, true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "table-month-reads")]
    public async Task An_empty_new_row_of_a_year_layout_is_told_to_the_other_months(string expression, bool named, bool months, bool ofCopy)
    {
        var world = await ArrangeAsync(expression: expression, rowMode: TableRowMode.Dynamic, yearLayout: true, monthColumn: months);
        var instance = world.Doc.TableInstanceId;
        if (ofCopy)
        {
            var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
            await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
            instance = Assert.Single(await CopyInstanceIdsAsync(world.Doc, copy.SheetCopyId));
            world.Jobs.ClearReceivedCalls();
        }

        var created = await world.CreateRowAsync(instance);

        Assert.NotNull(created.RecalculationJobId);
        var call = Assert.Single(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == "EnqueueCoalescedAsync");
        Assert.Equal(typeof(IFormulaRecalculationJob), call.GetMethodInfo().GetGenericArguments()[0]);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(call.GetArguments()[1]));
        var cells = payload.RootElement.GetProperty("Cells").EnumerateArray().ToList();
        var input = months ? MonthColumnId : CommonColumnId;
        int[] expected = named ? [world.Doc.ColumnDefIds[0], input] : [input];
        Assert.Equal(expected.Order(), cells.Select(c => c.GetProperty("ColumnDefId").GetInt32()).Order());
        var row = await RowIdAsync(world.Doc, instance, created.RowKey.Value);
        Assert.All(cells, c => Assert.Equal(row, c.GetProperty("RowId").GetInt64()));
    }

    /// <summary>
    /// A table of a year layout that has rows of its own in each month: no other month sees the new row, so there is nobody to tell. Mutation: the layout of
    /// the table not asked - a job, red.
    /// </summary>
    /// <param name="layout">Layout of the table.</param>
    [Theory]
    [InlineData(TableLayoutKind.Static)]
    [InlineData(TableLayoutKind.MonthsInRows)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "table-month-reads")]
    public async Task An_empty_new_row_of_a_table_with_rows_of_each_month_is_told_to_nobody(TableLayoutKind layout)
    {
        var world = await ArrangeAsync(expression: "'fixed'", rowMode: TableRowMode.Dynamic, yearLayout: true, layout: layout);

        var created = await world.CreateRowAsync(world.Doc.TableInstanceId);

        Assert.Null(created.RecalculationJobId);
        Assert.DoesNotContain(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name.StartsWith("Enqueue", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "SHEETNAME-1109")]
    public async Task Перейменування_групи_ставить_перерахунок_і_формула_дає_нову_назву()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await world.RecalculateSheetAsync();
        world.Jobs.ClearReceivedCalls();

        await world.Run(h => h.RenameGroupAsync(
            world.Doc.DocumentId, world.Doc.SheetDefId, new Dictionary<string, string> { ["en"] = "Contract" }, default));

        // Постановка — та сама задача й ціль, що в правки шапки, звужена до аркуша.
        var call = Assert.Single(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == "EnqueueCoalescedAsync");
        Assert.Equal(typeof(IRecalculationJob), call.GetMethodInfo().GetGenericArguments()[0]);
        Assert.Equal(RecalculateDocumentHandler.TargetOf(world.Doc.DocumentId, world.Doc.PeriodKey), call.GetArguments()[0]);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(call.GetArguments()[1]));
        Assert.Equal(world.Doc.SheetDefId, payload.RootElement.GetProperty("SheetDefId").GetInt32());
        Assert.Equal(world.Doc.PeriodKey.Value, payload.RootElement.GetProperty("PeriodKey").GetInt32());

        // Що зробить задача: повний прогін аркуша (RecalculationJob → RecalculateAllAsync(sheetDefId)).
        await world.RecalculateSheetAsync();

        Assert.Equal("Contract 1", await TextAsync(world.Doc, world.Doc.RowIds[0]));
        Assert.Equal("Contract 2", await TextAsync(world.Doc, copyRow));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "SHEETNAME-1109")]
    public async Task Аркуш_без_SHEETNAME_не_ставить_перерахунку_при_перейменуванні()
    {
        var world = await ArrangeAsync(expression: "'fixed'");
        await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        world.Jobs.ClearReceivedCalls();

        await world.Run(h => h.RenameGroupAsync(
            world.Doc.DocumentId, world.Doc.SheetDefId, new Dictionary<string, string> { ["en"] = "Contract" }, default));

        Assert.DoesNotContain(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name.StartsWith("Enqueue", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "SHEETNAME-1109")]
    public async Task Нова_копія_при_першому_відкритті_ставить_перерахунок_і_дає_назву_з_номером()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        world.Jobs.ClearReceivedCalls();

        // Перше відкриття періоду після додавання копії — екземпляр копії створює саме воно (без ручного «Перерахувати»).
        await world.OpenTablesAsync();

        var call = Assert.Single(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == "EnqueueCoalescedAsync");
        Assert.Equal(RecalculateDocumentHandler.TargetOf(world.Doc.DocumentId, world.Doc.PeriodKey), call.GetArguments()[0]);

        // Друге відкриття нічого не створює — і нічого не ставить.
        world.Jobs.ClearReceivedCalls();
        await world.OpenTablesAsync();
        Assert.DoesNotContain(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name.StartsWith("Enqueue", StringComparison.Ordinal));

        await world.RecalculateSheetAsync();
        Assert.Equal("Vessel 2", await TextAsync(world.Doc, await CopyRowAsync(world.Doc, copy.SheetCopyId)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "SHEETNAME-1109")]
    public async Task Перейменування_й_нова_копія_ставлять_перерахунок_лише_в_періоди_з_екземплярами_аркуша()
    {
        var world = await ArrangeAsync();

        // Другий відкритий період проєкту, у якому документ ще не відкривали (екземплярів немає).
        await using (var db = new EcrDbContext(
                         new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options))
        {
            var april = new Period(
                world.Doc.ProjectId, new PeriodKey(202604), 4, new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30));
            april.AdvanceTo(PeriodState.Open, Now);
            db.Periods.Add(april);
            await db.SaveChangesAsync();
        }

        await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        await world.Run(h => h.RenameGroupAsync(
            world.Doc.DocumentId, world.Doc.SheetDefId, new Dictionary<string, string> { ["en"] = "Contract" }, default));

        var targets = world.Jobs.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == "EnqueueCoalescedAsync")
            .Select(c => (string)c.GetArguments()[0]!)
            .ToList();

        // Додавання + перейменування — по одній задачі, і лише за березень (там є екземпляр); квітня немає.
        var march = RecalculateDocumentHandler.TargetOf(world.Doc.DocumentId, world.Doc.PeriodKey);
        Assert.Equal([march, march], targets);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218")]
    public async Task Затверджений_оригінал_перейменування_задача_проходить_копія_Barge_2_оригінал_незмінний()
    {
        // F13 p218 (P2): затверджений оригінал + перейменування -> задача падала ECR-CALC-4221 цілим періодом, копія-чернетка
        // лишалась «Fleet 2» під вкладкою «Barge 2». Правило людини 07.11: пропускати лише затверджені аркуші.
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await world.Run(h => h.RenameGroupAsync(
            world.Doc.DocumentId, world.Doc.SheetDefId, new Dictionary<string, string> { ["en"] = "Fleet" }, default));
        await world.RecalculateSheetAsync();
        Assert.Equal("Fleet 1", await TextAsync(world.Doc, world.Doc.RowIds[0]));
        await ApproveOriginalAsync(world.Doc);
        world.Jobs.ClearReceivedCalls();

        await world.Run(h => h.RenameGroupAsync(
            world.Doc.DocumentId, world.Doc.SheetDefId, new Dictionary<string, string> { ["en"] = "Barge" }, default));
        var payload = Assert.Single(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == "EnqueueCoalescedAsync")
            .GetArguments()[1];

        // Та сама задача, що поставило перейменування, справжнім RecalculationJob: без винятку.
        await world.RunRecalculationJobAsync(payload);

        Assert.Equal("Barge 2", await TextAsync(world.Doc, copyRow));
        Assert.Equal("Fleet 1", await TextAsync(world.Doc, world.Doc.RowIds[0]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218")]
    public async Task Ручний_перерахунок_документа_з_затвердженим_оригіналом_рахує_копію_а_не_відмовляє_періодом()
    {
        // Загальний шлях: «Перерахувати» документа (без області аркуша) — єдиний аркуш затверджений, його копія — чернетка.
        // Доти період вважався «поданим цілком» за оригіналом і відмовляв 4221.
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await ApproveOriginalAsync(world.Doc);

        await world.RunRecalculationJobAsync(new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId));

        Assert.Equal("Vessel 2", await TextAsync(world.Doc, copyRow));
        Assert.Null(await TextAsync(world.Doc, world.Doc.RowIds[0]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218-788")]
    public async Task Подана_копія_перераховується_з_позначкою_і_записом_журналу()
    {
        // F13 p218 #788 (правило людини 07.11): подана копія — перераховується З позначкою «перераховано після подання»
        // і записом журналу, як оригінал. Доти журнал і позначка бачили лише оригінали («marked: 0»).
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await using (var db = new EcrDbContext(
                         new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options))
        {
            var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, world.Doc.PeriodKey.Value, copy.SheetCopyId);
            state.Submit(UserId, Now.AddMinutes(-5));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var messages = await world.RunRecalculationJobAsync(new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId));

        Assert.Equal("Vessel 2", await TextAsync(world.Doc, copyRow));

        // Запис журналу — з ключем копії.
        var correlation = RecalculationSkips.AuditCorrelation(
            world.Doc.DocumentId, world.Doc.SheetDefId, world.Doc.PeriodKey.Value, copy.SheetCopyId);
        await using (var connection = new SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = @t AND Operation = @o AND CorrelationId = @c AND EntityId = @s";
            // B138: EntityId запису — аркуш: на цьому тримається пошук позначки у вʼюхах rpt за наявним індексом журналу
            // (rpt.fn_RecalculatedAfterSubmission: rc.EntityId = a.SheetDefId).
            command.Parameters.AddWithValue("@s", world.Doc.SheetDefId);
            command.Parameters.AddWithValue("@t", RecalculationSkips.AuditEntityType);
            command.Parameters.AddWithValue("@o", RecalculationSkips.AuditRecalculatedAfterSubmission);
            command.Parameters.AddWithValue("@c", correlation);
            Assert.Equal(1, (int)(await command.ExecuteScalarAsync())!);
        }

        // Підсумок задачі: «перераховано поданих» ≥ 1.
        var marked = messages
            .Select(m => { try { return JsonDocument.Parse(m); } catch (JsonException) { return null; } })
            .Where(d => d is not null && d.RootElement.ValueKind == JsonValueKind.Object
                        && d.RootElement.TryGetProperty("k", out var k) && k.GetString() == "jobs.recalcSheetLog")
            .Select(d => int.Parse(d!.RootElement.GetProperty("p").GetProperty("recalculatedSubmitted").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        Assert.True(marked.Count == 1 && marked[0] >= 1, $"повідомлення задачі: {string.Join(" | ", messages)}");

        // Картка документа: позначка на стані КОПІЇ («КОД#sheetCopyId»).
        await using (var db = new EcrDbContext(
                         new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options))
        {
            var summary = await new DocumentStore(db).FindAsync(
                world.Doc.DocumentId, new PeriodKeyFilter(world.Doc.PeriodKey.Value), CancellationToken.None);
            var copyState = Assert.Single(summary!.Sheets!, s => s.Code == SheetCopyNaming.StateKey(world.Doc.SheetCode, copy.SheetCopyId));
            Assert.True(copyState.RecalculatedAfterSubmission);
        }

        // B138: те саме правило у вʼюсі сирих даних — запис СПРАВЖНЬОГО записувача (RecalculationJob) дає позначку 1 на
        // рядках копії (усі комірки копії документа за період; інших станів у документа немає).
        await using (var connection = new SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT COUNT(*), MIN(_RecalculatedAfterSubmission), MAX(_RecalculatedAfterSubmission) FROM rpt.v_DocumentCells "
                + "WHERE DocumentId = @d AND PeriodKey = @p AND SheetCopyOrdinal > 1";
            command.Parameters.AddWithValue("@d", world.Doc.DocumentId);
            command.Parameters.AddWithValue("@p", world.Doc.PeriodKey.Value);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetInt32(0) > 0, "у довгій вʼюсі немає рядків копії");
            Assert.Equal(((byte)1, (byte)1), (reader.GetByte(1), reader.GetByte(2)));
        }
    }

    /// <remarks>
    /// e2e «SHEETNAME: copy marker» (падіння 20–21.11, CI 44831495997 і 44894378582). Кнопка «Перерахувати» ставить задачу
    /// з витісненням (Exclusive) і скасовує виконуваний автоперерахунок того самого документа й періоду. Фаза формул
    /// комітить комірки одразу, а позначку «перераховано після подання» ставив лише журнал аркушів у кінці задачі:
    /// витіснена між ними задача лишала число поданої копії зміненим без позначки, а прогін, що її витіснив, змін уже не
    /// бачив (B79) — позначка не з'являлась ніколи. Скасування тут — рівно в тому місці: оркестратор методологій після
    /// формул. Мутація (локально): прибрати виклик <c>FlushSubmittedMarksAsync</c> у гілці скасування
    /// <c>RecalculationJob.ExecuteAsync</c> — позначки немає, тест червоніє.
    /// integ-recalc-atomic-visibility (human decision 21.12, AC-3): formulas are now written only in the period switch, so
    /// the preempted run leaves the copy's previous value and no mark at all, and the run that preempted it sees the change,
    /// writes it and marks the copy. Red if the formula phase writes immediately again (the copy would hold "Vessel 2"
    /// after the preempted run).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218-788")]
    public async Task Подана_копія_перерахунок_витіснений_лишає_попередній_стан_а_наступний_позначає()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await SubmitCopyAsync(world.Doc, copy.SheetCopyId);

        using var preempt = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.RunRecalculationJobAsync(
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId),
            new PreemptingRunner(preempt),
            ct: preempt.Token));

        // The preempted run wrote nothing: the copy keeps its previous value and has no mark.
        Assert.Null(await TextAsync(world.Doc, copyRow));
        Assert.False(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));

        // The run that preempted it writes the change in its switch and marks the copy.
        await world.RunRecalculationJobAsync(new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId));
        Assert.Equal("Vessel 2", await TextAsync(world.Doc, copyRow));
        Assert.True(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));
    }

    /// <remarks>
    /// Огляд M-1 (було): прогін формул періоду йшов по «видах», і кожен вид комітив сам — скасування посеред виду №2
    /// лишало закомічену зміну виду №1 з позначкою.
    /// integ-recalc-atomic-visibility (human decision 21.12, AC-3): a recalculation's formulas are written only in the
    /// period switch; a cancel mid-run - here inside the second view - leaves the previous state of BOTH views and no
    /// "recalculated after submission" mark (nothing was written). Red if the formula phase writes immediately again.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218-788")]
    public async Task Скасування_посеред_другого_виду_лишає_попередній_стан_обох_без_позначок()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await SubmitOriginalAsync(world.Doc);
        await SubmitCopyAsync(world.Doc, copy.SheetCopyId);

        using var preempt = new CancellationTokenSource();
        var scopes = 0;
        string? held = null;
        world.BeforeScope = () =>
        {
            if (++scopes == 2)
            {
                // View 1 was computed and is held unwritten for the switch (the overlay of this step).
                held = Held(world.Doc, world.Doc.RowIds[0]);
                preempt.Cancel();
                preempt.Token.ThrowIfCancellationRequested();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.RunRecalculationJobAsync(
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId),
            ct: preempt.Token));
        world.BeforeScope = null;

        // The cancel came inside view 2: view 1 was computed but not written - the previous state of both, no marks.
        Assert.Equal(2, scopes);
        Assert.Null(await TextAsync(world.Doc, world.Doc.RowIds[0]));
        Assert.Null(await TextAsync(world.Doc, copyRow));
        Assert.False(await MarkedAsync(world.Doc, world.Doc.SheetCode));
        Assert.False(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));
        Assert.Equal("Vessel 1", held);

        // The next run writes both views in its switch and marks both submitted sheets.
        await world.RunRecalculationJobAsync(new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId));
        Assert.Equal("Vessel 1", await TextAsync(world.Doc, world.Doc.RowIds[0]));
        Assert.Equal("Vessel 2", await TextAsync(world.Doc, copyRow));
        Assert.True(await MarkedAsync(world.Doc, world.Doc.SheetCode));
        Assert.True(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));
    }

    /// <remarks>
    /// Огляд L-1: гілка збою/відкладення. Перемикання щоразу відмовляє «аркуш подається» (Y1-02) — повтори вичерпано,
    /// задача відкладається (<see cref="JobDeferredException"/>).
    /// integ-recalc-atomic-visibility (human decision 21.12, AC-3): the formulas of the period are written inside that
    /// switch, so every refused attempt rolls them back too - the submitted copy keeps its previous value and gets no mark
    /// (before: the formula phase had committed "Vessel 2" and the failure branch marked it). The deferred job writes both
    /// when it switches. Red if the formula phase writes immediately again.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218-788")]
    public async Task Подана_копія_відкладений_перерахунок_лишає_попередній_стан_без_позначки()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await SubmitCopyAsync(world.Doc, copy.SheetCopyId);

        var busy = new Ecr.Application.Errors.ConcurrencyConflictException(
            Ecr.Domain.Errors.ErrorCodes.SheetBusy, "Аркуш подається.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-4091.sheetBeingSubmitted" });
        SwitchFailingStore? store = null;
        string? held = null;
        var thrown = await Record.ExceptionAsync(() => world.RunRecalculationJobAsync(
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId),
            calculationRunner: new ProbeRunner(() => held = Held(world.Doc, copyRow)),
            results: inner => store = new SwitchFailingStore(inner, busy)));

        Assert.IsType<JobDeferredException>(thrown);
        Assert.True(store!.Switches > 1, "перемикання мало повторюватися (Y1-02)");
        Assert.Null(await TextAsync(world.Doc, copyRow));
        Assert.False(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));

        // The formula was computed and held for the switch (the methodologies read it), only never committed.
        Assert.Equal("Vessel 2", held);

        // The deferred job's next run switches: it writes the copy and marks it.
        await world.RunRecalculationJobAsync(new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId));
        Assert.Equal("Vessel 2", await TextAsync(world.Doc, copyRow));
        Assert.True(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));
    }

    /// <remarks>
    /// Огляд L-1: зміни результатів методологій потрапляють у набір прогону лише після КОМІТУ перемикання. Тут порівняння
    /// в транзакції перемикання знаходить зміну поданого оригіналу, а саме перемикання падає — транзакція відкочена, числа
    /// методологій не змінились, і аварійний запис позначок не мусить позначити аркуш. Мутація (локально): передати в
    /// <c>ResultChangesAsync</c> сам набір прогону (як доти) — позначка з'являється, тест червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218-788")]
    public async Task Відкочене_перемикання_не_додає_змін_результатів_і_позначки_не_ставить()
    {
        var world = await ArrangeAsync();
        var methodologyId = await AddBindingAsync(world.Doc);
        await world.RecalculateSheetAsync();
        await SubmitOriginalAsync(world.Doc);

        var failure = new InvalidOperationException("перемикання впало");
        SwitchFailingStore? store = null;
        var thrown = await Record.ExceptionAsync(() => world.RunRecalculationJobAsync(
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId),
            new RecordingRunner(),
            results: inner => store = new SwitchFailingStore(
                inner, failure, new ChangedResultScope(methodologyId, world.Doc.TableInstanceId))));

        Assert.Same(failure, thrown);
        Assert.Equal(1, store!.ChangeQueries);
        Assert.False(await MarkedAsync(world.Doc, world.Doc.SheetCode));
    }

    /// <remarks>
    /// e2e «SHEETNAME: copy marker»: сценарій тесту (копія → рядок → подання → «Перерахувати») покладався на те, що
    /// SHEETNAME() нового рядка ще НЕ пораховано на мить подання. Задача формул нового рядка й перерахунок першого
    /// відкриття копії йдуть у фоні й часто встигають раніше за подання — тоді перерахунок після подання нічого не
    /// змінює, і позначки немає (B79: позначка — лише за зміну числа). Тут цей стан детерміновано: ручний перерахунок без
    /// змін позначки не ставить, а перейменування групи ПІСЛЯ подання (SHEETNAME поданої копії змінюється) — ставить.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218-788")]
    public async Task Подана_копія_з_уже_порахованою_назвою_перерахунок_без_змін_не_позначає_а_перейменування_після_подання_позначає()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await world.RecalculateSheetAsync();
        Assert.Equal("Vessel 2", await TextAsync(world.Doc, copyRow));
        await SubmitCopyAsync(world.Doc, copy.SheetCopyId);

        var manual = new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId);
        await world.RunRecalculationJobAsync(manual);
        Assert.False(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));

        world.Jobs.ClearReceivedCalls();
        await world.Run(h => h.RenameGroupAsync(
            world.Doc.DocumentId, world.Doc.SheetDefId, new Dictionary<string, string> { ["en"] = "Contract" }, default));
        var renamed = Assert.Single(world.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == "EnqueueCoalescedAsync")
            .GetArguments()[1];
        await world.RunRecalculationJobAsync(renamed);

        Assert.Equal("Contract 2", await TextAsync(world.Doc, copyRow));
        Assert.True(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));

        // «Перерахувати» після цього нічого не змінює, а позначка лишається.
        await world.RunRecalculationJobAsync(manual);
        Assert.True(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218-788")]
    public async Task Методології_копій_не_рахуються_за_побудовою_тож_затверджений_оригінал_копію_не_позбавляє()
    {
        // Ризик «IsActive по SheetDefId позбавляє методологій копію-чернетку затвердженого оригіналу» не застосовний:
        // методології прив'язані до таблиць ОРИГІНАЛУ (RS 03.11, release notes «методології — лише оригінали»), і план
        // прив'язок копій не містить ні до, ні після затвердження оригіналу. Тест фіксує це твердження.
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await AddBindingAsync(world.Doc);
        var copyInstances = await CopyInstanceIdsAsync(world.Doc, copy.SheetCopyId);

        var draft = new RecordingRunner();
        await world.RunRecalculationJobAsync(
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId),
            draft);

        // Чернетка: методологія рахується на оригіналі, на копії — ніколи.
        Assert.Contains(draft.Instances, id => id == world.Doc.TableInstanceId);
        Assert.DoesNotContain(draft.Instances, copyInstances.Contains);

        await ApproveOriginalAsync(world.Doc);
        var approved = new RecordingRunner();
        await world.RunRecalculationJobAsync(
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId),
            approved);

        // Затверджений оригінал пропущено; копія, як і доти, без методологій — нічого не втратила.
        Assert.Empty(approved.Instances);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F13-p218-788")]
    public async Task Перерахунок_проєкту_не_вважає_все_затвердженим_коли_копія_чернетка()
    {
        // WorkflowStore.AllSheetsApprovedAsync (перерахунок проєкту «рахувати нічого») бачив лише оригінали.
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        await ApproveOriginalAsync(world.Doc);

        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var store = new WorkflowStore(db);
        Assert.False(await store.AllSheetsApprovedAsync(world.Doc.ProjectId, world.Doc.PeriodKey.Value, CancellationToken.None));

        var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, world.Doc.PeriodKey.Value, copy.SheetCopyId);
        state.Submit(UserId, Now);
        state.Approve(UserId, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();

        Assert.True(await store.AllSheetsApprovedAsync(world.Doc.ProjectId, world.Doc.PeriodKey.Value, CancellationToken.None));
    }

    /// <summary>
    /// D-558: логічно видалений (<c>IsDeleted</c>) аркуш у складі документа затвердити не можна — він не блокує «усі аркуші
    /// затверджені» (те саме правило <c>ApprovalSheetScope</c>, що й в оцінці впливу джерела: див. SourceImpactApiTests).
    /// </summary>
    /// <remarks>
    /// Мутація: у <c>ApprovalSheetScope.InScope</c> прибрати <c>&amp;&amp; !db.SheetDefs.Any(sd =&gt; sd.Id == s.SheetDefId &amp;&amp; sd.IsDeleted)</c> —
    /// видалений аркуш лишається без стану, <c>AllSheetsApprovedAsync</c> повертає false, червоний (і в оцінці впливу
    /// червоніє «Видалений_або_не_включений_аркуш_не_блокує_затвердження_періоду»).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-558")]
    public async Task Перерахунок_проєкту_не_чекає_затвердження_логічно_видаленого_аркуша()
    {
        var world = await ArrangeAsync();
        await ApproveOriginalAsync(world.Doc);

        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var dead = new SheetDef(world.Doc.TemplateVersionId, EcrCode.Create($"DEL{Guid.NewGuid():N}"[..14]), Name("Deleted"), 9);
        db.SheetDefs.Add(dead);
        await db.SaveChangesAsync();
        db.DocumentSheets.Add(new DocumentSheet(world.Doc.DocumentId, dead.Id));
        await db.SaveChangesAsync();

        var store = new WorkflowStore(db);
        Assert.False(await store.AllSheetsApprovedAsync(world.Doc.ProjectId, world.Doc.PeriodKey.Value, CancellationToken.None));

        dead.SoftDelete(userId: 1, Now);
        await db.SaveChangesAsync();
        Assert.True(await store.AllSheetsApprovedAsync(world.Doc.ProjectId, world.Doc.PeriodKey.Value, CancellationToken.None));
    }

    private async Task<int> AddBindingAsync(TestDocument doc)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var methodology = new Ecr.Domain.Entities.Calculations.Methodology(
            EcrCode.Create($"SNM{Guid.NewGuid():N}"[..16]), Name("m"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        db.CalculationBindings.Add(new CalculationBinding(
            doc.TableDefId, doc.ColumnDefIds[0], methodology.Id, "out", "{}"));
        db.MethodologyVersions.Add(new Ecr.Domain.Entities.Calculations.MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now));
        await db.SaveChangesAsync();
        return methodology.Id;
    }

    // ───────────────────────────────────────────────────────────────
    // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6): перерахунок у місяці, закритому для вводу.
    // Справжній RecalculationJob над SQL; годинник — Now (20.03.2026), проєкт 2026 активний (вікно до 14.02.2027).
    // ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Місяць, ЗАКРИТИЙ для вводу, у відкритому вікні проєкту: прогін рахує формулу чернетки й лишає позначку
    /// «перераховано після закриття вводу» (запис журналу + поле картки); повторний прогін без зміни чисел нового
    /// запису не додає.
    /// </summary>
    /// <remarks>
    /// ⛔ Червоне без зміни: закритий період відмовляв 4221 (<c>RecalculationWritePolicy.Check</c> за самим <c>Closed</c>) —
    /// виняток замість числа. Мутація (локально): прибрати <c>NoteInputClosedFormulaChangesAsync</c> — запису й позначки немає.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Вікно_місяць_закритий_для_вводу_перераховується_і_чернетка_отримує_позначку()
    {
        var world = await ArrangeAsync();
        await ActivateAndCloseAsync(world.Doc);
        var request = new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId);
        Assert.False(await InputClosedMarkedAsync(world.Doc, world.Doc.SheetCode));

        await world.RunRecalculationJobAsync(request);

        Assert.Equal("Vessel", await TextAsync(world.Doc, world.Doc.RowIds[0]));
        var correlation = RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, world.Doc.PeriodKey.Value);
        Assert.Equal(1, await AuditCountAsync(RecalculationSkips.AuditRecalculatedAfterInputClosed, correlation));
        Assert.True(await InputClosedMarkedAsync(world.Doc, world.Doc.SheetCode));

        // Позначка — лише за зміною чисел: той самий прогін удруге нічого не змінює.
        await world.RunRecalculationJobAsync(request);
        Assert.Equal(1, await AuditCountAsync(RecalculationSkips.AuditRecalculatedAfterInputClosed, correlation));

        // Подання аркуша знімає позначку чернетки (у поданого — власна, «після подання»).
        await SubmitOriginalAsync(world.Doc, Now.AddMinutes(5));
        Assert.False(await InputClosedMarkedAsync(world.Doc, world.Doc.SheetCode));
    }

    /// <summary>Контроль: місяць, ВІДКРИТИЙ для вводу, перераховується без позначки «після закриття вводу».</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Вікно_відкритий_для_вводу_місяць_позначки_закритого_вводу_не_отримує()
    {
        var world = await ArrangeAsync();
        await ActivateAndCloseAsync(world.Doc, close: false);

        await world.RunRecalculationJobAsync(new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId));

        Assert.Equal("Vessel", await TextAsync(world.Doc, world.Doc.RowIds[0]));
        Assert.Equal(0, await AuditCountAsync(
            RecalculationSkips.AuditRecalculatedAfterInputClosed,
            RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, world.Doc.PeriodKey.Value)));
        Assert.False(await InputClosedMarkedAsync(world.Doc, world.Doc.SheetCode));
    }

    /// <summary>Той самий закритий місяць ПОЗА вікном проєкту (вікно закінчилось до Now): відмова, число не пишеться.</summary>
    /// <remarks>⛔ Мутація: <c>RecalculationWritePolicy.Check</c> для <c>Ended</c> повертає <c>None</c> — число записано, червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Вікно_закритий_місяць_поза_вікном_проєкту_відмовляє_і_нічого_не_пише()
    {
        var world = await ArrangeAsync();
        await ActivateAndCloseAsync(world.Doc, windowEnded: true);

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(
            () => world.RunRecalculationJobAsync(new RecalculationRequest(
                world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId)));

        Assert.Equal("ECR-CALC-4221", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-4221.windowClosed", error.Details?["messageKey"]);
        Assert.Null(await TextAsync(world.Doc, world.Doc.RowIds[0]));
        Assert.False(await InputClosedMarkedAsync(world.Doc, world.Doc.SheetCode));
    }

    /// <summary>
    /// Закритий для вводу місяць у вікні: ЗАТВЕРДЖЕНИЙ оригінал пропущено (число не змінено, запис <c>SkippedApproved</c>,
    /// позначки немає), чернетка-копія порахована з позначкою «після закриття вводу».
    /// </summary>
    /// <remarks>⛔ Червоне без зміни: закритий період відмовляв 4221 цілком — копія лишалась без числа.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Вікно_затверджений_аркуш_закритого_місяця_пропущено_а_чернетка_копія_порахована_з_позначкою()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await ApproveOriginalAsync(world.Doc);
        await ActivateAndCloseAsync(world.Doc);

        await world.RunRecalculationJobAsync(new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId));

        Assert.Null(await TextAsync(world.Doc, world.Doc.RowIds[0]));
        Assert.Equal("Vessel 2", await TextAsync(world.Doc, copyRow));

        var original = RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, world.Doc.PeriodKey.Value);
        var copyKey = RecalculationSkips.AuditCorrelation(
            world.Doc.DocumentId, world.Doc.SheetDefId, world.Doc.PeriodKey.Value, copy.SheetCopyId);
        Assert.Equal(1, await AuditCountAsync(RecalculationSkips.AuditSkippedApproved, original));
        Assert.Equal(0, await AuditCountAsync(RecalculationSkips.AuditRecalculatedAfterInputClosed, original));
        Assert.Equal(1, await AuditCountAsync(RecalculationSkips.AuditRecalculatedAfterInputClosed, copyKey));
        Assert.False(await InputClosedMarkedAsync(world.Doc, world.Doc.SheetCode));
        Assert.True(await InputClosedMarkedAsync(world.Doc, SheetCopyNaming.StateKey(world.Doc.SheetCode, copy.SheetCopyId)));
    }

    /// <summary>
    /// Закритий для вводу місяць у вікні: ПОДАНА копія перераховується з наявною позначкою «після подання» (не «після
    /// закриття вводу»); чернетка-оригінал — з позначкою закритого вводу.
    /// </summary>
    /// <remarks>⛔ Червоне без зміни: закритий період відмовляв 4221 — жодного числа й жодної позначки.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Вікно_поданий_аркуш_закритого_місяця_перераховується_з_позначкою_після_подання()
    {
        var world = await ArrangeAsync();
        var copy = await world.Run(h => h.AddAsync(world.Doc.DocumentId, world.Doc.SheetDefId, default));
        var copyRow = await AddCopyInstanceAsync(world.Doc, copy.SheetCopyId);
        await SubmitCopyAsync(world.Doc, copy.SheetCopyId);
        await ActivateAndCloseAsync(world.Doc);

        await world.RunRecalculationJobAsync(new RecalculationRequest(
            world.Doc.ProjectId, world.Doc.DocumentId, world.Doc.PeriodKey.Value, TriggeredByUserId: UserId));

        Assert.Equal("Vessel 2", await TextAsync(world.Doc, copyRow));
        Assert.Equal("Vessel 1", await TextAsync(world.Doc, world.Doc.RowIds[0]));

        var original = RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, world.Doc.PeriodKey.Value);
        var copyKey = RecalculationSkips.AuditCorrelation(
            world.Doc.DocumentId, world.Doc.SheetDefId, world.Doc.PeriodKey.Value, copy.SheetCopyId);
        Assert.Equal(1, await AuditCountAsync(RecalculationSkips.AuditRecalculatedAfterSubmission, copyKey));
        Assert.Equal(0, await AuditCountAsync(RecalculationSkips.AuditRecalculatedAfterInputClosed, copyKey));
        Assert.Equal(1, await AuditCountAsync(RecalculationSkips.AuditRecalculatedAfterInputClosed, original));
        Assert.True(await CopyMarkedAsync(world.Doc, copy.SheetCopyId));
        Assert.False(await InputClosedMarkedAsync(world.Doc, SheetCopyNaming.StateKey(world.Doc.SheetCode, copy.SheetCopyId)));
        Assert.True(await InputClosedMarkedAsync(world.Doc, world.Doc.SheetCode));
    }

    /// <summary>
    /// Активує проєкт документа й (за <paramref name="close"/>) закриває його період для вводу. <paramref name="windowEnded"/> —
    /// проєкт 2025 року без зміщення: вікно закінчилось 01.01.2026, до <see cref="Now"/>.
    /// </summary>
    private async Task ActivateAndCloseAsync(TestDocument doc, bool close = true, bool windowEnded = false)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var project = await db.Projects.Include(p => p.Periods).SingleAsync(p => p.Id == doc.ProjectId);
        project.Activate(Now.AddDays(-1));
        if (close)
        {
            foreach (var period in project.Periods)
            {
                period.AdvanceTo(PeriodState.Closed, Now.AddHours(-1));
            }
        }

        await db.SaveChangesAsync();
        if (windowEnded)
        {
            await db.Projects.Where(p => p.Id == doc.ProjectId).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.PeriodStart, new DateOnly(2025, 1, 1))
                .SetProperty(p => p.PeriodEnd, new DateOnly(2025, 12, 31))
                .SetProperty(p => p.WindowOffsetDays, (int?)0));
        }
    }

    /// <summary>Скільки записів журналу аркушів (<c>SheetRecalc</c>) з такою операцією й кореляцією.</summary>
    private async Task<int> AuditCountAsync(string operation, string correlation)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = @t AND Operation = @o AND CorrelationId = @c";
        command.Parameters.AddWithValue("@t", RecalculationSkips.AuditEntityType);
        command.Parameters.AddWithValue("@o", operation);
        command.Parameters.AddWithValue("@c", correlation);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Позначка «перераховано після закриття вводу» стану аркуша на картці документа за ключем стану.</summary>
    private async Task<bool> InputClosedMarkedAsync(TestDocument doc, string stateKey)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var summary = await new DocumentStore(db).FindAsync(
            doc.DocumentId, new PeriodKeyFilter(doc.PeriodKey.Value), CancellationToken.None);
        return Assert.Single(summary!.Sheets!, s => s.Code == stateKey).RecalculatedAfterInputClosed;
    }

    private async Task<List<long>> CopyInstanceIdsAsync(TestDocument doc, long sheetCopyId)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        return await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == doc.DocumentId && i.SheetCopyId == sheetCopyId)
            .Select(i => i.Id)
            .ToListAsync();
    }

    private async Task ApproveOriginalAsync(TestDocument doc)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
        state.Submit(UserId, Now);
        state.Approve(UserId, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private async Task SubmitCopyAsync(TestDocument doc, long sheetCopyId)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, sheetCopyId);
        state.Submit(UserId, Now.AddMinutes(-5));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private async Task SubmitOriginalAsync(TestDocument doc, DateTime? at = null)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
        state.Submit(UserId, at ?? Now.AddMinutes(-5));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    /// <summary>Позначка «перераховано після подання» копії на картці документа (ключ «КОД#sheetCopyId»).</summary>
    private Task<bool> CopyMarkedAsync(TestDocument doc, long sheetCopyId)
        => MarkedAsync(doc, SheetCopyNaming.StateKey(doc.SheetCode, sheetCopyId));

    /// <summary>Позначка «перераховано після подання» стану аркуша на картці документа за ключем стану.</summary>
    private async Task<bool> MarkedAsync(TestDocument doc, string stateKey)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var summary = await new DocumentStore(db).FindAsync(
            doc.DocumentId, new PeriodKeyFilter(doc.PeriodKey.Value), CancellationToken.None);
        return Assert.Single(summary!.Sheets!, s => s.Code == stateKey).RecalculatedAfterSubmission;
    }

    private async Task ApproveCopyAsync(TestDocument doc, long sheetCopyId)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, sheetCopyId);
        state.Submit(UserId, Now);
        state.Approve(UserId, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private async Task<long> RowIdAsync(TestDocument doc, long tableInstanceId, string rowKey)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        return await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.TableInstanceId == tableInstanceId
                        && r.RowKeyValue == rowKey)
            .Select(r => r.Id)
            .SingleAsync();
    }

    private async Task<long> CopyRowAsync(TestDocument doc, long sheetCopyId)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

        return await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value
                        && db.TableInstances.Any(i => i.Id == r.TableInstanceId
                                                      && i.PeriodKeyValue == doc.PeriodKey.Value
                                                      && i.SheetCopyId == sheetCopyId))
            .Select(r => r.Id)
            .SingleAsync();
    }

    private async Task<World> ArrangeAsync(
        string expression = "SHEETNAME()", TableRowMode rowMode = TableRowMode.Fixed, bool yearLayout = false, bool monthColumn = true,
        TableLayoutKind layout = TableLayoutKind.PerPeriodInstance)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: 202603, columnCount: 1, rowCount: 1, rowMode: rowMode, ct: CancellationToken.None);

        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            var period = await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId);
            period.AdvanceTo(PeriodState.Open, Now);
            await db.SaveChangesAsync();
        }

        var snapshot = Snapshot(doc, expression, rowMode, yearLayout, monthColumn, layout);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);

        var access = Substitute.For<IAccessDecisionService>();
        var profile = new AccessBuilder { UserId = UserId }
            .Permission(DocumentSheetCopyHandler.Permission)
            .Permission(GetDocumentTablesHandler.Permission)
            .Grant(ResourceKind.Project, doc.ProjectId, GrantLevel.Write)
            .Build();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), doc.DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), doc.DocumentId, Arg.Any<CancellationToken>())
            .Returns(_ => DocumentReadScope.For(profile, doc.ProjectId, snapshot));
        access.CanCreateRowsAsync(
                Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyDictionary<string, NewRowAccess>)call.ArgAt<IReadOnlyCollection<string>>(2)
                .ToDictionary(
                    k => k, _ => new NewRowAccess(EditDecision.Allow(), new Dictionary<int, EditDecision>()),
                    StringComparer.Ordinal));

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        user.CorrelationId.Returns("sheet-name");

        // Quartz-подібна черга: постановка ПІСЛЯ коміту (EnlistsInCallerTransaction = false).
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(false);

        return new World(builder, doc, metadata, access, user, jobs);
    }

    /// <summary>Екземпляр копії аркуша за період з тим самим Fixed-рядком (як при першому відкритті копії).</summary>
    private async Task<long> AddCopyInstanceAsync(TestDocument doc, long sheetCopyId)
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);

        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var rowKey = await db.TableRows.AsNoTracking()
            .Where(r => r.Id == doc.RowIds[0] && r.PeriodKeyValue == doc.PeriodKey.Value)
            .Select(r => r.RowKeyValue)
            .SingleAsync();

        db.TableInstances.Add(new TableInstance(doc.PeriodKey, instanceId, doc.DocumentId, doc.TableDefId, Now, sheetCopyId));
        db.TableRows.Add(new TableRow(doc.PeriodKey, rowId, instanceId, RowKey.Create(rowKey), 1, Now));
        await db.SaveChangesAsync();

        return rowId;
    }

    private static TemplateVersionSnapshot Snapshot(
        TestDocument doc, string expression, TableRowMode rowMode, bool yearLayout, bool monthColumn, TableLayoutKind layout)
    {
        var tag = doc.SheetCode["SHEET".Length..];

        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create(doc.SheetCode), Name("Vessel"), 1);
        SetId(sheet, doc.SheetDefId);
        sheet.SetCopyable(true);

        var table = new TableDef(doc.SheetDefId, EcrCode.Create($"TBL{tag}"), Name("Table"), 1,
            layout, rowMode);
        SetId(table, doc.TableDefId);

        var column = new ColumnDef(
            doc.TableDefId, EcrCode.Create($"C1_{tag}"), Name("Name"), 1,
            rowMode == TableRowMode.Fixed ? CellDataType.String : CellDataType.Formula);
        SetId(column, doc.ColumnDefIds[0]);
        table.AddColumn(column);

        var columns = new Dictionary<int, ColumnDef> { [column.Id] = column };
        if (yearLayout)
        {
            var common = new ColumnDef(doc.TableDefId, EcrCode.Create("NOTE"), Name("Note"), 2, CellDataType.String);
            SetId(common, CommonColumnId);
            var month = new ColumnDef(doc.TableDefId, EcrCode.Create("QTY_M01"), Name("January"), 3, CellDataType.Decimal);
            month.SetMonth(true, 1);
            SetId(month, MonthColumnId);
            foreach (var input in monthColumn ? new[] { common, month } : [common])
            {
                table.AddColumn(input);
                columns[input.Id] = input;
            }
        }

        var row = new RowDef(doc.TableDefId, RowKey.Create($"R1_{tag}"), 1, Name("Row 1"), RowKind.Item);
        SetId(row, doc.RowDefIds[0]);
        if (rowMode == TableRowMode.Fixed)
        {
            table.AddRow(row);
        }

        var formula = new FormulaDef(table.Id, FormulaScope.Column, expression, ExpressionDialect.Template);
        SetId(formula, FormulaId);
        formula.AssignColumn(column.Id);
        formula.SetEvaluationOrder(1);
        table.AddFormula(formula);

        sheet.AddTable(table);

        return new TemplateVersionSnapshot(
            doc.TemplateVersionId, 0, [sheet], columns,
            rowMode == TableRowMode.Fixed
                ? new Dictionary<(int, string), RowDef> { [(table.Id, row.RowKeyValue)] = row }
                : [])
        {
            YearLayout = yearLayout,
        };
    }

    private async Task<string?> TextAsync(TestDocument doc, long rowId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT ValueString FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} " +
            $"AND TableRowId = {rowId} AND ColumnDefId = {doc.ColumnDefIds[0]}";
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? null : (string)result;
    }

    /// <summary>The step's unwritten formula value of the row (the overlay of the running step), read where the step runs.</summary>
    private static string? Held(TestDocument doc, long rowId)
        => FormulaOverlay.PendingIn([doc.PeriodKey.Value], [doc.TableDefId])
            .SingleOrDefault(c => c.Address.TableRowId == rowId && c.Address.ColumnDefId == doc.ColumnDefIds[0])
            ?.Value.ValueString;

    private static void SetId(object entity, int id)
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class World(
        TestDocumentBuilder builder, TestDocument doc, IMetadataCache metadata, IAccessDecisionService access,
        ICurrentUser user, IBackgroundJobScheduler jobs)
    {
        public TestDocument Doc { get; } = doc;

        public IBackgroundJobScheduler Jobs { get; } = jobs;

        /// <summary>Викликається на початку кожного «виду» прогону формул (оригінал, кожна копія) — до його коміту.</summary>
        public Action? BeforeScope { get; set; }

        /// <summary>Новий контекст і обробник на КОЖЕН виклик — як на кожен HTTP-запит.</summary>
        public async Task<T> Run<T>(Func<DocumentSheetCopyHandler, Task<T>> action)
        {
            await using var db = builder.CreateContext();
            return await action(Handler(db)).ConfigureAwait(false);
        }

        public async Task Run(Func<DocumentSheetCopyHandler, Task> action)
        {
            await using var db = builder.CreateContext();
            await action(Handler(db)).ConfigureAwait(false);
        }

        /// <summary>Відкриття документа за період (<c>GET …/tables</c>): ліниве створення екземплярів.</summary>
        public async Task OpenTablesAsync()
        {
            await using var db = builder.CreateContext();
            var clock = new FixedClock();
            var handler = new GetDocumentTablesHandler(
                new RowStore(db, new BulkCellLoader(db.Database.GetConnectionString()!, 1000), clock),
                Substitute.For<IPermitBindingStore>(), metadata, access, user, new DocumentSheetCopyStore(db), Jobs);
            await handler.HandleAsync(Doc.DocumentId, Doc.PeriodKey.Value, CancellationToken.None);
        }

        /// <summary>POST row (<c>CreateRowHandler</c>) у екземпляр; кожен виклик — новий контекст.</summary>
        public async Task<CreateRowResult> CreateRowAsync(long tableInstanceId)
        {
            await using var db = builder.CreateContext();
            var clock = new FixedClock();
            var handler = new CreateRowHandler(
                new RowStore(db, new BulkCellLoader(db.Database.GetConnectionString()!, 1000), clock), new DocumentStore(db),
                metadata, access, new UnitOfWork(db), clock, new SheetEditGate(db), jobs: Jobs);
            var profile = await access.BuildProfileAsync(UserId, CancellationToken.None);
            return await handler.CreateAsync(Doc.DocumentId, tableInstanceId, null, profile, CancellationToken.None);
        }

        /// <summary>Справжній <c>FormulaRecalculationJob</c> з payload постановки.</summary>
        public async Task RunFormulaJobAsync(object? payload)
        {
            await using var db = builder.CreateContext();
            await new FormulaRecalculationJob(Service(db), db)
                .ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        /// <summary>Те, що робить <c>RecalculationJob</c> з payload постановки: повний прогін аркуша за період.</summary>
        public async Task RecalculateSheetAsync()
        {
            await using var db = builder.CreateContext();
            await Service(db).RecalculateAllAsync(Doc.DocumentId, Doc.PeriodKey, CancellationToken.None, Doc.SheetDefId);
        }

        /// <summary>Справжній <c>RecalculationJob</c> над цим документом (методологій немає — оркестратор порожній).</summary>
        public async Task<List<string>> RunRecalculationJobAsync(
            object? payload, ICalculationRunner? calculationRunner = null,
            Func<ICalculationResultStore, ICalculationResultStore>? results = null, CancellationToken ct = default)
        {
            await using var db = builder.CreateContext();
            var clock = new FixedClock();
            var runner = calculationRunner ?? new EmptyRunner();
            ICalculationResultStore store = new CalculationResultStore(db, clock);
            var runs = new RunCalculationHandler(
                Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), results?.Invoke(store) ?? store,
                Substitute.For<IBackgroundJobScheduler>(), new UnitOfWork(db), Substitute.For<IAccessDecisionService>(),
                Substitute.For<ICurrentUser>(), clock);

            var messages = new List<string>();
            var progress = Substitute.For<IJobProgress>();
            progress.ReportAsync(Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    messages.Add(call.ArgAt<string?>(1) ?? string.Empty);
                    return Task.CompletedTask;
                });

            var job = new RecalculationJob(
                db, runner, runs, Service(db), clock, sheetGate: new SheetEditGate(db), audit: new AuditWriter(db))
            {
                // Повтори перемикання «аркуш подається» (Y1-02) — без 5-секундних пауз.
                CompletionBusyDelay = TimeSpan.Zero,
            };
            await job.ExecuteAsync(payload, progress, ct);
            return messages;
        }

        private DocumentSheetCopyHandler Handler(EcrDbContext db)
            => new(
                new DocumentStore(db), new DocumentSheetCopyStore(db), metadata, new SheetEditGate(db), access,
                new UnitOfWork(db), new AuditWriter(db), user, new FixedClock(), Jobs, new PeriodStore(db));

        private RecalculationService Service(EcrDbContext db)
        {
            var clock = new FixedClock();
            var periods = Substitute.For<IPeriodStore>();
            periods.FindPeriodBoundsAsync(Doc.DocumentId, Doc.PeriodKey.Value, Arg.Any<CancellationToken>())
                   .Returns(new PeriodBounds(new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31)));
            periods.FindPeriodStateAsync(Doc.DocumentId, Doc.PeriodKey.Value, Arg.Any<CancellationToken>())
                   .Returns((PeriodState?)PeriodState.Open);

            var versions = Substitute.For<ITemplateVersionStore>();
            versions.ListFormulaDependenciesAsync(Doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns([]);

            var units = Substitute.For<IUnitCatalog>();
            units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

            var headers = Substitute.For<IDocumentHeaderStore>();
            headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                   .Returns(_ =>
                   {
                       // Шапку читає КОЖЕН «вид» прогону (оригінал, копія) на початку — точка втручання тестів.
                       BeforeScope?.Invoke();
                       return new Dictionary<string, ExpressionValue>();
                   });

            return new RecalculationService(
                new NormalizedCellStore(db), new RowStore(db, new BulkCellLoader(db.Database.GetConnectionString()!, 1000), clock),
                periods, metadata, versions, new RealFormulaEngine(), units, Substitute.For<IRegistryStore>(), headers,
                new AuditWriter(db), clock, new UnitOfWork(db), new SheetEditGate(db),
                sheetCopies: new DocumentSheetCopyStore(db));
        }
    }

    /// <summary>Оркестратор, що лише запам'ятовує екземпляри, на яких рахувались прив'язки.</summary>
    private sealed class RecordingRunner : ICalculationRunner
    {
        public List<long> Instances { get; } = [];

        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            Instances.AddRange(bindings.Select(b => b.TableInstanceId));
            return Task.FromResult(new ModuleProfile());
        }
    }

    /// <summary>
    /// Витіснення посеред прогону: фаза формул уже закомітила, і саме тут кнопка «Перерахувати» (Exclusive) скасовує
    /// задачу — токен задачі скасовано, оркестратор кидає скасування.
    /// </summary>
    private sealed class PreemptingRunner(CancellationTokenSource preempt) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            await preempt.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return new ModuleProfile();
        }
    }

    /// <summary>
    /// Сховище результатів, у якого перемикання актуальності (<c>SwitchCurrentRunAsync</c>) щоразу падає — транзакцію
    /// перемикання відкочено. <paramref name="change"/> — що повертає порівняння в тій самій транзакції (B79).
    /// </summary>
    private sealed class SwitchFailingStore(
        ICalculationResultStore inner, Exception failure, ChangedResultScope? change = null) : ICalculationResultStore
    {
        public int Switches { get; private set; }

        public int ChangeQueries { get; private set; }

        public Task WriteResultsAsync(long calculationRunId, IReadOnlyList<CalculationOutput> outputs, CancellationToken ct)
            => inner.WriteResultsAsync(calculationRunId, outputs, ct);

        public Task WriteTraceAsync(
            long calculationRunId, IReadOnlyList<CalculationOutput> outputs, TraceLevel traceLevel, CancellationToken ct)
            => inner.WriteTraceAsync(calculationRunId, outputs, traceLevel, ct);

        public Task<IReadOnlyList<SupersededRun>> SwitchCurrentRunAsync(
            long calculationRunId, string modulesProfileJson, CancellationToken ct)
        {
            Switches++;
            return Task.FromException<IReadOnlyList<SupersededRun>>(failure);
        }

        public Task<int> PurgeSupersededRunsAsync(IReadOnlyList<SupersededRun> runs, CancellationToken ct)
            => inner.PurgeSupersededRunsAsync(runs, ct);

        public Task<int> CarryOverResultsAsync(
            long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct,
            IReadOnlyCollection<long>? tableInstanceIds = null)
            => inner.CarryOverResultsAsync(calculationRunId, documentId, methodologyIds, ct, tableInstanceIds);

        public async Task<IReadOnlyList<ChangedResultScope>> ChangedResultsAsync(
            long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
        {
            ChangeQueries++;
            return change is null
                ? await inner.ChangedResultsAsync(calculationRunId, documentId, methodologyIds, ct)
                : [change];
        }

        public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(long documentId, int periodKey, CancellationToken ct)
            => inner.ReadCurrentAsync(documentId, periodKey, ct);

        public Task<CurrentRunProfile?> ReadCurrentRunProfileAsync(long documentId, int periodKey, CancellationToken ct)
            => inner.ReadCurrentRunProfileAsync(documentId, periodKey, ct);

        public Task<IReadOnlyList<CalculationResultRow>> ReadRunAsync(
            long calculationRunId, long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct)
            => inner.ReadRunAsync(calculationRunId, documentId, periodKey, filter, ct);
    }

    /// <summary>The methodology phase as a probe: runs where the step's methodologies run (formulas computed, not switched).</summary>
    private sealed class ProbeRunner(Action probe) : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            probe();
            return Task.FromResult(new ModuleProfile());
        }
    }

    /// <summary>Оркестратор методологій без прив'язок: прогін методологій порожній.</summary>
    private sealed class EmptyRunner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }

    private sealed class FixedClock : IClock
    {
        public DateTime UtcNow { get; } = Now;
    }
}
