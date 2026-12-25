// tests/Ecr.Infrastructure.Tests/Persistence/MethodologyReadCacheTests.cs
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
/// PR4b (W6): methodology reads of a calculation job are served from the process cache until ANY methodology row changes —
/// including the derived-rule backfill of a published version and a script migration.
/// </summary>
/// <remarks>
/// MUTATIONS (build, red): drop <c>calc.MethodologyRule</c> rows from <c>RevisionSql</c> — the backfill row is red; drop
/// <c>calc.MethodologyVersion</c> rows — the script-migration row is red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class MethodologyReadCacheTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Дозапис_виведених_правил_після_публікації_скидає_кеш()
    {
        using var cache = new MethodologyReadCache(1_000_000);
        var versionId = await VersionAsync();

        var first = await InJobAsync(cache, s => s.GetOutputsAsync(versionId, CancellationToken.None));
        var again = await InJobAsync(cache, s => s.GetOutputsAsync(versionId, CancellationToken.None));
        Assert.Equal(1, cache.Loads);
        Assert.Same(first, again);

        // The backfill of a published version: only calc.MethodologyRule changes.
        await using (var db = sql.CreateContext())
        {
            await new MethodologyStore(db).ReplaceDerivedRulesAsync(
                versionId, [MethodologyRule.Derived(versionId, 1, "{\"1\":\"Gas\"}", "row.KIND == \"Gas\"")], null, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await InJobAsync(cache, s => s.GetOutputsAsync(versionId, CancellationToken.None));
        Assert.Equal(2, cache.Loads);
    }

    [Fact]
    public async Task Міграція_тексту_скрипта_повертає_новий_текст()
    {
        using var cache = new MethodologyReadCache(1_000_000);
        var versionId = await VersionAsync();

        var before = await InJobAsync(cache, s => s.GetScriptAsync(versionId, CancellationToken.None));
        await using (var db = sql.CreateContext())
        {
            // A script migration rewrites the text of a published version in place; SetScript writes text and hash together.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.MethodologyVersion SET ScriptText = ScriptText + N' ', ScriptHash = HASHBYTES('SHA2_256', ScriptText + N' ') WHERE Id = {versionId}");
        }

        var after = await InJobAsync(cache, s => s.GetScriptAsync(versionId, CancellationToken.None));
        Assert.NotNull(before);
        Assert.Equal(before.Text + " ", after?.Text);
    }

    [Fact]
    public async Task Поза_задачею_кешу_немає()
    {
        using var cache = new MethodologyReadCache(1_000_000);
        var versionId = await VersionAsync();

        await using var db = sql.CreateContext();
        var store = new MethodologyStore(db) { ReadCache = cache };
        var first = await store.GetOutputsAsync(versionId, CancellationToken.None);
        var second = await store.GetOutputsAsync(versionId, CancellationToken.None);

        Assert.NotSame(first, second);
        Assert.Equal(0, cache.Loads);
    }

    /// <summary>
    /// #1359 review: a two-field edit that a row checksum cannot see. (Code 'AB', Expression 'aa') → ('AC', 'aq') leaves
    /// <c>BINARY_CHECKSUM(*)</c> of the row unchanged (asserted below), yet the revision (serialized rows) changes.
    /// MUTATION: hash <c>BINARY_CHECKSUM(*)</c> of the formula rows instead of their JSON — red.
    /// </summary>
    [Fact]
    public async Task Правка_двох_полів_що_гасить_контрольну_суму_рядка_все_одно_скидає_кеш()
    {
        using var cache = new MethodologyReadCache(1_000_000);
        var versionId = await VersionAsync();
        int formulaId;
        await using (var db = sql.CreateContext())
        {
            formulaId = (await db.Database.SqlQuery<int>(
                    $"""
                    INSERT INTO calc.MethodologyFormula (MethodologyVersionId, Code, Expression, EvaluationOrder, ResultType, IsVisible, Scope)
                    OUTPUT INSERTED.Id AS [Value] VALUES ({versionId}, N'AB', N'aa', 1, 1, 1, 0)
                    """)
                .ToListAsync()).Single();
        }

        await InJobAsync(cache, s => s.GetOutputsAsync(versionId, CancellationToken.None));
        int Checksum(EcrDbContext db) => db.Database
            .SqlQuery<int>($"SELECT BINARY_CHECKSUM(*) AS [Value] FROM calc.MethodologyFormula WHERE Id = {formulaId}")
            .ToList()
            .Single();

        await using (var db = sql.CreateContext())
        {
            var before = Checksum(db);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.MethodologyFormula SET Code = N'AC', Expression = N'aq' WHERE Id = {formulaId}");
            Assert.Equal(before, Checksum(db)); // the old row checksum would not have noticed
        }

        await InJobAsync(cache, s => s.GetOutputsAsync(versionId, CancellationToken.None));
        Assert.Equal(2, cache.Loads);
    }

    /// <summary>
    /// #1359 review: the revision of a version covers the formulas of the libraries it imports (import declared through
    /// <see cref="MethodologyStore.ReplaceScriptImportsAsync"/>). An edit of a library formula resets the cached imports.
    /// MUTATION: drop the import CTE (<c>lib</c> → no rows) — red.
    /// </summary>
    [Fact]
    public async Task Правка_формули_імпортованої_бібліотеки_скидає_кеш()
    {
        using var cache = new MethodologyReadCache(1_000_000);
        var libraryVersionId = await VersionAsync();
        var versionId = await VersionAsync();
        int formulaId;
        await using (var db = sql.CreateContext())
        {
            var libraryId = await db.MethodologyVersions.Where(v => v.Id == libraryVersionId).Select(v => v.MethodologyId).SingleAsync();
            var formula = new MethodologyFormula(libraryVersionId, EcrCode.Create("LIB_F"), "1");
            db.MethodologyFormulas.Add(formula);
            await new MethodologyStore(db).ReplaceScriptImportsAsync(versionId, [libraryId], CancellationToken.None);
            await db.SaveChangesAsync();
            formulaId = formula.Id;
        }

        var onDate = new DateOnly(2026, 6, 1);
        await InJobAsync(cache, s => s.ResolveImportsAsync(versionId, onDate, CancellationToken.None));
        await InJobAsync(cache, s => s.ResolveImportsAsync(versionId, onDate, CancellationToken.None));
        Assert.Equal(1, cache.Loads);

        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.MethodologyFormula SET Expression = N'2' WHERE Id = {formulaId}");
        }

        await InJobAsync(cache, s => s.ResolveImportsAsync(versionId, onDate, CancellationToken.None));
        Assert.Equal(2, cache.Loads);
    }

    [Fact]
    public void Вага_запису_росте_з_довжиною_скрипта()
    {
        var small = MethodologyReadCache.EstimateBytes(new MethodologyScript("x", null, MethodologyEngine.Script, false, NumericMode.Legacy));
        var large = MethodologyReadCache.EstimateBytes(new MethodologyScript(new string('x', 10_000), null, MethodologyEngine.Script, false, NumericMode.Legacy));

        Assert.True(large - small >= 19_998);
    }

    [Fact]
    public void Стеля_у_коді_дорівнює_appsettings()
    {
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppSettingsPath()));
        var shipped = json.RootElement.GetProperty("Jobs").GetProperty("Recalculation").GetProperty("MethodologyCacheMaxBytes").GetInt64();

        Assert.Equal(MethodologyReadCache.DefaultMaxBytes, shipped);
    }

    private async Task<T> InJobAsync<T>(MethodologyReadCache cache, Func<MethodologyStore, Task<T>> read)
    {
        using var job = CalculationJobCache.Begin();
        await using var db = sql.CreateContext();
        return await read(new MethodologyStore(db) { ReadCache = cache });
    }

    private async Task<int> VersionAsync()
    {
        await using var db = sql.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create("RC_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "read cache" }));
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

    private static string AppSettingsPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Ecr.Api", "appsettings.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("src/Ecr.Api/appsettings.json not found above the test output folder.");
    }
}
