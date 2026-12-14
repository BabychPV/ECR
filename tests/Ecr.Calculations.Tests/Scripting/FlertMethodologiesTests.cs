// tests/Ecr.Calculations.Tests/Scripting/FlertMethodologiesTests.cs
using System.Globalization;
using Ecr.Domain.Enums;
using Ecr.MethodologyScriptMigration.Flaring;
using Ecr.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ integ-flert-methodologies (DESIGN-pi-composition-methodology v2, L2): каталог розрахунків факелів FLERT — суб'єкти й скрипти,
/// згенеровані <c>tools/flert/gen_flert_methodologies.py</c>, — компілюється в режимі Legacy без жодної діагностики. CI — вигаданий
/// каталог <c>tools/flert/example</c>; реальний (поза git) — там, де його тека є.
/// </summary>
public sealed class FlertMethodologiesTests
{
    public static TheoryData<string, string, string> AllVersions()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var name in FlertCatalogs.Available())
        {
            foreach (var version in FlertCatalogs.ByName(name).Versions)
            {
                data.Add(name, version.Code, version.EffectiveFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllVersions))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Кожна_версія_компілюється_без_діагностик(string catalog, string code, string from)
    {
        var version = FlertCatalogs.ByName(catalog).VersionsOf(code).Single(v => v.EffectiveFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == from);
        var compilation = ScriptCompiler.Compile(version.Text, new ScriptCompileOptions(NumericMode.Legacy, IsLibrary: false));

        Assert.True(
            compilation.IsSuccess,
            $"{catalog} {code}@{from}: " + string.Join("; ", compilation.Diagnostics.Take(10).Select(d => $"{d.Line}:{d.Column} {d.Code} {d.Message}")));
    }

    [Theory]
    [MemberData(nameof(FlertCatalogs.Names), MemberType = typeof(FlertCatalogs))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Каталог_має_суб_єкти_і_версії_для_кожного(string catalog)
    {
        var flert = FlertCatalogs.ByName(catalog);

        Assert.Equal(
            ["FLERT_INT_SG", "FLERT_INT_FG", "FLERT_INT_FG_N2", "FLERT_CONT_SG", "FLERT_CONT_FG", "FLERT_TOX_SG", "FLERT_TOX_FG", "FLERT_TOX_AGR", "FLERT_TOX_SG_M", "FLERT_TOX_FG_M", "FLERT_TOX_AGR_M"],
            flert.Subjects.Select(s => s.Code));
        Assert.All(flert.Subjects, s => Assert.NotEmpty(flert.VersionsOf(s.Code)));
        Assert.All(flert.Versions, v => Assert.Contains(flert.Subjects, s => s.Code == v.Code));
        Assert.All(flert.Subjects, s => Assert.Contains(FlertMethodologies.LegacyDbPlaceholder, s.Query, StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Немає_теки_каталогу__зрозуміла_відмова_з_іменем_теки_і_командою_генератора()
    {
        var missing = Path.Combine(Path.GetTempPath(), "flert-catalog-" + Guid.NewGuid().ToString("N"));

        var error = Assert.Throws<FlertCatalogMissingException>(() => FlertCatalog.Load(missing));

        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
        Assert.Contains("gen_flert_methodologies.py", error.Message, StringComparison.Ordinal);
        Assert.Contains(FlertMethodologies.DirectoryVariable, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Тека_без_скриптів_суб_єкта__відмова_з_кодом_суб_єкта()
    {
        var dir = Directory.CreateTempSubdirectory("flert-catalog-").FullName;
        try
        {
            File.Copy(Path.Combine(FlertCatalogs.Example.Directory, FlertCatalog.SubjectsFile), Path.Combine(dir, FlertCatalog.SubjectsFile));
            Directory.CreateDirectory(Path.Combine(dir, FlertCatalog.ScriptsFolder));
            foreach (var script in Directory.GetFiles(Path.Combine(FlertCatalogs.Example.Directory, FlertCatalog.ScriptsFolder), "*.ecrs")
                         .Where(f => !Path.GetFileName(f).StartsWith("FLERT_CONT_FG@", StringComparison.Ordinal)))
            {
                File.Copy(script, Path.Combine(dir, FlertCatalog.ScriptsFolder, Path.GetFileName(script)));
            }

            var error = Assert.Throws<FlertCatalogMissingException>(() => FlertCatalog.Load(dir));

            Assert.Contains("FLERT_CONT_FG", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
