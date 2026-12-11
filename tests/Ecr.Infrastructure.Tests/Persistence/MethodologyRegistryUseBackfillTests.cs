// tests/Ecr.Infrastructure.Tests/Persistence/MethodologyRegistryUseBackfillTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ fx-calc-subject-recalc-triggers (AC-1): дозапис ребер <c>cfg.RegistryUse</c> для опублікованої версії-скрипта, якій їх не
/// записали (провізія поза обробником публікації). Перший старт — ребро на кожен відомий довідник <c>REG*</c>; другий — 0
/// змін (upgrade ×2). ⛔ Доказ: прибрати умову «без жодного ребра» у вибірці — другий прохід дає дубль, червоне.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class MethodologyRegistryUseBackfillTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2097, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    public async Task Дозапис_ребер_ідемпотентний_і_лише_відомі_довідники()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        int versionId, registryId;
        await using (var db = builder.CreateContext())
        {
            var registry = new RegistryDef(EcrCode.Create("RBF_" + tag), Name("r"), isTemporal: false);
            db.RegistryDefs.Add(registry);
            var methodology = new Methodology(EcrCode.Create("MBF_" + tag), Name("m"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();

            // Другий довідник у скрипті не існує — ребра на нього не буде (і повторний старт не «дописує» його вічно).
            var text = $"rows from SRC;\nvar f = REGFIELD(REGFIND(\"RBF_{tag}\", \"C1\"), \"FACTOR\");\n"
                + $"var g = REGFIELD(REGFIND(\"RBFMISSING_{tag}\", \"C1\"), \"FACTOR\");\noutput Y: kg = row.Volume * f * g;";
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
            version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
            version.SetScript(text, ScriptCompiler.Hash(text));
            version.Publish(2, "test", new DateOnly(2097, 1, 1), testsPassed: true, Now);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync();
            (versionId, registryId) = (version.Id, registry.Id);
        }

        await using (var db = builder.CreateContext())
        {
            Assert.Equal(1, await new MethodologyRegistryUseBackfill(db) { OnlyVersions = [versionId] }.RunAsync(CancellationToken.None));
        }

        await using (var db = builder.CreateContext())
        {
            Assert.Equal(0, await new MethodologyRegistryUseBackfill(db) { OnlyVersions = [versionId] }.RunAsync(CancellationToken.None));
            var use = await db.RegistryUses.AsNoTracking()
                .SingleAsync(u => u.SourceKind == RegistryUse.MethodologyVersionSource && u.SourceId == versionId);
            Assert.Equal((registryId, "script"), (use.RegistryDefId, use.FormulaCode));
        }
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
