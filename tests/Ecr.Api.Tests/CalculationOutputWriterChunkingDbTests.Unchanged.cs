using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>H20: which rows count as the same as those of the present run, by the store itself.</summary>
public sealed partial class CalculationOutputWriterChunkingDbTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    [InlineData("nothing", true)]
    [InlineData("trailing zeros", true)]
    [InlineData("beyond the stored digits", true)]
    [InlineData("end of a long text", true)]
    [InlineData("value", false)]
    [InlineData("last stored digit", false)]
    [InlineData("output", false)]
    [InlineData("row", false)]
    [InlineData("kind", false)]
    [InlineData("input value", false)]
    [InlineData("input text", false)]
    [InlineData("input unit", false)]
    [InlineData("one more value", false)]
    public async Task Only_a_row_that_is_stored_the_same_is_kept(string change, bool kept)
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f)]);

        Assert.Equal(kept, await KeepAsync(f, present, next, [Changed(Row(f), change)], CalculationResultStore.DefaultMaxComparedRows));
    }

    /// <summary>Two results and two inputs: a limit of four compares them, a limit of three does not.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    [InlineData(4, true)]
    [InlineData(3, false)]
    [InlineData(1, false)]
    public async Task A_month_with_more_rows_than_are_compared_is_written(int limit, bool kept)
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f)]);

        Assert.Equal(kept, await KeepAsync(f, present, next, [Row(f)], limit));
    }

    /// <summary>The same row twice in the present run answers for two rows and not for a third.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    public async Task A_row_of_the_present_run_answers_once()
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f), Row(f)]);

        using (CalculationJobCache.Begin())
        {
            await using var db = f.Builder.CreateContext();
            var store = new CalculationResultStore(db, new TestClock(Now));
            await store.CompareWithPresentAsync(next, present, CancellationToken.None);

            Assert.False(await store.KeepUnchangedAsync(next, [Row(f), Row(f), Row(f)], TraceLevel.Full, CancellationToken.None));
            Assert.True(await store.KeepUnchangedAsync(next, [Row(f), Row(f)], TraceLevel.Full, CancellationToken.None));
            Assert.False(await store.KeepUnchangedAsync(next, [Row(f)], TraceLevel.Full, CancellationToken.None));
        }
    }

    private static async Task<bool> KeepAsync(Fixture f, long present, long next, List<CalculationOutput> outputs, int limit)
    {
        using var job = CalculationJobCache.Begin();
        await using var db = f.Builder.CreateContext();
        var store = new CalculationResultStore(db, new TestClock(Now)) { MaxComparedRows = limit };
        await store.CompareWithPresentAsync(next, present, CancellationToken.None);
        return await store.KeepUnchangedAsync(next, outputs, TraceLevel.Full, CancellationToken.None);
    }

    /// <summary>A present run of the document with these rows, and the run that is calculated next.</summary>
    private static async Task<(long Present, long Next)> PresentAndNextAsync(Fixture f, List<CalculationOutput> outputs)
    {
        await using var db = f.Builder.CreateContext();
        var present = new CalculationRun(f.ProjectId, f.PeriodKey, triggeredByUserId: null, Now, documentId: f.DocumentId);
        db.CalculationRuns.Add(present);
        await db.SaveChangesAsync();

        var store = new CalculationResultStore(db, new TestClock(Now));
        await store.WriteResultsAsync(present.Id, outputs, CancellationToken.None);
        await store.WriteTraceAsync(present.Id, outputs, TraceLevel.Full, CancellationToken.None);
        present.Complete(CalculationRun.CurrentStatus, Now, profileJson: "{}", errorMessage: null);
        var next = new CalculationRun(f.ProjectId, f.PeriodKey, triggeredByUserId: null, Now.AddMinutes(1), documentId: f.DocumentId);
        db.CalculationRuns.Add(next);
        await db.SaveChangesAsync();
        return (present.Id, next.Id);
    }

    private static CalculationOutput Row(Fixture f)
        => new(
            f.DocumentId,
            "R001",
            [
                new CalculationOutputValue(f.VersionId, null, "A", 1.5m, f.UnitId),
                new CalculationOutputValue(f.VersionId, null, "B", 0.1234567890123456m, f.UnitId),
            ],
            [],
            [
                new CalculationArgument("X", 3m, null, f.UnitId),
                new CalculationArgument("T", null, new string('t', 401), null),
            ]);

    private static CalculationOutput Changed(CalculationOutput row, string change)
    {
        var (a, b, x, t) = (row.Values[0], row.Values[1], row.Inputs![0], row.Inputs[1]);
        return change switch
        {
            "nothing" => row,
            "trailing zeros" => row with { Values = [a with { Value = 1.500m }, b], Inputs = [x with { Value = 3.00m }, t] },
            "beyond the stored digits" => row with { Values = [a, b with { Value = 0.12345678901234564m }] },
            "end of a long text" => row with { Inputs = [x, t with { ValueString = new string('t', 400) + "z" }] },
            "value" => row with { Values = [a with { Value = 2m }, b] },
            "last stored digit" => row with { Values = [a, b with { Value = 0.1234567890123457m }] },
            "output" => row with { Values = [a with { OutputCode = "C" }, b] },
            "row" => row with { SourceRowKey = "R002" },
            "kind" => row with { Values = [a with { Kind = CalculationResultKind.Intermediate }, b] },
            "input value" => row with { Inputs = [x with { Value = 4m }, t] },
            "input text" => row with { Inputs = [x, t with { ValueString = "z" }] },
            "input unit" => row with { Inputs = [x with { UnitId = null }, t] },
            "one more value" => row with { Values = [a, b, a with { OutputCode = "D" }] },
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };
    }
}
