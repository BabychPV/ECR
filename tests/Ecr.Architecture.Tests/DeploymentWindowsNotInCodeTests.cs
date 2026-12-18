using System.Reflection;
using System.Text.RegularExpressions;
using Ecr.Application.Health.JobWindows;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ огляд #1307 (HIGH, integ-job-windows-screen): вікна викладки майданчика — ДАНІ (<c>sys_ecr.SystemSetting</c>
/// <c>Jobs.DeploymentWindows</c>, початкове — <c>appsettings</c> <c>Jobs:DeploymentWindows</c>), не код. Сторож тримає: (1) у коді
/// екрана часу задач немає жодного вбудованого переліку вікон (ні властивості-переліку, ні <c>new TimeSpan(…)</c>); (2) у
/// <c>src/**/*.cs|ts|tsx</c> немає літералів вікон майданчика, які раніше жили в <c>JobWindowCatalog.DeploymentWindows</c>.
/// </summary>
/// <remarks>
/// Мутація: повернути <c>public static IReadOnlyList&lt;JobWindow&gt; DeploymentWindows { get; } = [new(new TimeSpan(2, 0, 0), …)]</c>
/// у <c>JobWindowCatalog</c> — червоніє перший тест (перевірено, 1/2); повернути вікна рядком (<c>"02:00-02:45"</c> у
/// <c>.cs</c>/<c>.ts</c>) — другий.
/// </remarks>
public sealed partial class DeploymentWindowsNotInCodeTests
{
    /// <summary>Вікна, які стояли в коді до огляду #1307 (рядок у формі <see cref="JobWindow.ToString"/>).</summary>
    private static readonly string[] FormerLiterals = ["02:00-02:45", "03:15-04:15"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Requirement", "integ-job-windows-screen")]
    public void Типи_екрана_часу_задач_не_тримають_вбудованого_переліку_вікон()
    {
        var types = typeof(JobWindowCatalog).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(JobWindowCatalog).Namespace)
            .ToList();
        Assert.NotEmpty(types);

        var builtIn = types
            .SelectMany(t => t.GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(p => typeof(IEnumerable<JobWindow>).IsAssignableFrom(p.PropertyType))
                .Select(p => $"{t.Name}.{p.Name}")
                .Concat(t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(f => typeof(IEnumerable<JobWindow>).IsAssignableFrom(f.FieldType))
                    .Select(f => $"{t.Name}.{f.Name}")))
            .ToList();
        Assert.True(builtIn.Count == 0, "Вбудований перелік вікон у коді (огляд #1307 — лише дані): " + string.Join(", ", builtIn));

        var folder = Path.Combine(SourceTree.Root, "src", "Ecr.Application", "Health", "JobWindows");
        var files = Directory.GetFiles(folder, "*.cs");
        Assert.NotEmpty(files);
        var constructed = files
            .Where(f => TimeSpanLiteral().IsMatch(File.ReadAllText(f)))
            .Select(Path.GetFileName)
            .ToList();
        Assert.True(constructed.Count == 0, "Час із числових літералів у коді екрана часу задач: " + string.Join(", ", constructed));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Requirement", "integ-job-windows-screen")]
    public void Вікна_викладки_майданчика_не_записані_в_коді()
    {
        // ⛔ Самоперевірка: пошук бачить літерал (інакше зелене ні про що).
        Assert.True(Contains("x = \"02:00-02:45\";"));
        Assert.False(Contains("x = \"02:00-02:50\";"));

        var hits = SourceTree.Walk(Path.Combine(SourceTree.Root, "src"))
            .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                        || f.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                        || f.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.Replace('\\', '/').Contains("/__tests__/", StringComparison.Ordinal)
                        && !f.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)
                        && !f.EndsWith(".test.tsx", StringComparison.OrdinalIgnoreCase)
                        && !f.Replace('\\', '/').Contains("/e2e/", StringComparison.Ordinal))
            .Where(f => Contains(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'))
            .ToList();

        Assert.True(hits.Count == 0, "Вікна викладки — дані (Jobs:DeploymentWindows / екран «Schedules»), не код: " + string.Join(", ", hits));
    }

    private static bool Contains(string text) => FormerLiterals.Any(l => text.Contains(l, StringComparison.Ordinal));

    [GeneratedRegex(@"new\s+TimeSpan\s*\(\s*\d")]
    private static partial Regex TimeSpanLiteral();
}
