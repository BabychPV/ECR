using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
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
        var progress = new AfterFirstMonth(f);

        var press = await PressWholeDocumentAsync(f, budget: 600_000, progress: progress);

        Assert.Equal(1, press.Claims);
        Assert.True(progress.Fired);
        var results = await CurrentResultsAsync(f);
        Assert.Contains(results[(PressYear * 100) + 1], line => line.StartsWith("V3|", StringComparison.Ordinal));
        Assert.Contains(results[(PressYear * 100) + 4], line => line.StartsWith("V2|", StringComparison.Ordinal));
        Assert.DoesNotContain(results[(PressYear * 100) + 4], line => line.StartsWith("V3|", StringComparison.Ordinal));
    }

    /// <summary>Switches the third binding off at the first report after January has its present run.</summary>
    private sealed class AfterFirstMonth(Fixture f) : IJobProgress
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

            var binding = await db.CalculationBindings.SingleAsync(b => b.TableDefId == f.Document.TableDefId && b.OutputCode == "V3", ct);
            binding.Update(binding.MatchJson, isActive: false);
            await db.SaveChangesAsync(ct);
            Fired = true;
        }
    }
}
