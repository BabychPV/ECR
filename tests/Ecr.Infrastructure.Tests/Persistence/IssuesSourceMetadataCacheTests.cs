// tests/Ecr.Infrastructure.Tests/Persistence/IssuesSourceMetadataCacheTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ⚡ b32 issues-source-batch (AC-2): метадані джерел, які панель проблем питала на кожне відкриття, — перелік джерел
/// (<see cref="SourceLinks.LoadCachedAsync"/>, запит шаблонів з підзапитами по версіях і таблицях) і тексти методологій з
/// <c>DOCVALUE</c> (скан усіх формул і скриптів) — тепер читаються раз на ревізію графа й відбиток шаблонів.
/// </summary>
/// <remarks>
/// Мутація: (1) <c>CachedLoads.Set</c> / <c>QueriedTexts.Set</c> прибрати — другий виклик ходить у базу, тести «без читання» червоні;
/// (2) відбиток шаблонів без <c>SourceState</c> — тест «зміна стану видна одразу» червоний; (3) ключ без ревізії — тести «нова
/// ревізія — нове читання» червоні.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "b32-issues-source-batch")]
public sealed class IssuesSourceMetadataCacheTests(SqlServerFixture sql)
{
    private const int Year = 2099;
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    public async Task Друге_читання_джерел_за_тієї_самої_ревізії_не_читає_шаблони_з_підзапитами()
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);
        await using var warm = sql.CreateContext();
        var revision = (await DependencyGraphTestKit.Provider(warm).GetAsync(CancellationToken.None)).Revision;
        var first = await SourceLinks.LoadCachedAsync(warm, revision, CancellationToken.None);

        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        counter.Tally.Reset();
        var misses = SourceLinks.CachedLoadMisses;
        var second = await SourceLinks.LoadCachedAsync(db, revision, CancellationToken.None);

        Assert.Equal(misses, SourceLinks.CachedLoadMisses);
        Assert.Equal(1, counter.Tally.Snapshot().Total); // лише відбиток шаблонів
        Assert.Equal(first, second);
        Assert.Equal(await SourceLinks.LoadAsync(db, CancellationToken.None), second); // те саме, що пряме читання
        Assert.Contains(second, l => l.SourceTemplateId == world.SourceTemplateId && l.State == DocumentSourceState.ApprovedOnly);
    }

    [Fact]
    public async Task Зміна_стану_джерела_видна_одразу_за_тієї_самої_ревізії()
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);
        await using var warm = sql.CreateContext();
        var revision = (await DependencyGraphTestKit.Provider(warm).GetAsync(CancellationToken.None)).Revision;
        Assert.Contains(
            await SourceLinks.LoadCachedAsync(warm, revision, CancellationToken.None),
            l => l.SourceTemplateId == world.SourceTemplateId && l.State == DocumentSourceState.ApprovedOnly);

        await Jobs.SourceDependencyWorld.MakeSourceAsync(sql, world.SourceTemplateId, DocumentSourceState.Any);

        await using var db = sql.CreateContext();
        Assert.Contains(
            await SourceLinks.LoadCachedAsync(db, revision, CancellationToken.None),
            l => l.SourceTemplateId == world.SourceTemplateId && l.State == DocumentSourceState.Any);
    }

    [Fact]
    public async Task Інша_ревізія_графа_читає_джерела_знову()
    {
        await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);
        await using var db = sql.CreateContext();
        _ = await SourceLinks.LoadCachedAsync(db, $"rev-a-{_tag}", CancellationToken.None);
        var misses = SourceLinks.CachedLoadMisses;

        _ = await SourceLinks.LoadCachedAsync(db, $"rev-b-{_tag}", CancellationToken.None);

        Assert.Equal(misses + 1, SourceLinks.CachedLoadMisses);
    }

    [Fact]
    public async Task У_транзакції_джерела_читаються_напряму_без_кешу()
    {
        await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);
        await using var db = sql.CreateContext();
        var revision = $"rev-tx-{_tag}";
        _ = await SourceLinks.LoadCachedAsync(db, revision, CancellationToken.None);
        var misses = SourceLinks.CachedLoadMisses;

        await using var transaction = await db.Database.BeginTransactionAsync();
        _ = await SourceLinks.LoadCachedAsync(db, revision, CancellationToken.None);

        Assert.Equal(misses, SourceLinks.CachedLoadMisses);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Тексти_методологій_з_DOCVALUE_за_тієї_самої_ревізії_читаються_раз()
    {
        var consumer = (await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly)).Land;
        await FormulaMethodologyAsync(consumer, $"DOCVALUE('B32SRC{_tag}', 'FG_Internal', 'Density20')");
        var revision = $"rev-docvalue-{_tag}";

        var (firstCommands, first) = await ReadAsync(consumer, revision);
        var loads = DirectSourceProjectCheck.QueriedTextLoads;
        var (secondCommands, second) = await ReadAsync(consumer, revision);

        Assert.Contains($"B32SRC{_tag}", first.Found[SourceIssueWorld.March].Missing);
        Assert.Equal(first.Found[SourceIssueWorld.March].Missing, second.Found[SourceIssueWorld.March].Missing);
        Assert.Equal(loads, DirectSourceProjectCheck.QueriedTextLoads);
        Assert.Equal(firstCommands - 1, secondCommands); // без запиту текстів методологій
    }

    [Fact]
    public async Task Інша_ревізія_графа_читає_тексти_методологій_знову()
    {
        var consumer = (await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly)).Land;
        await FormulaMethodologyAsync(consumer, $"DOCVALUE('B32REV{_tag}', 'FG_Internal', 'Density20')");
        _ = await ReadAsync(consumer, $"rev-1-{_tag}");
        var loads = DirectSourceProjectCheck.QueriedTextLoads;

        _ = await ReadAsync(consumer, $"rev-2-{_tag}");

        Assert.Equal(loads + 1, DirectSourceProjectCheck.QueriedTextLoads);
    }

    [Fact]
    public async Task Без_ревізії_тексти_методологій_не_кешуються()
    {
        var consumer = (await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly)).Land;
        await FormulaMethodologyAsync(consumer, $"DOCVALUE('B32NOREV{_tag}', 'FG_Internal', 'Density20')");
        var (firstCommands, _) = await ReadAsync(consumer, revision: null);
        var loads = DirectSourceProjectCheck.QueriedTextLoads;

        var (secondCommands, second) = await ReadAsync(consumer, revision: null);

        Assert.Equal(loads, DirectSourceProjectCheck.QueriedTextLoads);
        Assert.Equal(firstCommands, secondCommands);
        Assert.Contains($"B32NOREV{_tag}", second.Found[SourceIssueWorld.March].Missing);
    }

    /// <summary>
    /// perf-doc-open-slow-panel-reads F1: the submit gate of a month reads the methodology texts once for all months, not once per
    /// month (validation for a year asks it per month). Mutation: `revision: null` in the gate - 12 reads for 12 months, red.
    /// </summary>
    [Theory]
    [Trait("Requirement", "perf-doc-open-slow-panel-reads")]
    [InlineData(1)]
    [InlineData(12)]
    public async Task The_gate_reads_methodology_texts_once_for_any_number_of_months(int months)
    {
        var consumer = (await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly)).Land;
        await AddMonthsAsync(consumer);
        await FormulaMethodologyAsync(consumer, $"DOCVALUE('GATESRC{_tag}', 'FG_Internal', 'Density20')");

        var recorder = new MethodologyTextReads();
        await using var db = sql.CreateContext(recorder);
        var gate = new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db));
        for (var month = 1; month <= months; month++)
        {
            var missing = await gate.FindUnapprovedSourceMonthAsync(consumer.DocumentId, (Year * 100) + month, CancellationToken.None);
            Assert.Equal($"GATESRC{_tag}", missing?.SourceDocumentKey);
        }

        Assert.Equal(1, recorder.Count);
    }

    /// <summary>
    /// F1, data: the gate sees a methodology published a moment ago, also when the graph still keeps its revision for a while (as in
    /// the product). Mutation: take the revision from the graph provider - red, the old texts answer "no obstacle".
    /// </summary>
    [Fact]
    [Trait("Requirement", "perf-doc-open-slow-panel-reads")]
    public async Task The_gate_sees_a_new_methodology_at_once()
    {
        var consumer = (await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any)).Land;
        await FormulaMethodologyAsync(consumer, "1 + 1");
        using var memory = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        await using var db = sql.CreateContext();
        var window = TimeSpan.FromMinutes(30);
        var graph = new Ecr.Infrastructure.DocumentDependencies.DependencyGraphProvider(
            db, memory, new RealFormulaEngine(), new Ecr.Infrastructure.DocumentDependencies.MethodologyRegistryEdges(db),
            new Ecr.Infrastructure.Caching.CacheLifetimes(window, window, window));
        var gate = new DocumentSourceMonthGate(db, graph);
        Assert.Null(await gate.FindUnapprovedSourceMonthAsync(consumer.DocumentId, SourceIssueWorld.March, CancellationToken.None));

        await FormulaMethodologyAsync(consumer, $"DOCVALUE('NEWSRC{_tag}', 'FG_Internal', 'Density20')", "B");

        var missing = await gate.FindUnapprovedSourceMonthAsync(consumer.DocumentId, SourceIssueWorld.March, CancellationToken.None);
        Assert.Equal($"NEWSRC{_tag}", missing?.SourceDocumentKey);
    }

    /// <summary>F1: inside a transaction (submit, approve) the gate reads the database, never the cache.</summary>
    [Fact]
    [Trait("Requirement", "perf-doc-open-slow-panel-reads")]
    public async Task In_a_transaction_the_gate_reads_the_texts_itself()
    {
        var consumer = (await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly)).Land;
        await FormulaMethodologyAsync(consumer, $"DOCVALUE('TXSRC{_tag}', 'FG_Internal', 'Density20')");
        var recorder = new MethodologyTextReads();
        await using var db = sql.CreateContext(recorder);
        var gate = new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db));
        _ = await gate.FindUnapprovedSourceMonthAsync(consumer.DocumentId, SourceIssueWorld.March, CancellationToken.None);

        await using var transaction = await db.Database.BeginTransactionAsync();
        _ = await gate.FindUnapprovedSourceMonthAsync(consumer.DocumentId, SourceIssueWorld.March, CancellationToken.None);
        await transaction.RollbackAsync();

        Assert.Equal(2, recorder.Count);
    }

    /// <summary>All months of the year in the project of the consumer (March is there already).</summary>
    private async Task AddMonthsAsync(TestDocument consumer)
    {
        await using var db = sql.CreateContext();
        foreach (var month in Enumerable.Range(1, 12).Where(m => m != SourceIssueWorld.March % 100))
        {
            db.Periods.Add(new Ecr.Domain.Entities.Documents.Period(
                consumer.ProjectId, new PeriodKey((Year * 100) + month), (byte)month,
                new DateOnly(Year, month, 1), new DateOnly(Year, month, DateTime.DaysInMonth(Year, month))));
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Counts the reads of methodology texts that name a source document.</summary>
    private sealed class MethodologyTextReads : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains("[MethodologyFormula]", StringComparison.Ordinal)
                && command.CommandText.Contains("DOCVALUE", StringComparison.Ordinal))
            {
                Count++;
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private async Task<(int Commands, (Dictionary<int, (string ProjectCode, IReadOnlyList<string> Missing)> Found, List<OwnTemplate> Owners) Result)> ReadAsync(
        TestDocument consumer, string? revision)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        counter.Tally.Reset();
        var result = await DirectSourceProjectCheck.ReadAsync(
            db, consumer.DocumentId, [SourceIssueWorld.March], CancellationToken.None, mentions: null, revision: revision);
        return (counter.Tally.Snapshot().Total, result);
    }

    private async Task FormulaMethodologyAsync(TestDocument target, string expression, string suffix = "")
    {
        await using var db = sql.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"B32M{_tag}{suffix}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.MethodologyFormulas.Add(new MethodologyFormula(version.Id, EcrCode.Create("OUT_A"), expression));
        await db.SaveChangesAsync();
        version.Publish(1, "b32-issues-source-batch", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.CalculationBindings.Add(new CalculationBinding(target.TableDefId, target.ColumnDefIds[2], methodology.Id, "OUT_A", "{}"));
        await db.SaveChangesAsync();
    }
}


