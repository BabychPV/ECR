// tests/Ecr.MethodologyScriptMigration.Tests/FlertProvisionCommandTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.MethodologyScriptMigration.Cli;
using Ecr.MethodologyScriptMigration.Flaring;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.MethodologyScriptMigration.Tests;

/// <summary>
/// ✎ integ-flert-methodologies: <c>flert-provision</c> — методології FLERT (Script, Legacy, опубліковані версії з датами
/// 2024-01-01/2025-01-01, виходи з одиницями) і суб'єкти розрахунку над джерелом FLERT. Сухий прогін нічого не пише,
/// <c>--apply</c> пише, повтор нічого не створює; без джерела — відмова. Публікуються лише версії з маніфесту паритету
/// (<c>tools/flert/parity-verified.json</c>); суб'єкт з тим самим кодом над іншою методологією — конфлікт.
/// </summary>
[Collection("SqlServer")]
public sealed class FlertProvisionCommandTests(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>Методологій до тесту немає (теги унікальні).</summary>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>
    /// Прибирає свої методології (<c>*_&lt;тег&gt;</c>), версії з дочірніми рядками, суб'єкти й джерело: база тестів спільна, а
    /// <c>convert</c> (<c>MigrationDbTests</c>) рахує ВСІ методології бази — залишені Script-версії давали йому «skipped» +5.
    /// </summary>
    public async Task DisposeAsync()
    {
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync(
            """
            DECLARE @m TABLE (Id int PRIMARY KEY);
            INSERT @m SELECT Id FROM calc.Methodology WHERE Code LIKE '%[_]' + {0};
            DECLARE @v TABLE (Id int PRIMARY KEY);
            INSERT @v SELECT Id FROM calc.MethodologyVersion WHERE MethodologyId IN (SELECT Id FROM @m);
            DELETE calc.CalcSubject WHERE MethodologyId IN (SELECT Id FROM @m) OR Code LIKE '%[_]' + {0};
            DELETE calc.CategoryRule WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologyCategory WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologyConstant WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologyFormula WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologyImport WHERE MethodologyVersionId IN (SELECT Id FROM @v) OR ImportedMethodologyId IN (SELECT Id FROM @m);
            DELETE calc.MethodologyOutput WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologyReadField WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologyReadTable WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologyRequiredInput WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologyRule WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologySubstance WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.TestCase WHERE MethodologyVersionId IN (SELECT Id FROM @v);
            DELETE calc.MethodologyDependency WHERE FromMethodologyId IN (SELECT Id FROM @m) OR ToMethodologyId IN (SELECT Id FROM @m);
            DELETE calc.MethodologyVersion WHERE Id IN (SELECT Id FROM @v);
            DELETE calc.Methodology WHERE Id IN (SELECT Id FROM @m);
            DELETE ext.DataSource WHERE Code = 'FLERT_' + {0}
                AND NOT EXISTS (SELECT 1 FROM ext.SourceEntity e WHERE e.DataSourceId = ext.DataSource.Id);
            """,
            _tag);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-3")]
    public async Task Сухий_прогін_нічого_не_пише__apply_створює_методології_й_суб_єкти__повтор_нічого_не_створює()
    {
        var source = "FLERT_" + _tag;
        var missing = await CliAsync("flert-provision", "--connection", sql.ConnectionString, "--data-source", source, "--code-suffix", _tag);
        Assert.Equal(MigrationCli.UsageOrEnvironment, missing.Code);
        Assert.Contains(source, missing.Error, StringComparison.Ordinal);

        var project = await EnvironmentAsync(source);
        string[] common = ["flert-provision", "--connection", sql.ConnectionString, "--data-source", source, "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag, "--legacy-db", "LEGACY_" + _tag];

        var dry = await CliAsync(common);
        Assert.True(dry.Code == MigrationCli.Ok, dry.Error + dry.Output);
        Assert.Contains("DRY RUN", dry.Output, StringComparison.Ordinal);
        var versions = FlertMethodologies.Versions.Count(IsVerified);
        Assert.True(versions >= FlertMethodologies.Subjects.Count);
        Assert.Contains($"Created: methodologies {FlertMethodologies.Subjects.Count}, versions {versions}, subjects {FlertMethodologies.Subjects.Count}.", dry.Output, StringComparison.Ordinal);
        Assert.Contains(FlertMethodologies.Versions, v => !IsVerified(v));
        foreach (var unverified in FlertMethodologies.Versions.Where(v => !IsVerified(v)))
        {
            Assert.Contains($"{unverified.Code}_{_tag} from {unverified.EffectiveFrom:yyyy-MM-dd}: SKIPPED", dry.Output, StringComparison.Ordinal);
        }

        Assert.Equal(0, await CountMethodologiesAsync());

        var applied = await CliAsync([.. common, "--apply"]);
        Assert.True(applied.Code == MigrationCli.Ok, applied.Error + applied.Output);
        Assert.Contains("APPLIED", applied.Output, StringComparison.Ordinal);
        await AssertProvisionedAsync(project);

        var again = await CliAsync([.. common, "--apply"]);
        Assert.True(again.Code == MigrationCli.Ok, again.Error + again.Output);
        Assert.Contains("Created: methodologies 0, versions 0, subjects 0.", again.Output, StringComparison.Ordinal);
        Assert.Contains("unchanged", again.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("WARNING", again.Output, StringComparison.Ordinal);

        var otherDb = await CliAsync([.. common[..^2], "--legacy-db", "OTHER_" + _tag]);
        Assert.True(otherDb.Code == MigrationCli.Ok, otherDb.Error + otherDb.Output);
        Assert.Contains("its source query differs from the catalog", otherDb.Output, StringComparison.Ordinal);
    }

    private async Task AssertProvisionedAsync(int project)
    {
        await using var db = Context();
        var codes = FlertMethodologies.Subjects.Select(s => $"{s.Code}_{_tag}").ToList();
        var methodologies = await db.Methodologies.AsNoTracking().Include(m => m.Versions).Where(m => codes.Contains(m.Code)).ToListAsync();
        Assert.Equal(codes.Count, methodologies.Count);
        foreach (var methodology in methodologies)
        {
            var subject = FlertMethodologies.Subjects.Single(s => methodology.Code == $"{s.Code}_{_tag}");
            Assert.Equal(MethodologyKind.Bespoke, methodology.Kind);
            Assert.Equal(FlertMethodologies.Group, methodology.Group);
            var expected = FlertMethodologies.VersionsOf(subject.Code).Where(IsVerified).Select(v => v.EffectiveFrom).ToList();
            Assert.Equal(expected, methodology.Versions.Where(v => v.IsPublished).Select(v => v.EffectiveFrom!.Value).Order().ToList());
            foreach (var version in methodology.Versions)
            {
                Assert.Equal(MethodologyEngine.Script, version.Engine);
                Assert.Equal(NumericMode.Legacy, version.NumericMode);
                var outputs = await db.MethodologyOutputs.AsNoTracking().Where(o => o.MethodologyVersionId == version.Id).ToListAsync();
                Assert.NotEmpty(outputs);
            }

            var calc = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == methodology.Code);
            Assert.Equal(methodology.Id, calc.MethodologyId);
            Assert.Equal(subject.Grain, calc.Grain);
            Assert.Equal(subject.Key, calc.RowKeyColumns);
            Assert.Equal(subject.UsesHse400 ? project : null, calc.SourceProjectId);
            Assert.DoesNotContain(FlertMethodologies.LegacyDbPlaceholder, calc.SourceQuery, StringComparison.Ordinal);
            Assert.Contains("[LEGACY_" + _tag + "].[dbo].[AF_Flarings", calc.SourceQuery, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-3")]
    public async Task Суб_єкт_з_тим_самим_кодом_над_іншою_методологією__відмова_нічого_не_записано()
    {
        var source = "FLERT_" + _tag;
        var project = await EnvironmentAsync(source);
        var first = FlertMethodologies.Subjects[0];
        var code = $"{first.Code}_{_tag}";
        await using (var db = Context())
        {
            var other = new Methodology(EcrCode.Create("OTHER_" + _tag), Name("other"));
            db.Methodologies.Add(other);
            await db.SaveChangesAsync();
            var sourceId = await db.DataSources.Where(s => s.Code == source).Select(s => s.Id).SingleAsync();
            db.CalcSubjects.Add(new CalcSubject(code, first.Name, sourceId, "SELECT 1 AS EFID", first.Key, first.Date, other.Id, first.Grain, null));
            await db.SaveChangesAsync();
        }

        var run = await CliAsync(
            "flert-provision", "--connection", sql.ConnectionString, "--data-source", source,
            "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag, "--apply");

        Assert.Equal(MigrationCli.UsageOrEnvironment, run.Code);
        Assert.Contains($"{code}: calc subject exists but points to methodology", run.Error, StringComparison.Ordinal);
        Assert.Equal(1, await CountMethodologiesAsync());   // лише OTHER_<tag>: транзакцію відкочено
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Номер_версії__найбільший_номер_плюс_один__а_не_кількість_версій()
    {
        var methodology = new Methodology(EcrCode.Create("NUM_" + _tag), Name("n"));
        Assert.Equal("1.0", FlertProvisionCommand.NextVersionNumber(methodology));
        methodology.AddVersion(new MethodologyVersion(0, "3.0", CalculationLevel.Configuration, 1, DateTime.UtcNow, MethodologyEngine.Script));
        methodology.AddVersion(new MethodologyVersion(0, "2.1", CalculationLevel.Configuration, 1, DateTime.UtcNow, MethodologyEngine.Script));
        Assert.Equal("4.0", FlertProvisionCommand.NextVersionNumber(methodology));
    }

    [Theory]
    [InlineData("ECR", true)]
    [InlineData("Ecr_Legacy2", true)]
    [InlineData("ECR]; DROP TABLE x;--", false)]
    [InlineData("", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Ім_я_бази_старої_системи__лише_ідентифікатор(string name, bool valid)
    {
        Assert.Equal(valid, FlertMethodologies.IsLegacyDbName(name));
        if (valid)
        {
            Assert.All(FlertMethodologies.Subjects, s => Assert.Contains($"[{name}].[dbo].", FlertMethodologies.QueryFor(s, name), StringComparison.Ordinal));
        }
        else
        {
            Assert.Throws<ArgumentException>(() => FlertMethodologies.QueryFor(FlertMethodologies.Subjects[0], name));
        }
    }

    /// <summary>
    /// Незалежно від маніфесту: звірені зі старою системою лише версії, чинні в місяцях реальних витягів (2025-03, 2026-03);
    /// версії від 2024-01-01, яких у 2025 уже заміщено, звірити нема на чому (AF_Flarings* — з 2025-01).
    /// </summary>
    private static bool IsVerified(FlertScriptVersion version)
        => new[] { new DateOnly(2025, 3, 1), new DateOnly(2026, 3, 1) }.Any(m => FlertMethodologies.VersionOn(version.Code, m) == version);

    /// <summary>Джерело FLERT, проєкт HSE400 і довідники складу (без них скрипти SG не пройдуть перевірку оточення).</summary>
    private async Task<int> EnvironmentAsync(string source)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await using (var db = Context())
        {
            db.DataSources.Add(new DataSource(EcrCode.Create(source), Name("FLERT " + _tag), ExternalTransport.Sql, "sql://test", "secret-" + _tag));
            await db.SaveChangesAsync();
        }

        await using var provider = SgfProvisionCommand.Build(sql.ConnectionString);
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var author = await services.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
        await services.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
            async tx => await services.GetRequiredService<FlertRegistryProvisioner>().EnsureAsync(FlertRegistryCodes.Default, tx),
            CancellationToken.None);
        return document.ProjectId;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прибирання_знімає_свої_методології_й_суб_єкти()
    {
        var source = "FLERT_" + _tag;
        var project = await EnvironmentAsync(source);
        var applied = await CliAsync(
            "flert-provision", "--connection", sql.ConnectionString, "--data-source", source,
            "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag, "--apply");
        Assert.True(applied.Code == MigrationCli.Ok, applied.Error + applied.Output);
        Assert.Equal(FlertMethodologies.Subjects.Count, await CountMethodologiesAsync());

        await DisposeAsync();

        Assert.Equal(0, await CountMethodologiesAsync());
        await using var db = Context();
        Assert.False(await db.CalcSubjects.AnyAsync(s => s.Code.EndsWith("_" + _tag)));
        Assert.False(await db.DataSources.AnyAsync(s => s.Code == source));
    }

    private async Task<int> CountMethodologiesAsync()
    {
        await using var db = Context();
        return await db.Methodologies.AsNoTracking().CountAsync(m => m.Code.EndsWith("_" + _tag));
    }

    private EcrDbContext Context() => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static async Task<(int Code, string Output, string Error)> CliAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await MigrationCli.RunAsync(args, output, error, CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }
}
