using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The two readings of <see cref="FullCalculation"/> over the same runs, and the LINQ form of the lenient one.</summary>
/// <remarks>Mutation proof: swap two fallbacks of a reading, or give <c>Moments</c> its own expression - a line differs, red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-registry-use-complete")]
public sealed class FullCalculationReadingsTests(SqlServerFixture sql)
{
    private static readonly DateTime Start = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Carried = Start.AddDays(-3);

    /// <summary>Strict: unknown is NULL. Lenient: always a moment, and the same one in SQL and in LINQ.</summary>
    [Fact]
    public async Task Strict_and_lenient_readings_of_the_same_runs()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        // Months without data of the document: a run has no foreign key to them.
        await AddRunAsync(builder, document, 209901, ModuleProfile.DocumentInputsScope, carried: false);
        await AddRunAsync(builder, document, 209902, ModuleProfile.SheetInputsScope(1), carried: true);
        await AddRunAsync(builder, document, 209903, scope: null, carried: false);
        await AddRunAsync(builder, document, 209904, scope: null, carried: true);

        // A document run that left approved sheets out recorded the scope of the document, but it is not full: the mark must not be missed.
        await AddRunAsync(builder, document, 209905, ModuleProfile.DocumentInputsScope, carried: true);

        await AssertReadingsAsync(builder, document,
        [
            new(209901, Start, Start),
            new(209902, null, Carried),
            new(209903, null, Start),
            new(209904, null, Carried),
            new(209905, Start, Carried),
        ]);
    }

    /// <summary>
    /// The column answers first in both readings. A partial run inherits the known moment or, if it is unknown, the assumed one; if the
    /// previous run carried older results over, the older moment wins.
    /// </summary>
    [Fact]
    public async Task Column_answers_first_and_a_partial_run_inherits_it()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var later = Start.AddDays(1);
        var full = await AddRunAsync(builder, document, 209901, scope: null, carried: false);
        var partial = await AddRunAsync(builder, document, 209902, ModuleProfile.DocumentInputsScope, carried: true, later);
        var chained = await AddRunAsync(builder, document, 209903, ModuleProfile.SheetInputsScope(1), carried: false, later);
        var byScope = await AddRunAsync(builder, document, 209904, ModuleProfile.DocumentInputsScope, carried: true);
        var ofScope = await AddRunAsync(builder, document, 209905, ModuleProfile.SheetInputsScope(1), carried: false, later);
        var unknown = await AddRunAsync(builder, document, 209906, scope: null, carried: true);
        var ofUnknown = await AddRunAsync(builder, document, 209907, ModuleProfile.SheetInputsScope(1), carried: false, later);
        var first = await AddRunAsync(builder, document, 209908, ModuleProfile.SheetInputsScope(1), carried: false);

        await using (var db = builder.CreateContext())
        {
            await PartialRunInheritance.ApplyAsync(db, full, null, partial: false, null, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, partial, full, partial: true, 7, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, chained, partial, partial: true, null, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, ofScope, byScope, partial: true, null, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, ofUnknown, unknown, partial: true, null, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, first, null, partial: true, 7, CancellationToken.None);
        }

        await AssertReadingsAsync(builder, document,
        [
            new(209901, Start, Start),
            new(209902, Start, Start),
            new(209903, Carried, Carried),
            new(209904, Start, Carried),
            new(209905, Carried, Carried),
            new(209906, null, Carried),
            new(209907, Carried, Carried),
            new(209908, null, Start),
        ]);
    }

    private static async Task AssertReadingsAsync(TestDocumentBuilder builder, TestDocument document, Reading[] expected)
    {
        await using var db = builder.CreateContext();
        var fromSql = await db.Database
            .SqlQuery<Reading>(FormattableStringFactory.Create(
                $$"""
                SELECT r.PeriodKey AS PeriodKey, {{FullCalculation.Since("r")}} AS Strict, {{FullCalculation.SinceOrAssumed("r")}} AS Lenient
                  FROM calc.CalculationRun AS r
                 WHERE r.DocumentId = {0} AND r.PeriodKey >= 209901
                """,
                document.DocumentId))
            .OrderBy(r => r.PeriodKey)
            .ToListAsync();
        var fromLinq = await FullCalculation.Moments(db)
            .Where(r => r.DocumentId == document.DocumentId && r.PeriodKey >= 209901)
            .OrderBy(r => r.PeriodKey)
            .Select(r => new { r.PeriodKey, r.Since })
            .ToListAsync();

        Assert.Equal(expected, fromSql);
        Assert.Equal(expected.Select(r => ((int?)r.PeriodKey, r.Lenient)), fromLinq.Select(r => (r.PeriodKey, r.Since)));
    }

    private static async Task<long> AddRunAsync(
        TestDocumentBuilder builder, TestDocument document, int period, string? scope, bool carried, DateTime? at = null)
    {
        await using var db = builder.CreateContext();
        var run = new CalculationRun(document.ProjectId, period, null, at ?? Start, document.DocumentId);
        run.Complete("Succeeded", at ?? Start, scope is null ? null : $$"""{"modules":[],"inputsScope":"{{scope}}"}""", null);
        run.MakeCurrent();
        if (carried)
        {
            run.LimitInputsAsOf(Carried);
        }

        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private sealed record Reading(int PeriodKey, DateTime? Strict, DateTime Lenient);
}
