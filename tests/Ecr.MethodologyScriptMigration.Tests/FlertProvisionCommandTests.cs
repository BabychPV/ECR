// tests/Ecr.MethodologyScriptMigration.Tests/FlertProvisionCommandTests.cs
using Ecr.Application.Ports;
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
/// <c>--apply</c> пише, повтор нічого не створює; без джерела — відмова.
/// </summary>
[Collection("SqlServer")]
public sealed class FlertProvisionCommandTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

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
        string[] common = ["flert-provision", "--connection", sql.ConnectionString, "--data-source", source, "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag];

        var dry = await CliAsync(common);
        Assert.True(dry.Code == MigrationCli.Ok, dry.Error + dry.Output);
        Assert.Contains("DRY RUN", dry.Output, StringComparison.Ordinal);
        var versions = FlertMethodologies.Versions.Count;
        Assert.Contains($"Created: methodologies {FlertMethodologies.Subjects.Count}, versions {versions}, subjects {FlertMethodologies.Subjects.Count}.", dry.Output, StringComparison.Ordinal);
        Assert.Equal(0, await CountMethodologiesAsync());

        var applied = await CliAsync([.. common, "--apply"]);
        Assert.True(applied.Code == MigrationCli.Ok, applied.Error + applied.Output);
        Assert.Contains("APPLIED", applied.Output, StringComparison.Ordinal);
        await AssertProvisionedAsync(project);

        var again = await CliAsync([.. common, "--apply"]);
        Assert.True(again.Code == MigrationCli.Ok, again.Error + again.Output);
        Assert.Contains("Created: methodologies 0, versions 0, subjects 0.", again.Output, StringComparison.Ordinal);
        Assert.Contains("unchanged", again.Output, StringComparison.Ordinal);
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
            var expected = FlertMethodologies.VersionsOf(subject.Code).Select(v => v.EffectiveFrom).ToList();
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
        }
    }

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
