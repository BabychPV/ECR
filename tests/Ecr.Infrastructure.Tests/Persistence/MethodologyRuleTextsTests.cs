// tests/Ecr.Infrastructure.Tests/Persistence/MethodologyRuleTextsTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-year-issues: the expressions of many methodology versions, read together, are those of the reads of one version, in the same order.
/// </summary>
/// <remarks>Mutation: take the newest version of a library whatever the date - the dates before it differ.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-year-issues")]
public sealed class MethodologyRuleTextsTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Before the first version of the library, in its retired version, in the published one.</summary>
    private static readonly DateOnly[] Dates = [new(2023, 12, 31), new(2024, 6, 30), new(2025, 1, 31), new(2026, 12, 31)];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Many_versions_together_give_the_texts_of_one_by_one(bool categoryRules)
    {
        var versions = await SeedAsync().ConfigureAwait(true);
        await using var db = sql.CreateContext();
        var store = new MethodologyStore(db);

        var together = await store
            .GetRuleTextsAsync([.. versions.SelectMany(v => Dates.Select(d => (v, d)))], categoryRules, CancellationToken.None)
            .ConfigureAwait(true);

        Assert.Equal(versions.Length * Dates.Length, together.Count);
        foreach (var version in versions)
        {
            foreach (var date in Dates)
            {
                var rule = categoryRules ? await store.GetCategoryRuleAsync(version, CancellationToken.None).ConfigureAwait(true) : null;
                var texts = together[(version, date)];
                Assert.Equal(rule, texts.CategoryRule);
                if (categoryRules && rule is null)
                {
                    Assert.Empty(texts.Own);
                    Assert.Empty(texts.Libraries);
                    continue;
                }

                var own = await store.GetFormulasAsync(version, CancellationToken.None).ConfigureAwait(true);
                var libraries = await store.GetLibraryContentsAsync(version, date, CancellationToken.None).ConfigureAwait(true);
                Assert.Equal(own.Select(f => new MethodologyFormulaText(f.Code, f.Expression)), texts.Own);
                Assert.Equal(
                    libraries.SelectMany(l => l.Formulas).Select(f => new MethodologyFormulaText(f.Code, f.Expression)), texts.Libraries);
            }
        }

        // The seed has something to compare: two libraries, and a library version that changes with the date.
        Assert.Empty(together[(versions[0], Dates[0])].Libraries);
        Assert.Equal(["OLD", "Z"], together[(versions[0], Dates[1])].Libraries.Select(f => f.Expression.Trim('\'')).Order(StringComparer.Ordinal));
        Assert.Equal(["NEW", "Z"], together[(versions[0], Dates[2])].Libraries.Select(f => f.Expression.Trim('\'')).Order(StringComparer.Ordinal));
        Assert.Same(together[(versions[0], Dates[2])], together[(versions[0], Dates[3])]);
    }

    [Fact]
    public async Task The_commands_depend_neither_on_the_versions_nor_on_the_dates()
    {
        var versions = await SeedAsync().ConfigureAwait(true);

        var one = await CommandsAsync([(versions[0], Dates[2])]).ConfigureAwait(true);
        var many = await CommandsAsync([.. versions.SelectMany(v => Dates.Select(d => (v, d)))]).ConfigureAwait(true);

        Assert.True(one.Total is > 0 and <= 5, one.Format());
        Assert.True(many.Total <= one.Total, $"{many.Total} commands for all, {one.Total} for one\n{many.Format()}");
    }

    private async Task<CommandTallySnapshot> CommandsAsync(IReadOnlyCollection<(int VersionId, DateOnly OnDate)> wanted)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        counter.Tally.Reset();
        _ = await new MethodologyStore(db).GetRuleTextsAsync(wanted, categoryRules: true, CancellationToken.None).ConfigureAwait(true);
        return counter.Tally.Snapshot();
    }

    /// <summary>
    /// Versions of three methodologies: with a rule and two libraries; with a rule and no library; without a rule. Library A has a
    /// retired version of 2024 and a published one of 2025, library B one version of 2024.
    /// </summary>
    private async Task<int[]> SeedAsync()
    {
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8];

        // The library that comes later by code is created first: the order must be by code.
        var second = await LibraryAsync(db, $"RTB_{tag}", (new DateOnly(2024, 1, 1), "'Z'")).ConfigureAwait(true);
        var first = await LibraryAsync(
            db, $"RTA_{tag}", (new DateOnly(2024, 1, 1), "'OLD'"), (new DateOnly(2025, 1, 1), "'NEW'")).ConfigureAwait(true);

        var result = new List<int>();
        foreach (var (name, rule, libraries) in new (string, string?, int[])[]
                 {
                     ("RTM", "!Own_B + !Shared", [second, first]),
                     ("RTN", "!Own_A", []),
                     ("RTO", null, [first]),
                 })
        {
            var methodology = new Methodology(EcrCode.Create($"{name}_{tag}"), Name(name));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(true);
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync().ConfigureAwait(true);

            // Stored in one order, evaluated in another.
            var late = new MethodologyFormula(version.Id, EcrCode.Create("Own_A"), "@Second");
            late.SetEvaluationOrder(2);
            var early = new MethodologyFormula(version.Id, EcrCode.Create("Own_B"), "@First + !Own_A");
            early.SetEvaluationOrder(1);
            db.MethodologyFormulas.AddRange(late, early);
            db.MethodologyImports.AddRange(libraries.Select(l => new MethodologyImport(version.Id, l, methodology.Id)));
            if (rule is not null)
            {
                db.MethodologyCategoryRules.Add(new MethodologyCategoryRule(version.Id, rule, Now));
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
            result.Add(version.Id);
        }

        return [.. result];
    }

    /// <summary>A library with one formula in each version; every version but the last is retired.</summary>
    private static async Task<int> LibraryAsync(EcrDbContext db, string code, params (DateOnly From, string Expression)[] versions)
    {
        var library = new Methodology(EcrCode.Create(code), Name(code));
        library.SetKind(MethodologyKind.Library);
        db.Methodologies.Add(library);
        await db.SaveChangesAsync().ConfigureAwait(true);

        var added = versions
            .Select((_, i) => new MethodologyVersion(library.Id, $"{i + 1}.0", CalculationLevel.Configuration, createdByUserId: 1, Now))
            .ToList();
        db.MethodologyVersions.AddRange(added);
        await db.SaveChangesAsync().ConfigureAwait(true);
        for (var i = 0; i < versions.Length; i++)
        {
            db.MethodologyFormulas.Add(new MethodologyFormula(added[i].Id, EcrCode.Create("Shared"), versions[i].Expression));
        }

        await db.SaveChangesAsync().ConfigureAwait(true);

        var aggregate = await db.Methodologies.Include(m => m.Versions).FirstAsync(m => m.Id == library.Id).ConfigureAwait(true);
        for (var i = 0; i < versions.Length; i++)
        {
            aggregate.PublishVersion(aggregate.Versions.Single(v => v.Id == added[i].Id), 2, "test", versions[i].From, true, Now);
        }

        foreach (var retired in added.SkipLast(1))
        {
            aggregate.Versions.Single(v => v.Id == retired.Id).Deprecate();
        }

        await db.SaveChangesAsync().ConfigureAwait(true);
        return library.Id;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
