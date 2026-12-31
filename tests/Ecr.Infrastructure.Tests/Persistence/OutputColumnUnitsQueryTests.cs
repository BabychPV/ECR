// tests/Ecr.Infrastructure.Tests/Persistence/OutputColumnUnitsQueryTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F422: which result columns are in another unit than their result. The answer decides whether a number is converted, so it is compared with the rule
/// written out in memory, over every kind of difference. The price was 19 million pages per recalculation, because each binding asked again.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage4)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F422")]
public sealed class OutputColumnUnitsQueryTests(ITestOutputHelper output)
{
    /// <summary>Two versions of one methodology: what each declares for its result, as an output and as the unit of a formula (0 - nothing).</summary>
    private static readonly (string Code, int[] Outputs, int[] Formulas)[] Results =
    [
        ("SAME", [1, 1], [1, 0]),
        ("OTHER", [2, 2], [0, 0]),
        ("ONEVERSION", [1, 2], [0, 0]),
        ("FORMULA", [0, 0], [2, 0]),
        ("NOUNIT", [0, 0], [0, 0]),
        ("BOTH", [1, 0], [0, 3]),
    ];

    [Fact]
    public async Task Answer_is_the_rule_for_every_kind_of_difference()
    {
        var own = SqlServerFixture.WithOwnDatabase("_outunits");
        await own.InitializeAsync();
        try
        {
            var (first, units) = await ArrangeAsync(own);
            var (second, _) = await ArrangeAsync(own);
            await using var db = own.CreateContext();

            // 0 - no unit. The codes of the columns are written in small letters: the server doesn't tell them apart.
            var plans = new[] { new[] { 1 }, [2], [3], [0], [1, 2], [1, 0], [2, 2] };
            foreach (var f in new[] { first, second })
            {
                foreach (var (result, _, _) in Results)
                {
                    foreach (var plan in plans)
                    {
                        var table = await AddTableAsync(db, f);
                        await AddColumnsAsync(db, table, f.MethodologyId, result.ToLowerInvariant(), [.. plan.Select(u => u == 0 ? (int?)null : units[u - 1])]);
                    }
                }
            }

            await db.SaveChangesAsync();

            // A deleted column and an inactive binding stand in another unit in tables where everything else is the same.
            var dead = await AddTableAsync(db, first);
            await AddColumnsAsync(db, dead, first.MethodologyId, "SAME", [units[0], units[1], units[2]]);
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE TableDefId = {dead} AND UnitId = {units[1]}");
            await db.Database.ExecuteSqlAsync(
                $"UPDATE b SET IsActive = 0 FROM cfg.CalculationBinding b JOIN cfg.ColumnDef c ON c.Id = b.ColumnDefId WHERE c.TableDefId = {dead} AND c.UnitId = {units[2]}");

            var expected = new List<string>();
            foreach (var f in new[] { first, second })
            {
                expected.AddRange(await ByTheRuleAsync(db, f.MethodologyId));
            }

            int[] asked = [first.MethodologyId, second.MethodologyId];
            var found = await new CalculationBindingStore(db).ListOutputColumnUnitsAsync(asked, CancellationToken.None);
            var answer = found.SelectMany(m => m.Value.Select(u => Line(m.Key, u.OutputCode, u.TableDefId, u.UnitId))).Order(StringComparer.Ordinal);

            Assert.True(expected.Count > 40, $"only {expected.Count} differences: the data proves little");
            Assert.Equal(expected.Order(StringComparer.Ordinal), answer);
            Assert.DoesNotContain(found[first.MethodologyId], u => u.TableDefId == dead);

            // One methodology alone gives its own part.
            var alone = await new CalculationBindingStore(db).ListOutputColumnUnitsAsync([second.MethodologyId], CancellationToken.None);
            Assert.Equal(found[second.MethodologyId], Assert.Single(alone).Value);
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    /// <summary>The bindings are read once: ten times as many cost about ten times the pages, and a few pages each.</summary>
    [Fact]
    public async Task Price_follows_the_bindings_once()
    {
        const int Few = 200;
        const int Many = 2_000;
        const int PagesOfABinding = 5;
        var own = SqlServerFixture.WithOwnDatabase("_outunitsprice");
        await own.InitializeAsync();
        try
        {
            var (f, units) = await ArrangeAsync(own);
            await using var db = own.CreateContext();
            var few = await GrowAsync(Few);
            var many = await GrowAsync(Many);

            var report = $"{Few} bindings: {few} pages; {Many} bindings: {many} pages";
            output.WriteLine(report);
            Assert.True(few <= (Few * PagesOfABinding) + 200 && many <= (Many * PagesOfABinding) + 200, report);

            async Task<long> GrowAsync(int count)
            {
                var table = await AddTableAsync(db, f);
                var have = await db.CalculationBindings.CountAsync(b => b.MethodologyId == f.MethodologyId);
                foreach (var (code, _, _) in Results)
                {
                    await AddColumnsAsync(db, table, f.MethodologyId, code, [.. Enumerable.Repeat((int?)units[0], (count - have) / Results.Length)]);
                }

                await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_updatestats");
                await using var read = own.CreateContext();
                return (await PagesOf.SmallestAsync(read, () =>
                    new CalculationBindingStore(read).ListOutputColumnUnitsAsync([f.MethodologyId], CancellationToken.None))).Pages;
            }
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    private static string Line(int methodology, string code, int table, int unit) => $"{methodology}|{code.ToUpperInvariant()}|{table}|{unit}";

    /// <summary>A methodology with two versions that declare <see cref="Results"/>; the second fixture call gives another template too.</summary>
    private static async Task<(PurgeStand Stand, int[] Units)> ArrangeAsync(SqlServerFixture own)
    {
        var f = await PurgeKit.ArrangeAsync(own, 203001);
        await using var db = own.CreateContext();
        var units = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).Take(3).ToArrayAsync();
        var version = new MethodologyVersion(f.MethodologyId, "2.0", CalculationLevel.Configuration, createdByUserId: 1, new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        var versions = await db.MethodologyVersions.Where(v => v.MethodologyId == f.MethodologyId).OrderBy(v => v.Id).Select(v => v.Id).ToListAsync();
        foreach (var (code, outputs, formulas) in Results)
        {
            for (var i = 0; i < versions.Count; i++)
            {
                if (outputs[i] > 0)
                {
                    db.MethodologyOutputs.Add(new MethodologyOutput(versions[i], EcrCode.Create(code), units[outputs[i] - 1]));
                }

                var formula = new MethodologyFormula(versions[i], EcrCode.Create(code), "1");
                if (formulas[i] > 0)
                {
                    formula.SetOutputUnit(units[formulas[i] - 1]);
                }

                db.MethodologyFormulas.Add(formula);
            }
        }

        await db.SaveChangesAsync();
        return (f, units);
    }

    private static async Task<int> AddTableAsync(EcrDbContext db, PurgeStand f)
    {
        var table = new TableDef(
            f.Document.SheetDefId, EcrCode.Create("T" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "T" }), 5, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        return table.Id;
    }

    private static async Task AddColumnsAsync(EcrDbContext db, int table, int methodology, string result, List<int?> units)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var columns = units.Select((unit, i) =>
        {
            var column = new ColumnDef(
                table, EcrCode.Create($"C{tag}_{i}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "C" }), i, CellDataType.Calculated);
            if (unit is { } id)
            {
                column.SetUnit(id);
            }

            return column;
        }).ToList();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        db.CalculationBindings.AddRange(columns.Select(c => new CalculationBinding(table, c.Id, methodology, result, "{}")));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    /// <summary>The rule in plain words: a column with a unit is named when a version declares another one, or a column of its table takes the same result in another one.</summary>
    private static async Task<List<string>> ByTheRuleAsync(EcrDbContext db, int methodology)
    {
        var versions = await db.MethodologyVersions.Where(v => v.MethodologyId == methodology).Select(v => v.Id).ToListAsync();
        var declared = (await db.MethodologyOutputs.Where(o => versions.Contains(o.MethodologyVersionId)).Select(o => new { o.Code, Unit = (int?)o.UnitId }).ToListAsync())
            .Concat(await db.MethodologyFormulas.Where(o => versions.Contains(o.MethodologyVersionId)).Select(o => new { o.Code, Unit = o.OutputUnitId }).ToListAsync())
            .Where(d => d.Unit != null)
            .ToLookup(d => d.Code, d => d.Unit!.Value, StringComparer.OrdinalIgnoreCase);
        var bindings = await db.CalculationBindings.Where(b => b.MethodologyId == methodology && b.IsActive).ToListAsync();
        var columns = await db.ColumnDefs.Where(c => !c.IsDeleted && c.UnitId != null).ToDictionaryAsync(c => c.Id);
        var pairs = bindings.Where(b => columns.ContainsKey(b.ColumnDefId))
            .Select(b => (Code: b.OutputCode.ToUpperInvariant(), Table: columns[b.ColumnDefId].TableDefId, Unit: columns[b.ColumnDefId].UnitId!.Value))
            .Distinct().ToList();
        return
        [
            .. pairs
                .Where(p => declared[p.Code].Any(u => u != p.Unit) || pairs.Any(o => o.Code == p.Code && o.Table == p.Table && o.Unit != p.Unit))
                .Select(p => Line(methodology, p.Code, p.Table, p.Unit)),
        ];
    }
}