// tests/Ecr.Infrastructure.Tests/Persistence/MethodologyStoreDerivedRulesTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ integ-ms-script-rules: <see cref="MethodologyStore.ReplaceDerivedRulesAsync"/> — виведені з умови скрипта правила
/// заміщують лише виведені (повтор того самого набору — без змін Id), правила людини (мігрована версія) мають перевагу, а
/// нерозпізнана умова лишає позначку на версії, за якою дозапис старту версію вже не бере.
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально): (1) прибрати перевірку <c>!r.IsDerived</c> — червоний «правила людини не чіпаються»; (2) у
/// <c>GetScriptVersionsWithoutRulesAsync</c> прибрати <c>UnrecognizedCondition == null</c> — червоний «позначка».
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "integ-ms-script-rules")]
public sealed class MethodologyStoreDerivedRulesTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Виведені_правила_замінюються_а_той_самий_набір_не_чіпається()
    {
        var versionId = await VersionAsync();

        await ReplaceAsync(versionId, [MethodologyRule.Derived(versionId, 1, "{\"1\":\"Gas\"}", "row.KIND == \"Gas\"")], null);
        var first = await RulesAsync(versionId);
        await ReplaceAsync(versionId, [MethodologyRule.Derived(versionId, 1, "{\"1\":\"Gas\"}", "row.KIND == \"Gas\"")], null);
        Assert.Equal(first.Select(r => r.Id), (await RulesAsync(versionId)).Select(r => r.Id));

        await ReplaceAsync(
            versionId,
            [MethodologyRule.Derived(versionId, 1, "{\"1\":\"Oil\"}", "row.KIND == \"Oil\""), MethodologyRule.Derived(versionId, 2, "{}", "rows from T2")],
            null);
        var rules = await RulesAsync(versionId);
        Assert.Equal(["{\"1\":\"Oil\"}", "{}"], rules.Select(r => r.MatchJson));
        Assert.All(rules, r => Assert.True(r.IsDerived));
        Assert.Equal("row.KIND == \"Oil\"", rules[0].ConditionText);
    }

    [Fact]
    public async Task Правила_людини_не_чіпаються()
    {
        var versionId = await VersionAsync();
        await using (var db = sql.CreateContext())
        {
            db.MethodologyRules.Add(new MethodologyRule(versionId, EcrCode.Create("ONLY_GAS"), "{\"1\":\"Gas\"}", 1));
            await db.SaveChangesAsync();
        }

        Assert.False(await ReplaceAsync(versionId, [MethodologyRule.Derived(versionId, 1, "{\"1\":\"Oil\"}", "x")], null));

        var rule = Assert.Single(await RulesAsync(versionId));
        Assert.Equal("ONLY_GAS", rule.Code);
        Assert.False(rule.IsDerived);
    }

    [Fact]
    public async Task Нерозпізнана_умова_лишає_позначку_і_дозапис_версію_вже_не_бере()
    {
        var versionId = await VersionAsync();
        await using (var db = sql.CreateContext())
        {
            Assert.Contains(versionId, (await new MethodologyStore(db).GetScriptVersionsWithoutRulesAsync(100_000, default)).Select(v => v.VersionId));
        }

        await ReplaceAsync(versionId, [], "row.KIND != \"Gas\"");

        await using (var db = sql.CreateContext())
        {
            var version = await db.MethodologyVersions.AsNoTracking().SingleAsync(v => v.Id == versionId);
            Assert.Equal("row.KIND != \"Gas\"", version.UnrecognizedCondition);
            Assert.DoesNotContain(versionId, (await new MethodologyStore(db).GetScriptVersionsWithoutRulesAsync(100_000, default)).Select(v => v.VersionId));
        }

        // Розпізнано (новий текст скрипта): позначка знімається.
        await ReplaceAsync(versionId, [MethodologyRule.Derived(versionId, 1, "{\"1\":\"Gas\"}", "row.KIND == \"Gas\"")], null);
        await using (var db = sql.CreateContext())
        {
            Assert.Null((await db.MethodologyVersions.AsNoTracking().SingleAsync(v => v.Id == versionId)).UnrecognizedCondition);
        }
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private async Task<bool> ReplaceAsync(int versionId, IReadOnlyList<MethodologyRule> rules, string? unrecognized)
    {
        await using var db = sql.CreateContext();
        var result = await new MethodologyStore(db).ReplaceDerivedRulesAsync(versionId, rules, unrecognized, CancellationToken.None);
        await db.SaveChangesAsync();
        return result;
    }

    private async Task<List<MethodologyRule>> RulesAsync(int versionId)
    {
        await using var db = sql.CreateContext();
        return await db.MethodologyRules.AsNoTracking()
            .Where(r => r.MethodologyVersionId == versionId)
            .OrderBy(r => r.Priority)
            .ToListAsync();
    }

    private async Task<int> VersionAsync()
    {
        await using var db = sql.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create("DR_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "derived rules" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetScript("rows from T1 where row.KIND != \"Gas\";\noutput O : t = 1;", new byte[32]);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE calc.MethodologyVersion
               SET Status = {(int)TemplateVersionStatus.Published}, PublishedAt = {Now}, EffectiveFrom = {new DateOnly(2026, 1, 1)},
                   ChangeReason = N'test'
             WHERE Id = {version.Id}
            """);
        return version.Id;
    }
}
