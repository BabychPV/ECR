// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.GoneInOneMonth.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <content>F88: whether numbers go with the switch is asked together with the present run of the month, not in a command of its own.</content>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>
    /// The present run of March has a number of a methodology that nothing works out any more (an approved sheet had held it). The next
    /// recalculation of March alone names its column as changed; the one before and the one after change nothing.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    [Trait("AC", "AC-D")]
    public async Task A_number_that_goes_with_a_recalculation_of_one_month_is_a_change_of_its_column()
    {
        var (builder, document) = await ArrangeAsync();
        var column = await ColumnAsync(document.TableDefId, CellDataType.Calculated, month: null);
        int version;
        await using (var db = Sql.CreateContext())
        {
            var methodology = new Methodology(
                EcrCode.Create($"GONE_{Guid.NewGuid().ToString("N")[..8]}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var ofIt = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Baseline);
            db.MethodologyVersions.Add(ofIt);
            db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, column, methodology.Id, "old", "{}"));
            await db.SaveChangesAsync();
            version = ofIt.Id;
        }

        await ExecAsync(
            "UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE ColumnDefId = CAST(@id AS int);",
            column.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var first = await MarchAloneAsync(builder, document, Press);
        var second = await MarchAloneAsync(builder, document, Press.AddMinutes(10));
        Assert.Empty(second.History.ChangedAfter(first.Id)!);

        await using (var db = Sql.CreateContext())
        {
            var instance = await db.TableInstances
                .Where(i => i.DocumentId == document.DocumentId && i.PeriodKeyValue == 202603 && i.TableDefId == document.TableDefId)
                .Select(i => i.Id)
                .SingleAsync();
            await new CalculationResultStore(db, new TestClock(Press)).WriteResultsAsync(
                second.Id,
                [
                    new CalculationOutput(
                        document.DocumentId, "R-9", [new CalculationOutputValue(version, null, "old", 5m, _unitId)], [], TableInstanceId: instance),
                ],
                CancellationToken.None);
            await db.SaveChangesAsync();
        }

        var third = await MarchAloneAsync(builder, document, Press.AddMinutes(20));
        Assert.Equal(column, Assert.Single(third.History.ChangedAfter(second.Id)!));
        var fourth = await MarchAloneAsync(builder, document, Press.AddMinutes(30));
        Assert.Empty(fourth.History.ChangedAfter(third.Id)!);
    }

    /// <summary>A job of March alone, as Quartz runs it for a cascade: not a step of a chain.</summary>
    private async Task<(long Id, MonthNumbersHistory History)> MarchAloneAsync(TestDocumentBuilder builder, TestDocument document, DateTime at)
    {
        await using (var db = builder.CreateContext())
        {
            await NewJob(builder, db, at, scheduler: null, lease: null, queue: null)
                .ExecuteAsync(new { document.DocumentId, PeriodKey = 202603 }, new Progress(null), CancellationToken.None);
        }

        await using var check = Sql.CreateContext();
        var run = await check.CalculationRuns.AsNoTracking()
            .SingleAsync(r => r.DocumentId == document.DocumentId && r.PeriodKey == 202603 && r.Status == CalculationRun.CurrentStatus);
        return (run.Id, Assert.IsType<MonthNumbersHistory>(MonthNumbersHistory.Read(run.ModulesProfileJson)));
    }
}
