using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>✎ integ-pi-sync-chunked: помісячні шматки синку потоку і стан незавершеного синку в підписі діапазону.</summary>
public sealed class SyncChunksTests
{
    private static DateTime Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Шматки_покривають_діапазон_без_пропусків_і_перекриттів_до_межі()
    {
        var site = new CalcSubjectProjectLink(1, "P", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 0, 0, 0, []);
        var intervals = SyncRange.Union([site]);

        var chunks = SyncChunks.Plan(intervals, [site], Utc(2026, 3, 15, 6));

        Assert.Equal(
            [
                new SyncInterval(Utc(2025, 12, 31, 19), Utc(2026, 1, 31, 19)),
                new SyncInterval(Utc(2026, 1, 31, 19), Utc(2026, 2, 28, 19)),
                new SyncInterval(Utc(2026, 2, 28, 19), Utc(2026, 3, 15, 6)),
            ],
            chunks);
    }

    /// <remarks>✎ огляд #1139 LOW. Мутація: без стелі — 100 000 с проходить як є.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Тайм_аут_шматка_з_конфігурації_має_стелю_і_типове_значення()
    {
        Assert.Equal(TimeSpan.FromSeconds(CalcSubjectSyncOptions.MaxChunkTimeoutSeconds), CalcSubjectSyncOptions.From(100_000, null).ChunkTimeout);
        Assert.Equal(TimeSpan.FromSeconds(300), CalcSubjectSyncOptions.From(300, null).ChunkTimeout);
        Assert.Equal(TimeSpan.FromSeconds(CalcSubjectSyncOptions.DefaultChunkTimeoutSeconds), CalcSubjectSyncOptions.From(0, -1).ChunkTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(CalcSubjectSyncOptions.DefaultChunkPauseMilliseconds), CalcSubjectSyncOptions.From(null, -1).ChunkPause);

        // ✎ integ-pi-sync-live-load: охолодження після тайм-ауту — типово 120 с, 0 — вимкнено, стеля — година.
        Assert.Equal(TimeSpan.FromSeconds(120), CalcSubjectSyncOptions.Default.TimeoutCooldown);
        Assert.Equal(TimeSpan.Zero, CalcSubjectSyncOptions.From(null, null, 0).TimeoutCooldown);
        Assert.Equal(TimeSpan.FromSeconds(CalcSubjectSyncOptions.MaxChunkTimeoutSeconds), CalcSubjectSyncOptions.From(null, null, 100_000).TimeoutCooldown);
        Assert.Equal(TimeSpan.FromSeconds(120), CalcSubjectSyncOptions.From(null, null, -5).TimeoutCooldown);
        // ✎ integ-pi-sync-b71 (огляд L): загальна межа читання синку — типова, обрізана до доби, із конфігурації.
        Assert.Equal(TimeSpan.FromMinutes(CalcSubjectSyncOptions.DefaultReadBudgetMinutes), CalcSubjectSyncOptions.From(null, null, null, 0).ReadBudget);
        Assert.Equal(TimeSpan.FromMinutes(CalcSubjectSyncOptions.MaxReadBudgetMinutes), CalcSubjectSyncOptions.From(null, null, null, 100_000).ReadBudget);
        Assert.Equal(TimeSpan.FromMinutes(90), CalcSubjectSyncOptions.From(null, null, null, 90).ReadBudget);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Діапазон_у_майбутньому_не_дає_шматків()
    {
        var future = new CalcSubjectProjectLink(1, "P", new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), "UTC", 0, 0, 0, []);

        Assert.Empty(SyncChunks.Plan(SyncRange.Union([future]), [future], Utc(2026, 12, 11)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Стан_незавершеного_синку_читається_лише_для_того_самого_діапазону()
    {
        const string signature = "2026-01-01T00:00:00..2027-01-01T00:00:00;tz=utc;";
        var progress = new SyncProgress(Utc(2026, 4, 1), Utc(2026, 2, 3, 4));
        var stored = progress.ToSignature(signature);

        Assert.Equal(progress, SyncProgress.Parse(stored, signature));
        Assert.Equal(new SyncProgress(Utc(2026, 4, 1), null), SyncProgress.Parse(new SyncProgress(Utc(2026, 4, 1), null).ToSignature(signature), signature));
        Assert.Null(SyncProgress.Parse(stored, "2025-01-01T00:00:00..2027-01-01T00:00:00;tz=utc;"));
        Assert.Null(SyncProgress.Parse(signature, signature));
        Assert.Null(SyncProgress.Parse(null, signature));
        Assert.NotEqual(signature, stored);
    }
}
