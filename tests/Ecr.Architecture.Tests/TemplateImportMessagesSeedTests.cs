// tests/Ecr.Architecture.Tests/TemplateImportMessagesSeedTests.cs
using System.Text.RegularExpressions;
using Ecr.Application.Templates.Package.Import;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Звіт імпорту пакета шаблону локалізований ключами: кожне зауваження й причина несумісності, які створює код плану, мають
/// ключ у <see cref="TemplateImportMessages"/> і текст en/ru/kz у <c>TPLPKG-template-package.sql</c>. Нова причина без тексту —
/// червоний сторож.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально): додати в планувальник <c>Reason("newCode", …)</c> без запису в <c>ReasonCodes</c> — червоний
/// другий тест; прибрати рядок <c>ru</c> ключа з сіду — червоний перший.
/// </remarks>
public sealed class TemplateImportMessagesSeedTests
{
    private static readonly string[] Languages = ["en", "ru", "kz"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Кожен_ключ_зауваження_і_причини_має_текст_en_ru_kz_у_сіді()
    {
        var seed = File.ReadAllText(SeedPath());
        var keys = TemplateImportMessages.IssueNames.Select(n => TemplateImportMessages.IssuePrefix + n)
            .Concat(TemplateImportMessages.ReasonCodes.Select(c => TemplateImportMessages.ReasonPrefix + c))
            .ToList();

        var missing = new List<string>();
        foreach (var key in keys)
        {
            foreach (var language in Languages)
            {
                if (!Regex.IsMatch(seed, $@"\(N'{Regex.Escape(key)}', N'{language}', N'[^']+'"))
                {
                    missing.Add($"{key} [{language}]");
                }
            }
        }

        Assert.True(missing.Count == 0, "Немає тексту в TPLPKG-template-package.sql: " + string.Join("; ", missing));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Усе_що_код_імпорту_кладе_у_звіт_є_в_переліках_ключів()
    {
        var directory = Path.Combine(RepositoryRoot(), "src", "Ecr.Application", "Templates", "Package");
        var source = string.Concat(Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith("TemplateImportMessages.cs", StringComparison.Ordinal))
            .Select(File.ReadAllText));

        // `TemplateImportMessages.Issue(kind, "name", …)` — друге літеральне значення; `Reason("code", …)` — перше.
        var issueNames = Regex.Matches(source, @"TemplateImportMessages\.Issue\(\s*""[A-Za-z]+"",\s*""([A-Za-z]+)""")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        var reasonCodes = Regex.Matches(source, @"TemplateImportMessages\.Reason\(\s*""([A-Za-z]+)""")
            .Select(m => m.Groups[1].Value).Distinct().ToList();

        Assert.NotEmpty(issueNames);
        Assert.NotEmpty(reasonCodes);
        Assert.Empty(issueNames.Except(TemplateImportMessages.IssueNames));
        Assert.Empty(reasonCodes.Except(TemplateImportMessages.ReasonCodes));

        // Жодного зауваження без ключа: конструктор `new TemplateImportIssueDto(` поза фабрикою заборонений.
        Assert.DoesNotContain("new TemplateImportIssueDto(", source, StringComparison.Ordinal);

        // Неназвані коди ззовні (`permitTypeRegistryMissing` дає перейменування в плані): у переліку теж.
        Assert.Contains("permitTypeRegistryMissing", TemplateImportMessages.ReasonCodes);
    }

    private static string SeedPath()
        => Path.Combine(RepositoryRoot(), "src", "Ecr.Infrastructure", "Persistence", "Sql", "seed", "features", "TPLPKG-template-package.sql");

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln не знайдено.");
    }
}
