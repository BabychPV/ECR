using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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

    /// <summary>
    /// F429: a version of the third methodology, in force from April, is published once January is ready. April has no numbers and no run yet, so the
    /// publication marks nobody, and April has to be calculated with it.
    /// </summary>
    /// <remarks>Mutation: the claim does not look for a publication between its months - April has the numbers of the version before.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F429")]
    public async Task Version_published_during_a_whole_document_press_counts_for_the_later_months()
    {
        var f = await ArrangeNextVersionAsync(fromMonth: 4);
        var progress = new AfterFirstMonth(f, PublishNextVersionSql);
        await PressWholeDocumentAsync(f, budget: 600_000, progress: progress);

        Assert.True(progress.Fired);
        var results = await CurrentResultsAsync(f);
        Assert.Equal(["30.0000000000000000", "15.0000000000000000"], ThirdOf(results, 1));
        Assert.Equal(["120.0000000000000000", "240.0000000000000000"], ThirdOf(results, 4));
    }

    /// <summary>
    /// F429: the same publication, but it comes after the claim has looked for one and before February begins (it waited for the document lock).
    /// The claim ends only after February, so February itself has to be calculated with the new version.
    /// </summary>
    /// <remarks>Mutation: the claim keeps what it read under the setup before - February has the numbers of the version before, 6 and 12.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F429")]
    public async Task Version_published_while_the_next_month_waits_counts_for_that_month()
    {
        var f = await ArrangeNextVersionAsync(fromMonth: 2);
        var setups = 0;
        using var listener = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            // The second setup read is February's; the change is committed before the server gets it.
            if (MeasuringCommands.Value && command.CommandText?.Contains("bound AS (", StringComparison.Ordinal) == true
                && Interlocked.Increment(ref setups) == 2)
            {
                using var db = f.Builder.CreateContext();
                Assert.Equal(1, db.Database.ExecuteSqlRaw(PublishNextVersionSql, ThirdBinding(f)));
            }

            return false;
        });

        var press = await PressWholeDocumentAsync(f, budget: 600_000, measure: true);

        Assert.Equal(2, press.Claims);
        Assert.True(setups >= 2, "the version was not published");
        var results = await CurrentResultsAsync(f);
        Assert.Equal(["30.0000000000000000", "15.0000000000000000"], ThirdOf(results, 1));
        Assert.Equal(["120.0000000000000000", "60.0000000000000000"], ThirdOf(results, 2).OrderBy(v => v, StringComparer.Ordinal));
    }

    /// <summary>
    /// F429: a second result of a methodology in use, in t, is connected to a column in kg once January is ready. April has to store it in kg.
    /// </summary>
    /// <remarks>Mutation: the claim keeps the units it read for January - April stores 8 and 16 t in the column in kg.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F429")]
    public async Task Column_in_another_unit_connected_during_a_whole_document_press_gets_its_unit_in_the_later_months()
    {
        var f = await ArrangeYearAsync(4);
        var first = await AddCalculatedColumnAsync(f, $"UA_{f.Tag}", ordinal: 71);
        var second = await AddCalculatedColumnAsync(f, $"UB_{f.Tag}", ordinal: 72);
        await SetColumnUnitAsync(f, second, "kg");
        var (methodologyId, versionId) = await PublishScriptAsync(
            f, "UC", $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\noutput UA: kg = row.{f.C2};\noutput UB: t = row.{f.C2} * 2;", [("UA", first)]);
        int kilograms;
        await using (var db = f.Builder.CreateContext())
        {
            kilograms = await db.Units.Where(u => u.Code == "kg").Select(u => u.Id).SingleAsync();
            var output = new MethodologyOutput(versionId, EcrCode.Create("UB"), await db.Units.Where(u => u.Code == "t").Select(u => u.Id).SingleAsync(), 2);
            output.SetPerSubstance(false);
            db.MethodologyOutputs.Add(output);
            db.CalculationBindings.Add(new CalculationBinding(f.Document.TableDefId, second, methodologyId, "UB", "{}"));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE ColumnDefId = {second}");
        }

        var results = await PressWithChangeAsync(f, "UPDATE cfg.CalculationBinding SET IsActive = 1 WHERE TableDefId = @table AND OutputCode = N'UB';");

        var april = results[(PressYear * 100) + 4].Where(l => l.StartsWith("UB|", StringComparison.Ordinal))
            .Select(l => l.Split('|')).Select(p => (decimal.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture), int.Parse(p[3], System.Globalization.CultureInfo.InvariantCulture)))
            .Order();
        Assert.Equal([(8000m, kilograms), (16000m, kilograms)], april);
    }

    private const string PublishNextVersionSql = """
        UPDATE v SET Status = 1 FROM calc.MethodologyVersion AS v
          JOIN cfg.CalculationBinding AS b ON b.MethodologyId = v.MethodologyId AND b.TableDefId = @table AND b.OutputCode = @output
         WHERE v.Status = 0;
        """;

    /// <summary>Four months, and a version of the third methodology in force from the month given that is not published yet.</summary>
    private async Task<Fixture> ArrangeNextVersionAsync(int fromMonth)
    {
        var f = await ArrangeYearAsync(4);
        await using (var db = f.Builder.CreateContext())
        {
            var methodology = await db.CalculationBindings
                .Where(b => b.TableDefId == f.Document.TableDefId && b.OutputCode == "V3").Select(b => b.MethodologyId).SingleAsync();
            var text = $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\noutput V3: kg = row.{f.C2} * 30;";
            var next = new MethodologyVersion(methodology, "2.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
            next.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
            next.SetScript(text, Ecr.Scripting.ScriptCompiler.Hash(text));
            next.Publish(2, "test", new DateOnly(PressYear, fromMonth, 1), testsPassed: true, Now);
            db.MethodologyVersions.Add(next);
            await db.SaveChangesAsync();
            db.MethodologyOutputs.Add(new MethodologyOutput(next.Id, EcrCode.Create("V3"), f.UnitId, 1));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE calc.MethodologyVersion SET Status = 0 WHERE Id = {next.Id}");
        }

        return f;
    }

    private static IEnumerable<string> ThirdOf(SortedDictionary<int, List<string>> results, int month)
        => results[(PressYear * 100) + month].Where(l => l.StartsWith("V3|", StringComparison.Ordinal)).Select(l => l.Split('|')[2]);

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
