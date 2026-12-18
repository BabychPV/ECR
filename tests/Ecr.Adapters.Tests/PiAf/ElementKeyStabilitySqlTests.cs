// tests/Ecr.Adapters.Tests/PiAf/ElementKeyStabilitySqlTests.cs
using Ecr.Adapters.PiAf;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// ✎ огляд L #1312 MED-2: природний ключ зібраної точки (<c>сутність × адреса × час</c>) НІКОЛИ не переїжджає. Атрибут
/// шаблону зібрано, коли ім'я елемента було унікальним (<c>ім'я|атрибут</c>); потім в AF зʼявився однойменний елемент —
/// наявний елемент лишає свою адресу (історія не розколюється), новий отримує <c>ім'я{ID}|атрибут</c>, точки не зливаються.
/// Справжні збирач і сховище над SQL Server; адаптер — правило адрес <c>PiSqlClientDataSource.ElementAddresses</c>.
/// </summary>
/// <remarks>
/// ⛔ Доказ: <c>ElementAddresses</c> без <c>owners</c> (правило до фіксу) — після появи двійника точки елемента A лягають
/// під <c>ім'я{id-a}|атрибут</c>, крок 2 червоний; збирач не записує власників (<c>AddElementKeysAsync</c> не кличеться) —
/// те саме.
/// </remarks>
[Collection("SqlServer")]
public sealed class ElementKeyStabilitySqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime FromUtc = Now.AddDays(-1);

    private const string Name = "1300-EDV-001";
    private const string IdA = "6f1c0e9a-0000-4000-8000-0000000000a1";
    private const string IdB = "6f1c0e9a-0000-4000-8000-0000000000b2";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Однойменний_елемент_зʼявився_після_збору_ключ_наявного_не_переїжджає_точки_нового_не_зливаються()
    {
        await using var db = sql.CreateContext();
        var entityId = await ArrangeAsync(db);

        try
        {
            // 1. Ім'я унікальне: елемент A — під `ім'я|Flow`.
            await RunAsync(entityId, [new(Name, IdA)], FromUtc);
            Assert.Equal([$"{Name}|Flow"], await PathsAsync(entityId));

            // 2. В AF зʼявився двійник B: A лишає `ім'я|Flow`, B — `ім'я{IdB}|Flow`; точки не злилися (у кожної адреси —
            //    значення свого елемента).
            await RunAsync(entityId, [new(Name, IdB), new(Name, IdA)], FromUtc.AddHours(12));
            await using var check = sql.CreateContext();
            var points = await check.RawDataPoints.AsNoTracking()
                .Where(p => p.SourceEntityId == entityId)
                .Select(p => new { p.SourcePath, p.Timestamp, p.ValueNumeric })
                .ToListAsync(CancellationToken.None);

            Assert.Equal(
                [($"{Name}|Flow", 1m), ($"{Name}|Flow", 1m), ($"{Name}{{{IdB}}}|Flow", 2m)],
                points.OrderBy(p => p.SourcePath.Contains('{', StringComparison.Ordinal)).ThenBy(p => p.Timestamp)
                    .Select(p => (p.SourcePath, p.ValueNumeric ?? -1m)));

            // 3. Пам'ять ключів: кожна адреса — свого елемента.
            var keys = await new CollectionStore(check, new TestClock(Now)).GetElementKeysAsync(entityId, CancellationToken.None);
            Assert.Equal(IdA, keys[$"{Name}|Flow"]);
            Assert.Equal(IdB, keys[$"{Name}{{{IdB}}}|Flow"]);
            Assert.Equal(2, keys.Count);
        }
        finally
        {
            await CleanUpAsync(entityId);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Запис_власників_ідемпотентний_і_не_перезаписує_наявного()
    {
        await using var db = sql.CreateContext();
        var entityId = await ArrangeAsync(db);

        try
        {
            var store = new CollectionStore(db, new TestClock(Now));
            await store.AddElementKeysAsync(entityId, [new($"{Name}|Flow", IdA)], CancellationToken.None);
            await store.AddElementKeysAsync(entityId, [new($"{Name}|Flow", IdB), new($"{Name}|Flow", IdA)], CancellationToken.None);

            var keys = await store.GetElementKeysAsync(entityId, CancellationToken.None);
            Assert.Equal(IdA, Assert.Single(keys).Value);
        }
        finally
        {
            await CleanUpAsync(entityId);
        }
    }

    /// <summary>Прогін збору: адаптер розгортає атрибут шаблону правилом адрес, точка кожного елемента — 1 (A) або 2 (B).</summary>
    private async Task RunAsync(int entityId, IReadOnlyList<PiSqlClientDataSource.TemplateElement> elements, DateTime from)
    {
        var source = Substitute.For<IExternalDataSource, ITemplateElementExpansionSource>();
        source.Transport.Returns(ExternalTransport.PiSqlClient);
        ((ITemplateElementExpansionSource)source)
            .ExpandTemplateAttributeElementsAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SourceElementAddress>)PiSqlClientDataSource.ElementAddresses(
                elements, "Flow", call.ArgAt<IReadOnlyDictionary<string, string>>(2)));
        source.ReadAsync(Arg.Any<CollectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.ArgAt<CollectionRequest>(0);
                var value = string.Equals(request.ElementId, IdB, StringComparison.OrdinalIgnoreCase) ? 2m : 1m;
                return new CollectionResult([new SourceDataPoint(request.SourcePath, from, value, null, null, "Good")], [], null);
            });

        await using var db = sql.CreateContext();
        var catalog = Substitute.For<IUnitCatalog>();
        catalog.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.Ordinal)));
        var store = new CollectionStore(db, new TestClock(Now));

        await new CollectionRunner(
                [source],
                new SourceUnitConverter(new UnitConverter(), catalog),
                new CatchUpPlanner(store, new TestClock(Now)),
                store)
            .RunAsync(entityId, FromUtc, Now, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    private async Task<List<string>> PathsAsync(int entityId)
    {
        await using var db = sql.CreateContext();
        return await db.RawDataPoints.AsNoTracking()
            .Where(p => p.SourceEntityId == entityId)
            .Select(p => p.SourcePath).Distinct().OrderBy(p => p)
            .ToListAsync(CancellationToken.None);
    }

    /// <summary>Власні джерело PI SQL Client і активна сутність «атрибут шаблону» без мапінгів.</summary>
    private static async Task<int> ArrangeAsync(EcrDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];

        var dataSource = new DataSource(
            EcrCode.Create($"Med2{tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "MED-2" }),
            ExternalTransport.PiSqlClient,
            "pi-sql.example",
            "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync(CancellationToken.None);

        var entity = new SourceEntity(dataSource.Id, $"Med2Template{tag}|Flow", RegistrySourceKind.External, SourceEntityKind.TemplateAttribute);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync(CancellationToken.None);

        return entity.Id;
    }

    /// <summary>Прибирає точки, ключі, покриття й прогони сутності та вимикає її.</summary>
    private async Task CleanUpAsync(int entityId)
    {
        await using var db = sql.CreateContext();
        await db.CollectionCoverages.Where(c => c.SourceEntityId == entityId).ExecuteDeleteAsync(CancellationToken.None);
        await db.RawDataPoints.Where(p => p.SourceEntityId == entityId).ExecuteDeleteAsync(CancellationToken.None);
        await db.SourceElementKeys.Where(k => k.SourceEntityId == entityId).ExecuteDeleteAsync(CancellationToken.None);
        await db.CollectionRuns.Where(r => r.SourceEntityId == entityId).ExecuteDeleteAsync(CancellationToken.None);
        await db.SourceEntities.Where(e => e.Id == entityId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false), CancellationToken.None);
    }
}
