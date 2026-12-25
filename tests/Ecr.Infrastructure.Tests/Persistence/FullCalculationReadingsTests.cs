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
            await PartialRunInheritance.ApplyAsync(db, full, null, partial: false, null, null, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, partial, full, partial: true, 7, null, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, chained, partial, partial: true, null, null, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, ofScope, byScope, partial: true, null, null, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, ofUnknown, unknown, partial: true, null, null, CancellationToken.None);
            await PartialRunInheritance.ApplyAsync(db, first, null, partial: true, 7, null, CancellationToken.None);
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

    /// <summary>
    /// The bound of the cell log, the state of the sources and the moment of the full calculation are written by one command; a value the
    /// caller does not know leaves what the run already has.
    /// </summary>
    /// <remarks>Mutation proof: split the statement, or take <c>COALESCE</c> off a column - red.</remarks>
    [Fact]
    public async Task Partial_run_gets_all_inherited_values_in_one_command()
    {
        const string State = """{"1:209901":"a"}""";
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var full = await AddRunAsync(builder, document, 209901, scope: null, carried: false);
        var partial = await AddRunAsync(builder, document, 209902, ModuleProfile.SheetInputsScope(1), carried: false, Start.AddDays(1));
        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);

        await PartialRunInheritance.ApplyAsync(db, partial, full, partial: true, 7, State, CancellationToken.None);

        Assert.Equal(1, counter.Tally.Snapshot().Total);
        await AssertInheritedAsync();

        await PartialRunInheritance.ApplyAsync(db, partial, full, partial: true, null, null, CancellationToken.None);

        await AssertInheritedAsync();

        async Task AssertInheritedAsync()
        {
            var run = await db.CalculationRuns.AsNoTracking().SingleAsync(r => r.Id == partial);
            Assert.Equal((7L, State, Start), (run.InputsCellChangeWatermark, run.SourceStateJson, run.FullAsOfUtc));
        }
    }

    /// <summary>
    /// The record "numbers since" of a run, asked for a sheet of an outer table as every statement asks it: the moment of the sheet, without
    /// one that of the whole document, without a record none.
    /// </summary>
    /// <remarks>Mutation proof: turn the order round, or take the document's key out of the list - a line differs, red.</remarks>
    [Fact]
    public async Task The_record_of_a_sheet_goes_before_that_of_the_whole_document()
    {
        const string Sheet = "\"7\":\"2026-03-01T10:00:00\"";
        const string Whole = $"\"{NumbersSince.DocumentKey}\":\"2026-02-26T10:00:00\"";
        static string Profile(string record) => $"{{\"{NumbersSince.ProfileKey}\":{{{record}}}}}";
        (string? Profile, DateTime? Expected)[] cases =
        [
            (Profile($"{Sheet},{Whole}"), Start),
            (Profile($"{Whole},{Sheet}"), Start),
            (Profile(Whole), Carried),
            (Profile($"\"7\":null,{Whole}"), Carried),
            (Profile("\"8\":\"2026-03-01T10:00:00\""), null),
            ("{}", null),
            (null, null),
        ];
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var read = new List<DateTime?>();
        foreach (var (profile, _) in cases)
        {
            read.Add(await db.Database
                .SqlQuery<DateTime?>(FormattableStringFactory.Create(
                    $$"""
                    SELECT {{FullCalculation.RecordedOfFormulas("run", "sheet.Id")}} AS Value
                      FROM (SELECT 7 AS Id) AS sheet
                     CROSS JOIN (SELECT CAST({0} AS nvarchar(max)) AS ModulesProfileJson) AS run
                    """,
                    profile!))
                .SingleAsync());
        }

        Assert.Equal(cases.Select(c => c.Expected), read);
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
