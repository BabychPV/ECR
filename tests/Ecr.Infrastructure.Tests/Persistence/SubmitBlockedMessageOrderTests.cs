using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Порядок блокувальних повідомлень у тілі 422 подання аркуша — детермінований:
/// таблиця (порядок на аркуші) → рядок (порядок створення) → колонка (порядок
/// на екрані).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Що було: <c>MissingRequiredColumnMessages</c> перебирав словник рядків у
/// порядку, в якому їх повернула база (без <c>ORDER BY</c>), а таблиці йшли за
/// <c>TableInstance.Id</c> — порядком створення екземплярів, а не таблиць на
/// аркуші. Колонки — за порядком у списку знімка, а не за <c>Ordinal</c>.
/// </para>
/// <para>
/// ⚠ Дані зібрані так, щоб кожен із цих «природних» порядків РОЗХОДИВСЯ з
/// очікуваним: таблиці створюються у зворотному до <c>TableDef.Ordinal</c>
/// порядку, колонки лежать у знімку у зворотному до <c>ColumnDef.Ordinal</c>
/// порядку, а ключі рядків ідуть рядково у зворотному до <c>TableRow.Id</c>
/// порядку (сортування за <c>RowKey</c> теж дало б хибне).
/// </para>
/// <para>
/// ⚠ Рядки — за ПОРЯДКОМ СТВОРЕННЯ (<c>TableRow.Id</c>), а не «як на екрані»:
/// екранний <c>TableRow.Ordinal</c> пакетно жоден порт не віддає (наближення,
/// названий борг у <c>SubmitSheetHandler.OrderAsOnScreen</c>).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class SubmitBlockedMessageOrderTests(SqlServerFixture sql)
{
    private const int UserId = 1;

    private const int TableCount = 3;

    private const int RowsPerTable = 3;

    private const int ColumnsPerTable = 3;

    /// <summary>Скільки перших за <c>Ordinal</c> колонок кожної таблиці обов'язкові.</summary>
    private const int RequiredColumns = 2;

    private static int _counter;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P3")]
    public async Task Два_подання_на_тих_самих_даних_дають_однаковий_порядок_повідомлень()
    {
        var doc = await ArrangeAsync();

        var first = await BlockedMessagesAsync(doc);
        var second = await BlockedMessagesAsync(doc);

        Assert.Equal(TableCount * RowsPerTable * RequiredColumns, first.Count);
        Assert.Equal(first, second);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P3")]
    public async Task Порядок_повідомлень_таблиця_аркуша_порядок_створення_рядків_колонка_екрана()
    {
        var doc = await ArrangeAsync();

        // Очікуване будується явно, не з обробника: таблиці за Ordinal на
        // аркуші, рядки за порядком створення (TableRow.Id), колонки за Ordinal.
        var expected = doc.Tables
            .OrderBy(t => t.Ordinal)
            .SelectMany(t => t.Rows
                .OrderBy(r => r.Id)
                .SelectMany(r => t.Columns
                    .Where(c => c.Required)
                    .OrderBy(c => c.Ordinal)
                    .Select(c => (RowKey: (string?)r.Key, ColumnCode: (string?)c.Code))))
            .ToList();

        var actual = await BlockedMessagesAsync(doc);

        Assert.True(
            expected.SequenceEqual(actual),
            "Порядок повідомлень 422 не «таблиця аркуша → порядок створення рядків → колонка екрана».\n"
            + $"Очікувано:\n  {string.Join("\n  ", expected)}\nФактично:\n  {string.Join("\n  ", actual)}");
    }

    /// <summary>
    /// ✎ D-577 (Q6, рішення людини 26.11; BUG-9): порожній обов'язковий вхід методології рівня Block блокує подання — і в
    /// рядку, якого ніхто не правив після появи вимоги (ворота PATCH його не бачили). Порожній запасний рядок — ні (Q4).
    /// </summary>
    /// <remarks>
    /// Мутація (локально, не комітити): у <c>SubmitSheetHandler</c> прибрати блок D-577 (Q6) — тест червоніє (подання
    /// проходить без 422). Без сканера (<c>requiredInputs = null</c>) — те саме: перевірка лише за наявності порту.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-577")]
    public async Task Q6_порожній_вхід_методології_Block_блокує_подання_порожній_запасний_рядок_ні()
    {
        var arranged = await ArrangeAsync();
        var doc = arranged with
        {
            Tables = [.. arranged.Tables.Select(t => t with { Columns = [.. t.Columns.Select(c => c with { Required = false })] })],
        };
        var first = doc.Tables.Single(t => t.TableDefId == doc.Document.TableDefId);
        var started = first.Rows.OrderBy(r => r.Id).First();
        var inputColumn = first.Columns.OrderBy(c => c.Ordinal).First();
        var requiredColumn = first.Columns.OrderBy(c => c.Ordinal).Skip(1).First();

        await using (var db = CreateContext())
        {
            await new NormalizedCellStore(db).ApplyAsync(
                new CellChangeSet(
                    doc.Document.TableInstanceId,
                    [new CellRecord(new CellAddress(doc.PeriodKey, started.Id, inputColumn.Id), first.TableDefId, new CellValueData { ValueNumeric = 5m })],
                    [], [], UserId, IsLateEdit: false),
                CancellationToken.None);
        }

        await using var context = CreateContext();
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() =>
            BuildSubmit(context, doc, RequiredInputs(first.TableDefId, requiredColumn.Id))
                .HandleAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, CancellationToken.None));

        Assert.Equal("err.ECR-SUB-4221.validationBlocked", error.Details?["messageKey"]);
        var messages = Assert.IsAssignableFrom<System.Collections.IEnumerable>(error.Details?["messages"]).Cast<object>().ToList();
        var only = Assert.Single(messages);
        var type = only.GetType();
        Assert.Equal("ECR-CALC-0437", (string?)type.GetProperty("RuleCode")!.GetValue(only));
        Assert.Equal(started.Key, (string?)type.GetProperty("RowKey")!.GetValue(only));
        Assert.Equal(requiredColumn.Code, (string?)type.GetProperty("ColumnCode")!.GetValue(only));
    }

    /// <summary>
    /// ✎ P-1129-MONTHWARN (рішення людини 29.11): виведена вимога, знайдена через МІСЯЧНИЙ розв'язувач річної розкладки (скрипт
    /// читає <c>QTY</c>, у таблиці — <c>QTY_M01</c> місяця періоду), — лише Warn: подання з порожньою коміркою НЕ дає 422.
    /// Контроль: та сама колонка, яку скрипт читає ТОЧНИМ кодом (<c>QTY_M01</c>) на версії з правилами, — Block, 422.
    /// </summary>
    /// <remarks>Мутація (локально): <c>DerivedSeverity</c> без гілки <c>monthResolved</c> — «base» червоний (422).</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-578")]
    [InlineData("base", false)]
    [InlineData("exact", true)]
    public async Task MonthWarn_місячний_вхід_річної_розкладки_не_блокує_подання_точний_блокує(string read, bool blocks)
    {
        var arranged = await ArrangeAsync();
        var firstSpec = arranged.Tables.Single(t => t.TableDefId == arranged.Document.TableDefId);
        var month = (byte)(arranged.PeriodKey.Value % 100);
        var monthColumn = firstSpec.Columns.OrderBy(c => c.Ordinal).Skip(1).First();
        var monthCode = $"QTY_M{month:00}";
        var doc = arranged with
        {
            Tables =
            [
                .. arranged.Tables.Select(t => t with
                {
                    Columns =
                    [
                        .. t.Columns.Select(c => c.Id == monthColumn.Id
                            ? c with { Required = false, Code = monthCode, Month = month }
                            : c with { Required = false }),
                    ],
                }),
            ],
        };
        var first = doc.Tables.Single(t => t.TableDefId == doc.Document.TableDefId);
        var started = first.Rows.OrderBy(r => r.Id).First();
        var inputColumn = first.Columns.OrderBy(c => c.Ordinal).First();

        await using (var db = CreateContext())
        {
            await new NormalizedCellStore(db).ApplyAsync(
                new CellChangeSet(
                    doc.Document.TableInstanceId,
                    [new CellRecord(new CellAddress(doc.PeriodKey, started.Id, inputColumn.Id), first.TableDefId, new CellValueData { ValueNumeric = 5m })],
                    [], [], UserId, IsLateEdit: false),
                CancellationToken.None);
        }

        await using var context = CreateContext();
        var submit = BuildSubmit(context, doc, DerivedRequiredInputs(first.TableDefId, read == "base" ? "QTY" : monthCode));
        if (!blocks)
        {
            // Жодного 422 з ECR-CALC-0437: вимога місячного входу — лише попередження.
            var error = await Record.ExceptionAsync(() => submit.HandleAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, CancellationToken.None));
            Assert.False(
                error is BusinessRuleException rule && Equals(rule.Details?["messageKey"], "err.ECR-SUB-4221.validationBlocked"),
                $"подання заблоковано: {error}");
            return;
        }

        var blocked = await Assert.ThrowsAsync<BusinessRuleException>(() =>
            submit.HandleAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, CancellationToken.None));
        Assert.Equal("err.ECR-SUB-4221.validationBlocked", blocked.Details?["messageKey"]);
        var only = Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(blocked.Details?["messages"]).Cast<object>());
        Assert.Equal("ECR-CALC-0437", (string?)only.GetType().GetProperty("RuleCode")!.GetValue(only));
        Assert.Equal(monthCode, (string?)only.GetType().GetProperty("ColumnCode")!.GetValue(only));
    }

    /// <summary>
    /// F245: period 2 of a project of quarters is April-June. A row with a value of April and without the value it needs all year is refused; a
    /// row with nothing but a value in the column of February has no data of the quarter and is not refused.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F245")]
    [InlineData(4, true)]
    [InlineData(2, false)]
    public async Task Submission_of_the_second_quarter_goes_by_the_columns_of_April_to_June(int filledMonth, bool refused)
    {
        var arranged = await ArrangeAsync(periodKey: 202602);
        var columns = arranged.Tables.Single(t => t.TableDefId == arranged.Document.TableDefId).Columns.OrderBy(c => c.Ordinal).ToList();
        ColumnSpec Renamed(ColumnSpec column) => columns.FindIndex(c => c.Id == column.Id) switch
        {
            0 => column with { Required = false, Code = "KIND" },
            1 => column with { Required = false, Code = "QTY_M02", Month = 2 },
            2 => column with { Required = false, Code = "QTY_M04", Month = 4 },
            _ => column with { Required = false },
        };
        var doc = arranged with { Tables = [.. arranged.Tables.Select(t => t with { Columns = [.. t.Columns.Select(Renamed)] })] };
        var first = doc.Tables.Single(t => t.TableDefId == doc.Document.TableDefId);
        var started = first.Rows.OrderBy(r => r.Id).First();
        var filled = first.Columns.Single(c => c.Month == filledMonth);

        await using (var db = CreateContext())
        {
            await new NormalizedCellStore(db).ApplyAsync(
                new CellChangeSet(
                    doc.Document.TableInstanceId,
                    [new CellRecord(new CellAddress(doc.PeriodKey, started.Id, filled.Id), first.TableDefId, new CellValueData { ValueNumeric = 5m })],
                    [], [], UserId, IsLateEdit: false),
                CancellationToken.None);
        }

        await using var context = CreateContext();
        var submit = BuildSubmit(context, doc, DerivedRequiredInputs(
            first.TableDefId, "QTY", new PeriodBounds(new DateOnly(2026, 4, 1), new DateOnly(2026, 6, 30)), alsoReads: "KIND"));
        var error = await Record.ExceptionAsync(() => submit.HandleAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, CancellationToken.None));

        var blocked = error is BusinessRuleException rule && Equals(rule.Details?["messageKey"], "err.ECR-SUB-4221.validationBlocked")
            ? Assert.IsAssignableFrom<System.Collections.IEnumerable>(rule.Details!["messages"]).Cast<object>()
                .Select(m => (
                    (string?)m.GetType().GetProperty("RowKey")!.GetValue(m), (string?)m.GetType().GetProperty("ColumnCode")!.GetValue(m)))
                .ToList()
            : [];
        List<(string?, string?)> expected = refused ? [(started.Key, "KIND")] : [];
        Assert.Equal(expected, blocked);
    }

    /// <summary>Сканер над версією-скриптом із правилом, без заведених вимог: виведена вимога — з поля <paramref name="readField"/>.</summary>
    private static Ecr.Application.Documents.RequiredInputs.RequiredInputsScanner DerivedRequiredInputs(
        int tableDefId, string readField, PeriodBounds? bounds = null, string? alsoReads = null)
    {
        const int MethodologyId = 4_578;
        var at = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var version = new Ecr.Domain.Entities.Calculations.MethodologyVersion(
            MethodologyId, "1.0", CalculationLevel.Configuration, 1, at, MethodologyEngine.Script);
        IReadOnlyList<Ecr.Domain.Entities.Calculations.MethodologyRule> rules = [version.AddRule(EcrCode.Create("all"), "{}", 100)];
        version.Publish(publishedByUserId: 2, "monthwarn", new DateOnly(2026, 1, 1), testsPassed: true, at);

        var store = Substitute.For<IMethodologyStore>();
        store.GetMethodologyIdsBoundToTableAsync(tableDefId, Arg.Any<CancellationToken>()).Returns(new List<int> { MethodologyId });
        store.GetMethodologyIdsBoundPerTableAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(call => (IReadOnlyDictionary<int, IReadOnlyList<int>>)call.Arg<IReadOnlyCollection<int>>()
                 .ToDictionary(id => id, id => (IReadOnlyList<int>)(id == tableDefId ? [MethodologyId] : [])));
        store.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<int> { MethodologyId });
        store.GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<Ecr.Domain.Entities.Calculations.MethodologyVersion> { version });
        store.GetRulesOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(rules);
        store.GetRequiredInputsOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<Ecr.Domain.Entities.Calculations.MethodologyRequiredInput>());
        store.GetReadFieldsOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<string?> { "", readField, alsoReads }
                 .OfType<string>().Select(field => new MethodologyReadFieldInfo(version.Id, field, false)).ToList());
        store.GetVersionLabelsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<int, MethodologyVersionLabel> { [version.Id] = new(version.Id, "MW_TEST", "1.0") });

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(bounds ?? new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        return new Ecr.Application.Documents.RequiredInputs.RequiredInputsScanner(store, periods);
    }

    /// <summary>Сканер вимог над методологією з однією вимогою Block на <paramref name="columnId"/> таблиці <paramref name="tableDefId"/>.</summary>
    private static Ecr.Application.Documents.RequiredInputs.RequiredInputsScanner RequiredInputs(int tableDefId, int columnId)
    {
        const int MethodologyId = 4_577;
        var at = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var version = new Ecr.Domain.Entities.Calculations.MethodologyVersion(
            MethodologyId, "1.0", CalculationLevel.Configuration, 1, at);
        IReadOnlyList<Ecr.Domain.Entities.Calculations.MethodologyRule> rules = [version.AddRule(EcrCode.Create("all"), "{}", 100)];
        var required = version.AddRequiredInput(columnId, RequiredInputSeverity.Block, hint: null);
        version.Publish(publishedByUserId: 2, "q6", new DateOnly(2026, 1, 1), testsPassed: true, at);

        var store = Substitute.For<IMethodologyStore>();
        store.GetMethodologyIdsBoundToTableAsync(tableDefId, Arg.Any<CancellationToken>()).Returns(new List<int> { MethodologyId });
        // ✎ Огляд M1: подання планує вимоги на аркуш — прив'язки всіх таблиць одним зверненням.
        store.GetMethodologyIdsBoundPerTableAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(call => (IReadOnlyDictionary<int, IReadOnlyList<int>>)call.Arg<IReadOnlyCollection<int>>()
                 .ToDictionary(id => id, id => (IReadOnlyList<int>)(id == tableDefId ? [MethodologyId] : [])));
        store.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<int> { MethodologyId });
        store.GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<Ecr.Domain.Entities.Calculations.MethodologyVersion> { version });
        store.GetRulesOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(rules);
        store.GetRequiredInputsOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<Ecr.Domain.Entities.Calculations.MethodologyRequiredInput> { required });
        store.GetVersionLabelsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<int, MethodologyVersionLabel> { [version.Id] = new(version.Id, "Q6_TEST", "1.0") });

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        return new Ecr.Application.Documents.RequiredInputs.RequiredInputsScanner(store, periods);
    }

    /// <summary>Подає аркуш і повертає (RowKey, ColumnCode) повідомлень із тіла 422 у їхньому порядку.</summary>
    private async Task<List<(string? RowKey, string? ColumnCode)>> BlockedMessagesAsync(Scenario doc)
    {
        await using var db = CreateContext();
        var handler = BuildSubmit(db, doc);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() =>
            handler.HandleAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, CancellationToken.None));

        Assert.Equal("err.ECR-SUB-4221.validationBlocked", error.Details?["messageKey"]);
        var messages = Assert.IsAssignableFrom<System.Collections.IEnumerable>(error.Details?["messages"]);

        var result = new List<(string? RowKey, string? ColumnCode)>();
        foreach (var message in messages)
        {
            var type = message.GetType();
            Assert.Equal("ECR-CELL-0422", (string?)type.GetProperty("RuleCode")!.GetValue(message));
            result.Add((
                (string?)type.GetProperty("RowKey")!.GetValue(message),
                (string?)type.GetProperty("ColumnCode")!.GetValue(message)));
        }

        return result;
    }

    /// <summary>
    /// Документ з <see cref="TableCount"/> таблицями одного аркуша, без жодної
    /// клітинки: кожен рядок порушує кожну обов'язкову колонку.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(int periodKey = 202601)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey, columnCount: ColumnsPerTable, rowCount: RowsPerTable);
        var now = new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);

        // Таблиці: [0] — із будівника, створена ПЕРШОЮ (найменший TableInstance.Id).
        var created = new List<(int TableDefId, IReadOnlyList<int> ColumnIds, IReadOnlyList<(long Id, string Key)> Rows)>();

        await using (var db = builder.CreateContext())
        {
            var builderRows = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.TableInstanceId == doc.TableInstanceId)
                .Select(r => new { r.Id, r.RowKeyValue })
                .ToListAsync();
            created.Add((doc.TableDefId, doc.ColumnDefIds, [.. builderRows.Select(r => (r.Id, r.RowKeyValue))]));

            for (var t = 1; t < TableCount; t++)
            {
                var tag = $"{Interlocked.Increment(ref _counter)}O{Guid.NewGuid():N}"[..12].ToUpperInvariant();
                var table = new TableDef(
                    doc.SheetDefId, EcrCode.Create($"TO{tag}"), Name($"Table {tag}"), t + 1,
                    TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
                db.TableDefs.Add(table);
                await db.SaveChangesAsync();

                var columnIds = new List<int>();
                for (var c = 1; c <= ColumnsPerTable; c++)
                {
                    var column = new ColumnDef(table.Id, EcrCode.Create($"O{c}_{tag}"), Name($"Col {c}"), c, CellDataType.Decimal);
                    db.ColumnDefs.Add(column);
                    await db.SaveChangesAsync();
                    columnIds.Add(column.Id);
                }

                var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
                var firstRowId = await loader.ReserveIdsAsync("doc.TableRowSeq", RowsPerTable, CancellationToken.None);
                db.TableInstances.Add(new TableInstance(doc.PeriodKey, instanceId, doc.DocumentId, table.Id, now));

                // ⚠ Ключі рядків — рядково у ЗВОРОТНОМУ до Id порядку: сортування
                // за RowKey дало б інший порядок, ніж порядок створення.
                var rows = new List<(long Id, string Key)>();
                for (var r = 0; r < RowsPerTable; r++)
                {
                    var key = $"R{RowsPerTable - r}_{tag}";
                    db.TableRows.Add(new TableRow(doc.PeriodKey, firstRowId + r, instanceId, RowKey.Create(key), r + 1, now));
                    rows.Add((firstRowId + r, key));
                }

                await db.SaveChangesAsync();
                created.Add((table.Id, columnIds, rows));
            }
        }

        // ⚠ Ordinal на аркуші — ЗВОРОТНИЙ до порядку створення: перша створена
        // таблиця (найменший TableInstance.Id) стоїть на екрані останньою.
        var tables = created.Select((t, i) => new TableSpec(
            t.TableDefId,
            Ordinal: TableCount - i,
            Columns: [.. t.ColumnIds.Select((id, c) => new ColumnSpec(id, $"C{id}", Ordinal: c + 1, Required: c < RequiredColumns))],
            Rows: [.. t.Rows.Select(r => new RowSpec(r.Id, r.Key))])).ToList();

        return new Scenario(doc, tables);
    }

    private static SubmitSheetHandler BuildSubmit(
        EcrDbContext db, Scenario doc, Ecr.Application.Documents.RequiredInputs.RequiredInputsScanner? requiredInputs = null)
    {
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var clock = new FixedClock(new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc));

        var documents = Substitute.For<IDocumentStore>();
        documents.HasSheetAsync(doc.DocumentId, doc.SheetDefId, Arg.Any<CancellationToken>()).Returns(true);
        documents.FindProjectIdAsync(doc.DocumentId, Arg.Any<CancellationToken>()).Returns(doc.Document.ProjectId);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(Profile());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CanSubmitAsync(
                  Arg.Any<AccessProfile>(), doc.DocumentId, doc.SheetDefId, Arg.Any<PeriodKey>(),
                  Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<string, ExpressionValue>());
        headers.GetValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<int, DocumentHeaderValueData>());

        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetMethodologyIdsBoundToTableAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                     .Returns(new List<int>());
        methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                     .Returns(requiredInputs is null ? new List<int>() : new List<int> { 4_577, 4_578 });
        methodologies.GetCalculationFreshnessAsync(
                         Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
                     .Returns(new CalculationFreshness(null, null));

        var metadata = Metadata(doc);

        // ⚠ S6: тіло 422 фільтрується межами читання подавача; тут він бачить усе.
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), doc.DocumentId, Arg.Any<CancellationToken>())
              .Returns(async _ => ReadScopes.Everything(
                  await metadata.GetAsync(doc.Document.TemplateVersionId, CancellationToken.None)));

        return new SubmitSheetHandler(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), new WorkflowStore(db), documents,
            metadata, access,
            new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
            headers,
            new UnitOfWork(db), User(), clock, new SheetEditGate(db),
            Recalculation(db, doc, metadata, clock),
            methodologies,
            new TemplateVersionStore(db),
            new RegistryStore(db),
            new AuditWriter(db),
            requiredInputs: requiredInputs);
    }

    /// <summary>Перерахунок аркуша на реальних сховищах (формул у знімку немає).</summary>
    private static RecalculationService Recalculation(EcrDbContext db, Scenario doc, IMetadataCache metadata, IClock clock)
    {
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(doc.DocumentId, doc.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        periods.FindPeriodStateAsync(doc.DocumentId, doc.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns((PeriodState?)PeriodState.Open);

        var versions = Substitute.For<ITemplateVersionStore>();
        versions.ListFormulaDependenciesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<string, ExpressionValue>());

        return new RecalculationService(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), periods, metadata, versions,
            new RealFormulaEngine(), units, Substitute.For<IRegistryStore>(), headers,
            new AuditWriter(db), clock, new UnitOfWork(db), new SheetEditGate(db));
    }

    /// <summary>
    /// Знімок структури: таблиці з Ordinal зі сценарію; колонки кожної таблиці
    /// додані в список у ЗВОРОТНОМУ до Ordinal порядку.
    /// </summary>
    private static IMetadataCache Metadata(Scenario doc)
    {
        var sheet = new SheetDef(doc.Document.TemplateVersionId, EcrCode.Create($"SH{doc.SheetDefId}"), Name("Sheet"), 1);
        SetId(sheet, doc.SheetDefId);

        var columnsById = new Dictionary<int, ColumnDef>();
        foreach (var spec in doc.Tables)
        {
            var table = new TableDef(doc.SheetDefId, EcrCode.Create($"TB{spec.TableDefId}"), Name("Table"), spec.Ordinal,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
            SetId(table, spec.TableDefId);

            foreach (var columnSpec in spec.Columns.OrderByDescending(c => c.Ordinal))
            {
                var column = new ColumnDef(spec.TableDefId, EcrCode.Create(columnSpec.Code), Name("Col"), columnSpec.Ordinal, CellDataType.Decimal);
                SetId(column, columnSpec.Id);
                column.SetRequired(columnSpec.Required);
                if (columnSpec.Month is { } month)
                {
                    column.SetMonth(true, month);
                }

                table.AddColumn(column);
                columnsById[column.Id] = column;
            }

            sheet.AddTable(table);
        }

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: doc.Document.TemplateVersionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: columnsById,
            RowsByKey: new Dictionary<(int, string), RowDef>());

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.Document.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);
        return metadata;
    }

    private static void SetId(object entity, int id)
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    private static AccessProfile Profile() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p", UserId = UserId, SecurityStamp = "s",
        Permissions = new HashSet<string>(), Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(), RoleIds = new HashSet<int>(),
    };

    private static ICurrentUser User()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return user;
    }

    private EcrDbContext CreateContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private sealed record ColumnSpec(int Id, string Code, int Ordinal, bool Required, byte? Month = null);

    private sealed record RowSpec(long Id, string Key);

    private sealed record TableSpec(int TableDefId, int Ordinal, IReadOnlyList<ColumnSpec> Columns, IReadOnlyList<RowSpec> Rows);

    private sealed record Scenario(TestDocument Document, IReadOnlyList<TableSpec> Tables)
    {
        public long DocumentId => Document.DocumentId;

        public int SheetDefId => Document.SheetDefId;

        public PeriodKey PeriodKey => Document.PeriodKey;
    }

    private sealed class FixedClock(DateTime utcNow) : IClock
    {
        public DateTime UtcNow { get; } = utcNow;
    }
}
