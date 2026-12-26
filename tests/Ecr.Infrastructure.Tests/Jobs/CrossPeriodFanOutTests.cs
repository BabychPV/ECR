// tests/Ecr.Infrastructure.Tests/Jobs/CrossPeriodFanOutTests.cs
using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// WW-03 (G2): після зміни періоду перерахунок ставиться в періоди-читачі — coalesced, без закритих,
/// з обмеженим ланцюжком.
/// </summary>
/// <remarks>
/// ⛔ Що було: правка періоду k не перераховувала періоди, що її читають (`[Period:-1]` лютого після правки
/// січня; 7.0 періоду m після правки Water Report місяця k) — число лишалося старим без жодної помилки.
/// Постановка — <c>EnqueueCoalescedAsync</c> (НЕ <c>EnqueueExclusive</c>: той витісняє задачу, що виконується).
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CrossPeriodFanOutTests(SqlServerFixture sql)
{
    /// <summary>The version of the document in the database: the search asks there which versions the months of the year stand on.</summary>
    private int Version { get; set; }

    private const int ColumnDefId = 9001;

    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();

    private readonly List<(string Target, string PayloadJson)> _enqueued = [];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "WW-03")]
    public async Task Правка_періоду_1_ставить_читачів_2_відкритий_і_пропускає_3_закритий()
    {
        var (document, builder) = await ArrangeAsync();
        Arrange(document, Dep(5, 1));

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db);

        var count = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(document.TableDefId, ColumnDefId)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(1, count);
        var queued = Assert.Single(_enqueued);
        Assert.Equal(FormulaRecalculationTarget.Of(document.DocumentId, 202602, createdByUserId: null), queued.Target);

        // Елемент `cells` — «колонка таблиці змінилась у періоді 1», не адреса комірки; ланка = 1.
        using var json = JsonDocument.Parse(queued.PayloadJson);
        var cell = Assert.Single(json.RootElement.GetProperty("Cells").EnumerateArray().ToList());
        Assert.Equal(0, cell.GetProperty("RowId").GetInt32());
        Assert.Equal(document.TableDefId, cell.GetProperty("TableDefId").GetInt32());
        Assert.Equal(ColumnDefId, cell.GetProperty("ColumnDefId").GetInt32());
        Assert.Equal(1, cell.GetProperty("SourcePeriod").GetInt32());
        Assert.Equal(1, cell.GetProperty("Hops").GetInt32());
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 1): каскад залежних даних проходить крізь
    /// місяць, ЗАКРИТИЙ ДЛЯ ВВОДУ, доки відкрите вікно проєкту, — читач 3 (закритий) ставиться поряд із читачем 2.
    /// </summary>
    /// <remarks>⛔ Червоне без зміни: закритий читач відсікався за самим станом <c>Closed</c> — у черзі був лише період 2.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Каскад_проходить_крізь_місяць_закритий_для_вводу_поки_відкрите_вікно_проєкту()
    {
        var (document, builder) = await ArrangeAsync();
        Arrange(document, Dep(5, 1));
        _periods.FindRecalculationWindowAsync(document.DocumentId, Arg.Any<CancellationToken>())
            .Returns(Ecr.Application.Calculations.RecalculationWindowState.Open);

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db);

        var count = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(document.TableDefId, ColumnDefId)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(2, count);
        Assert.Equal(
            [
                FormulaRecalculationTarget.Of(document.DocumentId, 202602, createdByUserId: null),
                FormulaRecalculationTarget.Of(document.DocumentId, 202603, createdByUserId: null),
            ],
            _enqueued.Select(e => e.Target).Order(StringComparer.Ordinal));
    }

    /// <remarks>
    /// ✎ D-575: читач у НЕ ВІДКРИТОМУ періоді активного проєкту не будиться — його формули не обчислюються (прогін
    /// повернув би 0); той самий Scheduled у чернетці (D-575 не діє) — ставиться, як доти.
    /// ⛔ Мутація (локально, не комітити): прибрати гілку <c>AwaitingOpen</c> у <c>CrossPeriodFanOut</c> — червоніє.
    /// </remarks>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-575")]
    public async Task Читач_у_не_відкритому_періоді_не_будиться(bool awaitingOpen, int expected)
    {
        var (document, builder) = await ArrangeAsync();
        Arrange(document, Dep(5, 1));
        _periods.FindPeriodStateAsync(document.DocumentId, 202602, Arg.Any<CancellationToken>())
            .Returns(PeriodState.Scheduled);
        _periods.FindEvaluationStateAsync(document.DocumentId, 202602, Arg.Any<CancellationToken>())
            .Returns(new PeriodEvaluationState(PeriodState.Scheduled, awaitingOpen));

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db);

        var count = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(document.TableDefId, ColumnDefId)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(expected, count);
        Assert.Equal(expected, _enqueued.Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "WW-03")]
    public async Task Колонка_яку_ніхто_не_читає_з_іншого_періоду_нічого_не_ставить()
    {
        var (document, builder) = await ArrangeAsync();
        Arrange(document, Dep(5, 1));

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db);

        var count = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(document.TableDefId, ColumnDefId + 1)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(0, count);
        Assert.Empty(_enqueued);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "WW-03")]
    public async Task Ланцюжок_читачів_обмежений_щоб_розбіжний_цикл_не_ставив_задачі_безкінечно()
    {
        var (document, builder) = await ArrangeAsync();
        Arrange(document, Dep(5, 1));

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db);

        var count = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(document.TableDefId, ColumnDefId)],
            onlyEarlierReaders: false, CrossPeriodFanOut.MaxHops + 1, CancellationToken.None);

        Assert.Equal(0, count);
        Assert.Empty(_enqueued);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "WW-03")]
    public async Task Після_повного_перерахунку_року_ставляться_лише_читачі_раніше_за_джерело()
    {
        // Період 2 змінився; формули читають #2. Читачі: 1 (раніше — стале після прогону за зростанням)
        // і 3 (пізніше — уже пораховано від остаточного джерела).
        var (document, builder) = await ArrangeAsync();
        Arrange(document, Dep(5, 2));
        _periods.FindPeriodStateAsync(document.DocumentId, 202601, Arg.Any<CancellationToken>())
            .Returns(PeriodState.Open);

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db);

        var count = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202602), [(document.TableDefId, ColumnDefId)],
            onlyEarlierReaders: true, hops: 1, CancellationToken.None);

        Assert.Equal(1, count);
        Assert.Equal(
            FormulaRecalculationTarget.Of(document.DocumentId, 202601, createdByUserId: null),
            Assert.Single(_enqueued).Target);
    }

    // ── Q-17.4: введений стовпець з іншим власником ───────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    public async Task Q17_правка_введеного_стовпця_ставить_читачів_нульового_зсуву_і_несе_позначку_власника()
    {
        var (document, builder) = await ArrangeAsync();
        var (router, metadata, table, column) = ArrangeRouted(document, enabled: true);

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db, router, metadata);

        var count = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table, column)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None, inputChanged: [(table, column)]);

        // Читач — 2 (відкритий); 1 — джерело; 3 закритий не ставиться.
        Assert.Equal(1, count);
        var queued = Assert.Single(_enqueued);
        Assert.Equal(FormulaRecalculationTarget.Of(document.DocumentId, 202602, createdByUserId: null), queued.Target);

        using var json = JsonDocument.Parse(queued.PayloadJson);
        var cell = Assert.Single(json.RootElement.GetProperty("Cells").EnumerateArray().ToList());
        Assert.Equal(table, cell.GetProperty("TableDefId").GetInt32());
        Assert.Equal(column, cell.GetProperty("ColumnDefId").GetInt32());
        Assert.Equal(1, cell.GetProperty("SourcePeriod").GetInt32());
        Assert.True(cell.GetProperty("OwnerInput").GetBoolean());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    public async Task Q17_прапор_вимкнено_введений_стовпець_читачів_не_ставить()
    {
        var (document, builder) = await ArrangeAsync();
        var (router, metadata, table, column) = ArrangeRouted(document, enabled: false);

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db, router, metadata);

        var count = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table, column)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None, inputChanged: [(table, column)]);

        Assert.Equal(0, count);
        Assert.Empty(_enqueued);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    public async Task Q17_похідна_зміна_і_обчислювана_колонка_нового_правила_не_вмикають()
    {
        var (document, builder) = await ArrangeAsync();
        var (router, metadata, table, column) = ArrangeRouted(document, enabled: true);

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db, router, metadata);

        // Колонка змінена перерахунком, а не введенням (насіння порожнє) — власнику нічого читати.
        var derived = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table, column)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None, inputChanged: null);

        // Те саме з іншої колонки: введена зміна колонки, що не належить жодній залежності — читачів немає.
        var other = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table, column + 1)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None, inputChanged: [(table, column + 1)]);

        Assert.Equal(0, derived);
        Assert.Equal(0, other);
        Assert.Empty(_enqueued);
    }

    // ── L1: вузький набір читачів (метадані відомі) ───────────────────────

    private int OtherVersion { get; set; } = -2;

    private int ThirdVersion { get; set; } = -3;

    /// <summary>The months from this one on stand on a copy of the version, in the database: the tables and the scale of the project.</summary>
    private static async Task<int> MoveMonthsAsync(TestDocumentBuilder builder, TestDocument document, int from)
    {
        await using var db = builder.CreateContext();
        var version = await new TemplateVersionStore(db).CloneAsync(
            document.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, DateTime.UtcNow,
            CancellationToken.None);
        var code = await db.TableDefs.Where(t => t.Id == document.TableDefId).Select(t => t.Code).SingleAsync();
        var table = await db.TableDefs
            .Where(t => t.Code == code && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == version))
            .Select(t => t.Id)
            .SingleAsync();
        var first = 202600 + from;
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.TableInstance SET TableDefId = {table} WHERE DocumentId = {document.DocumentId} AND PeriodKey >= {first}");

        // As the move does it, in the transaction of the tables: the scale of the project says from which month on the version applies.
        var templateId = await db.TemplateVersions.Where(v => v.Id == document.TemplateVersionId).Select(v => v.TemplateId).SingleAsync();
        if (!await db.ProjectTemplateVersions.AnyAsync(v => v.ProjectId == document.ProjectId && v.TemplateId == templateId))
        {
            db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(document.ProjectId, templateId, 202601, document.TemplateVersionId));
        }

        db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(document.ProjectId, templateId, first, version));
        await db.SaveChangesAsync();
        return version;
    }

    /// <summary>All months but the first one stand on another version: the same codes, other ids, the same formula.</summary>
    /// <param name="document">Document.</param>
    /// <param name="tableOfFirstMonth">Table of the first month.</param>
    /// <param name="kind">Kind of the dependency.</param>
    /// <param name="offset">Its month.</param>
    /// <param name="third">The months from August on stand on a third version.</param>
    private (TableDef Table, ColumnDef Column) ArrangeOtherVersion(
        TestDocument document, int tableOfFirstMonth, byte kind, short offset, bool third = false)
    {
        var tableOfThird = third ? ArrangeVersion(ThirdVersion, firstId: 901, kind, offset).Table.Id : 0;
        var (table, column) = ArrangeVersion(OtherVersion, firstId: 501, kind, offset);
        _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<TableInstanceRef>)
            [
                call.ArgAt<PeriodKey>(1).Value switch
                {
                    202601 => new TableInstanceRef(1, document.DocumentId, tableOfFirstMonth, Version, 202601),
                    >= 202608 and var period when third => new TableInstanceRef(3, document.DocumentId, tableOfThird, ThirdVersion, period),
                    var period => new TableInstanceRef(2, document.DocumentId, table.Id, OtherVersion, period),
                },
            ]);
        return (table, column);
    }

    private (TableDef Table, ColumnDef Column) ArrangeVersion(int version, int firstId, byte kind, short offset)
    {
        var other = new TemplateBuilder { TemplateVersionId = version, NextId = firstId };
        var table = other.Table(other.Sheet("S"), "T1");
        var column = other.Column(table, "C1");
        var formula = other.Formula(table, "[C1] * 2");
        _versions.ListFormulaDependenciesAsync(version, Arg.Any<CancellationToken>()).Returns(
            [FormulaDependency.ForFormula(formula.Id, kind, table.Id, "R1", column.Id, null, offset, 0)]);
        _metadata!.GetAsync(version, Arg.Any<CancellationToken>()).Returns(other.Build());
        return (table, column);
    }

    /// <summary>Шаблон з однією формулою «[C1] * 2» у таблиці T1; залежності й екземпляри — на розсуд тесту.</summary>
    private (TemplateBuilder Template, TableDef Table, ColumnDef Column, FormulaDef Formula) ArrangeNarrow(
        TestDocument document,
        byte kind,
        short? offset,
        Func<int, int> tableOfPeriod,
        bool formulaLive = true,
        bool relationsActive = false,
        bool inputs = false)
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = template.Sheet("S");
        var table = template.Table(sheet, "T1");
        var column = template.Column(table, "C1", isMonthColumn: inputs);
        var formula = template.Formula(table, "[C1] * 2");

        Arrange(document, Dep(0, 0));

        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(
        [
            FormulaDependency.ForFormula(
                formulaLive ? formula.Id : formula.Id + 1000, kind, table.Id, "R1", column.Id, null, offset, 0),
        ]);
        _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<TableInstanceRef>)
            [
                new TableInstanceRef(
                    1, document.DocumentId, tableOfPeriod(call.ArgAt<PeriodKey>(1).Value), Version,
                    call.ArgAt<PeriodKey>(1).Value),
            ]);

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Version, Arg.Any<CancellationToken>())
            .Returns(template.Build() with { HasActiveRollupOrCheck = relationsActive });
        _metadata = metadata;

        return (template, table, column, formula);
    }

    private IMetadataCache? _metadata;

    private CrossPeriodFanOut Narrow(EcrDbContext db) => new(_rows, _versions, _periods, _jobs, db, null, _metadata);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "L1")]
    public async Task L1_абсолютне_ребро_читач_із_таблицею_формули_ставиться()
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 5, offset: 1, tableOfPeriod: _ => 0);
        ArrangeAllPeriodsHave(document, table.Id);

        await using var db = builder.CreateContext();
        var count = await Narrow(db).EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(1, count);
        Assert.Equal(
            FormulaRecalculationTarget.Of(document.DocumentId, 202602, createdByUserId: null),
            Assert.Single(_enqueued).Target);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "L1")]
    public async Task L1_відносне_ребро_читач_ставиться()
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 3, offset: -1, tableOfPeriod: _ => 0);
        ArrangeAllPeriodsHave(document, table.Id);

        await using var db = builder.CreateContext();
        var count = await Narrow(db).EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(1, count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "L1")]
    public async Task L1_абсолютне_ребро_період_без_таблиці_формули_не_ставиться()
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 5, offset: 1, tableOfPeriod: _ => 0);

        // Період 2 має екземпляр ІНШОЇ таблиці: формула там не має куди писати.
        _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<TableInstanceRef>)
            [
                new TableInstanceRef(
                    1, document.DocumentId, document.TableDefId, Version, call.ArgAt<PeriodKey>(1).Value),
            ]);

        await using var db = builder.CreateContext();
        var count = await Narrow(db).EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(0, count);
        Assert.Empty(_enqueued);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "L1")]
    public async Task L1_формула_ребра_видалена_або_відсутня_у_знімку_читача_не_ставить()
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 5, offset: 1, tableOfPeriod: _ => 0, formulaLive: false);
        ArrangeAllPeriodsHave(document, table.Id);

        await using var db = builder.CreateContext();
        var count = await Narrow(db).EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(0, count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "L1")]
    public async Task L1_читач_на_версії_без_цього_ребра_не_ставиться()
    {
        // Період-читач на ІНШІЙ версії шаблону, де формули немає: задача порахувала б порожні цілі.
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 5, offset: 1, tableOfPeriod: _ => 0);

        _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<TableInstanceRef>)
            [
                new TableInstanceRef(
                    1, document.DocumentId, table.Id,
                    call.ArgAt<PeriodKey>(1).Value == 202601 ? Version : OtherVersion,
                    call.ArgAt<PeriodKey>(1).Value),
            ]);
        _versions.ListFormulaDependenciesAsync(OtherVersion, Arg.Any<CancellationToken>()).Returns([]);
        _metadata!.GetAsync(OtherVersion, Arg.Any<CancellationToken>())
            .Returns(new TemplateBuilder { TemplateVersionId = OtherVersion }.Build());

        await using var db = builder.CreateContext();
        var count = await Narrow(db).EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(0, count);
    }

    /// <summary>
    /// The month that reads stands on another version of the template: the same sheet, table and column have other ids there. It is calculated again, and
    /// its job gets the ids of its own version, because it looks for its formulas by them.
    /// </summary>
    /// <remarks>Mutation: the changed columns keep the ids of the month they were changed in - no job, the number stays old and nobody says so.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task A_month_on_another_template_version_that_reads_the_change_is_calculated_again()
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 3, offset: -1, tableOfPeriod: _ => 0);
        OtherVersion = await MoveMonthsAsync(builder, document, from: 2);
        var (otherTable, otherColumn) = ArrangeOtherVersion(document, table.Id, kind: 3, offset: -1);

        await using var db = builder.CreateContext();
        var count = await Narrow(db).EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(1, count);
        using var json = JsonDocument.Parse(Assert.Single(_enqueued).PayloadJson);
        var cell = Assert.Single(json.RootElement.GetProperty("Cells").EnumerateArray().ToList());
        Assert.Equal(
            (otherTable.Id, otherColumn.Id, 1, 202602),
            (cell.GetProperty("TableDefId").GetInt32(), cell.GetProperty("ColumnDefId").GetInt32(),
                cell.GetProperty("SourcePeriod").GetInt32(), cell.GetProperty("PeriodKey").GetInt32()));
    }

    /// <summary>Only the later version has a formula over the months: the month with the change knows nothing of it, and its reader is calculated all the same.</summary>
    /// <remarks>Mutation: the readers are looked for in the formulas of the month with the change alone - no job, and the number stays old.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task A_formula_over_months_that_only_the_other_version_has_is_calculated_again()
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 0, offset: 0, tableOfPeriod: _ => 0);
        OtherVersion = await MoveMonthsAsync(builder, document, from: 2);
        var (otherTable, otherColumn) = ArrangeOtherVersion(document, table.Id, kind: 3, offset: -1);

        await using var db = builder.CreateContext();
        var count = await Narrow(db).EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(1, count);
        using var json = JsonDocument.Parse(Assert.Single(_enqueued).PayloadJson);
        var cell = Assert.Single(json.RootElement.GetProperty("Cells").EnumerateArray().ToList());
        Assert.Equal(
            (otherTable.Id, otherColumn.Id, 202602),
            (cell.GetProperty("TableDefId").GetInt32(), cell.GetProperty("ColumnDefId").GetInt32(), cell.GetProperty("PeriodKey").GetInt32()));
    }

    /// <summary>
    /// The kept renames are read once, however many months read the change and on however many versions they stand, and not at all while the whole year
    /// stands on one. Which versions there are is one command in every case.
    /// </summary>
    [Theory]
    [InlineData(1, 2, 1)]
    [InlineData(11, 2, 1)]
    [InlineData(11, 3, 1)]
    [InlineData(11, 1, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task The_renames_are_read_once_for_all_months_and_only_with_two_versions(int months, int onVersions, int reads)
    {
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(document, kind: 5, offset: 1, tableOfPeriod: _ => 0);
        ArrangeAllPeriodsHave(document, table.Id);
        var commands = new ReadingCommands();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(commands).Options);
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        for (var month = 4; month <= 12; month++)
        {
            var key = new PeriodKey(202600 + month);
            db.Periods.Add(new Period(document.ProjectId, key, (byte)month, new DateOnly(2026, month, 1), new DateOnly(2026, month, 28)));
            db.TableInstances.Add(new TableInstance(
                key, await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None), document.DocumentId, document.TableDefId, DateTime.UtcNow));
        }

        await db.SaveChangesAsync();
        if (onVersions > 1)
        {
            OtherVersion = await MoveMonthsAsync(builder, document, from: 2);
            ThirdVersion = onVersions > 2 ? await MoveMonthsAsync(builder, document, from: 8) : ThirdVersion;
            _ = ArrangeOtherVersion(document, table.Id, kind: 5, offset: 1, third: onVersions > 2);
        }

        for (var month = 2; month <= 12; month++)
        {
            _periods.FindPeriodStateAsync(document.DocumentId, 202600 + month, Arg.Any<CancellationToken>())
                .Returns(month <= months + 1 ? PeriodState.Open : PeriodState.Closed);
        }

        IReadOnlyDictionary<int, int> none = new Dictionary<int, int>();
        var renames = Substitute.For<IColumnRenameMap>();
        renames.GetAsync(Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns((none, none));
        var before = commands.Count;

        var count = await new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db, null, _metadata, renames).EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(months, count);
        _ = renames.Received(reads).GetAsync(document.DocumentId, Arg.Any<CancellationToken>());
        Assert.Equal(1, commands.Count - before);
    }

    private sealed class ReadingCommands : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "L1")]
    public async Task L1_версія_з_Rollup_або_Check_читача_не_відсікає()
    {
        // Сервіс іде далі й за порожніх цілей (relationsActive): відсікати такий період не можна.
        var (document, builder) = await ArrangeAsync();
        var (_, table, column, _) = ArrangeNarrow(
            document, kind: 5, offset: 1, tableOfPeriod: _ => 0, relationsActive: true);

        _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<TableInstanceRef>)
            [
                new TableInstanceRef(
                    1, document.DocumentId, document.TableDefId, Version, call.ArgAt<PeriodKey>(1).Value),
            ]);

        await using var db = builder.CreateContext();
        var count = await Narrow(db).EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table.Id, column.Id)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None);

        Assert.Equal(1, count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    public async Task L1_Q17_читач_без_таблиці_формули_не_ставиться()
    {
        var (document, builder) = await ArrangeAsync();
        var (router, metadata, table, column) = ArrangeRouted(document, enabled: true);

        _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<TableInstanceRef>)
            [
                new TableInstanceRef(
                    1, document.DocumentId,
                    call.ArgAt<PeriodKey>(1).Value == 202601 ? table : document.TableDefId,
                    Version, call.ArgAt<PeriodKey>(1).Value),
            ]);

        await using var db = builder.CreateContext();
        var fanOut = new CrossPeriodFanOut(_rows, _versions, _periods, _jobs, db, router, metadata);

        var count = await fanOut.EnqueueReadersAsync(
            document.DocumentId, new PeriodKey(202601), [(table, column)],
            onlyEarlierReaders: false, hops: 1, CancellationToken.None, inputChanged: [(table, column)]);

        Assert.Equal(0, count);
    }

    private void ArrangeAllPeriodsHave(TestDocument document, int tableDefId)
        => _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<TableInstanceRef>)
                [new TableInstanceRef(1, document.DocumentId, tableDefId, Version, call.ArgAt<PeriodKey>(1).Value)]);

    /// <summary>Роутер/метадані: таблиця «місяці в колонках» з введеною колонкою, яку читає формула коміркою.</summary>
    private (IMonthColumnRouter Router, IMetadataCache Metadata, int TableDefId, int ColumnDefId) ArrangeRouted(
        TestDocument document, bool enabled)
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = template.Sheet("S");
        var table = template.Table(sheet, "T1");
        var column = template.Column(table, "C1", isMonthColumn: true);
        template.Column(table, "C2");
        var formula = template.Formula(table, "[C1] * 2");

        Arrange(document, Dep(0, 0));

        // Залежність-комірка (зсув null) на введену колонку; сама формула — у цій таблиці (L1: формула має бути живою).
        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(
        [
            FormulaDependency.ForFormula(formula.Id, 0, table.Id, "R1", column.Id, null, null, 0),
        ]);
        _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<TableInstanceRef>)
                [new TableInstanceRef(1, document.DocumentId, table.Id, Version, call.ArgAt<PeriodKey>(1).Value)]);

        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(enabled);
        router.GetDocumentAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(document.DocumentId, document.ProjectId, Version));
        router.AppliesToTable(Arg.Any<TableDef>()).Returns(enabled);

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(template.Build());

        return (router, metadata, table.Id, column.Id);
    }

    private static FormulaDependency Dep(byte kind, int offset)
        => FormulaDependency.ForFormula(555, kind, tableDefId: null, "R1", ColumnDefId, null, (short)offset, 0);

    private void Arrange(TestDocument document, FormulaDependency dependency)
    {
        // Залежність адресує таблицю документа: `TableDefId` лише відомий після побудови документа.
        var edge = FormulaDependency.ForFormula(
            555, dependency.DependsOnKind, document.TableDefId, "R1", ColumnDefId, null, dependency.PeriodOffset, 0);

        _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<TableInstanceRef>)
                [new TableInstanceRef(1, document.DocumentId, document.TableDefId, Version, call.ArgAt<PeriodKey>(1).Value)]);
        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>())
            .Returns([edge]);

        _periods.FindPeriodStateAsync(document.DocumentId, 202602, Arg.Any<CancellationToken>())
            .Returns(PeriodState.Open);
        _periods.FindPeriodStateAsync(document.DocumentId, 202603, Arg.Any<CancellationToken>())
            .Returns(PeriodState.Closed);

        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): закритий читач не будиться лише ПОЗА вікном
        // проєкту — усі тести цього класу про «закритий період 3 пропущено» стоять на закінченому вікні; читач у вікні —
        // окремий тест «Каскад_проходить_крізь_місяць_закритий_для_вводу_поки_відкрите_вікно_проєкту».
        _periods.FindRecalculationWindowAsync(document.DocumentId, Arg.Any<CancellationToken>())
            .Returns(Ecr.Application.Calculations.RecalculationWindowState.Ended);

        _jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(call =>
            {
                _enqueued.Add((call.ArgAt<string>(0), JsonSerializer.Serialize(call.ArgAt<object?>(1))));
                return "job";
            });
    }

    /// <summary>Документ із екземплярами таблиць у періодах 2026-01 (відкритий), 2026-02 (відкритий), 2026-03 (закритий).</summary>
    private async Task<(TestDocument Document, TestDocumentBuilder Builder)> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        Version = document.TemplateVersionId;

        await using var setup = builder.CreateContext();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);

        var january = await setup.Periods.SingleAsync(
            p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == 202601);
        january.AdvanceTo(PeriodState.Open, DateTime.UtcNow);

        foreach (var (sequence, state) in new[] { (2, PeriodState.Open), (3, PeriodState.Closed) })
        {
            var key = new PeriodKey(202600 + sequence);
            var period = new Period(
                document.ProjectId, key, (byte)sequence,
                new DateOnly(2026, sequence, 1), new DateOnly(2026, sequence, 28));
            period.AdvanceTo(state, DateTime.UtcNow);
            setup.Periods.Add(period);

            var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            setup.TableInstances.Add(new TableInstance(
                key, instanceId, document.DocumentId, document.TableDefId, DateTime.UtcNow));
        }

        await setup.SaveChangesAsync();

        return (document, builder);
    }
}
