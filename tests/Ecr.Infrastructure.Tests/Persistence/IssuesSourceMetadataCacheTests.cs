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

    private async Task FormulaMethodologyAsync(TestDocument target, string expression)
    {
        await using var db = sql.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"B32M{_tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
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

