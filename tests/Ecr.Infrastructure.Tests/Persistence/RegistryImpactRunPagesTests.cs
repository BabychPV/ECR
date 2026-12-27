// tests/Ecr.Infrastructure.Tests/Persistence/RegistryImpactRunPagesTests.cs
using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Which months a registry read by a formula of a template touches: the price goes with the months that read it, not with all runs ever made.
/// The run of a month was looked for among all runs, once for each month (39,600 runs and 600 months: 455,465 pages, 12 s of CPU).
/// </summary>
/// <remarks>
/// Mutation proof: take the hint off <c>FullCalculation.Moments</c>, with the status as text or as a parameter - red with the wrong estimate:
/// a table taken for one row is read whole for each month.
/// </remarks>
[Collection("SqlServer")]
public sealed class RegistryImpactRunPagesTests(ITestOutputHelper output)
{
    private const int Documents = 60;
    private const int OldRuns = 20_000;
    private static readonly DateTime Now = new(2026, 9, 29, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-registry-impact-runs")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_price_goes_with_the_months_that_read_and_not_with_all_runs(bool wrongEstimate, bool changedAfterTheRuns)
    {
        // A database of its own, because the statistics are set by hand.
        var own = SqlServerFixture.WithOwnDatabase("_impactruns");
        await own.InitializeAsync();
        try
        {
            var registry = await ArrangeAsync(own, changedAfterTheRuns ? Now.AddHours(1) : Now.AddHours(-1));
            await using var db = own.CreateContext();
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync(wrongEstimate
                ? "UPDATE STATISTICS calc.CalculationRun WITH ROWCOUNT = 1, PAGECOUNT = 1; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;"
                : "UPDATE STATISTICS calc.CalculationRun WITH FULLSCAN; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");

            // The lowest of a few: the first ones also pay for the plans.
            var pages = long.MaxValue;
            for (var i = 0; i < 4; i++)
            {
                var start = await PagesAsync(db);
                var rows = await new RegistryImpactStore(db).ListImpactedAsync(registry, null, 1_000, CancellationToken.None);
                pages = Math.Min(pages, await PagesAsync(db) - start);
                Assert.Equal(Documents, rows.Count);
            }

            // A month: its run and its row, and the run of the whole project, 3 pages each; twice that for the rest and for what the run recorded.
            var numbers = $"{pages} pages for {Documents} months beside {OldRuns} old runs";
            output.WriteLine(numbers);
            Assert.True(pages <= 500 + (30 * Documents), numbers);
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    private static async Task<long> PagesAsync(EcrDbContext db)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>Documents of one project, each with a table that reads the registry, a current run of another sheet and many old runs.</summary>
    private static async Task<int> ArrangeAsync(SqlServerFixture own, DateTime changedAt)
    {
        var builder = new TestDocumentBuilder(own.ConnectionString);
        var chain = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        var month = chain.PeriodKey.Value;
        (await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == month)).TransitionTo(PeriodState.Open, Now);

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(
            EcrCode.Create($"RP{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Registry" }), isTemporal: false);
        registry.MarkDataChanged(changedAt);
        db.RegistryDefs.Add(registry);
        var formula = new FormulaDef(chain.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(chain.ColumnDefIds[0]);
        db.FormulaDefs.Add(formula);
        var documents = Enumerable.Range(1, Documents).Select(i => new Document(chain.ProjectId, $"RP{tag}-{i}", 1, Now)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, fieldPath: null));

        var instance = await new BulkCellLoader(own.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", Documents, CancellationToken.None);
        foreach (var document in documents)
        {
            db.TableInstances.Add(new TableInstance(chain.PeriodKey, instance++, document.Id, chain.TableDefId, Now));
            var run = new CalculationRun(chain.ProjectId, month, null, Now, document.Id);

            // One sheet was calculated, not the one that reads the registry; the whole month last before the change.
            run.Complete("Succeeded", Now, $$"""{"inputsScope":"sheet:{{chain.SheetDefId + 1}}"}""", null);
            run.LimitInputsAsOf(Now.AddDays(-1));
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
        }

        // The document of the builder reads the registry too. Its full run after every change keeps it out of the list.
        var full = new CalculationRun(chain.ProjectId, month, null, Now.AddDays(1), chain.DocumentId);
        full.Complete("Succeeded", Now.AddDays(1), """{"inputsScope":"doc"}""", null);
        full.MakeCurrent();
        db.CalculationRuns.Add(full);
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT TOP ({OldRuns}) {chain.ProjectId}, {month}, d.Id, {CalculationRun.SupersededStatus}, {Now.AddDays(-2)}, {Now.AddDays(-2)}
              FROM doc.Document AS d CROSS JOIN sys.all_columns AS c
             WHERE d.ProjectId = {chain.ProjectId}
             ORDER BY c.object_id, c.column_id;
            """);
        return registry.Id;
    }
}
