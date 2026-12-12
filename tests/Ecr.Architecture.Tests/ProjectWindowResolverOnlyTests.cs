// tests/Ecr.Architecture.Tests/ProjectWindowResolverOnlyTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ project-window (план 12.12, етап 2, §2 п. 2): вікно проєкту рахує ЛИШЕ <c>IProjectWindowResolver</c> — прямий
/// виклик <c>YearGraceWindow.For(…)</c> у продуктовому коді (<c>src/</c>) дозволений тільки в його реалізації.
/// </summary>
/// <remarks>
/// ⛔ Доти вікно року будувалося приблизно в сімнадцяти місцях одним і тим самим викликом із
/// <c>Project.YearGraceOffsetDays</c>. Після M1 зміщення проєкту може бути «як у системі» (NULL), і кожен прямий виклик
/// повз резолвер мусив би сам згадати про системне типове — забутий виклик дав би інше вікно в одному з рішень (правка
/// дозволена, а задача станів уже закрила місяць).
/// <para>
/// Тести домену (<c>tests/Ecr.Domain.Tests</c>) перевіряють сам примітив <c>YearGraceWindow.For</c> і під сторож не
/// потрапляють: він дивиться лише в <c>src/</c>. Коментарі й рядкові літерали вирізано (<see cref="SourceTree.CodeLines"/>).
/// Мутаційний доказ (локально): повернути <c>YearGraceWindow.For(project.PeriodEnd, 45, zone)</c> у
/// <c>ArchiveJob.cs</c> — червоне.
/// </para>
/// </remarks>
public sealed partial class ProjectWindowResolverOnlyTests
{
    /// <summary>Єдиний дозволений файл — чиста реалізація резолвера.</summary>
    private const string ResolverFile = "src/Ecr.Application/Projects/ProjectWindowResolver.cs";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "project-window")]
    public void YearGraceWindow_For_кличе_лише_резолвер_вікна_проєкту()
    {
        var files = SourceTree.Production();
        Assert.True(files.Count > 100, $"знайдено лише {files.Count} файлів — сторож дивиться не туди");

        var resolver = files.SingleOrDefault(f => f.Path == ResolverFile);
        Assert.True(resolver is not null, $"{ResolverFile} не знайдено — сторож дивиться не туди");
        Assert.True(Calls(resolver).Count == 1, $"{ResolverFile}: очікувано рівно один виклик YearGraceWindow.For — сканер зламано");

        var offenders = files
            .Where(f => f.Path != ResolverFile)
            .SelectMany(f => Calls(f).Select(line => $"{f.Path}:{line}"))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "YearGraceWindow.For поза IProjectWindowResolver — вікно проєкту рахується повз системне типове зміщення. "
            + "Бери IProjectWindowResolver (ProjectWindowResolution.ResolveAsync / Resolve(…).Grace):\n"
            + string.Join("\n", offenders));
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "project-window")]
    [InlineData("var w = YearGraceWindow.For(p.PeriodEnd, 45, zone);", 1)]
    [InlineData("var w = Domain.Services.YearGraceWindow.For(\n    p.PeriodEnd, 45, zone);", 1)]
    [InlineData("var w = Ecr.Domain.Services.YearGraceWindow . For (end, 0, z);", 1)]
    [InlineData("// YearGraceWindow.For(p.PeriodEnd, 45, zone);\nvar x = 1;", 0)]
    [InlineData("/// <see cref=\"YearGraceWindow.For\"/>\nvar x = 1;", 0)]
    [InlineData("var s = \"YearGraceWindow.For(\";", 0)]
    [InlineData("public static YearGraceWindow For(DateOnly projectEnd, int days, TimeZoneInfo zone)", 0)]
    public void Сканер_бачить_виклик_і_не_чіпає_коментарі_літерали_й_оголошення(string code, int expected)
        => Assert.Equal(expected, Calls(new SourceFile("src/Sample/Sample.cs", code)).Count);

    private static List<int> Calls(SourceFile file)
        => [.. file.CodeLines().Where(l => Call().IsMatch(l.Text)).Select(l => l.Line)];

    [GeneratedRegex(@"\bYearGraceWindow\s*\.\s*For\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex Call();
}
