using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Кожна міграція EF (файл <c>yyyyMMddHHmmss_Ім'я.cs</c>; допоміжні класи без мітки — ні) має атрибут <c>[Migration("&lt;ім'я файлу&gt;")]</c>, а файл <c>.Designer.cs</c>, якщо є, — не порожній.
/// </summary>
/// <remarks>
/// ⛔ all1217-pi-data-flow (18.12): нормалізація кінців рядків обнулила <c>SourceEntityElementId.Designer.cs</c> (запис файлу
/// до читання). Збірка зелена, сторожі міграцій зелені, але без <c>[Migration]</c> EF міграцію не бачить: колонок у базі
/// немає, і впали всі серверні частини CI («Invalid column name ExternalElementId»). Сторож ловить це до пушу.
/// Мутація: обнулити будь-який <c>.Designer.cs</c> — червоне.
/// </remarks>
public sealed class MigrationDesignerGuardTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Кожна_міграція_має_атрибут_Migration_і_непорожній_Designer()
    {
        var directory = Path.Combine(RepositoryRoot(), "src", "Ecr.Infrastructure", "Persistence", "Migrations");
        var migrations = Directory.GetFiles(directory, "*.cs")
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal)
                        && Regex.IsMatch(Path.GetFileName(f), @"^\d{14}_\w+\.cs$", RegexOptions.None, TimeSpan.FromSeconds(1)))
            .ToList();

        Assert.NotEmpty(migrations);

        var problems = new List<string>();
        foreach (var file in migrations)
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            var designer = Path.Combine(directory, stem + ".Designer.cs");
            var designerText = File.Exists(designer) ? File.ReadAllText(designer) : null;

            if (designerText is not null && string.IsNullOrWhiteSpace(designerText))
            {
                problems.Add($"{stem}.Designer.cs порожній");
                continue;
            }

            var attribute = $"[Migration(\"{stem}\")]";
            if (!(designerText ?? string.Empty).Contains(attribute, StringComparison.Ordinal)
                && !File.ReadAllText(file).Contains(attribute, StringComparison.Ordinal))
            {
                problems.Add($"{stem}: немає {attribute} — EF не застосує міграцію");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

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
