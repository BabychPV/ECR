// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.Roles.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-pi-source-wizard lane 3 (AC-3c): синк сутності з ролями колонок — запит за ролями; дельта не визначає зниклих
/// (подія поза дельтою лишається Synced); повне читання просуває межу розкладу до свого моменту (мінус запас), дельта — ні (огляд #1144 MED-2).
/// </summary>
public sealed partial class SourceEventSyncJobTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Дельта_за_ролями_не_видаляє_незмінених_а_повне_читання_просуває_межу()
    {
        await using var stand = await ArrangeAsync();
        var mark = Start.AddDays(2);
        await using (var db = sql.CreateContext())
        {
            var entity = await db.SourceEntities.SingleAsync(e => e.Id == stand.EntityId);
            entity.ConfigureColumns(
                SourceReadMethod.Sql,
                "SELECT ID, StartTime, Modified, Volume FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Modified >= @Modified",
                [
                    ("ID", SourceColumnRole.Key, "EventId", "Guid"),
                    ("StartTime", SourceColumnRole.Start, "StartTime", "DateTime"),
                    ("Modified", SourceColumnRole.ChangedAt, "Modified", "DateTime"),
                    ("Volume", SourceColumnRole.Value, "Volume", "Double"),
                ]);
            db.CollectionSchedules.Add(new CollectionSchedule(stand.EntityId, "0 * * * *"));
            await db.SaveChangesAsync();
        }

        var e1 = Ev("E1", Start, End, volume: 5m) with { ModifiedUtc = mark.AddHours(-3) };
        var e2 = Ev("E2", Start.AddHours(1), End.AddHours(1), volume: 7m) with { ModifiedUtc = mark };
        var source = new FakeEventSource(e1, e2);
        await RunAsync(stand, source);

        Assert.NotNull(source.LastQuery!.Roles);
        Assert.Equal(SourceReadMethod.Sql, source.LastQuery.Roles!.Method);
        Assert.Null(source.LastQuery.Roles.ChangedSinceUtc);
        Assert.Equal(2, (await LinksAsync(stand)).Count);
        var fullMark = Now - Ecr.Infrastructure.Jobs.SourceEventSyncJob.FullReadClockMargin;
        Assert.Equal(fullMark, await WatermarkAsync(stand));

        // Дельта бачить лише змінену E2: E1 не зникла — лише не змінювалась.
        source.Result = new SourceEventResult([e2 with { ModifiedUtc = mark.AddMinutes(5) }], false, null);
        await RunAsync(stand, source, changedSince: mark);

        Assert.Equal(mark, source.LastQuery!.Roles!.ChangedSinceUtc);
        var afterDelta = await LinksAsync(stand);
        Assert.Equal(["E1", "E2"], afterDelta.Select(l => l.SourceEventId).Order(StringComparer.Ordinal));
        Assert.All(afterDelta, l => Assert.Equal(SourceEventLinkStatus.Synced, l.Status));
        Assert.Equal(fullMark, await WatermarkAsync(stand)); // дельта не доводить повноти — межу не рухає

        // Повне читання без E1 — тепер зникла (рядок без правок людини знято разом зі зв'язком).
        source.Result = new SourceEventResult([e2], false, null);
        await RunAsync(stand, source);
        Assert.Equal(["E2"], (await LinksAsync(stand)).Select(l => l.SourceEventId));
        Assert.Equal(fullMark, await WatermarkAsync(stand)); // той самий момент — назад не рухається
    }

    private async Task<DateTime?> WatermarkAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        return (await db.CollectionSchedules.AsNoTracking().SingleAsync(s => s.SourceEntityId == stand.EntityId)).Watermark;
    }
}
