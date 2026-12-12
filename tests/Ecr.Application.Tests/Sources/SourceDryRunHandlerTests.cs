using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Application.Tests.Integration;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// ✎ integ-pi-source-wizard lane 4 (AC-4): пробне читання по місяцях — межі місяця в поясі майданчика за Start, по одному
/// місяцю послідовно зі стелею подій, суми Value, незіставлені Dimension; нічого не зберігається. Фейковий PI — події як у
/// макеті 11.12 (Flare / Volume / Reason).
/// </summary>
[Collection(SourceReadCeilingCollection.Name)]
public sealed class SourceDryRunHandlerTests
{
    private const int Actor = 11;
    private const int EntityId = 31;
    private const int SourceId = 4;
    private const int Flares = 9;

    private readonly ICollectionStore _sources = Substitute.For<ICollectionStore>();
    private readonly ISourceDryRunStore _store = Substitute.For<ISourceDryRunStore>();
    private readonly IExternalDataSource _adapter = Substitute.For<IExternalDataSource>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly List<SourceEventQuery> _reads = [];
    private readonly SourceEntity _entity = Entity(SourceReadMethod.View);

    public SourceDryRunHandlerTests()
    {
        _user.UserId.Returns(Actor);
        _access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission("Integration.Manage").Permission("Registry.View").Build());
        _adapter.Transport.Returns(ExternalTransport.PiSqlClient);
        _sources.FindSourceEntityAsync(EntityId, Arg.Any<CancellationToken>()).Returns(_ => _entity);
        _sources.FindDataSourceAsync(SourceId, Arg.Any<CancellationToken>()).Returns(Source());
        _store.EntityTimeZoneAsync(EntityId, Arg.Any<CancellationToken>()).Returns("Asia/Atyrau");
        _store.RegistryKeysAsync(Flares, Arg.Any<CancellationToken>()).Returns(["FL-101", "Flare 3", "FL-203"]);
        _adapter.ReadEventsAsync(Arg.Any<SourceEventQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var query = call.Arg<SourceEventQuery>();
            lock (_reads)
            {
                _reads.Add(query);
            }

            return Task.FromResult(EventsOf(query.FromUtc));
        });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Місяці_за_Start_у_поясі_майданчика_суми_й_незіставлені()
    {
        var result = await Handler().HandleAsync(
            EntityId, new SourceDryRunRequest("2026-10", "2026-12", Dimensions: [new("Flare", Flares)]), default);

        Assert.Equal("Asia/Atyrau", result.TimeZoneId);
        Assert.Equal(["2026-10", "2026-11", "2026-12"], result.Months.Select(m => m.Month));

        // Атирау UTC+5: жовтень місцевий = [30.09 19:00Z, 31.10 19:00Z) — місяць події визначає Start у поясі, не UTC.
        Assert.Equal(
            [
                (new DateTime(2026, 9, 30, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 31, 19, 0, 0, DateTimeKind.Utc)),
                (new DateTime(2026, 10, 31, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 30, 19, 0, 0, DateTimeKind.Utc)),
                (new DateTime(2026, 11, 30, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc)),
            ],
            _reads.Select(q => (q.FromUtc, q.ToUtc)));
        Assert.All(_reads, q =>
        {
            Assert.Equal(SourceDryRunHandler.MaxEventsPerMonth, q.MaxEvents); // стеля рядків на місяць
            Assert.NotNull(q.Roles);
            Assert.Null(q.Roles!.ChangedSinceUtc); // пробне читання — повне, без дельти
            Assert.Equal(SourceReadMethod.View, q.Roles.Method);
        });

        var november = result.Months[1];
        Assert.Equal(3, november.Events);
        var volume = Assert.Single(november.Sums);
        Assert.Equal(("Volume", "Volume, km3", 31.1m, 3), (volume.ColumnName, volume.EcrName, volume.Sum, volume.Count));
        var flare = Assert.Single(november.Unmatched);
        Assert.Equal(("Flare", 1), (flare.ColumnName, flare.Events));
        Assert.Equal(["FL-HP-OLD"], flare.Values);

        // Нічого не зберігається: ні сутність, ні точки.
        await _sources.DidNotReceiveWithAnyArgs().SaveSourceEntityAsync(default!, default);
        await _sources.DidNotReceiveWithAnyArgs().UpsertRawPointsAsync(default, default, default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task PI_читається_по_одному_місяцю_не_паралельно()
    {
        var running = 0;
        var peak = 0;
        _adapter.ReadEventsAsync(Arg.Any<SourceEventQuery>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await Task.Delay(20);
            Interlocked.Decrement(ref running);
            return EventsOf(call.Arg<SourceEventQuery>().FromUtc);
        });

        var result = await Handler().HandleAsync(EntityId, new SourceDryRunRequest("2026-01", "2026-12"), default);

        Assert.Equal(12, result.Months.Count);
        Assert.Equal(1, peak);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("2026-01", "2027-01")] // 13 місяців — понад межу
    [InlineData("2026-12", "2026-01")] // перевернуто
    [InlineData("2026-1", "2026-02")]
    [InlineData(null, "2026-02")]
    public async Task Неправильні_місяці_422_до_читання_PI(string? from, string to)
    {
        var error = await Assert.ThrowsAsync<DomainException>(
            () => Handler().HandleAsync(EntityId, new SourceDryRunRequest(from!, to), default));

        Assert.Equal(SourceDryRunHandler.InvalidKey, error.Details!["messageKey"]);
        Assert.Empty(_reads);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Словник_лише_для_колонки_Dimension()
    {
        var error = await Assert.ThrowsAsync<DomainException>(() => Handler().HandleAsync(
            EntityId, new SourceDryRunRequest("2026-11", "2026-11", Dimensions: [new("Volume", Flares)]), default));

        Assert.Equal(SourceDryRunHandler.InvalidKey, error.Details!["messageKey"]);
        Assert.Empty(_reads);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Сутність_без_ролей_422()
    {
        var legacy = new SourceEntity(SourceId, "FlareEventFull_Manual_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        _sources.FindSourceEntityAsync(EntityId, Arg.Any<CancellationToken>()).Returns(legacy);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => Handler().HandleAsync(EntityId, new SourceDryRunRequest("2026-11", "2026-11"), default));

        Assert.Equal(SourceDryRunHandler.NoColumnsKey, error.Details!["messageKey"]);
        Assert.Empty(_reads);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_мапінгу_типовий_пояс_а_неповний_місяць_видно()
    {
        _store.EntityTimeZoneAsync(EntityId, Arg.Any<CancellationToken>()).Returns((string?)null);
        _adapter.ReadEventsAsync(Arg.Any<SourceEventQuery>(), Arg.Any<CancellationToken>())
            .Returns(new SourceEventResult([Event("e1", 1m, "FL-101")], true, null));

        var result = await Handler().HandleAsync(EntityId, new SourceDryRunRequest("2026-11", "2026-11"), default);

        Assert.Equal(SourceDryRunHandler.DefaultTimeZoneId, result.TimeZoneId);
        Assert.True(Assert.Single(result.Months).Truncated);
        Assert.Empty(result.Months[0].Unmatched); // словника не задано — незіставлені не рахуються
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Відмова_місяця_повертає_прочитані_а_решту_не_читає()
    {
        // ✎ огляд #1144 LOW-2: один місяць відмовив — прочитане не губиться, решта не навантажує PI.
        var calls = 0;
        _adapter.ReadEventsAsync(Arg.Any<SourceEventQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                throw new BusinessRuleException(
                    "ECR-INT-0422", "view gone", new Dictionary<string, object?> { ["messageKey"] = "err.ECR-INT-0422.viewMissing" });
            }

            return Task.FromResult(EventsOf(call.Arg<SourceEventQuery>().FromUtc));
        });

        var result = await Handler().HandleAsync(EntityId, new SourceDryRunRequest("2026-10", "2026-12"), default);

        Assert.Equal(
            [
                ("2026-10", SourceDryRunHandler.StatusRead, (string?)null),
                ("2026-11", SourceDryRunHandler.StatusFailed, "err.ECR-INT-0422.viewMissing"),
                ("2026-12", SourceDryRunHandler.StatusNotRead, null),
            ],
            result.Months.Select(m => (m.Month, m.Status, m.MessageKey)));
        Assert.Equal(1, result.Months[0].Events);
        Assert.Equal(2, calls);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Межа_часу_всього_читання_решта_місяців_не_читається()
    {
        // ✎ огляд #1144 LOW-2: 12 місяців × межа місяця не тримають запит — після MaxTotalTime решта «notRead».
        var time = new ManualTimeProvider();
        var calls = 0;
        _adapter.ReadEventsAsync(Arg.Any<SourceEventQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                time.Advance(SourceDryRunHandler.MaxTotalTime - TimeSpan.FromSeconds(30));
            }

            return Task.FromResult(EventsOf(call.Arg<SourceEventQuery>().FromUtc));
        });
        var handler = new SourceDryRunHandler(
            _sources, _store, [_adapter], new SourceCatalogPolicy(TimeSpan.FromMinutes(10)) { Time = time }, _access, _user);

        var result = await handler.HandleAsync(EntityId, new SourceDryRunRequest("2026-01", "2026-12"), default);

        Assert.Equal(12, result.Months.Count);
        Assert.Equal(SourceDryRunHandler.StatusRead, result.Months[0].Status);
        Assert.All(result.Months.Skip(1), m => Assert.Equal(SourceDryRunHandler.StatusNotRead, m.Status));
        Assert.Equal(1, calls);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_Integration_Manage_403_до_читання()
    {
        // ✎ огляд #1144 LOW-1.
        _access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission("Integration.View").Permission("Registry.View").Build());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(EntityId, new SourceDryRunRequest("2026-11", "2026-11"), default));

        Assert.Equal("Integration.Manage", denied.Details!["permission"]);
        Assert.Empty(_reads);
        await _sources.DidNotReceiveWithAnyArgs().FindSourceEntityAsync(default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Невидимий_проєкт_як_відсутній_а_словник_без_Registry_View_403()
    {
        // ✎ огляд #1144 LOW-2: пояс проєкту — лише видимого; словник — лише з Registry.View.
        _store.ProjectTimeZoneAsync(5, Arg.Any<CancellationToken>()).Returns("Asia/Atyrau");
        var hidden = await Assert.ThrowsAsync<DomainException>(
            () => Handler().HandleAsync(EntityId, new SourceDryRunRequest("2026-11", "2026-11", ProjectId: 5), default));
        Assert.Equal(SourceDryRunHandler.InvalidKey, hidden.Details!["messageKey"]);
        await _store.DidNotReceiveWithAnyArgs().ProjectTimeZoneAsync(default, default);

        _access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission("Integration.Manage").Permission("Document.View").Build());
        var result = await Handler().HandleAsync(EntityId, new SourceDryRunRequest("2026-11", "2026-11", ProjectId: 5), default);
        Assert.Equal("Asia/Atyrau", result.TimeZoneId);

        await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            EntityId, new SourceDryRunRequest("2026-11", "2026-11", Dimensions: [new("Flare", Flares)]), default));
        await _store.DidNotReceiveWithAnyArgs().RegistryKeysAsync(default, default);
        Assert.Single(_reads); // лише видимий проєкт дочитав
    }

    private SourceDryRunHandler Handler()
        => new(_sources, _store, [_adapter], new SourceCatalogPolicy(TimeSpan.FromSeconds(10)), _access, _user);

    private static SourceEventResult EventsOf(DateTime fromUtc)
        => fromUtc.Month == 10 && fromUtc.Day == 31
            ? new SourceEventResult(
                [Event("e1", 14.2m, "Flare 3"), Event("e2", 12.1m, "FL-101"), Event("e3", 4.8m, "FL-HP-OLD")], false, null)
            : new SourceEventResult([Event("e9", 2m, "FL-203")], false, null);

    private static SourceEvent Event(string id, decimal volume, string flare)
        => new(
            id, "FlareEventFull_Manual_V", null, new DateTime(2026, 11, 14, 5, 0, 0, DateTimeKind.Utc), null, null, null, null,
            [
                new SourceEventAttribute("Flare", SourceEventAttributeScope.Event, null, flare, null),
                new SourceEventAttribute("Volume", SourceEventAttributeScope.Event, volume, null, null),
                new SourceEventAttribute("Reason", SourceEventAttributeScope.Event, null, "Compressor trip", null),
            ]);

    private static SourceEntity Entity(SourceReadMethod method)
    {
        var entity = new SourceEntity(SourceId, "FlareEventFull_Manual_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, EntityId);
        entity.ConfigureColumns(
            method,
            null,
            [
                ("ID", SourceColumnRole.Key, "EventId", "Guid"),
                ("StartTime", SourceColumnRole.Start, "StartTime", "DateTime"),
                ("Modified", SourceColumnRole.ChangedAt, "Modified", "DateTime"),
                ("Flare", SourceColumnRole.Dimension, "Flare", "String"),
                ("Volume", SourceColumnRole.Value, "Volume, km3", "Double"),
                ("Reason", SourceColumnRole.Text, "Reason", "String"),
            ]);
        return entity;
    }

    private static DataSource Source()
    {
        var source = new DataSource(
            EcrCode.Create("FLERT_REAL"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Flert_real" }),
            ExternalTransport.PiSqlClient, "Driver={PI SQL Client};AF Server=pi.example;AF Database=Flaring", "DataSource.FLERT_REAL");
        typeof(Entity<int>).GetProperty("Id")!.SetValue(source, SourceId);
        return source;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
