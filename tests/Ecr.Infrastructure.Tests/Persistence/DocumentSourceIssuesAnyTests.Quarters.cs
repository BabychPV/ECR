// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Quarters.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F231: an approved quarter that reads another document. The period 209903 is the third quarter here: July-September.
/// </summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    private const int ThirdQuarter = March;

    private static readonly int[] JulyToSeptember = [7, 8, 9];

    /// <summary>Keys under which the quarters of a source were recorded before F231: the first months of the quarters.</summary>
    private static readonly int[] OldQuarterNumbers = [1, 4, 7, 10];

    /// <summary>The approved quarter is marked after a change of the same quarter of the source, and of no other quarter.</summary>
    [Theory]
    [Trait("Finding", "F231")]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task An_approved_quarter_is_marked_only_for_a_change_of_its_own_quarter(int changedQuarter, bool marked)
    {
        var w = await ArrangeQuartersAsync();

        await ChangeInAsync(w, (March / 100 * 100) + changedQuarter);

        int[] expected = marked ? JulyToSeptember : [];
        Assert.Equal(expected, await MarkedMonthsAsync(w));
    }

    /// <summary>The recorded state of its own quarter decides too: the journal has nothing about it.</summary>
    [Fact]
    [Trait("Finding", "F231")]
    public async Task An_approved_quarter_is_marked_when_the_recorded_state_of_its_quarter_was_another_one()
    {
        var w = await ArrangeQuartersAsync();
        await RecordAsync(w, (prefix, state) => Enumerable.Range(1, 4)
            .ToDictionary(n => $"{prefix}{(March / 100 * 100) + n}", n => n == 3 ? "7:7|F2:0::" : state));

        Assert.Equal(JulyToSeptember, await MarkedMonthsAsync(w));
    }

    /// <summary>
    /// A run from before the update recorded the quarters of the source as 01, 04, 07 and 10. The approved quarter gets no mark because of
    /// that; a real change of its quarter still marks it.
    /// </summary>
    [Fact]
    [Trait("Finding", "F231")]
    public async Task An_approved_quarter_recorded_before_the_update_gets_no_mark_by_itself()
    {
        var w = await ArrangeQuartersAsync();
        await RecordAsync(w, (prefix, state) => OldQuarterNumbers.ToDictionary(n => $"{prefix}{(March / 100 * 100) + n}", _ => state));

        Assert.Empty(await MarkedMonthsAsync(w));

        await ChangeInAsync(w, ThirdQuarter);
        Assert.Equal(JulyToSeptember, await MarkedMonthsAsync(w));
    }

    private async Task<AnyWorld> ArrangeQuartersAsync()
    {
        var w = await ArrangeAsync();
        await using (var db = sql.CreateContext())
        {
            await db.Projects.Where(p => p.Id == w.World.Land.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly));
        }

        await ApproveLandAsync(w);
        return w;
    }

    private async Task<int[]> MarkedMonthsAsync(AnyWorld w)
    {
        var issues = await ListAsync(w.World.Land.DocumentId);
        Assert.All(issues, i => Assert.Equal((ISourceIssueReader.SourceChangedAfterApproval, ThirdQuarter), (i.Kind, i.PeriodKey)));
        return [.. issues.Select(i => i.MonthNumber).Order()];
    }

    private async Task ChangeInAsync(AnyWorld w, int periodKey)
    {
        await using var db = sql.CreateContext();
        await new AuditWriter(db).WriteCellChangesAsync(
            [
                new CellChangeRecord(
                    Approved.AddHours(2), new CellAddress(new PeriodKey(periodKey), 1, w.BoundColumnId), w.World.Source.DocumentId, "R1", "1", "2",
                    5, "UserEdit", false, null),
            ],
            CancellationToken.None);
    }

    /// <summary>Writes the recorded state of the consumer's run anew.</summary>
    /// <param name="w">World.</param>
    /// <param name="states">From the prefix of the source and the state of an untouched quarter to the record.</param>
    private async Task RecordAsync(AnyWorld w, Func<string, string, Dictionary<string, string>> states)
    {
        await using var db = sql.CreateContext();
        var run = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == w.World.Land.DocumentId && r.PeriodKey == ThirdQuarter && r.Status == CalculationRun.CurrentStatus)
            .Select(r => new { r.Id, r.SourceStateJson })
            .SingleAsync();
        var first = JsonSerializer.Deserialize<Dictionary<string, string>>(run.SourceStateJson!)!
            .Single(s => s.Key.EndsWith($":{(March / 100 * 100) + 1}", StringComparison.Ordinal));
        var json = JsonSerializer.Serialize(states(first.Key[..^6], first.Value));
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET SourceStateJson = {json} WHERE Id = {run.Id}");
    }
}
