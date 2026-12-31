// tests/Ecr.Infrastructure.Tests/Jobs/NightlyRecalculationTests.HiddenOwners.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F400: months calculated with the other position of the switch are calculated by the next night, once, whichever way it was turned. Nothing else says
/// that they are out of date: the switch is a row of the settings, and no journal tells of it.
/// </summary>
public sealed partial class NightlyRecalculationTests
{
    [Fact]
    [Trait("Requirement", "F400-1")]
    public async Task A_night_after_the_switch_was_turned_calculates_once()
    {
        var arranged = await ArrangeAsync();
        var night = QuietSlot.AddDays(170);
        await SwitchHiddenAsync(arranged, on: false);
        try
        {
            await RunMonthAsync(arranged, January, night);
            await RunMonthAsync(arranged, February, night.AddSeconds(1));
            Assert.Empty((await NightlyAsync(arranged, night.AddDays(1))).Children);

            foreach (var (on, day) in new[] { (true, 2), (false, 4) })
            {
                await SwitchHiddenAsync(arranged, on);
                var next = await NightlyAsync(arranged, night.AddDays(day));

                Assert.Equal(arranged.Document.DocumentId, Assert.Single(next.Children).DocumentId);
                Assert.Equal("configuration", Assert.Single(Reasons(next.Details)).Key);

                await RunChildrenAsync(arranged, next.Children, night.AddDays(day));
                Assert.Empty((await NightlyAsync(arranged, night.AddDays(day + 1))).Children);
            }
        }
        finally
        {
            await SwitchHiddenAsync(arranged, on: false);
        }
    }

    /// <summary>
    /// A run of a part of the month - one sheet, or the pass of a reader - leaves the rest of the month with the numbers of the former position. It works with that
    /// position too and does not say that the month has the new one: the night still calculates the month, once.
    /// </summary>
    [Theory]
    [Trait("Requirement", "F400-1")]
    [InlineData(false, true, 180)]
    [InlineData(true, true, 190)]
    [InlineData(false, false, 200)]
    [InlineData(true, false, 210)]
    public async Task A_run_of_a_part_of_a_month_keeps_the_former_position(bool readerPass, bool turnedOn, int slot)
    {
        var arranged = await ArrangeAsync();
        var night = QuietSlot.AddDays(slot);
        await SwitchHiddenAsync(arranged, !turnedOn);
        try
        {
            await RunMonthAsync(arranged, January, night);
            await RunMonthAsync(arranged, February, night.AddSeconds(1));
            await SwitchHiddenAsync(arranged, turnedOn);

            var runner = new PositionRunner();
            foreach (var month in new[] { January, February })
            {
                var whole = new RecalculationRequest(arranged.Document.ProjectId, arranged.Document.DocumentId, month.Value, null);
                await using var db = arranged.Builder.CreateContext();
                await Job(db, runner, NSubstitute.Substitute.For<IBackgroundJobScheduler>(), night.AddHours(1)).ExecuteAsync(
                    readerPass ? whole with { ForeignOwnerPass = true } : whole with { SheetDefId = arranged.Document.SheetDefId },
                    new RecordingProgress("part"), CancellationToken.None);
            }

            Assert.Equal([!turnedOn, !turnedOn], runner.Kept);
            await using (var db = arranged.Builder.CreateContext())
            {
                var runs = await RecalculationJob.NightlyBaselinesAsync(
                    db, arranged.Document.ProjectId, arranged.Document.DocumentId, [January.Value, February.Value], CancellationToken.None);
                Assert.Equal([night.AddHours(1), night.AddHours(1)], runs.Select(r => r.StartedAt));
                Assert.All(runs, r => Assert.Equal(!turnedOn, r.GaveReason));
            }

            var next = await NightlyAsync(arranged, night.AddDays(1));
            Assert.Equal(arranged.Document.DocumentId, Assert.Single(next.Children).DocumentId);
            Assert.Equal("configuration", Assert.Single(Reasons(next.Details)).Key);

            await RunChildrenAsync(arranged, next.Children, night.AddDays(1));
            Assert.Empty((await NightlyAsync(arranged, night.AddDays(2))).Children);
        }
        finally
        {
            await SwitchHiddenAsync(arranged, on: false);
        }
    }

    /// <summary>
    /// A night of 200 documents with 12 open months. The profile of a run is a large text; it is read only where the switch has a row, and a database
    /// that never had one pays for the position with the search for that row.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F400-1")]
    public async Task A_night_without_the_switch_reads_no_profiles()
    {
        const int Documents = 200;
        var arranged = await ArrangeAsync();
        for (var month = 3; month <= 12; month++)
        {
            await arranged.Builder.AddPeriodAsync(arranged.Document, new PeriodKey((Year * 100) + month));
        }

        await AddDocumentsAsync(arranged, Documents - 1);
        await using var db = arranged.Builder.CreateContext();
        var project = arranged.Document.ProjectId;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, ModulesProfileJson)
            SELECT {project}, p.PeriodKey, d.Id, N'Current', '2060-01-01', '2060-01-01',
                   CONCAT(NCHAR(123), N'"modules":[],"sheets":"', REPLICATE(CAST(N'x' AS nvarchar(max)), 20000), N'"', NCHAR(125))
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey BETWEEN {Year * 100} AND {(Year * 100) + 12}
             WHERE d.ProjectId = {project};
            UPDATE STATISTICS calc.CalculationRun;
            """);
        var documents = await db.Documents.Where(d => d.ProjectId == project).Select(d => d.Id).ToListAsync();
        Assert.Equal(Documents, documents.Count);
        int[] months = [.. Enumerable.Range(1, 12).Select(m => (Year * 100) + m)];

        async Task<int> NightAsync()
        {
            var found = 0;
            foreach (var document in documents)
            {
                found += (await RecalculationJob.NightlyBaselinesAsync(db, project, document, months, CancellationToken.None)).Count;
            }

            return found;
        }

        await SwitchHiddenAsync(arranged, on: false);
        var (off, runs) = await PagesOf.SmallestAsync(db, NightAsync, calls: 2);
        Assert.Equal(Documents * 12, runs);
        try
        {
            await SwitchHiddenAsync(arranged, on: true);
            var (on, _) = await PagesOf.SmallestAsync(db, NightAsync, calls: 2);

            // 20,000 characters are five pages at least.
            Assert.True(on - off >= Documents * 12 * 5L, $"without the switch {off} pages, with it {on}");
            Assert.True(off <= Documents * 12 * 5L, $"without the switch {off} pages, with it {on}");
        }
        finally
        {
            await SwitchHiddenAsync(arranged, on: false);
        }
    }

    /// <summary>Remembers the position each run is told to keep.</summary>
    private sealed class PositionRunner : ICalculationRunner
    {
        public List<bool> Kept { get; } = [];

        public void KeepHiddenGivesReason(long calculationRunId, bool givesReason) => Kept.Add(givesReason);

        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }

    private static async Task SwitchHiddenAsync(Arranged arranged, bool on)
    {
        await using var db = arranged.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {HiddenOwnerRules.SettingKey}");
        if (on)
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO sys_ecr.SystemSetting ([Key], Value, ModifiedAt) VALUES ({HiddenOwnerRules.SettingKey}, N'true', SYSUTCDATETIME())");
        }
    }
}
