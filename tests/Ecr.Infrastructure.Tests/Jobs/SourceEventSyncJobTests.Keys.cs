// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.Keys.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// PI-FLOW-C2, огляд #1104: синк подій за атрибутом бізнес-ключа (дубль ключа — MED-1) і відмова «вʼюхи немає»
/// (AC-9 на рівні задачі — MED-2).
/// </summary>
/// <remarks>
/// Мутаційні докази (2026-12-10, worktree <c>integ-pi-data-flow-c2</c>, кожна окремо, збірка зелена, після — відкат):
/// К4 — у <c>SourceRowKeys.RekeyEvents</c> не відкидати групу дублів → червоніє
/// <see cref="Дві_події_з_одним_ключем_не_пишуться_читання_неповне_і_відмова_названа"/>;
/// К5 — прибрати <c>catch</c> «вʼюхи немає» в <c>SourceEventSyncJob.ExecuteAsync</c> → червоніє
/// <see cref="Вʼюхи_немає_задача_Failed_зв_язки_цілі_і_подія_покриття"/>.
/// </remarks>
public sealed partial class SourceEventSyncJobTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Дві_події_з_одним_ключем_не_пишуться_читання_неповне_і_відмова_названа()
    {
        await using var stand = await ArrangeAsync();
        await ExecuteAsync($"UPDATE ext.SourceEntity SET KeyAttribute = N'IssueId' WHERE Id = {stand.EntityId}");

        var source = new FakeEventSource(Keyed("ef-x", "KX"));
        await RunAsync(stand, source);
        Assert.Equal(["EF-KX"], (await RowsAsync(stand)).Select(r => r.RowKey));

        // Подія X зникла, а дві інші події AF мають один ключ K.
        // ⚠ Інший початок: з тим самим природним ключем (початок + ім'я) подія перепривʼязала б зв'язок X (A5b).
        source.Result = new SourceEventResult([Keyed("ef-a", "K", hours: 1), Keyed("ef-b", "K", hours: 2)], false, null);
        await RunAsync(stand, source);

        // Жодна з двох не записана — і X не зникла: читання неповне.
        Assert.Equal(["EF-KX"], (await RowsAsync(stand)).Select(r => r.RowKey));
        var link = Assert.Single(await LinksAsync(stand));
        Assert.Equal((SourceEventLinkStatus.Synced, "KX"), (link.Status, link.SourceEventId));

        await using var db = sql.CreateContext();
        var refusal = Assert.Single(
            await db.CollectionCoverages.AsNoTracking()
                .Where(c => c.SourceEntityId == stand.EntityId && c.Status == CollectionCoverage.SourceDataRefused)
                .ToListAsync());
        Assert.Contains(SourceEventSyncJob.KeyDuplicateCoverageKey, refusal.Details, StringComparison.Ordinal);
        Assert.Contains("ef-a, ef-b", refusal.Details, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Вʼюхи_немає_задача_Failed_зв_язки_цілі_і_подія_покриття()
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("E1", Start, End, volume: 5m));
        await RunAsync(stand, source);
        var before = Assert.Single(await LinksAsync(stand));
        var version = await RowVersionAsync(stand, "EF-E1");

        source.Failure = new BusinessRuleException(
            IExternalDataSource.QueryRefusedCode,
            "no view",
            new Dictionary<string, object?>
            {
                ["messageKey"] = IExternalDataSource.ViewMissingKey,
                ["view"] = "Permit_V",
                ["dataSource"] = "AIR",
            });

        // Задача падає (Failed у черзі) з ключем відмови.
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(stand, source));
        Assert.Equal(IExternalDataSource.ViewMissingKey, error.Details!["messageKey"]);

        // Нічого не видалено й не змінено: зв'язок, його час синку і рядок — як були.
        var after = Assert.Single(await LinksAsync(stand));
        Assert.Equal((before.Id, before.Status, before.LastSyncAt), (after.Id, after.Status, after.LastSyncAt));
        Assert.Equal(version, await RowVersionAsync(stand, "EF-E1"));

        await using var db = sql.CreateContext();
        var refusal = Assert.Single(
            await db.CollectionCoverages.AsNoTracking()
                .Where(c => c.SourceEntityId == stand.EntityId && c.Status == CollectionCoverage.SourceDataRefused)
                .ToListAsync());
        Assert.Contains(SourceViewMissingEvent.CoverageKey, refusal.Details, StringComparison.Ordinal);
        Assert.Contains("Permit_V", refusal.Details, StringComparison.Ordinal);
    }

    /// <summary>Подія з атрибутом ключа <c>IssueId</c>.</summary>
    private static SourceEvent Keyed(string id, string key, int hours = 0)
    {
        var ev = Ev(id, Start.AddHours(hours), End.AddHours(hours), volume: 1m);
        return ev with
        {
            Attributes = [.. ev.Attributes, new SourceEventAttribute("IssueId", SourceEventAttributeScope.Event, null, key, null)],
        };
    }
}
