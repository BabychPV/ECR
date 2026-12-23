// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobOwnerReadersCutTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-recalc-owner-readers-cut: the reader pass of a month press (<c>ReaderPeriodsByYearAsync</c>) reads ALL bindings of the
/// month-routed tables of the template version. They were cut at 5 000 (ordered by table, column, methodology): a reader
/// bound to a column beyond the cut was not found, and the months that read a recalculated column kept the old number.
/// </summary>
/// <remarks>
/// AC-U: every case builds its own template; the two cases differ in how the reader is recorded — by table alias
/// (<c>calc.MethodologyReadTable</c>) or by a field of another month (<c>calc.MethodologyReadField</c>).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-recalc-owner-readers-cut")]
public sealed class RecalculationJobOwnerReadersCutTests(SqlServerFixture sql)
{
    private const int Year = 2097;
    private const int Months = 4;

    /// <summary>More bindings than the pass used to read.</summary>
    private const int ManyBindings = 5_001;

    private static readonly DateTime Now = new(2026, 12, 22, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime At = new(2097, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reader_months_of_a_pressed_month_are_the_same_above_five_thousand_bindings(bool aliasReader)
    {
        var small = await ArrangeAsync(olderBindings: 0, aliasReader);
        var large = await ArrangeAsync(olderBindings: ManyBindings, aliasReader);

        var found = 0;
        for (var owner = 1; owner <= Months; owner++)
        {
            var expected = await ReadersAsync(small, owner);
            var actual = await ReadersAsync(large, owner);

            Assert.Equal(expected, actual);
            found += expected.Count;
        }

        // Without readers in the small template the equality would prove nothing.
        Assert.True(found > 0);
    }

    /// <summary>
    /// perf-chain-only-months-that-read-changes: asked about certain changed columns, the pass names only the months whose script
    /// reads one of them; without the list it answers as before.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "perf-chain-only-months-that-read-changes")]
    public async Task Only_scripts_that_read_a_changed_column_are_named(bool aliasReader)
    {
        var world = await ArrangeAsync(olderBindings: 0, aliasReader);
        var all = new List<int>();
        for (var owner = 1; owner <= Months; owner++)
        {
            var expected = await ReadersAsync(world, owner);
            all.AddRange(expected);

            Assert.Equal(expected, await ReadersAsync(world, owner, world.Doc.MonthColumnDefIds.ToHashSet()));
            Assert.Empty(await ReadersAsync(world, owner, new HashSet<int> { int.MaxValue }));
        }

        Assert.NotEmpty(all);
    }

    /// <summary>
    /// The pass of a script that reads another month is watched too: the number of the reader month changes, and only a column the script
    /// reads in the owner month makes that expected.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "perf-chain-only-months-that-read-changes")]
    public async Task Watching_covers_the_pass_of_a_reader(bool ownerChangedWhatItReads)
    {
        var world = await ArrangeAsync(olderBindings: 0, aliasReader: false);
        async Task RunAsync(int month, bool pass, ILogger<RecalculationJob>? log = null)
        {
            await using var run = world.Builder.CreateContext();
            await Job(run, logger: log).ExecuteAsync(
                new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, Period(month), TriggeredByUserId: 7, ForeignOwnerPass: pass),
                new NoOpProgress(),
                CancellationToken.None);
        }

        for (var month = 1; month <= Months; month++)
        {
            await RunAsync(month, pass: false);
        }

        // The runs of the first round have nothing to compare with; the second one starts the lists.
        for (var month = 1; month <= Months; month++)
        {
            await RunAsync(month, pass: false);
        }

        var (owner, reader) = (2, 3);
        Assert.Contains(Period(reader), await ReadersAsync(world, owner));
        if (ownerChangedWhatItReads)
        {
            await CellChangeAsync(world, owner, world.Doc.MonthColumnDefIds[owner - 1]);
        }

        await RunAsync(owner, pass: false);
        await CellChangeAsync(world, reader, world.Doc.MonthColumnDefIds[reader - 1]);
        var entries = new List<(LogLevel Level, string Text)>();
        await RunAsync(reader, pass: true, new ListLogger(entries));

        var errors = entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Text).ToList();
        if (ownerChangedWhatItReads)
        {
            Assert.Empty(errors);
            Assert.Contains(entries, e => e.Text.Contains($"they read a change: {Period(reader)};", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains($"month {Period(reader)} would be left out WRONGLY", Assert.Single(errors), StringComparison.Ordinal);
        }
    }

    /// <summary>A computed cell of the month rewritten outside its run.</summary>
    private async Task CellChangeAsync(World world, int month, int columnDefId)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin)
            VALUES ({At}, {Period(month)}, {world.Doc.DocumentId}, {world.Doc.RowIds[0]}, N'R1', {columnDefId}, N'1', N'2', 1,
                    {Ecr.Application.Documents.CellChangeOrigins.Recalculation})
            """);
    }

    private sealed class ListLogger(List<(LogLevel Level, string Text)> entries) : ILogger<RecalculationJob>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => entries.Add((logLevel, formatter(state, exception)));
    }

    /// <summary>
    /// The year button («skip unchanged») repairs the months: its plan wakes a reader month whose run is older than the
    /// numbers of its owner (<c>ChangedMonthsAsync</c>, branch 5). With the cut the plan saw no reader and skipped them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Year_button_with_skip_unchanged_wakes_the_reader_months_above_five_thousand_bindings(bool aliasReader)
    {
        var small = await YearPlanAsync(await ArrangeAsync(olderBindings: 0, aliasReader));
        var large = await YearPlanAsync(await ArrangeAsync(olderBindings: ManyBindings, aliasReader));

        // Months were calculated one after another, so every month but the last is older than a later owner.
        Assert.Equal(Enumerable.Range(1, Months - 1).Select(Period), small);
        Assert.Equal(small, large);
    }

    /// <summary>Calculates the months one by one, then asks the plan of the year press which months changed.</summary>
    private async Task<List<int>> YearPlanAsync(World world)
    {
        for (var month = 1; month <= Months; month++)
        {
            await using var run = world.Builder.CreateContext();
            await Job(run).ExecuteAsync(
                new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, Period(month), TriggeredByUserId: 7),
                new NoOpProgress(),
                CancellationToken.None);
        }

        await using var db = sql.CreateContext();
        var press = new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7)
        {
            Year = Year,
            SkipUnchanged = true,
        };
        int[] open = [.. Enumerable.Range(1, Months).Select(Period)];
        int[] candidates = [.. open.Take(Months - 1)];
        var flagged = await Job(db).ChangedMonthsAsync(press, candidates, open, [], CancellationToken.None);
        return [.. flagged.Order()];
    }

    private static async Task<List<int>> ReadersAsync(World world, int owner, IReadOnlySet<int>? onlyColumns = null)
    {
        await using var db = world.Builder.CreateContext();
        var readers = await Job(db).ReaderPeriodsByYearAsync(world.Doc.DocumentId, [Period(owner)], CancellationToken.None, onlyColumns);
        return [.. readers.Order()];
    }

    private static RecalculationJob Job(EcrDbContext db, IMetadataCache? metadata = null, ILogger<RecalculationJob>? logger = null)
    {
        var clock = new TestClock(At);
        var registry = Substitute.For<ITemplateLayoutRegistry>();
        registry.HasAny.Returns(true);
        registry.IsYearVersion(Arg.Any<int>()).Returns(true);
        registry.IsYearSheet(Arg.Any<int>()).Returns(true);

        return new RecalculationJob(
            db,
            new Runner(),
            RunHandler(db, clock),
            FormulaService(),
            clock,
            jobs: Substitute.For<IBackgroundJobScheduler>(),
            audit: new AuditWriter(db),
            monthRouter: new MonthColumnRouter(db, Substitute.For<IConfiguration>(), registry),
            metadataCache: metadata,
            logger: logger)
        {
            CompletionBusyDelay = TimeSpan.Zero,
        };
    }

    /// <summary>
    /// A year-layout document with <see cref="Months"/> open months. Month columns are <c>Formula</c>; the reader's output is a
    /// <c>Calculated</c> column created AFTER <paramref name="olderBindings"/> other bound columns, so it has the largest id.
    /// </summary>
    private async Task<World> ArrangeAsync(int olderBindings, bool aliasReader)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: Period(1), columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        for (var month = 2; month <= Months; month++)
        {
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Period(month)));
        }

        await using var db = builder.CreateContext();
        for (var month = 1; month <= Months; month++)
        {
            var period = await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Period(month));
            period.AdvanceTo(PeriodState.Open, Now);
        }

        var field = "Q" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var monthColumns = doc.MonthColumnDefIds.ToList();
        await db.ColumnDefs.Where(c => monthColumns.Contains(c.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, CellDataType.Formula));
        foreach (var column in await db.ColumnDefs.AsNoTracking().Where(c => monthColumns.Contains(c.Id)).ToListAsync())
        {
            var code = $"{field}_M{column.MonthNumber!.Value:00}";
            await db.ColumnDefs.Where(c => c.Id == column.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Code, code));
        }

        await db.SaveChangesAsync();

        // Columns bound earlier by another methodology (as the other outputs of a large template are).
        var other = new Methodology(EcrCode.Create("QOT_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()), Name("other"));
        db.Methodologies.Add(other);
        db.ColumnDefs.AddRange(Enumerable.Range(1, olderBindings).Select(i => new ColumnDef(
            doc.TableDefId, EcrCode.Create($"OLD_{i:00000}"), Name("old"), 100 + i, CellDataType.Calculated)));
        await db.SaveChangesAsync();
        var bound = await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
             SELECT c.TableDefId, c.Id, {other.Id}, N'F', N'{"{}"}', 1
             FROM cfg.ColumnDef c
             WHERE c.TableDefId = {doc.TableDefId} AND c.Code LIKE N'OLD[_]%'
             """);
        Assert.Equal(olderBindings, bound);

        var output = new ColumnDef(doc.TableDefId, EcrCode.Create("ZOUT"), Name("output"), 90_000, CellDataType.Calculated);
        db.ColumnDefs.Add(output);
        await db.SaveChangesAsync();

        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId);
        var methodology = new Methodology(EcrCode.Create("QRC_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()), Name("reader"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetScript($"rows from T1; var a = row.{field}[period.Month]; output Z : t = a;", [1]);
        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
        if (aliasReader)
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, table.Code));
        }
        else
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, field, otherMonths: true));
        }

        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, output.Id, methodology.Id, "Z", "{}"));
        await db.SaveChangesAsync();

        return new World(builder, doc);
    }

    private static RunCalculationHandler RunHandler(EcrDbContext db, TestClock clock)
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            clock);

    private static Ecr.Application.Recalculation.RecalculationService FormulaService()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new(
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            new TestClock(Now),
            Substitute.For<IUnitOfWork>(), Substitute.For<ISheetEditGate>());
    }

    private static int Period(int month) => (Year * 100) + month;

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record World(TestDocumentBuilder Builder, TestDocument Doc);

    private sealed class NoOpProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Фейк оркестратора: нічого не рахує.</summary>
    private sealed class Runner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }
}
