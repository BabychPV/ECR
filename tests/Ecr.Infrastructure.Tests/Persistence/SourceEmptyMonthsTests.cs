// tests/Ecr.Infrastructure.Tests/Persistence/SourceEmptyMonthsTests.cs
using Ecr.Application.Common;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// land-gas-silent-zero (R3): місяць HSE400, введений самими нулями, — рядки Land, пораховані на ньому, названо
/// (<see cref="SourceEmptyMonths"/> через <see cref="DocumentSourceMonthGate.ListEmptyMonthsAsync"/>); результатів і воріт
/// подання це не змінює. Справжній SQL Server, період 2099xx, усе власне (правило 394).
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "land-gas-silent-zero")]
public sealed partial class SourceEmptyMonthsTests(SqlServerFixture sql)
{
    private const int Year = 2099;
    private const int March = SourceIssueWorld.March;
    private const string Gas = "Fuel Gas (Internal) - Топливный газ (Внутренний)";
    private static readonly DateTime Stamp = new(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);
    private static readonly int[] AllMonths = [.. Enumerable.Range(1, 12).Select(m => (Year * 100) + m)];

    /// <summary>AC-0: усі введені нулі — рядок, потік, місяць і документ-джерело названо.</summary>
    [Fact]
    public async Task Нульовий_місяць_названо_з_рядком_потоком_і_джерелом()
    {
        var w = await ArrangeAsync();

        var issue = Assert.Single(await ListAsync(w));

        Assert.Equal((March, 3, March), (issue.PeriodKey, issue.MonthNumber, issue.SourcePeriodKey));
        Assert.Equal(
            (w.World.Source.DocumentId, w.World.SourceProjectCode, w.World.SourceDocumentKey),
            (issue.SourceDocumentId, issue.SourceProjectCode, issue.SourceDocumentKey));
        var row = Assert.Single(issue.Rows);
        Assert.Equal((w.World.Land.TableDefId, w.RowKey, (long?)null), (row.TableDefId, row.RowKey, row.SheetCopyId));
        Assert.Equal(["FG_Internal"], row.Streams);
    }

    /// <summary>AC-2/AC-5: окремий нуль законний; порожній місяць — не цей вид (там своя проблема).</summary>
    [Theory]
    [InlineData(0.0, 85.0, 0)]
    [InlineData(0.0, 0.0, 1)]
    [InlineData(null, null, 0)]
    [InlineData(0.0, null, 1)]
    public async Task Лише_повністю_нульовий_введений_місяць(double? h2s, double? methane, int expected)
        => Assert.Equal(expected, (await ListAsync(await ArrangeAsync(new Options { H2S = (decimal?)h2s, Methane = (decimal?)methane }))).Count);

    /// <summary>AC-3: рідке паливо, нульовий обсяг, немає результату — не проблема.</summary>
    [Theory]
    [InlineData(Gas, 85000.0, true, 1)]
    [InlineData(Gas, null, true, 1)]
    [InlineData(Gas, 0.0, true, 0)]
    [InlineData("Diesel - Дизель", 85000.0, true, 0)]
    [InlineData(Gas, 85000.0, false, 0)]
    public async Task Нуль_за_задумом_не_проблема(string fuel, double? volume, bool hasResult, int expected)
        => Assert.Equal(
            expected,
            (await ListAsync(await ArrangeAsync(new Options { Fuel = fuel, Volume = (decimal?)volume, HasResult = hasResult }))).Count);

    /// <summary>Рахує лише місяць колонки: ненульовий обсяг ІНШОГО місяця нульового обсягу цього не скасовує.</summary>
    [Fact]
    public async Task Обсяг_іншого_місяця_не_враховується()
        => Assert.Empty(await ListAsync(await ArrangeAsync(new Options { Volume = 0m, OtherMonthVolume = 500m })));

    /// <summary>Зачеплений лише результат версії, що читає склад: через колонку-міст, прямо чи формулою.</summary>
    [Theory]
    [InlineData(Reader.BridgeField, 1)]
    [InlineData(Reader.OtherField, 0)]
    [InlineData(Reader.DirectScript, 0)]
    [InlineData(Reader.DocValueScript, 1)]
    [InlineData(Reader.FormulaArgument, 1)]
    [InlineData(Reader.FormulaOtherArgument, 0)]
    [InlineData(Reader.AllFields, 1)]
    [InlineData(Reader.NotRecorded, 1)]
    public async Task Рядок_лише_версії_яка_читає_склад(Reader reader, int expected)
        => Assert.Equal(expected, (await ListAsync(await ArrangeAsync(new Options { Reader = reader }))).Count);

    /// <summary>
    /// months-by-data: the script reads <c>Bridge</c>, a month column takes the composition from the source. Whether that column is
    /// <c>Bridge</c> is told by the link of the template; without links, by the usual code.
    /// </summary>
    [Theory]
    [Trait("Requirement", "months-by-data")]
    [InlineData("Bridge_M03", null, 1)]
    [InlineData("MarBridge", "Bridge", 1)]
    [InlineData("Quantity_M05", "Bridge", 1)]
    [InlineData("Bridge_M03", "Density", 0)]
    [InlineData("MarBridge", "Density", 0)]
    public async Task The_reader_of_a_month_column_is_found_by_the_link_not_by_the_code(string code, string? link, int expected)
        => Assert.Equal(
            expected,
            (await ListAsync(await ArrangeAsync(new Options { MonthBridgeCode = code, MonthBridgeLink = link }))).Count);

