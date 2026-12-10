using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ fx-calc-subject-followups AC-11: права логіна джерела FLERT на таблиці подій факелів старої системи (<c>AF_Flarings*</c>,
/// суб'єкти <c>FLERT_*</c>) — не служби ECR, тож не в <c>ServiceAccountGrants</c> і не в генерованому блоці. Тому сторож:
/// той самий набір <c>GRANT SELECT</c> стоїть і в інструкції встановлення (п. 2.9), і в runbook (п. 4.3), де DBA шукає права
/// FLERT; ручна копія, що відстала, — червоне.
/// </summary>
public sealed partial class FlertSourceGrantsRunbookTests
{
    private static readonly string[] Docs = ["docs/build/11-install-guide.md", "docs/admin/operations-runbook.md"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Права_на_AF_Flarings_однакові_в_інструкції_встановлення_і_runbook()
    {
        var root = SolutionRoot();
        var sets = Docs.ToDictionary(
            d => d,
            d => FlaringGrant().Matches(File.ReadAllText(Path.Combine(root, d))).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal));

        Assert.All(sets, s => Assert.True(s.Value.Count >= 3, $"{s.Key}: GRANT SELECT на AF_Flarings* — {s.Value.Count} з 3"));
        Assert.True(
            sets[Docs[0]].SetEquals(sets[Docs[1]]),
            $"{Docs[0]}: [{string.Join(", ", sets[Docs[0]])}]; {Docs[1]}: [{string.Join(", ", sets[Docs[1]])}]");
    }

    [GeneratedRegex(@"GRANT SELECT ON OBJECT::\[dbo\]\.\[(AF_Flarings\w+)\] TO", RegexOptions.CultureInvariant)]
    private static partial Regex FlaringGrant();

    private static string SolutionRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Немає Ecr.sln.");
    }
}
