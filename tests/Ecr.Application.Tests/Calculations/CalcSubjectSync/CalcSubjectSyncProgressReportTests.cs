using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ all1217-pi-data-flow (дефект людини 17.12, FLERT_CONT_SG_PI: «Synchronisation is queued.» крутиться без кінця, задача
/// жива з <c>Percent=0, Message=NULL</c> понад 5 хв): прогрес синку — відсоток + ключ каталогу з параметрами «місяць N з M,
/// період, рядків прочитано». AC-0 — місяць 3 з 12 і 420 рядків (випадок людини), AC-U — будь-який потік: один шматок, нуль рядків.
/// </summary>
/// <remarks>Мутації: відсоток із поточного шматка замість завершених → червоне (25 ≠ 16); прибрати <c>rows</c> → червоне.</remarks>
public sealed class CalcSubjectSyncProgressReportTests
{
    private sealed class Capture : IJobProgress
    {
        public List<(int Percent, string? Message)> Reports { get; } = [];

        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            Reports.Add((percent, message));
            return Task.CompletedTask;
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-PROGRESS")]
    public async Task AC0_місяць_3_з_12_і_420_рядків_ключем_каталогу_а_не_порожнім_повідомленням()
    {
        var progress = new Capture();

        await CalcSubjectSyncProgressReport.StartingAsync(progress, default);
        await CalcSubjectSyncProgressReport.StepAsync(progress, 3, 12, 420, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), default);

        Assert.Equal(2, progress.Reports.Count);
        Assert.Equal(0, progress.Reports[0].Percent);
        Assert.True(JobProgressMessageCodec.TryDecode(progress.Reports[0].Message, out var starting));
        Assert.Equal("jobs.calcSubjectSync.starting", starting.Key);

        Assert.Equal(16, progress.Reports[1].Percent);
        Assert.True(JobProgressMessageCodec.TryDecode(progress.Reports[1].Message, out var step));
        Assert.Equal("jobs.calcSubjectSync.step", step.Key);
        Assert.Equal(
            new Dictionary<string, string> { ["step"] = "3", ["steps"] = "12", ["period"] = "2026-03", ["rows"] = "420" },
            step.Params);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-PROGRESS")]
    [InlineData(1, 1, 0)]
    [InlineData(12, 12, 91)]
    [InlineData(200, 200, 99)]
    public void ACU_відсоток_частка_завершених_шматків_ніколи_не_100_до_підсумку(int step, int steps, int percent)
        => Assert.Equal(percent, CalcSubjectSyncProgressReport.Percent(step, steps));

    /// <summary>
    /// ✎ (лінія pi-read-arch, 17.12): синк чекає в черзі джерела — не «running 0 %» (людина: «8 хв на 0 %»), а «чекає джерело
    /// {source} (попереду N)»; позиція невідома — окремий ключ без числа.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-PROGRESS")]
    public async Task Очікування_джерела_ключем_з_позицією_або_без()
    {
        var progress = new Capture();

        await CalcSubjectSyncProgressReport.WaitingAsync(progress, "PIFD", 2, default);
        await CalcSubjectSyncProgressReport.WaitingAsync(progress, "PIFD", null, default);

        Assert.All(progress.Reports, r => Assert.Equal(0, r.Percent));
        Assert.True(JobProgressMessageCodec.TryDecode(progress.Reports[0].Message, out var ahead));
        Assert.Equal("jobs.calcSubjectSync.waitingAhead", ahead.Key);
        Assert.Equal(new Dictionary<string, string> { ["source"] = "PIFD", ["ahead"] = "2" }, ahead.Params);
        Assert.True(JobProgressMessageCodec.TryDecode(progress.Reports[1].Message, out var unknown));
        Assert.Equal("jobs.calcSubjectSync.waiting", unknown.Key);
        Assert.Equal(new Dictionary<string, string> { ["source"] = "PIFD" }, unknown.Params);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Черга_джерела_каже_скільки_попереду()
    {
        // ✎ all1217-pi-data-flow (AC-W): вільна черга — null (звіту «чекає» немає); зайнята — власник + ті, хто стоїть раніше;
        // синк людини стає перед синками розкладу.
        var gate = new CalcSubjectSyncGate();
        Assert.Null(gate.Ahead(5, priority: false));

        using var owner = await gate.EnterAsync(5, false, default);
        Assert.Equal(1, gate.Ahead(5, priority: false));

        using var cts = new CancellationTokenSource();
        var scheduled = gate.EnterAsync(5, false, cts.Token);
        Assert.Equal(2, gate.Ahead(5, priority: false));
        Assert.Equal(1, gate.Ahead(5, priority: true));
        Assert.Null(gate.Ahead(6, priority: false));

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduled);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Шматок_поза_межами_відмова()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => CalcSubjectSyncProgressReport.StepAsync(new Capture(), 13, 12, 0, DateTime.UtcNow, default));
    }
}
