// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.Settled.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class MaterializeCellBindingTests
{
    /// <summary>
    /// The answer of a reading is folded once. A binding that was added since then is not in that answer and is folded; so is a newer reading.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-refresh-button-and-hold")]
    public async Task Refresh_folds_again_only_for_a_new_binding_or_a_newer_reading()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        using var marks = new SourceFoldMarks();
        var readAt = AfterAll.AddMinutes(-1);

        Assert.Equal(1, await FoldsAsync(stand, marks, readAt));
        Assert.Equal(0, await FoldsAsync(stand, marks, readAt));

        await stand.BindAsync(2, AggregationKind.Avg, CellWindowSpec.CalendarMonth);
        Assert.Equal(1, await FoldsAsync(stand, marks, readAt));
        Assert.Equal(0, await FoldsAsync(stand, marks, readAt));

        Assert.Equal(1, await FoldsAsync(stand, marks, AfterAll.AddMinutes(1)));
    }

    /// <summary>A value that cannot be converted is told at every press as at the first one, without a new fold.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-refresh-button-and-hold")]
    public async Task Refresh_fails_the_same_way_without_a_new_fold()
    {
        var stand = await MonthlyStandAsync(PeriodState.Open);
        await using var cleanup = stand;
        var binding = await stand.BindAsync(1, AggregationKind.Avg, CellWindowSpec.CalendarMonth);
        var units = await stand.Db.Units.AsNoTracking().Where(u => u.Code == "Sm3" || u.Code == "m3").ToDictionaryAsync(u => u.Code, u => u.Id);
        var map = await stand.Db.EntityFieldMaps.SingleAsync(m => m.Id == binding.EntityFieldMapId);
        map.SetUnits(units["Sm3"], units["m3"]);
        await stand.Db.SaveChangesAsync();
        await stand.PointsAsync(Local2026, 24, _ => 1m);
        using var marks = new SourceFoldMarks();

        var first = await Assert.ThrowsAsync<BusinessRuleException>(() => FoldsAsync(stand, marks, AfterAll.AddMinutes(-1)));
        var mark = Assert.Single(marks.Find(new SourceFoldMarks.Key(
            stand.EntityId, stand.Chain.ProjectId, stand.Chain.TableDefId, stand.Chain.PeriodKey.Value))!.Failures);
        await stand.Db.RawDataPoints.Where(p => p.SourceEntityId == stand.EntityId).ExecuteDeleteAsync();
        var second = await Assert.ThrowsAsync<BusinessRuleException>(() => FoldsAsync(stand, marks, AfterAll.AddMinutes(-1)));

        Assert.Equal("ECR-UOM-0422", first.ErrorCode);
        Assert.Equal((first.ErrorCode, first.Message), (second.ErrorCode, second.Message));
        Assert.Contains(mark, first.Message, StringComparison.Ordinal);
    }

    /// <summary>The marks do not grow with the tables and months of an installation.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Marks_are_bounded_in_number_and_age()
    {
        using var marks = new SourceFoldMarks();
        for (var i = 0; i < SourceFoldMarks.Most + 100; i++)
        {
            marks.Set(new SourceFoldMarks.Key(i, 1, 1, 202601), MarkOf(AfterAll.AddSeconds(i)));
        }

        Assert.Equal(SourceFoldMarks.Most, marks.Count);
        Assert.Null(marks.Find(new SourceFoldMarks.Key(0, 1, 1, 202601)));

        marks.Set(new SourceFoldMarks.Key(1, 2, 1, 202601), MarkOf(AfterAll.AddDays(1)));
        Assert.Equal(1, marks.Count);

        static SourceFoldMarks.Mark MarkOf(DateTime at) => new(at, "", new HashSet<long>(), new Dictionary<long, HashSet<(string, int)>>(), []);
    }

    /// <summary>One press: the write of a refresh for a reading that ended at <paramref name="readAt"/>; returns how many times it folded.</summary>
    private async Task<int> FoldsAsync(Stand stand, SourceFoldMarks marks, DateTime readAt)
    {
        var folds = new FoldCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(folds).Options);
        var job = new MaterializeCollectedDataJob(
            db, RecordingPatcher(), Substitute.For<ICoverageJournal>(), new IntegrationActor(db, new JobActorScope()),
            clock: new TestClock(AfterAll), marks: marks);
        await job.WriteAsync(
            new MaterializeTask(
                stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31)) { SettledSince = readAt },
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
        return folds.Count;
    }

    private sealed class FoldCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count += command.CommandText.Contains("MERGE ext.CellSourceValue", StringComparison.Ordinal) ? 1 : 0;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