    /// <summary>The registry's name field may have any code, or the entry no value in it: the name and the code still count.</summary>
    [Theory]
    [InlineData("TITLE", "F1", "F1")]
    [InlineData(null, Gas, "F1")]
    [InlineData(null, "F1", "FG_Internal")]
    public async Task A_lookup_fuel_is_known_without_a_field_called_NAME(string? field, string name, string code)
        => Assert.Single(await ListAsync(await ArrangeAsync(
            new Options { FuelAsLookup = true, FuelNameField = field, FuelEntryName = name, FuelEntryCode = code })));

    /// <summary>Паливо Lookup-коміркою — за текстом запису, а не за ідентифікатором.</summary>
    [Fact]
    public async Task Паливо_Lookup_за_назвою_запису()
        => Assert.Single(await ListAsync(await ArrangeAsync(new Options { FuelAsLookup = true })));

    /// <summary>
    /// Текст, якого словник потоків не має: «Fuel gas» (умова в аргументі таблиці DOCVALUE веде його до FG_Internal — з AST,
    /// ✎ no-hardcode PR5) і сам префікс потоку.
    /// </summary>
    [Theory]
    [InlineData("Fuel gas", 1)]
    [InlineData("FG_Internal", 1)]
    [InlineData("FG_HMB", 0)]
    [InlineData("Fuel gas (Export)", 0)]
    public async Task Текст_скрипта_C12_01_і_префікс_потоку(string text, int expected)
        => Assert.Equal(
            expected,
            (await ListAsync(await ArrangeAsync(new Options { Fuel = text, Reader = Reader.DocValueScript }))).Count);

    /// <summary>
    /// ✎ no-hardcode PR5 (координатор 15.12): таблицю обирає умова, з якої потік за текстом не виводиться, — рядок названо окремим
    /// видом з усіма порожніми потоками місяця, а не мовчки пропущено й не вгадано. Однозначне відображення цього виду не дає.
    /// </summary>
    /// <remarks>Мутація: у <c>ListAsync</c> не додавати неоднозначні рядки — перший рядок червоніє.</remarks>
    [Theory]
    [InlineData(true, "Diesel - Дизель", ISourceIssueReader.SourceStreamAmbiguous)]
    [InlineData(false, "Diesel - Дизель", null)]
    [InlineData(false, Gas, ISourceIssueReader.SourceMonthEmpty)]
    public async Task Неоднозначна_умова_таблиці_окремий_вид(bool ambiguous, string fuel, string? kind)
    {
        var rows = await ListAsync(await ArrangeAsync(new Options { AmbiguousMapping = ambiguous, Fuel = fuel }));

        Assert.Equal(kind, rows.SingleOrDefault()?.Kind);
        if (kind is not null)
        {
            Assert.Equal(["FG_Internal"], Assert.Single(Assert.Single(rows).Rows).Streams);
        }
    }

    /// <summary>
    /// ✎ fx-source-stream-ambiguous-text AC-3: довідник, названий у формулі, має СКЛАДЕНИЙ ключ — <c>REGFIND</c> за одним текстом
    /// рядка запис однозначно не знаходить, тож пари «текст → потік» з нього не беруться, а рядок поза явними гілками формули
    /// названо неоднозначним (не пропущено мовчки). Простий ключ того самого довідника — рядка немає (дизель — не газ).
    /// </summary>
    /// <remarks>Мутація: у <c>MappingAsync</c> поріг складеного ключа <c>&gt; 1</c> → <c>&gt; 2</c> — червоне.</remarks>
    [Theory]
    [InlineData(true, ISourceIssueReader.SourceStreamAmbiguous)]
    [InlineData(false, null)]
    public async Task Складений_ключ_довідника_неоднозначно(bool compositeKey, string? kind)
    {
        var rows = await ListAsync(await ArrangeAsync(new Options { CompositeKey = compositeKey, Fuel = "Diesel - Дизель" }));

        Assert.Equal(kind, rows.SingleOrDefault()?.Kind);
    }

    /// <summary>
    /// AC-8 (P-1129-ACCESS): проєкт HSE400 у режимі власника — виконавець Land, який не є власником HSE400, бачить проблему й
    /// свій рядок, але не документ-джерело, проєкт і потоки; власник HSE400 — бачить. Рішення приймає справжня служба доступу.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(7_777, false)]
    public async Task Режим_власника_джерело_названо_лише_власнику(int userId, bool named)
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();

