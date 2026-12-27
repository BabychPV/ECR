// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.TypedBeforeBinding.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A person types a number, the cell is bound to a source, and the save of the number ends after the first fold has looked for such numbers. The number
/// has no mark: nobody knew the binding when it was typed.
/// </summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <param name="ofYear">The table keeps the cell in January and the job of March writes it.</param>
    /// <param name="afterPlan">The save ends after the writer has read who holds the cell; before - after the look of the job.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "binding-look")]
    public async Task A_number_whose_save_ends_after_the_look_of_the_first_fold_stays(bool ofYear, bool afterPlan)
    {
        var stand = ofYear ? await RowOfMarchAsync(documents: 1) : await YearLayoutStandAsync(yearLayout: false, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = ofYear ? stand.Chain.ColumnDefIds[1] : stand.Month(3);
        var kept = ofYear ? 1 : 3;
        var binding = await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.Db.CellSourceBindings.Where(b => b.Id == binding.Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.CreatedAt, DateTime.UtcNow));
        stand.Db.ChangeTracker.Clear();
        await stand.PointsAsync(Local2026, 90 * 24, _ => 1m);
        var (beforePlan, planned) = (new Meanwhile(), new Meanwhile());
        await using var provider = await YearProviderAsync(s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IClock>(new TestClock(DateTime.UtcNow)));
            Interrupt<ICellPatcher>(s, nameof(ICellPatcher.ApplyIntegrationBatchAsync), beforePlan);
            Interrupt<ICellStore>(s, nameof(ICellStore.LimitLockWaitAsync), planned);
        });
        var moment = afterPlan ? planned : beforePlan;
        moment.Next = () => EnterAsync(stand, column, 5m, month: kept);

        await RunMonthAsync(provider, stand, 3);

        Assert.Equal(1, moment.Ran);
        Assert.Equal([(202600 + kept, column, 5m)], await NumbersAsync(stand));

        // The next fold marks the number as one of a person, and it stays though the source has another one again.
        await stand.PointsAsync(Local2026.AddDays(65).AddMinutes(30), 10, _ => 1m);
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202600 + kept, column, 5m)], await NumbersAsync(stand));
        var mark = await stand.Db.CellFormulaOverrides.AsNoTracking().SingleAsync(o => o.BindingId == binding.Id);
        Assert.Equal((202600 + kept, CellOverrideSourceKind.Pi), (mark.PeriodKeyValue, mark.SourceKind));
    }

    /// <summary>Control: what a person has emptied, or given back to the source, is the source's, also in the first fold of the binding.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "binding-look")]
    public async Task A_cell_a_person_does_not_hold_is_filled_by_the_first_fold(bool givenBack)
    {
        var stand = await YearLayoutStandAsync(yearLayout: false, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = stand.Month(3);
        await EnterAsync(stand, column, 5m, month: 3);
        if (givenBack)
        {
            await EnterAsync(stand, column, 700m, CellChangeOrigins.SourceRestored, month: 3);
        }
        else
        {
            await EnterAsync(stand, column, number: null, month: 3);
        }

        var binding = await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.Db.CellSourceBindings.Where(b => b.Id == binding.Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.CreatedAt, DateTime.UtcNow));
        stand.Db.ChangeTracker.Clear();
        await stand.PointsAsync(March, 31 * 24, _ => 1m);
        await using var provider = await YearProviderAsync(s => s.Replace(ServiceDescriptor.Singleton<IClock>(new TestClock(DateTime.UtcNow))));

        await RunMonthAsync(provider, stand, 3);

        Assert.Equal([(202603, column, 744m)], await NumbersAsync(stand));
    }
}
