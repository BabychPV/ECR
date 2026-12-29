using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ScriptMethodologyRunSqlTests
{
    /// <summary>
    /// The first press of a document calculates four months in one job. A binding is switched off once January is ready: April has no run yet, so the
    /// change marks nobody, and April has to be calculated without it.
    /// </summary>
    /// <remarks>Mutation: share the bindings of the first month for the whole job - April has results of the binding and looks current.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G09")]
    public async Task Binding_switched_off_during_a_whole_document_press_counts_for_the_later_months()
    {
        var f = await ArrangeYearAsync(4);
        AssertThirdOnlyInJanuary(await PressWithChangeAsync(
            f, "UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE TableDefId = @table AND OutputCode = @output;"));
    }

    /// <summary>
    /// The same change together with two others: the ids of the bindings switched on have the same sum of squares as the id of the one switched off.
    /// </summary>
    /// <remarks>Mutation: compare a sum over the ids instead of the bindings - April has results of the binding.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G09")]
    public async Task Bindings_changed_with_an_equal_sum_of_squared_ids_count_for_the_later_months()
    {
        var f = await ArrangeYearAsync(4);
        await using (var db = f.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync(SquareSumBindings.ArrangeSql.Replace("{}", "{{}}", StringComparison.Ordinal), ThirdBinding(f), CancellationToken.None);
        }

        AssertThirdOnlyInJanuary(await PressWithChangeAsync(f, SquareSumBindings.SwitchSql));
    }

    private static SqlParameter[] ThirdBinding(Fixture f) => [new("@table", f.Document.TableDefId), new("@output", "V3")];

    /// <summary>Presses the year; the change comes once January is ready.</summary>
    private async Task<SortedDictionary<int, List<string>>> PressWithChangeAsync(Fixture f, string change)
    {
        var progress = new AfterFirstMonth(f, change);

        var press = await PressWholeDocumentAsync(f, budget: 600_000, progress: progress);

        Assert.Equal(1, press.Claims);
        Assert.True(progress.Fired);
        return await CurrentResultsAsync(f);
    }

    /// <summary>January has the results of the third binding, April only of the others.</summary>
    private static void AssertThirdOnlyInJanuary(SortedDictionary<int, List<string>> results)
    {
        Assert.Contains(results[(PressYear * 100) + 1], line => line.StartsWith("V3|", StringComparison.Ordinal));
        Assert.Contains(results[(PressYear * 100) + 4], line => line.StartsWith("V2|", StringComparison.Ordinal));
        Assert.DoesNotContain(results[(PressYear * 100) + 4], line => line.StartsWith("V3|", StringComparison.Ordinal));
    }

    /// <summary>Makes the change at the first report after January has its present run.</summary>
    private sealed class AfterFirstMonth(Fixture f, string change) : IJobProgress
    {
        public bool Fired { get; private set; }

        public async Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            if (Fired)
            {
                return;
            }

            await using var db = f.Builder.CreateContext();
            var january = (PressYear * 100) + 1;
            if (!await db.CalculationRuns.AnyAsync(
                    r => r.DocumentId == f.Document.DocumentId && r.PeriodKey == january && r.Status == CalculationRun.CurrentStatus, ct))
            {
                return;
            }

            Assert.InRange(await db.Database.ExecuteSqlRawAsync(change, ThirdBinding(f), ct), 1, 3);
            Fired = true;
        }
    }
}
