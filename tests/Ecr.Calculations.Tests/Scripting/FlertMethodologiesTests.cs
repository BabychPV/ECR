// tests/Ecr.Calculations.Tests/Scripting/FlertMethodologiesTests.cs
using Ecr.Domain.Enums;
using Ecr.MethodologyScriptMigration.Flaring;
using Ecr.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ integ-flert-methodologies (DESIGN-pi-composition-methodology v2, L2): каталог розрахунків факелів FLERT — суб'єкти й
/// згенеровані скрипти (<c>tools/flert</c>) — компілюється в режимі Legacy без жодної діагностики й дає виходи старих таблиць.
/// </summary>
public sealed class FlertMethodologiesTests
{
    public static TheoryData<string, string> AllVersions()
    {
        var data = new TheoryData<string, string>();
        foreach (var version in FlertMethodologies.Versions)
        {
            data.Add(version.Code, version.EffectiveFrom.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllVersions))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Кожна_версія_компілюється_без_діагностик(string code, string from)
    {
        var version = FlertMethodologies.VersionsOf(code).Single(v => v.EffectiveFrom.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) == from);
        var compilation = ScriptCompiler.Compile(version.Text, new ScriptCompileOptions(NumericMode.Legacy, IsLibrary: false));

        Assert.True(
            compilation.IsSuccess,
            $"{code}@{from}: " + string.Join("; ", compilation.Diagnostics.Take(10).Select(d => $"{d.Line}:{d.Column} {d.Code} {d.Message}")));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Каталог_має_суб_єкти_і_версії_для_кожного()
    {
        Assert.Equal(
            ["FLERT_INT_SG", "FLERT_INT_FG", "FLERT_INT_FG_N2", "FLERT_CONT_SG", "FLERT_CONT_FG"],
            FlertMethodologies.Subjects.Select(s => s.Code));
        Assert.All(FlertMethodologies.Subjects, s => Assert.NotEmpty(FlertMethodologies.VersionsOf(s.Code)));
        Assert.All(FlertMethodologies.Versions, v => Assert.Contains(FlertMethodologies.Subjects, s => s.Code == v.Code));
    }
}
