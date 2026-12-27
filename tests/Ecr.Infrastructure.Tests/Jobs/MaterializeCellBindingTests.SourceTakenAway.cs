// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.SourceTakenAway.cs
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence.Deletion;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Point 61: what stays of a number of a source when its binding or the source itself is taken away.</summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>The last number stays, also when the job comes again for new points: nothing fills the cell any more and nothing empties it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task The_last_number_stays_when_its_binding_or_source_is_taken_away(bool source)
    {
        var stand = await YearLayoutStandAsync(yearLayout: false, documents: 1, months: 1, TableLayoutKind.PerPeriodInstance);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var binding = await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 1);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        if (source)
        {
            var store = new SourceDeletionStore(stand.Db);
            var scope = await store.ResolveScopeAsync(SourceDeletionKind.SourceEntity, stand.EntityId, CancellationToken.None);
            await using var transaction = await stand.Db.Database.BeginTransactionAsync();
            var at = DateTime.UtcNow;
            await store.SoftDeleteAsync(
                scope!, new SourceSoftDelete(1, "test", new string('a', 64), "{}", at, at.AddDays(30)), CancellationToken.None);
            await transaction.CommitAsync();
        }
        else
        {
            await stand.Db.CellSourceBindings.Where(b => b.Id == binding.Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.IsActive, false));
        }

        stand.Db.ChangeTracker.Clear();
        await stand.PointsAsync(Local2026.AddMinutes(30), 10, _ => 1m);
        await using var later = await YearProviderAsync();
        await RunMonthAsync(later, stand, 1);

        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));
    }
}
