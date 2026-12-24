// tests/Ecr.Infrastructure.Tests/Jobs/EditAutoRecalculationDbTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ D-577 (Q2, рішення людини 26.11): автоперерахунок методологій після правки — тихо, з відкладенням і злиттям (без
/// шторму на масовій вставці), лише в періоди, куди можна писати, і лише для документа з методологіями.
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально, не комітити): (1) <c>CalculationTrigger.EditDebounce = TimeSpan.Zero</c> — червоний
/// <c>Q2_сплеск_правок_дає_одну_відкладену_задачу_авто</c> (claim «зараз» бере задачу); (2) прибрати перевірку
/// <c>WritableAsync</c> у <c>RequestAfterEditAsync</c> — червоний <c>Q2_закритий_період_не_ставиться</c>; (3) у
/// <c>EditAutoRecalculation.OnEditedAsync</c> прибрати ворота прив'язок (<c>withMethodologies.Count == 0</c>) — червоний
/// <c>Q2_документ_без_методологій_нічого_не_ставить</c>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "D-577")]
public sealed class EditAutoRecalculationDbTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const long Document = 9_577_001;

    private static readonly PeriodKey Period = new(202604);

    [Fact]
    public async Task Q2_сплеск_правок_дає_одну_відкладену_задачу_авто()
    {
        await using var host = NewHost();
        var trigger = Trigger(host, PeriodState.Open);

        // ✎ fx-calc-issues-ui-1213: детермінізм без годинника хоста — усі моменти беруться з годинника SQL (як і `AvailableAt`):
        // вікно ЗЛИТТЯ = AvailableAt − «до виклику» лежить у [EditDebounce, EditDebounce + тривалість першого виклику], а сплеск
        // не зсуває AvailableAt (злиття лишає раніший момент). Холодний хост подовжує лише верхню межу, а не ламає тест.
        var before = await SqlNowAsync();
        var first = await trigger.RequestAfterEditAsync(Document, Period, CancellationToken.None);
        var afterFirst = await SqlNowAsync();
        Assert.NotNull(first);
        var availableAt = await AvailableAtAsync(first!);
        Assert.InRange(availableAt - before, CalculationTrigger.EditDebounce, CalculationTrigger.EditDebounce + (afterFirst - before) + TimeSpan.FromMilliseconds(10));

        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(first, await trigger.RequestAfterEditAsync(Document, Period, CancellationToken.None));
        }

        await using (var db = Sql.CreateContext())
        {
            var rows = await db.JobProgresses.Where(p => p.Lane == JobLanes.Recalc && p.State == "Queued").ToListAsync();
            var row = Assert.Single(rows);
            Assert.EndsWith(CalculationTrigger.AutoTargetOf(Document, Period), row.TargetKey, StringComparison.Ordinal);
            Assert.Null(row.CreatedByUserId);
            Assert.Contains("\"recalculateSubmitted\":true", row.Payload!, StringComparison.OrdinalIgnoreCase);
        }

        // Злиття: сплеск лишив ТОЙ САМИЙ момент доступності (не зсунув вікно від кожної нової правки — інакше шторм без кінця).
        Assert.Equal(availableAt, await AvailableAtAsync(first!));
    }

    [Fact]
    public async Task Q2_закритий_період_не_ставиться()
    {
        await using var host = NewHost();
        Assert.Null(await Trigger(host, PeriodState.Closed).RequestAfterEditAsync(Document, Period, CancellationToken.None));
        Assert.Null(await Trigger(host, PeriodState.Scheduled).RequestAfterEditAsync(Document, Period, CancellationToken.None));

        await using var db = Sql.CreateContext();
        Assert.Equal(0, await db.JobProgresses.CountAsync(p => p.Lane == JobLanes.Recalc));
    }

    /// <summary>
    /// ✎ D-577 (рішення координатора): річна розкладка — правка НЕ-місячної колонки якоря (загальні дані року) ставить і
    /// місяці-читачі (скрипт методології читає поле — <c>calc.MethodologyReadField</c>); якщо скрипт поле не читає — лише
    /// період правки (без зайвих прогонів).
    /// </summary>
    /// <remarks>
    /// Мутація (локально): у <c>EditAutoRecalculation.WithReaderMonthsAsync</c> одразу повертати <c>keys</c> — червоний
    /// перший крок (ставиться лише якір).
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Q2_правка_загальних_даних_якоря_будить_місяці_читачі(bool scriptReadsColumn)
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202602));
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603));
        var yearlyColumn = doc.ColumnDefIds[0];

        string columnCode;
        await using (var db = builder.CreateContext())
        {
            columnCode = (await db.ColumnDefs.AsNoTracking().FirstAsync(c => c.Id == yearlyColumn)).Code;
            var methodology = new Methodology(
                EcrCode.Create($"EY_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var version = new MethodologyVersion(
                methodology.Id, "1.0", CalculationLevel.Configuration, 1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                MethodologyEngine.Script);
            version.Publish(2, "q2 anchor", new DateOnly(2026, 1, 1), testsPassed: true, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            db.MethodologyVersions.Add(version);
            db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[^1], methodology.Id, "E_CO2", "{}"));
            await db.SaveChangesAsync();
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, scriptReadsColumn ? columnCode : "SomethingElse", otherMonths: false));
            await db.SaveChangesAsync();
        }

        var column = new ColumnDef(doc.TableDefId, EcrCode.Create(columnCode),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "y" }), 1, CellDataType.Decimal);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(column, yearlyColumn);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            doc.TemplateVersionId, 0, [], new Dictionary<int, ColumnDef> { [yearlyColumn] = column },
            new Dictionary<(int, string), RowDef>()));
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true);
        layouts.IsYearVersion(doc.TemplateVersionId).Returns(true);

        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns("job");

        await using (var db = builder.CreateContext())
        {
            var edit = new EditAutoRecalculation(db, trigger, metadata: metadata, layouts: layouts);
            var enqueued = await edit.OnEditedAsync(
                doc.DocumentId, [202601], new HashSet<int> { doc.TemplateVersionId },
                new Dictionary<int, IReadOnlySet<int>> { [202601] = new HashSet<int> { yearlyColumn } }, CancellationToken.None);
            Assert.Equal(scriptReadsColumn ? 3 : 1, enqueued);
        }

        await trigger.Received(1).RequestAfterEditAsync(doc.DocumentId, new PeriodKey(202601), Arg.Any<CancellationToken>());
        await trigger.Received(scriptReadsColumn ? 1 : 0).RequestAfterEditAsync(doc.DocumentId, new PeriodKey(202603), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Q2_документ_без_методологій_нічого_не_ставить_а_з_методологією_ставить_період_правки()
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var plain = await builder.BuildAsync(periodKey: Period.Value);
        var bound = await builder.BuildAsync(periodKey: Period.Value);

        await using (var db = builder.CreateContext())
        {
            var methodology = new Methodology(
                EcrCode.Create($"EA_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new CalculationBinding(bound.TableDefId, bound.ColumnDefIds[^1], methodology.Id, "E_CO2", "{}"));
            await db.SaveChangesAsync();
        }

        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns("job-1");

        await using (var db = builder.CreateContext())
        {
            var edit = new EditAutoRecalculation(db, trigger);
            Assert.Equal(0, await edit.OnEditedAsync(plain.DocumentId, [Period.Value], CancellationToken.None));
            Assert.Equal(1, await edit.OnEditedAsync(bound.DocumentId, [Period.Value, Period.Value], CancellationToken.None));
        }

        await trigger.DidNotReceive().RequestAfterEditAsync(plain.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await trigger.Received(1).RequestAfterEditAsync(bound.DocumentId, Period, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ M5 (D-442, рішення людини): payload автоперерахунку після правки погоджувача несе його аркуш (<c>approverSheets</c>) і
    /// <c>skipIfFresh</c>; злиття з правкою БЕЗ звільнення знімає звільнення (перетин), а «пропустити, якщо актуально» лишається
    /// лише коли обидві постановки його мають.
    /// </summary>
    /// <remarks>Мутація (локально): у <c>DbJobQueue</c> прибрати злиття <c>$.approverSheets</c> — червоний другий крок.</remarks>
    [Fact]
    public async Task M5_payload_авто_несе_аркуш_погоджувача_а_злиття_без_нього_звільнення_знімає()
    {
        await using var host = NewHost();
        var trigger = Trigger(host, PeriodState.Open);

        var jobId = await trigger.RequestAfterEditAsync(Document, Period, [77, 78], CancellationToken.None);
        Assert.NotNull(jobId);
        Assert.Contains("\"approverSheets\":[77,78]", await PayloadAsync(jobId!), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"skipIfFresh\":true", await PayloadAsync(jobId!), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(jobId, await trigger.RequestAfterEditAsync(Document, Period, [78], CancellationToken.None));
        Assert.Contains("\"approverSheets\":[78]", await PayloadAsync(jobId!), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(jobId, await trigger.RequestAfterEditAsync(Document, Period, CancellationToken.None));
        Assert.Contains("\"approverSheets\":[]", await PayloadAsync(jobId!), StringComparison.OrdinalIgnoreCase);

        // Власний перерахунок (без skipIfFresh) — злитий запит має виконатись.
        Assert.Equal(jobId, await trigger.RequestAsync(Document, Period, CancellationToken.None));
        Assert.Contains("\"skipIfFresh\":false", await PayloadAsync(jobId!), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ✎ P-1201-LIMITS: злиття в черзі в базі — період правки адміністратора додається до задачі, що вже чекає, і лишається після
    /// пізнішої звичайної постановки; сама по собі звичайна постановка його не має.
    /// </summary>
    /// <remarks>Мутація (локально): прибрати блок <c>adminClosedPeriods</c> у <c>DbJobQueue.MergePressFieldsSql</c> — червоний.</remarks>
    [Fact]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task Закритий_період_правки_адміністратора_переживає_злиття()
    {
        await using var host = NewHost();
        var trigger = Trigger(host, PeriodState.Open);
        var jobId = await trigger.RequestAfterEditAsync(Document, Period, CancellationToken.None);
        Assert.DoesNotContain("\"adminClosedPeriods\":[", await PayloadAsync(jobId!), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(jobId, await trigger.RequestAfterClosedEditAsync(Document, Period, null, CancellationToken.None));
        Assert.Equal(jobId, await trigger.RequestAfterEditAsync(Document, Period, CancellationToken.None));
        Assert.Contains("\"adminClosedPeriods\":[202604]", await PayloadAsync(jobId!), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ✎ Огляд H1: період, у який хук документа-джерела вже поставив власний перерахунок (з місяцями правки), автоперерахунок
    /// не ставить (інакше злиття без місяців розширило б його на весь рік).
    /// </summary>
    /// <remarks>Мутація (локально): прибрати фільтр <c>edit.Claimed</c> — червоний.</remarks>
    [Fact]
    public async Task H1_період_власного_перерахунку_хука_не_ставиться_вдруге()
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: Period.Value);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202605));
        await BindAsync(builder, doc);

        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns("job");

        await using (var db = builder.CreateContext())
        {
            var enqueued = await new EditAutoRecalculation(db, trigger).OnEditedAsync(
                doc.DocumentId, new EditedPeriods([Period.Value, 202605]) { Claimed = new HashSet<int> { Period.Value } },
                CancellationToken.None);
            Assert.Equal(1, enqueued);
        }

        await trigger.DidNotReceive().RequestAfterEditAsync(doc.DocumentId, Period, Arg.Any<CancellationToken>());
        await trigger.Received(1).RequestAfterEditAsync(doc.DocumentId, new PeriodKey(202605), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ Огляд H2 (c): документ, у якого рядків за період більше за межу <see cref="EditAutoRecalculation.MaxRowsKey"/>, —
    /// без автоперерахунку (прогін не тримає лок документа після кожної правки); на межі й нижче — ставиться; 0 — без межі.
    /// </summary>
    /// <remarks>Мутація (локально): у <c>WithoutHeavyAsync</c> повертати <c>periods</c> одразу — червоний (межа 3).</remarks>
    [Theory]
    [InlineData(3, 0)]
    [InlineData(4, 1)]
    [InlineData(0, 1)]
    public async Task H2_важкий_документ_без_автоперерахунку(int maxRows, int expected)
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: Period.Value, rowCount: 4);
        await BindAsync(builder, doc);

        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns("job");
        var configuration = Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(
                new Microsoft.Extensions.Configuration.ConfigurationBuilder(),
                new Dictionary<string, string?>
            {
                [EditAutoRecalculation.MaxRowsKey] = maxRows.ToString(System.Globalization.CultureInfo.InvariantCulture),
            })
            .Build();

        await using var db = builder.CreateContext();
        Assert.Equal(expected, await new EditAutoRecalculation(db, trigger, configuration).OnEditedAsync(
            doc.DocumentId, [Period.Value], CancellationToken.None));
    }

    /// <summary>
    /// ✎ Огляд M6: річна розкладка — правка МІСЯЧНОЇ колонки <c>X_M01</c>, яку скрипт читає за ІНШИЙ місяць (<c>row.X[m]</c>,
    /// <c>OtherMonths</c>), будить місяці року; читання лише свого місяця — лише період правки.
    /// </summary>
    /// <remarks>Мутація (локально): у <c>AnyReaderAsync</c> прибрати умову <c>OtherMonths</c> для основ місячних — червоний (true).</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task M6_правка_місячної_колонки_яку_читають_за_інший_місяць_будить_рік(bool otherMonths)
        => EditOfMonthColumnAsync("QTY_M01", link: null, otherMonths, otherMonths ? 3 : 1);

    /// <summary>
    /// ms-bindings-month-metadata: which name the edited month column belongs to is told by the link of the template, not by its code.
    /// A column of another scheme wakes the months that read it, a column linked to another name does not wake the readers of its code.
    /// </summary>
    [Theory]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    [InlineData("JAN_QTY", "QTY", 3)]
    [InlineData("QTY_M01", "OTHER", 1)]
    public Task An_edit_wakes_the_months_that_read_the_linked_name(string code, string link, int expected)
        => EditOfMonthColumnAsync(code, link, otherMonths: true, expected);

    /// <summary>
    /// fx-approved-month-mark MED1: a typed value that the script reads from another month was changed, and that month is approved. It is not
    /// calculated again, so it gets a mark; the open month gets none, and a second edit writes no second mark.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task An_edit_marks_the_approved_months_that_read_it()
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202602));
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603));
        var version = await BindAsync(builder, doc);
        var now = new DateTime(2026, 4, 1, 9, 0, 0, DateTimeKind.Utc);
        await using (var db = builder.CreateContext())
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version, MethodologyReadField.RecordedMarker, otherMonths: false));
            db.MethodologyReadFields.Add(new MethodologyReadField(version, "QTY", otherMonths: true));
            var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, 202602);
            state.Submit(5, now);
            state.Approve(6, now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var column = new ColumnDef(doc.TableDefId, EcrCode.Create("QTY_M01"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "q" }), 1, CellDataType.Decimal);
        column.SetMonth(true, 1);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(column, doc.ColumnDefIds[0]);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            doc.TemplateVersionId, 0, [], new Dictionary<int, ColumnDef> { [doc.ColumnDefIds[0]] = column },
            new Dictionary<(int, string), RowDef>()));
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true);
        layouts.IsYearVersion(doc.TemplateVersionId).Returns(true);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(now.AddMinutes(1));

        await using (var db = builder.CreateContext())
        {
            // As the container builds it: with everything it asks for.
            await using var services = new ServiceCollection()
                .AddSingleton(db).AddSingleton(Substitute.For<ICalculationTrigger>()).AddSingleton(metadata).AddSingleton(layouts)
                .AddSingleton<IAuditWriter>(new AuditWriter(db)).AddSingleton(clock)
                .BuildServiceProvider();
            var edit = ActivatorUtilities.CreateInstance<EditAutoRecalculation>(services);
            for (var i = 0; i < 2; i++)
            {
                await edit.OnEditedAsync(
                    doc.DocumentId, [202601], new HashSet<int> { doc.TemplateVersionId },
                    new Dictionary<int, IReadOnlySet<int>> { [202601] = new HashSet<int> { doc.ColumnDefIds[0] } }, CancellationToken.None);
            }
        }

        await using (var db = builder.CreateContext())
        {
            var prefix = $"{RecalculationSkips.AuditCorrelationPrefix}{doc.DocumentId}:%";
            var marks = await db.Database.SqlQuery<string>(
                $"SELECT CorrelationId AS Value FROM aud.StructureChange WHERE CorrelationId LIKE {prefix}").ToListAsync();
            Assert.Equal(RecalculationSkips.AuditCorrelation(doc.DocumentId, doc.SheetDefId, 202602), Assert.Single(marks));
        }
    }

    private async Task EditOfMonthColumnAsync(string code, string? link, bool otherMonths, int expected)
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202602));
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603));
        var monthColumn = doc.ColumnDefIds[0];

        var version = await BindAsync(builder, doc);
        await using (var db = builder.CreateContext())
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version, MethodologyReadField.RecordedMarker, otherMonths: false));
            db.MethodologyReadFields.Add(new MethodologyReadField(version, "QTY", otherMonths));
            await db.SaveChangesAsync();
        }

        var column = new ColumnDef(doc.TableDefId, EcrCode.Create(code),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "q" }), 1, CellDataType.Decimal);
        column.SetMonth(true, 1);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(column, monthColumn);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            doc.TemplateVersionId, 0, [], new Dictionary<int, ColumnDef> { [monthColumn] = column },
            new Dictionary<(int, string), RowDef>())
        {
            MonthInputAliases = link is null
                ? new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>>()
                : new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>>
                {
                    [(doc.TableDefId, 1)] = [new MonthInputAlias(doc.TableDefId, link, 1, monthColumn)],
                },
        });
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true);
        layouts.IsYearVersion(doc.TemplateVersionId).Returns(true);
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns("job");

        await using (var db = builder.CreateContext())
        {
            var enqueued = await new EditAutoRecalculation(db, trigger, metadata: metadata, layouts: layouts).OnEditedAsync(
                doc.DocumentId, [202601], new HashSet<int> { doc.TemplateVersionId },
                new Dictionary<int, IReadOnlySet<int>> { [202601] = new HashSet<int> { monthColumn } }, CancellationToken.None);
            Assert.Equal(expected, enqueued);
        }
    }

    /// <summary>
    /// ✎ Огляд L2: ворота без бази (кеш прив'язаних таблиць + знімки версій) дивляться версію КОЖНОГО періоду правки: правка
    /// двох періодів, де методологія прив'язана лише до таблиці версії другого, ставить автоперерахунок; без неї — ні.
    /// </summary>
    /// <remarks>Мутація (локально): у воротах брати лише першу версію (<c>versions.Take(1)</c>) — червоний перший рядок.</remarks>
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public async Task L2_ворота_без_бази_дивляться_версію_кожного_періоду(bool secondPeriodBound, int expected)
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: Period.Value);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202605));
        if (secondPeriodBound)
        {
            await BindAsync(builder, doc);
        }

        const int unboundVersion = -977_001; // менший за будь-який справжній Id: «лише перша версія» взяла б саме її
        const int unboundTable = 977_002;
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(unboundVersion, Arg.Any<CancellationToken>()).Returns(SnapshotWithTable(unboundVersion, unboundTable));
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(SnapshotWithTable(doc.TemplateVersionId, doc.TableDefId));
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns("job");

        await using var db = builder.CreateContext();
        var edit = new EditAutoRecalculation(db, trigger, boundTables: new BoundTablesCache(), metadata: metadata);
        Assert.Equal(expected, await edit.OnEditedAsync(
            doc.DocumentId, [Period.Value, 202605], new HashSet<int> { unboundVersion, doc.TemplateVersionId }, CancellationToken.None));
    }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE AC-0/AC-3 (live doc 96 202601, 04.12 13:18): правка в ЗАКРИТОМУ місяці, дозволена без обходу
    /// AC-45 (не-місячна колонка закритого якоря у відкритому році, B24), — позначки адміністратора немає, а задачу перерахунку
    /// ставить сам факт насіння: по задачі на кожен аркуш правки (ціль <c>-auto-s{аркуш}</c>, payload з аркушем і цим закритим
    /// періодом). Закритий місяць-читач тієї самої правки (без насіння) не ставиться.
    /// </summary>
    /// <remarks>
    /// Мутації (локально, не комітити): (1) у <c>EditAutoRecalculation.EnqueueAsync</c> прибрати умову <c>SeedColumns</c> —
    /// червоний (0 задач: тригер відкидає закритий); (2) <c>RecalculationWritePolicy.PermitsAfterEdit</c> → <c>Check(state)</c> —
    /// червоний (так само); (3) у <c>CalculationTrigger.EnqueueAfterEditAsync</c> ціль <c>AutoTargetOf</c> для аркуша — червоний
    /// (одна злита задача замість двох); (4) у <c>EnqueueAsync</c> ставити й місяці без насіння як правку — червоний (є задача 202602).
    /// </remarks>
    [Fact]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task AC0_правка_закритого_місяця_без_обходу_ставить_перерахунок_лише_аркушів_правки()
    {
        const int closedEdited = 202601;
        const int closedReader = 202602;
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: closedEdited);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(closedReader));
        await BindAsync(builder, doc);

        const int otherSheet = 977_101;
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(TwoSheetSnapshot(
            doc.TemplateVersionId, (doc.SheetDefId, doc.TableDefId, doc.ColumnDefIds[0]), (otherSheet, 977_102, 977_103)));

        await using var host = NewHost();
        var trigger = Trigger(host, PeriodState.Closed);
        await using (var db = builder.CreateContext())
        {
            var enqueued = await new EditAutoRecalculation(db, trigger, metadata: metadata).OnEditedAsync(
                doc.DocumentId,
                new EditedPeriods([closedEdited, closedReader])
                {
                    TemplateVersionIds = new HashSet<int> { doc.TemplateVersionId },
                    SeedColumns = new Dictionary<int, IReadOnlySet<int>> { [closedEdited] = new HashSet<int> { doc.ColumnDefIds[0], 977_103 } },
                },
                CancellationToken.None);
            Assert.Equal(1, enqueued);
        }

        await using (var db = Sql.CreateContext())
        {
            var rows = await db.JobProgresses.AsNoTracking().Where(p => p.Lane == JobLanes.Recalc).ToListAsync();
            Assert.Equal(2, rows.Count);
            foreach (var sheet in new[] { otherSheet, doc.SheetDefId })
            {
                var target = CalculationTrigger.AutoSheetTargetOf(doc.DocumentId, new PeriodKey(closedEdited), sheet);
                Assert.Contains(rows, r => r.TargetKey!.EndsWith(target, StringComparison.Ordinal));
            }

            foreach (var row in rows)
            {
                Assert.Contains("\"adminClosedPeriods\":[202601]", row.Payload!, StringComparison.OrdinalIgnoreCase);
                Assert.Matches("\"sheetDefId\":\\d+", row.Payload!);

                // ✎ огляд HIGH-2: задача аркуша — без «пропустити, якщо свіжо» (свіжість документа сховала б інший аркуш).
                Assert.Contains("\"skipIfFresh\":false", row.Payload!, StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain(rows, r => r.TargetKey!.Contains("p202602", StringComparison.Ordinal));
        }
    }

    /// <summary>✎ P-1204-ISSUES-ONE-SOURCE AC-3: відкритий місяць правки — звичайна постановка документа (як доти).</summary>
    [Fact]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task AC3_відкритий_місяць_правки_звичайна_постановка_документа()
    {
        await using var host = NewHost();
        var jobId = await Trigger(host, PeriodState.Open)
            .RequestAfterEditInPeriodAsync(Document, Period, [5, 6], approverSheetDefIds: null, CancellationToken.None);
        Assert.NotNull(jobId);
        await using var db = Sql.CreateContext();
        var row = Assert.Single(await db.JobProgresses.AsNoTracking().Where(p => p.Lane == JobLanes.Recalc).ToListAsync());
        Assert.EndsWith(CalculationTrigger.AutoTargetOf(Document, Period), row.TargetKey, StringComparison.Ordinal);
        Assert.DoesNotContain("\"adminClosedPeriods\":[", row.Payload!, StringComparison.OrdinalIgnoreCase);
    }

    private static TemplateVersionSnapshot TwoSheetSnapshot(
        int versionId, params (int Sheet, int Table, int Column)[] sheets)
    {
        var defs = new List<SheetDef>();
        var columns = new Dictionary<int, ColumnDef>();
        foreach (var (sheetId, tableId, columnId) in sheets)
        {
            var sheet = new SheetDef(versionId, EcrCode.Create($"AC0S{sheetId}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "s" }), 1);
            typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(sheet, sheetId);
            var table = new TableDef(sheetId, EcrCode.Create($"AC0T{tableId}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "t" }), 1,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(table, tableId);
            var column = new ColumnDef(tableId, EcrCode.Create($"AC0C{columnId}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "c" }), 1, CellDataType.Decimal);
            typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(column, columnId);
            table.AddColumn(column);
            sheet.AddTable(table);
            defs.Add(sheet);
            columns[columnId] = column;
        }

        return new TemplateVersionSnapshot(versionId, 0, defs, columns, new Dictionary<(int, string), RowDef>());
    }

    private static TemplateVersionSnapshot SnapshotWithTable(int versionId, int tableId)
    {
        var sheet = new SheetDef(versionId, EcrCode.Create($"L2S{tableId}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "s" }), 1);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(sheet, tableId + 1);
        var table = new TableDef(tableId + 1, EcrCode.Create($"L2T{tableId}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "t" }), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(table, tableId);
        sheet.AddTable(table);
        return new TemplateVersionSnapshot(versionId, 0, [sheet], new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>());
    }

    private static async Task<int> BindAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        await using var db = builder.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create($"EB_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            MethodologyEngine.Script);
        version.Publish(2, "review", new DateOnly(2026, 1, 1), testsPassed: true, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        db.MethodologyVersions.Add(version);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[^1], methodology.Id, "E_CO2", "{}"));
        await db.SaveChangesAsync();
        return version.Id;
    }

    private async Task<string> PayloadAsync(string jobId)
    {
        await using var db = Sql.CreateContext();
        return (await db.JobProgresses.AsNoTracking().SingleAsync(p => p.JobId == jobId)).Payload!;
    }

    private async Task<DateTime> SqlNowAsync()
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(SYSUTCDATETIME() AS datetime2(3));";
        return (DateTime)(await command.ExecuteScalarAsync())!;
    }

    private async Task<DateTime> AvailableAtAsync(string jobId)
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT AvailableAt FROM itg.JobProgress WHERE JobId = @id;";
        command.Parameters.AddWithValue("@id", jobId);
        return (DateTime)(await command.ExecuteScalarAsync())!;
    }

    private static CalculationTrigger Trigger(Host host, PeriodState state)
    {
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodStateAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(state);

        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): закритий місяць відмовляє автоперерахунку лише
        // ПОЗА вікном проєкту — «закритий» у тестах цього класу означає «закритий, вікно закінчилось» (у вікні він
        // ставиться, як відкритий: CalculationTriggerTests).
        periods.FindRecalculationWindowAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(state == PeriodState.Closed ? RecalculationWindowState.Ended : RecalculationWindowState.Open);

        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSheetsAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<ApprovalState>());

        var documents = Substitute.For<IDocumentStore>();
        documents.GetIncludedSheetIdsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<int>());

        var sheetCopies = Substitute.For<IDocumentSheetCopyStore>();
        sheetCopies.ListGroupsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<SheetCopyGroupInfo>());

        var scheduler = new DbBackgroundJobScheduler(
            host.Queue, new QuartzJobScheduler(null, new JobProgressStore(host.Db), new SystemClock()), new JobQueueSignal());
        return new CalculationTrigger(scheduler, periods, workflow, documents, sheetCopies);
    }
}
