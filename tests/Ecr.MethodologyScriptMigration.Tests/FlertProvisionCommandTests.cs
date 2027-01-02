// tests/Ecr.MethodologyScriptMigration.Tests/FlertProvisionCommandTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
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
/// <c>--apply</c> пише, повтор нічого не створює; без джерела чи без теки каталогу — відмова. Публікуються лише версії з маніфесту
/// паритету каталогу; суб'єкт з тим самим кодом над іншою методологією — конфлікт. Каталог — копія ВИГАДАНОГО <c>tools/flert/example</c>
/// у тимчасовій теці з маніфестом лише версій, чинних у 2025-03 (рішення людини 10.12: реального каталогу в репозиторії немає).
/// </summary>
[Collection("SqlServer")]
public sealed class FlertProvisionCommandTests(SqlServerFixture sql) : IAsyncLifetime
{
    private static readonly DateOnly VerifiedMonth = new(2025, 3, 1);

    private static readonly string[] VerifiedMonths = ["2025-03"];

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private readonly string _catalog = Directory.CreateTempSubdirectory("flert-catalog-").FullName;

    private static FlertCatalog Example { get; } = FlertCatalog.Load(Path.Combine(AppContext.BaseDirectory, "FlertExample"));

    /// <summary>
    /// Методологій до тесту немає (теги унікальні). Каталог — копія вигаданого з маніфестом лише версій, чинних у
    /// <see cref="VerifiedMonth"/>: версії 2024, заміщені у 2025, лишаються незвіреними (SKIPPED), як у реальному каталозі.
    /// </summary>
    public Task InitializeAsync()
    {
        foreach (var file in Directory.GetFiles(Example.Directory, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_catalog, Path.GetRelativePath(Example.Directory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        var verified = Example.Versions.Where(IsVerified).Select(v => new
        {
            script = v.Name,
            sha256 = Convert.ToHexStringLower(Ecr.Scripting.ScriptCompiler.Hash(v.Text)),
            evidence = "test",
            months = VerifiedMonths,
            rows = 7,
        });
        File.WriteAllText(Path.Combine(_catalog, FlertCatalog.ManifestFile), System.Text.Json.JsonSerializer.Serialize(new { verified }));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Прибирає свої методології (<c>*_&lt;тег&gt;</c>), версії з дочірніми рядками, суб'єкти й джерело: база тестів спільна, а
    /// <c>convert</c> (<c>MigrationDbTests</c>) рахує ВСІ методології бази — залишені Script-версії давали йому «skipped» +5.
    /// </summary>
    public async Task DisposeAsync()
    {
        if (Directory.Exists(_catalog))
        {
            Directory.Delete(_catalog, recursive: true);
        }

        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync(
            """
            DECLARE @m TABLE (Id int PRIMARY KEY);
            INSERT @m SELECT Id FROM calc.Methodology WHERE Code LIKE '%[_]' + {0};
            DECLARE @v TABLE (Id int PRIMARY KEY);
            INSERT @v SELECT Id FROM calc.MethodologyVersion WHERE MethodologyId IN (SELECT Id FROM @m);
            DELETE calc.CalcSubjectSourceProject WHERE CalcSubjectId IN
                (SELECT Id FROM calc.CalcSubject WHERE MethodologyId IN (SELECT Id FROM @m) OR Code LIKE '%[_]' + {0});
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
        var missing = await CliAsync("flert-provision", "--connection", sql.ConnectionString, "--catalog", _catalog, "--data-source", source, "--code-suffix", _tag);
        Assert.Equal(MigrationCli.UsageOrEnvironment, missing.Code);
        Assert.Contains(source, missing.Error, StringComparison.Ordinal);

        var project = await EnvironmentAsync(source);
        string[] common = ["flert-provision", "--connection", sql.ConnectionString, "--catalog", _catalog, "--data-source", source, "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag, "--legacy-db", "LEGACY_" + _tag];

        var dry = await CliAsync(common);
        Assert.True(dry.Code == MigrationCli.Ok, dry.Error + dry.Output);
        Assert.Contains("DRY RUN", dry.Output, StringComparison.Ordinal);
        var versions = Example.Versions.Count(IsVerified);
        Assert.True(versions >= Example.Subjects.Count);
        Assert.Contains($"Created: methodologies {Example.Subjects.Count}, versions {versions}, subjects {Example.Subjects.Count}.", dry.Output, StringComparison.Ordinal);
        Assert.Contains(Example.Versions, v => !IsVerified(v));
        foreach (var unverified in Example.Versions.Where(v => !IsVerified(v)))
        {
            // ✎ fx-calc-subject-followups AC-12: маніфест — у теці каталогу, а не старий tools/flert/parity-verified.json.
            Assert.Contains(
                $"{unverified.Code}_{_tag} from {unverified.EffectiveFrom:yyyy-MM-dd}: SKIPPED — text not parity-verified ({Path.Combine(_catalog, FlertCatalog.ManifestFile)})",
                dry.Output,
                StringComparison.Ordinal);
        }

        // ✎ AC-9: у звіті — доказ (місяці й рядки звірки), а не лише прапор.
        Assert.Contains("parity: months 2025-03, 7 rows compared; test", dry.Output, StringComparison.Ordinal);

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

    /// <summary>
    /// ✎ fx-flert-fg-new-version (AC-1, AC-3; рішення людини 11.12 «нові версії методологій 61/62/64»): інший звірений текст FG
    /// від дати опублікованої версії — без <c>--new-version</c> відмова з підказкою прапорця, нічого не записано; з прапорцем —
    /// НОВА версія (найбільший номер + 1) від тієї ж дати, стара лишається з тим самим текстом як <c>Deprecated</c>; повтор — 0 змін.
    /// Незвірений інший текст і з прапорцем — SKIPPED, стара версія чинна. ⛔ Мутації (локально): прибрати <c>same?.Deprecate()</c> —
    /// червоне (домен відмовляє публікувати другу від тієї ж дати); не перевіряти прапорець — червоне (відмова не настає).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-3")]
    public async Task Інший_звірений_текст_FG_від_тієї_ж_дати__нова_версія_лише_з_new_version__стара_незмінна()
    {
        var source = "FLERT_" + _tag;
        var project = await EnvironmentAsync(source);
        string[] common = ["flert-provision", "--connection", sql.ConnectionString, "--catalog", _catalog, "--data-source", source, "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag];
        var first = await CliAsync([.. common, "--apply"]);
        Assert.True(first.Code == MigrationCli.Ok, first.Error + first.Output);

        var fg = Example.Versions.First(v => IsVerified(v) && v.Code.EndsWith("_FG", StringComparison.Ordinal));
        var code = $"{fg.Code}_{_tag}";
        var (oldId, oldNumber, oldText) = await PublishedOnAsync(code, fg.EffectiveFrom);

        // Новий текст FG (DOCVALUE за назвами показників) — у каталозі; спершу НЕ звірений.
        var path = Path.Combine(_catalog, "scripts", fg.Name + ".ecrs");
        var newText = "// fx-flert-fg-new-version: DOCVALUE by indicator names\n" + (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n"); // F349: CRLF in some checkouts
        await File.WriteAllTextAsync(path, newText);

        var refused = await CliAsync([.. common, "--apply"]);
        Assert.Equal(MigrationCli.UsageOrEnvironment, refused.Code);
        Assert.Contains($"{code}: a published version from {fg.EffectiveFrom:yyyy-MM-dd} ({oldNumber}) has another text", refused.Error, StringComparison.Ordinal);
        Assert.Contains("--new-version", refused.Error, StringComparison.Ordinal);

        var unverified = await CliAsync([.. common, "--new-version", "--apply"]);
        Assert.True(unverified.Code == MigrationCli.Ok, unverified.Error + unverified.Output);
        Assert.Contains($"{code} from {fg.EffectiveFrom:yyyy-MM-dd}: SKIPPED — text not parity-verified", unverified.Output, StringComparison.Ordinal);
        Assert.Equal((oldId, oldNumber, oldText), await PublishedOnAsync(code, fg.EffectiveFrom));

        // Звірка нового тексту — у маніфест; сухий прогін нічого не пише, --apply публікує нову версію.
        var manifest = Path.Combine(_catalog, FlertCatalog.ManifestFile);
        var json = (await File.ReadAllTextAsync(manifest)).Replace(
            Convert.ToHexStringLower(Ecr.Scripting.ScriptCompiler.Hash(fg.Text)),
            Convert.ToHexStringLower(Ecr.Scripting.ScriptCompiler.Hash(newText)),
            StringComparison.Ordinal);
        await File.WriteAllTextAsync(manifest, json);

        var dry = await CliAsync([.. common, "--new-version"]);
        Assert.True(dry.Code == MigrationCli.Ok, dry.Error + dry.Output);
        Assert.Contains($"version {oldNumber} kept as Deprecated", dry.Output, StringComparison.Ordinal);
        Assert.Equal((oldId, oldNumber, oldText), await PublishedOnAsync(code, fg.EffectiveFrom));

        var applied = await CliAsync([.. common, "--new-version", "--apply"]);
        Assert.True(applied.Code == MigrationCli.Ok, applied.Error + applied.Output);
        Assert.Contains("Created: methodologies 0, versions 1, subjects 0.", applied.Output, StringComparison.Ordinal);
        var (newId, newNumber, publishedText) = await PublishedOnAsync(code, fg.EffectiveFrom);
        Assert.NotEqual(oldId, newId);
        Assert.Equal(newText, publishedText);
        Assert.Contains($"{code} from {fg.EffectiveFrom:yyyy-MM-dd}: NEW version {newNumber} published, version {oldNumber} kept as Deprecated", applied.Output, StringComparison.Ordinal);
        await using (var db = Context())
        {
            var old = await db.MethodologyVersions.AsNoTracking().SingleAsync(v => v.Id == oldId);
            Assert.Equal((TemplateVersionStatus.Deprecated, oldText, (DateOnly?)fg.EffectiveFrom), (old.Status, old.ScriptText, old.EffectiveFrom));
            Assert.NotEmpty(await db.MethodologyOutputs.AsNoTracking().Where(o => o.MethodologyVersionId == oldId).ToListAsync());
            var methodology = await db.Methodologies.AsNoTracking().Include(m => m.Versions).SingleAsync(m => m.Code == code);
            Assert.Equal(newId, methodology.VersionOn(fg.EffectiveFrom)!.Id);
        }

        var again = await CliAsync([.. common, "--new-version", "--apply"]);
        Assert.True(again.Code == MigrationCli.Ok, again.Error + again.Output);
        Assert.Contains("Created: methodologies 0, versions 0, subjects 0.", again.Output, StringComparison.Ordinal);
        Assert.Contains($"{code} from {fg.EffectiveFrom:yyyy-MM-dd}: unchanged (version {newNumber})", again.Output, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ огляд #1167 LOW: <c>--new-version</c> без кодів — лише FG-суб'єкти; інший звірений текст SG від тієї ж дати — відмова,
    /// нічого не записано; явно названий код SG — нова версія. ⛔ Мутація: <c>AllowsNewVersion</c> → завжди <c>true</c> — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-3")]
    public async Task New_version_без_кодів__лише_FG__SG_лише_явно_названим_кодом()
    {
        var source = "FLERT_" + _tag;
        var project = await EnvironmentAsync(source);
        string[] common = ["flert-provision", "--connection", sql.ConnectionString, "--catalog", _catalog, "--data-source", source, "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag];
        var first = await CliAsync([.. common, "--apply"]);
        Assert.True(first.Code == MigrationCli.Ok, first.Error + first.Output);

        var sg = Example.Versions.First(v => IsVerified(v) && !FlertProvisionOptions.IsFuelGas(v.Code));
        var code = $"{sg.Code}_{_tag}";
        var (oldId, oldNumber, _) = await PublishedOnAsync(code, sg.EffectiveFrom);
        var path = Path.Combine(_catalog, "scripts", sg.Name + ".ecrs");
        var newText = "// another SG text\n" + (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n"); // F349: CRLF in some checkouts
        await File.WriteAllTextAsync(path, newText);
        var manifest = Path.Combine(_catalog, FlertCatalog.ManifestFile);
        await File.WriteAllTextAsync(manifest, (await File.ReadAllTextAsync(manifest)).Replace(
            Convert.ToHexStringLower(Ecr.Scripting.ScriptCompiler.Hash(sg.Text)),
            Convert.ToHexStringLower(Ecr.Scripting.ScriptCompiler.Hash(newText)),
            StringComparison.Ordinal));

        var fgOnly = await CliAsync([.. common, "--new-version", "--apply"]);
        Assert.Equal(MigrationCli.UsageOrEnvironment, fgOnly.Code);
        Assert.Contains($"{code}: a published version from {sg.EffectiveFrom:yyyy-MM-dd} ({oldNumber}) has another text", fgOnly.Error, StringComparison.Ordinal);
        Assert.Equal(oldId, (await PublishedOnAsync(code, sg.EffectiveFrom)).Id);

        var named = await CliAsync([.. common, "--new-version", sg.Code, "--apply"]);
        Assert.True(named.Code == MigrationCli.Ok, named.Error + named.Output);
        Assert.Contains($"version {oldNumber} kept as Deprecated", named.Output, StringComparison.Ordinal);
        Assert.NotEqual(oldId, (await PublishedOnAsync(code, sg.EffectiveFrom)).Id);
    }

    [Theory]
    [InlineData("FLERT_CONT_FG", true)]
    [InlineData("FLERT_INT_FG", true)]
    [InlineData("FLERT_INT_FG_N2", true)]
    [InlineData("FLERT_INT_SG", false)]
    [InlineData("FLERT_TOX_SG_M", false)]
    [InlineData("FLERT_FGX", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void FG_суб_єкт__сегмент_FG_у_коді(string code, bool fuelGas)
    {
        Assert.Equal(fuelGas, FlertProvisionOptions.IsFuelGas(code));
        var options = new FlertProvisionOptions(Example, "FLERT", null, false, NewVersion: []);
        Assert.Equal(fuelGas, options.AllowsNewVersion(code));
        Assert.True((options with { NewVersion = [code] }).AllowsNewVersion(code));
        Assert.False((options with { NewVersion = null }).AllowsNewVersion(code));
    }

    private async Task<(int Id, string Number, string? Text)> PublishedOnAsync(string code, DateOnly effectiveFrom)
    {
        await using var db = Context();
        var version = await (
                from v in db.MethodologyVersions.AsNoTracking()
                join m in db.Methodologies.AsNoTracking() on v.MethodologyId equals m.Id
                where m.Code == code && v.EffectiveFrom == effectiveFrom && v.Status == TemplateVersionStatus.Published
                select v)
            .SingleAsync();
        return (version.Id, version.Version, version.ScriptText);
    }

    private async Task AssertProvisionedAsync(int project)
    {
        await using var db = Context();
        var codes = Example.Subjects.Select(s => $"{s.Code}_{_tag}").ToList();
        var methodologies = await db.Methodologies.AsNoTracking().Include(m => m.Versions).Where(m => codes.Contains(m.Code)).ToListAsync();
        Assert.Equal(codes.Count, methodologies.Count);
        foreach (var methodology in methodologies)
        {
            var subject = Example.Subjects.Single(s => methodology.Code == $"{s.Code}_{_tag}");
            Assert.Equal(MethodologyKind.Bespoke, methodology.Kind);
            Assert.Equal(FlertMethodologies.Group, methodology.Group);
            var expected = Example.VersionsOf(subject.Code).Where(IsVerified).Select(v => v.EffectiveFrom).ToList();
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

            // ✎ project-window (§7.7): запуск читає запис на рік проєкту — він пишеться разом зі старою колонкою.
            var years = await db.CalcSubjectSourceProjects.AsNoTracking().Where(x => x.CalcSubjectId == calc.Id).ToListAsync();
            if (subject.UsesHse400)
            {
                var sourceYear = await db.Projects.AsNoTracking().Where(p => p.Id == project).Select(p => p.Year ?? (short)p.PeriodStart.Year).SingleAsync();
                Assert.Equal((sourceYear, project), (Assert.Single(years).Year, years[0].ProjectId));
            }
            else
            {
                Assert.Empty(years);
            }
            Assert.DoesNotContain(FlertMethodologies.LegacyDbPlaceholder, calc.SourceQuery, StringComparison.Ordinal);
            Assert.Contains("[LEGACY_" + _tag + "].[dbo].[EX_", calc.SourceQuery, StringComparison.Ordinal);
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
        var first = Example.Subjects[0];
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
            "flert-provision", "--connection", sql.ConnectionString, "--catalog", _catalog, "--data-source", source,
            "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag, "--apply");

        Assert.Equal(MigrationCli.UsageOrEnvironment, run.Code);
        Assert.Contains($"{code}: calc subject exists but points to methodology", run.Error, StringComparison.Ordinal);
        Assert.Equal(1, await CountMethodologiesAsync());   // лише OTHER_<tag>: транзакцію відкочено
    }

    /// <summary>✎ fx-calc-subject-followups AC-14: вигаданий каталог поза тестами (без --code-suffix) — відмова до бази.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-14")]
    public async Task Вигаданий_каталог_поза_тестами__відмова()
    {
        Assert.True(FlertCatalog.Load(_catalog).IsFictional);

        var run = await CliAsync("flert-provision", "--connection", sql.ConnectionString, "--catalog", _catalog, "--apply");

        Assert.Equal(MigrationCli.UsageOrEnvironment, run.Code);
        Assert.Contains("REFUSED", run.Error, StringComparison.Ordinal);
        Assert.Contains("FICTIONAL example", run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("APPLIED", run.Output, StringComparison.Ordinal);
    }

    /// <summary>✎ fx-calc-subject-followups AC-10: методологія з тим самим кодом, але не FLERT/Script — відмова, нічого не записано.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-10")]
    public async Task Чужа_методологія_з_тим_самим_кодом__відмова_нічого_не_записано()
    {
        var source = "FLERT_" + _tag;
        var project = await EnvironmentAsync(source);
        var code = $"{Example.Subjects[0].Code}_{_tag}";
        await using (var db = Context())
        {
            var foreign = new Methodology(EcrCode.Create(code), Name("foreign"));
            foreign.SetGroup("OTHER");
            db.Methodologies.Add(foreign);
            await db.SaveChangesAsync();
        }

        var run = await CliAsync(
            "flert-provision", "--connection", sql.ConnectionString, "--catalog", _catalog, "--data-source", source,
            "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag, "--apply");

        Assert.Equal(MigrationCli.UsageOrEnvironment, run.Code);
        Assert.Contains($"{code}: methodology", run.Error, StringComparison.Ordinal);
        Assert.Contains("is not a FLERT Script methodology", run.Error, StringComparison.Ordinal);
        Assert.Equal(1, await CountMethodologiesAsync());   // лише чужа: транзакцію відкочено
        await using var check = Context();
        Assert.False(await check.CalcSubjects.AnyAsync(s => s.Code.EndsWith("_" + _tag)));
    }

    /// <summary>✎ fx-calc-subject-followups AC-13: усі версії суб'єкта SKIPPED (маніфест порожній) — відмова, суб'єкта без версій немає.</summary>
    /// <remarks>
    /// ✎ fx-calc-issues-purge AC-6 (приймання #1099): методологію першого суб'єкта команда СТВОРЮЄ (її ще немає) до того, як
    /// з'ясовує, що версій немає; відмова кидає <c>DryRunRollback</c> усередині транзакції, тож і вона відкочується — порожньої
    /// методології без версій не лишається навіть з <c>--apply</c>. Мутація: у гілці відмови замість <c>throw new
    /// DryRunRollback()</c> — <c>return</c> (транзакція комітиться) — червоніє (методологій ≠ 0).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-13")]
    public async Task Усі_версії_SKIPPED__відмова_замість_суб_єкта_без_версій()
    {
        var source = "FLERT_" + _tag;
        var project = await EnvironmentAsync(source);
        await File.WriteAllTextAsync(Path.Combine(_catalog, FlertCatalog.ManifestFile), """{ "verified": [] }""");

        var run = await CliAsync(
            "flert-provision", "--connection", sql.ConnectionString, "--catalog", _catalog, "--data-source", source,
            "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag, "--apply");

        Assert.Equal(MigrationCli.UsageOrEnvironment, run.Code);
        Assert.Contains("no parity-verified version to publish", run.Error, StringComparison.Ordinal);
        Assert.Equal(0, await CountMethodologiesAsync());
        await using var check = Context();
        Assert.False(await check.CalcSubjects.AnyAsync(s => s.Code.EndsWith("_" + _tag)));

        // AC-6: створена на початку методологія відкотилась разом із відмовою — жодної методології без версій.
        Assert.False(await check.Methodologies.AnyAsync(m => m.Code.EndsWith("_" + _tag) && !m.Versions.Any()));
    }

    /// <summary>✎ AC-9: запис маніфесту старого формату (без місяців і рядків) — у звіті попередження, а не мовчазний прапор.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-9")]
    public void Доказ_паритету_без_місяців_і_рядків__попередження()
    {
        Assert.StartsWith("WARNING", new FlertParityEvidence("X@2025-01-01", "00", "old").Describe(), StringComparison.Ordinal);
        Assert.Equal(
            "months 2025-03, 2026-03, 12 rows compared; e",
            new FlertParityEvidence("X@2025-01-01", "00", "e", ["2025-03", "2026-03"], 12).Describe());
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
            Assert.All(Example.Subjects, s => Assert.Contains($"[{name}].[dbo].", FlertMethodologies.QueryFor(s, name), StringComparison.Ordinal));
        }
        else
        {
            Assert.Throws<ArgumentException>(() => FlertMethodologies.QueryFor(Example.Subjects[0], name));
        }
    }

    /// <summary>Незалежно від маніфесту: звірена лише версія, чинна в <see cref="VerifiedMonth"/>.</summary>
    private static bool IsVerified(FlertScriptVersion version) => Example.VersionOn(version.Code, VerifiedMonth) == version;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-3")]
    public async Task Немає_теки_каталогу__відмова_з_іменем_теки__нічого_не_записано()
    {
        var absent = Path.Combine(_catalog, "absent");

        var run = await CliAsync("flert-provision", "--connection", sql.ConnectionString, "--catalog", absent, "--code-suffix", _tag, "--apply");

        Assert.Equal(MigrationCli.UsageOrEnvironment, run.Code);
        Assert.Contains("REFUSED", run.Error, StringComparison.Ordinal);
        Assert.Contains(absent, run.Error, StringComparison.Ordinal);
        Assert.Contains("gen_flert_methodologies.py", run.Error, StringComparison.Ordinal);
        Assert.Equal(0, await CountMethodologiesAsync());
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

        await SourceTemplatesAsync();
        await using var provider = SgfProvisionCommand.Build(sql.ConnectionString);
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var author = await services.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
        await services.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
            async tx => await services.GetRequiredService<FlertRegistryProvisioner>().EnsureAsync(SgfProvisionCommand.ProductionGasCodes, tx),
            CancellationToken.None);
        return document.ProjectId;
    }

    /// <summary>
    /// The source templates the scripts of the catalogue name in <c>DOCVALUE</c>, with exactly the tables and rows they name:
    /// a version that names a source the system does not have is refused. Made once in the shared test database.
    /// </summary>
    private async Task SourceTemplatesAsync()
    {
        var named = Example.Versions
            .SelectMany(v => System.Text.RegularExpressions.Regex.Matches(v.Text, @"DOCVALUE\(\s*""([^""]+)""\s*,\s*""([^""]+)""\s*,\s*""([^""]+)""\s*\)"))
            .Select(m => (Template: m.Groups[1].Value, Table: m.Groups[2].Value, Row: m.Groups[3].Value))
            .Distinct()
            .ToList();
        Assert.NotEmpty(named);

        await using var db = Context();
        foreach (var ofTemplate in named.GroupBy(n => n.Template, StringComparer.Ordinal))
        {
            if (await db.Templates.AnyAsync(t => t.Code == ofTemplate.Key))
            {
                continue;
            }

            var now = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var template = new Template(EcrCode.Create(ofTemplate.Key), Name(ofTemplate.Key), 1, now);
            template.SetSingleDocumentPerProject(true);
            db.Templates.Add(template);
            await db.SaveChangesAsync();
            var version = new TemplateVersion(template.Id, "1.0", 1, now);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            var sheet = new SheetDef(version.Id, EcrCode.Create("Composition"), Name("Composition"), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            var ordinal = 0;
            foreach (var ofTable in ofTemplate.GroupBy(n => n.Table, StringComparer.Ordinal))
            {
                var table = new TableDef(
                    sheet.Id, EcrCode.Create(ofTable.Key), Name(ofTable.Key), ++ordinal, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
                db.TableDefs.Add(table);
                await db.SaveChangesAsync();
                var month = new ColumnDef(table.Id, EcrCode.Create("M01"), Name("M01"), 1, CellDataType.Decimal);
                month.SetMonth(true, 1);
                db.ColumnDefs.Add(month);
                var row = 0;
                foreach (var key in ofTable.Select(n => n.Row))
                {
                    db.RowDefs.Add(new RowDef(table.Id, RowKey.Create(key), ++row, Name(key), RowKind.Item));
                }

                await db.SaveChangesAsync();
            }

            version.Publish(1, now);
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прибирання_знімає_свої_методології_й_суб_єкти()
    {
        var source = "FLERT_" + _tag;
        var project = await EnvironmentAsync(source);
        var applied = await CliAsync(
            "flert-provision", "--connection", sql.ConnectionString, "--catalog", _catalog, "--data-source", source,
            "--hse400-project", project.ToString(System.Globalization.CultureInfo.InvariantCulture), "--code-suffix", _tag, "--apply");
        Assert.True(applied.Code == MigrationCli.Ok, applied.Error + applied.Output);
        Assert.Equal(Example.Subjects.Count, await CountMethodologiesAsync());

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