        // Обидва документи — в одному проєкті режиму власника; виконавець Land — автор лише свого документа.
        await db.Documents.Where(d => d.Id == w.World.Land.DocumentId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.CreatedByUserId, userId));
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(userId);
        currentUser.GroupSids.Returns([]);
        var memory = new MemoryCache(new MemoryCacheOptions());
        var real = new AccessDecisionService(
            db, new MetadataCache(memory, db), new AccessProfileCache(memory), new TestClock(Stamp), currentUser,
            Substitute.For<IWorkflowStore>());
        var profile = new AccessBuilder { UserId = userId, OwnerScopedProjects = new HashSet<int> { w.World.Source.ProjectId } }
            .Grant(ResourceKind.Project, w.World.Source.ProjectId, GrantLevel.Read)
            .Grant(ResourceKind.Project, w.World.Land.ProjectId, GrantLevel.Read)
            .Permission(GetCalculationIssuesHandler.Permission)
            .Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(userId, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(c => real.CanReadDocumentAsync(c.Arg<AccessProfile>(), c.Arg<long>(), CancellationToken.None));
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(c => real.CanReadDocumentsAsync(c.Arg<AccessProfile>(), c.Arg<IReadOnlyCollection<long>>(), CancellationToken.None));
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(c => real.ReadScopeAsync(c.Arg<AccessProfile>(), c.Arg<long>(), CancellationToken.None));
        var issues = Substitute.For<ICalculationIssueStore>();
        issues.ListAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns([]);

        var result = await new GetCalculationIssuesHandler(issues, access, currentUser, sourceIssues: Gate(db, w))
            .HandleAsync(w.World.Land.DocumentId, March, null, CancellationToken.None);

        var issue = Assert.Single(result.SourceIssues!);
        Assert.Equal(ISourceIssueReader.SourceMonthEmpty, issue.Kind);
        Assert.Equal(w.RowKey, Assert.Single(issue.Rows!).RowKey);
        Assert.Equal(named ? w.World.Source.DocumentId : null, issue.SourceDocumentId);
        Assert.Equal(named ? w.World.SourceProjectCode : null, issue.SourceProjectCode);
        Assert.Equal(named ? w.World.SourceDocumentKey : null, issue.SourceDocumentKey);
        Assert.Equal(named, issue.Streams is not null);
        if (!named)
        {
            var text = System.Text.Json.JsonSerializer.Serialize(result);
            Assert.DoesNotContain($"\"{w.World.SourceDocumentKey}\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("FG_", text, StringComparison.Ordinal);
        }
    }

    /// <summary>AC-4: колонка-міст на DOCVALUE дає те саме, що REGFIND довідника.</summary>
    [Fact]
    public async Task Міст_DOCVALUE_так_само_як_REGFIND()
        => Assert.Single(await ListAsync(await ArrangeAsync(new Options { DocValueBridge = true })));

    /// <summary>AC-4: лише пряме посилання — тільки HSE400 СВОГО проєкту; чужий нульовий HSE400 проблеми не дає.</summary>
    [Fact]
    public async Task Пряме_посилання_не_бере_HSE400_чужого_проєкту()
    {
        var w = await ArrangeAsync(new Options { DocValueBridge = true });
        Assert.Single(await ListAsync(w));

        // Той самий нульовий HSE400 — уже в іншому проєкті.
        var foreign = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: March);
        await using (var db = sql.CreateContext())
        {
            await db.Documents.Where(d => d.Id == w.World.Source.DocumentId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.ProjectId, foreign.ProjectId));
        }

        Assert.Empty(await ListAsync(w));
    }

    /// <summary>
    /// AC-4: лише пряме посилання — порожній HSE400 СВОГО проєкту названо, хоч у чужому проєкті є новіший (більший id)
    /// заповнений. Мутація: читати склад без проєкту — береться чужий заповнений, проблема зникає.
    /// </summary>
    [Fact]
    public async Task Пряме_посилання_бере_нульовий_HSE400_свого_проєкту_а_не_новіший_чужий()
    {
        var w = await ArrangeAsync(new Options { DocValueBridge = true });
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: March);
        await using (var db = sql.CreateContext())
        {
            var foreign = new Document(other.ProjectId, $"FOREIGN-{w.World.Source.DocumentId}", 1, Stamp);
            db.Documents.Add(foreign);
            await db.SaveChangesAsync();
            Assert.True(foreign.Id > w.World.Source.DocumentId);
            var ids = new BulkCellLoader(sql.ConnectionString, 1000);
            var instance = await ids.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            var row = await ids.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            var key = new PeriodKey(March);
            db.TableInstances.Add(new TableInstance(key, instance, foreign.Id, w.StreamTableId, Stamp));
            db.TableRows.Add(new TableRow(key, row, instance, RowKey.Create("Methane"), 1, Stamp));
            await db.SaveChangesAsync();
            var column = await db.ColumnDefs.Where(c => c.TableDefId == w.StreamTableId).Select(c => c.Id).SingleAsync();
            db.CellValues.Add(new CellValue(new CellAddress(key, row, column), w.StreamTableId, new CellValueData { ValueNumeric = 85m }));
            await db.SaveChangesAsync();
        }

        Assert.Equal(w.World.Source.DocumentId, Assert.Single(await ListAsync(w)).SourceDocumentId);
    }

    /// <summary>AC-5: за ApprovedOnly незатверджений місяць називає SourceMonthNotApproved, затверджений нульовий — цей вид.</summary>
    [Fact]
    public async Task ApprovedOnly_незатверджений_має_свій_вид_а_затверджений_нульовий_цей()
    {
        var w = await ArrangeAsync(new Options { State = DocumentSourceState.ApprovedOnly });

        Assert.Empty(await ListAsync(w));
        await using (var db = sql.CreateContext())
        {
            var other = Assert.Single(await Gate(db, w).ListSourceIssuesAsync(w.World.Land.DocumentId, [March], CancellationToken.None));
            Assert.Equal(ISourceIssueReader.SourceMonthNotApproved, other.Kind);
        }

        await SourceIssueWorld.AddStateAsync(
            sql, w.World.Source.DocumentId, w.World.Source.SheetDefId, March, Stamp, Stamp.AddHours(1));

        Assert.Single(await ListAsync(w));
    }

    /// <summary>AC-6: затверджений місяць споживача теж названо; результати — ті самі (лише читання).</summary>
    [Fact]
    public async Task Затверджений_споживач_названо_а_результати_незмінні()
    {
        var w = await ArrangeAsync();
        await SourceIssueWorld.AddStateAsync(sql, w.World.Land.DocumentId, w.World.Land.SheetDefId, March, Stamp, Stamp.AddHours(1));
        var before = await ResultsAsync(w);

        Assert.Single(await ListAsync(w));

        Assert.Single(before);
        Assert.Equal(before, await ResultsAsync(w));
    }

    /// <summary>AC-7: ворота подання й підказка подання цього виду не бачать.</summary>
    [Fact]
    public async Task Подання_не_блокується()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var gate = Gate(db, w);

        Assert.Null(await gate.FindUnapprovedSourceMonthAsync(w.World.Land.DocumentId, March, CancellationToken.None));
        Assert.Empty(await gate.ListSourceIssuesAsync(w.World.Land.DocumentId, [March], CancellationToken.None));
        var result = await SubmissionSourceGate.ApplyAsync(
            gate, w.World.Land.DocumentId, [new SubmissionPeriodDto(March, PeriodState.Open, DocumentStatus.Draft, true)], [], March, CancellationToken.None);
        Assert.Null(Assert.Single(result.Periods).UnapprovedSourcePeriodKey);
        Assert.Null(result.AnchorUnapprovedSourcePeriodKey);
    }

    /// <summary>AC-9: кількість звернень не росте з кількістю періодів; друге читання бере склад із кешу.</summary>
    [Fact]
    public async Task Стала_кількість_звернень_і_склад_з_кешу()
    {
        var w = await ArrangeAsync();
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        foreach (var month in AllMonths)
        {
            await builder.AddPeriodAsync(w.World.Land, new PeriodKey(month));
        }

        var one = await CountAsync(w, [March], cache: null);
        var twelve = await CountAsync(w, AllMonths, cache: null);
        Assert.Equal(1, one.Rows);
        Assert.Equal(1, twelve.Rows);
        Assert.True(twelve.Queries <= one.Queries, $"12 періодів: {twelve.Queries} звернень, 1 період: {one.Queries}.");

        var cache = new SourceDocumentCompositionCache();
        var cold = await CountAsync(w, [March], cache);
        var warm = await CountAsync(w, [March], cache);
        Assert.Equal((1L, 1L), (cache.Misses, cache.Hits));
        Assert.Equal((1, 1), (cold.Rows, warm.Rows));
        Assert.True(warm.Queries < cold.Queries, $"тепле {warm.Queries}, холодне {cold.Queries}");
    }

    /// <summary>Правка джерела (ненульовий компонент) знімає проблему й через кеш.</summary>
    [Fact]
    public async Task Заповнений_склад_знімає_проблему_попри_кеш()
    {
        var w = await ArrangeAsync();
        var cache = new SourceDocumentCompositionCache();
        Assert.Single(await ListAsync(w, cache));

        await using (var db = sql.CreateContext())
        {
            var cell = await db.CellValues.AsNoTracking().FirstAsync(c => c.TableDefId == w.StreamTableId);
            var instance = await db.TableRows.Where(r => r.Id == cell.TableRowId).Select(r => r.TableInstanceId).SingleAsync();
            await new NormalizedCellStore(db, new ArchiveAwareCellReader(db)).ApplyAsync(
                new CellChangeSet(
                    instance,
                    [new CellRecord(cell.Address, w.StreamTableId, new CellValueData { ValueNumeric = 85m })],
                    [], [cell.TableRowId], ChangedByUserId: 1, IsLateEdit: false),
                CancellationToken.None);
        }

        Assert.Empty(await ListAsync(w, cache));
    }

    /// <summary>Річна розкладка: паливо рядка живе в екземплярі січня, обсяг і результат — у березні.</summary>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, 1)]
    [InlineData(TemplateLayout.PerMonthCopies, 0)]
    public async Task Паливо_з_екземпляра_якоря_лише_в_річній_розкладці(TemplateLayout layout, int expected)
    {
        var w = await ArrangeAsync(new Options { Layout = layout, FuelInJanuary = true });

        Assert.Equal(expected, (await ListAsync(w)).Count);
    }

    /// <summary>
    /// A project of its own periods keeps a copy of the table for every period, whatever the layout: the fuel another period has for the row says nothing
    /// about this one.
    /// </summary>
    /// <param name="kind">Periods of the project.</param>
    /// <param name="expected">Empty months found.</param>
    [Theory]
    [Trait("Finding", "C06")]
    [InlineData(PeriodKind.Monthly, 1)]
    [InlineData(PeriodKind.Custom, 0)]
    public async Task The_fuel_of_another_period_counts_only_in_a_project_of_months(PeriodKind kind, int expected)
    {
        var w = await ArrangeAsync(new Options { Layout = TemplateLayout.YearWithMonthColumns, FuelInJanuary = true });
        await using (var db = sql.CreateContext())
        {
            Assert.Equal(1, await db.Projects.Where(p => p.Id == w.World.Land.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.PeriodKind, kind)));
        }

        Assert.Equal(expected, (await ListAsync(w)).Count);
    }

    /// <summary>
    /// ✎ silent-zero-2 AC-2: текст палива/потоку береться лише з колонки, яку читає скрипт версії; примітка «Fuel gas» в іншій
    /// колонці рядок не зачіпає. Скрипт «читає будь-що» чи перелік не про текстові колонки — як було (будь-який текст рядка).
    /// </summary>
    /// <remarks>Мутація: у <c>ConsumerRowsAsync</c> не звужувати <c>textCells</c> — перший і третій рядки червоніють.</remarks>
    [Theory]
    [InlineData(Reader.FuelField, "Diesel - Дизель", Gas, 0)]
    [InlineData(Reader.FuelField, Gas, "інше", 1)]
    [InlineData(Reader.FuelField, "Diesel - Дизель", null, 0)]
    [InlineData(Reader.AllFields, "Diesel - Дизель", Gas, 1)]
    [InlineData(Reader.BridgeField, "Diesel - Дизель", Gas, 1)]
    public async Task Текст_потоку_лише_з_колонки_яку_читає_скрипт(Reader reader, string fuel, string? note, int expected)
        => Assert.Equal(
            expected,
            (await ListAsync(await ArrangeAsync(new Options { Reader = reader, Fuel = fuel, Note = note }))).Count);

    /// <summary>
    /// ✎ silent-zero-2 AC-3: явний 0 лише в екземплярі-якорі перенесеного документа (річна розкладка) — законний нуль; у
    /// розкладці по місяцях екземпляр січня чужий, нуль не зараховується. Ненульовий обсяг якоря нуль не пояснює.
    /// </summary>
    /// <remarks>Мутація: повернути <c>c.InstanceId == w.InstanceId</c> без <c>|| table.YearLayout</c> — перший рядок червоніє.</remarks>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, 0.0, 0)]
    [InlineData(TemplateLayout.PerMonthCopies, 0.0, 1)]
    [InlineData(TemplateLayout.YearWithMonthColumns, 85000.0, 1)]
    public async Task Явний_нуль_лише_в_якорі_річної_розкладки(TemplateLayout layout, double volume, int expected)
        => Assert.Equal(
            expected,
            (await ListAsync(await ArrangeAsync(new Options { Layout = layout, Volume = (decimal)volume, VolumeInJanuary = true }))).Count);

    /// <summary>The composition is read by a formula of the row: the empty month of the source is told as with a formula of the column.</summary>
    [Fact]
    [Trait("Requirement", "row-formula-readers")]
    public async Task An_empty_month_is_told_when_a_formula_of_the_row_reads_the_source()
        => Assert.Single(await ListAsync(await ArrangeAsync(new Options { DocValueBridge = true, BridgeOfRow = true })));

    // ───────────────────────────── допоміжне ─────────────────────────────

    /// <summary>Як версія методології читає склад.</summary>
    public enum Reader
    {
        /// <summary>Скрипт читає колонку-міст.</summary>
        BridgeField,

        /// <summary>Скрипт читає колонку палива (і лише її серед текстових).</summary>
        FuelField,

        /// <summary>Скрипт читає інше поле.</summary>
        OtherField,

        /// <summary>Скрипт читає лише довідник (не джерело) — не читач (✎ no-hardcode PR5: довідника складу більше немає).</summary>
        DirectScript,

        /// <summary>Скрипт читає DOCVALUE сам.</summary>
        DocValueScript,

        /// <summary>Формула з аргументом-мостом.</summary>
        FormulaArgument,

        /// <summary>Формула з іншим аргументом.</summary>
        FormulaOtherArgument,

        /// <summary>Скрипт «читає будь-що».</summary>
        AllFields,

        /// <summary>Переліку полів не записано.</summary>
        NotRecorded,
    }

    private sealed record Options
    {
        public decimal? H2S { get; init; } = 0m;

        public decimal? Methane { get; init; } = 0m;

        public string Fuel { get; init; } = Gas;

        public bool FuelAsLookup { get; init; }

        /// <summary>Code of the text field of the fuel registry that holds the name; <c>null</c> - the entry has no value there.</summary>
        public string? FuelNameField { get; init; } = "NAME";

        /// <summary>Name of the fuel entry as the pages show it.</summary>
        public string FuelEntryName { get; init; } = "F1";

        public string FuelEntryCode { get; init; } = "F1";

        public bool FuelInJanuary { get; init; }

        public bool VolumeInJanuary { get; init; }

        public string? Note { get; init; }

        public decimal? Volume { get; init; } = 85000m;

        public decimal? OtherMonthVolume { get; init; }

        public bool HasResult { get; init; } = true;

        public Reader Reader { get; init; } = Reader.BridgeField;

        public bool DocValueBridge { get; init; }

        /// <summary>The bridge is written by a formula of the row, without a column.</summary>
        public bool BridgeOfRow { get; init; }

        /// <summary>Makes the bridge a March column with this code; the script then reads the name <c>Bridge</c>.</summary>
        public string? MonthBridgeCode { get; init; }

        /// <summary>Name the template links the March bridge to; <c>null</c> - no link.</summary>
        public string? MonthBridgeLink { get; init; }

        public bool AmbiguousMapping { get; init; }

        public bool CompositeKey { get; init; }

        public DocumentSourceState State { get; init; } = DocumentSourceState.Any;

        public TemplateLayout Layout { get; init; } = TemplateLayout.PerMonthCopies;
    }

    private sealed record EmptyWorld(
        SourceIssueWorld.World World, string CompositionCode, string StreamCode, int StreamTableId, string RowKey,
        Func<EcrDbContext, IDependencyGraphProvider> Graph);

    private async Task<IReadOnlyList<SourceEmptyMonthRow>> ListAsync(EmptyWorld w, SourceDocumentCompositionCache? cache = null)
    {
        await using var db = sql.CreateContext();
        return await Gate(db, w, cache).ListEmptyMonthsAsync(w.World.Land.DocumentId, [March], CancellationToken.None);
    }

    private static DocumentSourceMonthGate Gate(EcrDbContext db, EmptyWorld w, SourceDocumentCompositionCache? cache = null)
    {
        var graph = w.Graph(db);
        return new DocumentSourceMonthGate(
            db, graph,
            new SourceEmptyMonths(db, graph, Results(), cache));
    }

    private async Task<(int Rows, int Queries)> CountAsync(EmptyWorld w, int[] periods, SourceDocumentCompositionCache? cache)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        var gate = Gate(db, w, cache);
        counter.Tally.Reset();
        var rows = await gate.ListEmptyMonthsAsync(w.World.Land.DocumentId, periods, CancellationToken.None);
        return (rows.Count, counter.Tally.Snapshot().Total);
    }

    private async Task<List<(long Id, decimal Value, long Run)>> ResultsAsync(EmptyWorld w)
    {
        await using var db = sql.CreateContext();
        return [.. (await db.CalculationResults.AsNoTracking()
                .Where(r => r.DocumentId == w.World.Land.DocumentId && r.PeriodKey == March)
                .OrderBy(r => r.Id)
                .Select(r => new { r.Id, r.Value, r.CalculationRunId })
                .ToListAsync())
            .Select(r => (r.Id, r.Value, r.CalculationRunId))];
    }

    private static ICalculationResultStore Results()
    {
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CalculationResultRow>>([]));
        return results;
    }

    /// <summary>
    /// Світ B80 N4 (джерело з таблицею <c>FG_Internal</c>, зв'язка, споживач) з вводом березня в джерелі, колонками палива й
    /// обсягу в Land, версією методології й одним нульовим результатом рядка.
    /// </summary>
    private async Task<EmptyWorld> ArrangeAsync(Options? options = null)
    {
        var o = options ?? new Options();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        ColumnDef fuelColumn = null!, volume = null!, other = null!, note = null!, map = null!;

        // Структура Land — до публікації версії (опублікована заморожена). Колонка-міст — формула на ColumnDefIds[1].
        var world = await SourceIssueWorld.ArrangeAsync(sql, o.State, async (c, consumer, code) =>
        {
            fuelColumn = new ColumnDef(consumer.TableDefId, EcrCode.Create($"FUEL_{tag}"), Text("fuel"), 60, CellDataType.String);
            volume = new ColumnDef(consumer.TableDefId, EcrCode.Create($"VOL_{tag}_M03"), Text("v3"), 61, CellDataType.Decimal);
            volume.SetMonth(true, 3);
            other = new ColumnDef(consumer.TableDefId, EcrCode.Create($"VOL_{tag}_M04"), Text("v4"), 62, CellDataType.Decimal);
            other.SetMonth(true, 4);
            note = new ColumnDef(consumer.TableDefId, EcrCode.Create($"NOTE_{tag}"), Text("note"), 63, CellDataType.String);
            map = new ColumnDef(consumer.TableDefId, EcrCode.Create($"MAP_{tag}"), Text("map"), 64, CellDataType.Decimal);
            c.ColumnDefs.AddRange(fuelColumn, volume, other, note, map);
            await c.SaveChangesAsync();

            // ✎ no-hardcode PR5: «текст → потік» — з AST формули таблиці (словник потоків і умова «Fuel gas»), не з коду.
            var table = o.AmbiguousMapping
                ? $"if([{fuelColumn.Code}] <> 'Diesel', 'FG_Internal', 'FG_HMB')"
                : $"if([{fuelColumn.Code}] = 'Fuel gas', 'FG_Internal', REGFIELD(REGFIND('STR{tag}', [{fuelColumn.Code}]), 'PREFIX'))";
            var mapping = new FormulaDef(consumer.TableDefId, FormulaScope.Column, $"DOCVALUE('{code}', {table}, 'Density20')", ExpressionDialect.Template);
            mapping.AssignColumn(map.Id);
            c.FormulaDefs.Add(mapping);
            await c.SaveChangesAsync();
            if (o.MonthBridgeCode is { } bridgeColumn)
            {
                var id = consumer.ColumnDefIds[1];
                await c.ColumnDefs.Where(x => x.Id == id).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Code, bridgeColumn).SetProperty(x => x.IsMonthColumn, true).SetProperty(x => x.MonthNumber, (byte?)3));
                if (o.MonthBridgeLink is { } name)
                {
                    c.MonthInputAliases.Add(new MonthInputAlias(consumer.TableDefId, name, 3, id));
                    await c.SaveChangesAsync();
                }
            }

            if (o.Layout != TemplateLayout.PerMonthCopies)
            {
                await c.TemplateVersions.Where(v => v.Id == consumer.TemplateVersionId).ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, o.Layout));
            }

            if (!o.DocValueBridge)
            {
                await DependencyGraphTestKit.MakeConsumerAsync(c, consumer, code);
                return;
            }

            var bridge = new FormulaDef(
                consumer.TableDefId, o.BridgeOfRow ? FormulaScope.Row : FormulaScope.Column,
                "DOCVALUE('HSE400', 'FG_Internal', 'Density20')", ExpressionDialect.Template);
            if (o.BridgeOfRow)
            {
                bridge.AssignRow(consumer.RowDefIds[0]);
            }
            else
            {
                bridge.AssignColumn(consumer.ColumnDefIds[1]);
            }

            c.FormulaDefs.Add(bridge);
            await c.SaveChangesAsync();
        });
        await using var db = sql.CreateContext();
        var compositionCode = await db.Templates.Where(x => x.Id == world.Source.TemplateId).Select(x => x.Code).SingleAsync();
        var streamTable = await db.TableDefs.SingleAsync(t => t.SheetDefId == world.Source.SheetDefId && t.Code == "FG_Internal");
        var ids = new BulkCellLoader(sql.ConnectionString, 1000);

        // Джерело: рядки вводу й березнева колонка.
        var sourceMonth = await db.ColumnDefs.SingleAsync(c => c.TableDefId == streamTable.Id && c.MonthNumber == 3);
        var sourceInstance = await db.TableInstances.Where(i => i.TableDefId == streamTable.Id).Select(i => i.Id).SingleAsync();
        await AddCellsAsync(sourceInstance, streamTable.Id, March, "H2S", ids, (sourceMonth.Id, new CellValueData { ValueNumeric = o.H2S }));
        await AddCellsAsync(sourceInstance, streamTable.Id, March, "Methane", ids, (sourceMonth.Id, new CellValueData { ValueNumeric = o.Methane }));

        // Словник потоків і паливо.
        var stream = new RegistryDef(EcrCode.Create($"STR{tag}"), Text("streams"), isTemporal: false);
        var fuel = new RegistryDef(EcrCode.Create($"FUEL{tag}"), Text("fuel"), isTemporal: false);
        db.RegistryDefs.AddRange(stream, fuel);
        await db.SaveChangesAsync();
        var text = new RegistryFieldDef(stream.Id, EcrCode.Create("TEXT"), Text("TEXT"), CellDataType.String, 1);
        text.MarkKey(true);
        var prefix = new RegistryFieldDef(stream.Id, EcrCode.Create("PREFIX"), Text("PREFIX"), CellDataType.String, 2);
        prefix.MarkKey(o.CompositeKey);
        var name = new RegistryFieldDef(fuel.Id, EcrCode.Create(o.FuelNameField ?? "NAME"), Text("Name"), CellDataType.String, 1);
        db.RegistryFieldDefs.AddRange(text, prefix, name);
        var entry = new RegistryEntry(stream.Id, EcrCode.Create("S1"), Text("S1"), 1, Stamp);
        var fuelEntry = new RegistryEntry(fuel.Id, EcrCode.Create(o.FuelEntryCode), Text(o.FuelEntryName), 1, Stamp);
        db.RegistryEntries.AddRange(entry, fuelEntry);
        await db.SaveChangesAsync();
        db.RegistryValues.AddRange(Value(entry.Id, text.Id, Gas), Value(entry.Id, prefix.Id, "FG_Internal"));
        if (o.FuelNameField is not null)
        {
            db.RegistryValues.Add(Value(fuelEntry.Id, name.Id, Gas));
        }


        // Land: паливо, обсяг березня й квітня.
        var land = world.Land;
        var bridgeCode = o.MonthBridgeCode is not null ? "Bridge" : await db.ColumnDefs.Where(c => c.Id == land.ColumnDefIds[1]).Select(c => c.Code).SingleAsync();
        var rowKey = await db.TableRows.Where(r => r.Id == land.RowIds[0] && r.PeriodKeyValue == March).Select(r => r.RowKeyValue).SingleAsync();
        var instanceId = await db.TableInstances.Where(i => i.DocumentId == land.DocumentId && i.TableDefId == land.TableDefId).Select(i => i.Id).SingleAsync();
        var key = new PeriodKey(March);
        var fuelData = o.FuelAsLookup ? new CellValueData { ValueRegistryEntryId = fuelEntry.Id } : new CellValueData { ValueString = o.Fuel };
        if (o.FuelInJanuary)
        {
            var january = await new TestDocumentBuilder(sql.ConnectionString).AddPeriodInstanceAsync(land, new PeriodKey((Year * 100) + 1));
            db.CellValues.Add(new CellValue(new CellAddress(january.PeriodKey, january.RowIds[0], fuelColumn.Id), land.TableDefId, fuelData));
        }
        else
        {
            db.CellValues.Add(new CellValue(new CellAddress(key, land.RowIds[0], fuelColumn.Id), land.TableDefId, fuelData));
        }

        foreach (var (column, value) in new[] { (volume.Id, o.Volume), (other.Id, o.OtherMonthVolume) })
        {
            if (value is not null && !(o.VolumeInJanuary && column == volume.Id))
            {
                db.CellValues.Add(new CellValue(new CellAddress(key, land.RowIds[0], column), land.TableDefId, new CellValueData { ValueNumeric = value }));
            }
        }

        if (o.VolumeInJanuary && o.Volume is not null)
        {
            // ✎ AC-3: явне значення лише в екземплярі-якорі (січень) — як у перенесеному документі.
            var anchor = await new TestDocumentBuilder(sql.ConnectionString).AddPeriodInstanceAsync(land, new PeriodKey((Year * 100) + 1));
            db.CellValues.Add(new CellValue(new CellAddress(anchor.PeriodKey, anchor.RowIds[0], volume.Id), land.TableDefId, new CellValueData { ValueNumeric = o.Volume }));
        }

        if (o.Note is not null)
        {
            db.CellValues.Add(new CellValue(new CellAddress(key, land.RowIds[0], note.Id), land.TableDefId, new CellValueData { ValueString = o.Note }));
        }

        await db.SaveChangesAsync();
        if (o.HasResult)
        {
            await AddResultAsync(db, land, rowKey, instanceId, await AddVersionAsync(db, o.Reader, bridgeCode, compositionCode, tag, fuelColumn.Code));
        }

        var documentGraph = (EcrDbContext c) => DependencyGraphTestKit.Provider(c);
        if (o.DocValueBridge)
        {
            // Формула більше не читає довідника: ребро — до справжнього знімка графа (зв'язка або лише пряме посилання).
            var real = await DependencyGraphTestKit.Provider(db).GetAsync(CancellationToken.None);
            var graph = Substitute.For<IDependencyGraphProvider>();
            graph.GetAsync(Arg.Any<CancellationToken>()).Returns(real with
            {
                TemplateDependencies =
                [
                    .. real.TemplateDependencies.Where(d => d.ConsumerTemplateId != land.TemplateId),
                    new TemplateDependency(
                        world.Source.TemplateId, land.TemplateId, new PeriodScope(PeriodScopeKind.Month, 0), true, false, Direct: true),
                ],
            });
            documentGraph = _ => graph;
        }

        return new EmptyWorld(world, compositionCode, stream.Code, streamTable.Id, rowKey, documentGraph);

        async Task AddCellsAsync(
            long instance, int tableDefId, int periodKey, string row, BulkCellLoader loader, (int ColumnId, CellValueData Data) cell)
        {
            var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.RowDefs.Add(new RowDef(tableDefId, RowKey.Create(row), (int)(rowId % 10000), Text(row), RowKind.Item));
            db.TableRows.Add(new TableRow(new PeriodKey(periodKey), rowId, instance, RowKey.Create(row), 1, Stamp));
            await db.SaveChangesAsync();
            if (cell.Data.ValueNumeric is not null)
            {
                db.CellValues.Add(new CellValue(new CellAddress(new PeriodKey(periodKey), rowId, cell.ColumnId), tableDefId, cell.Data));
                await db.SaveChangesAsync();
            }
        }
    }

    private static async Task<int> AddVersionAsync(EcrDbContext db, Reader reader, string bridgeCode, string compositionCode, string tag, string fuelCode)
    {
        var methodology = new Methodology(EcrCode.Create($"EM{tag}"), Text("m"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var formula = reader is Reader.FormulaArgument or Reader.FormulaOtherArgument;
        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Stamp, formula ? MethodologyEngine.Formulas : MethodologyEngine.Script);
        if (!formula)
        {
            version.SetScript(
                reader switch
                {
                    Reader.DirectScript => $"output A : t = REGFIELD(REGFIND(\"{compositionCode}\", 1), \"VALUE\");",
                    Reader.DocValueScript => "output A : t = DOCVALUE(\"HSE400\", \"FG_Internal\", \"Density20\");",
                    _ => "output A : t = 1;",
                },
                [1]);
        }

        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        string[] fields = reader switch
        {
            Reader.BridgeField => [MethodologyReadField.RecordedMarker, bridgeCode],
            Reader.FuelField => [MethodologyReadField.RecordedMarker, bridgeCode, fuelCode],
            Reader.OtherField or Reader.DirectScript or Reader.DocValueScript => [MethodologyReadField.RecordedMarker, "Other"],
            Reader.AllFields => [MethodologyReadField.AllFields],
            _ => [],
        };
        db.MethodologyReadFields.AddRange(fields.Select(f => new MethodologyReadField(version.Id, f, false)));
        if (formula)
        {
            var row = new MethodologyFormula(version.Id, EcrCode.Create("A"), "@X");
            row.SetArguments(reader == Reader.FormulaArgument ? $"CST.k1;@{bridgeCode}" : "CST.k1;@Other");
            db.MethodologyFormulas.Add(row);
        }

        await db.SaveChangesAsync();
        return version.Id;
    }

    private async Task AddResultAsync(EcrDbContext db, TestDocument land, string rowKey, long instanceId, int versionId)
    {
        var run = new CalculationRun(land.ProjectId, March, triggeredByUserId: 1, Stamp, land.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        run.Complete(CalculationRun.CurrentStatus, Stamp, null, null);
        await db.SaveChangesAsync();
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var seq = connection.CreateCommand();
        seq.CommandText = "SELECT NEXT VALUE FOR calc.CalculationResultSeq";
        var id = (long)(await seq.ExecuteScalarAsync())!;
        var result = new CalculationResult(run.Id, versionId, March, land.DocumentId, rowKey, "A", 0m, unitId);
        typeof(Ecr.Domain.Abstractions.Entity<long>).GetProperty("Id")!.SetValue(result, id);
        result.SetTable(instanceId);
        db.CalculationResults.Add(result);
        await db.SaveChangesAsync();
    }

    private static RegistryValue Value(long entryId, int fieldId, string value)
    {
        var registryValue = new RegistryValue(entryId, fieldId);
        registryValue.Set(CellDataType.String, value, null);
        return registryValue;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
