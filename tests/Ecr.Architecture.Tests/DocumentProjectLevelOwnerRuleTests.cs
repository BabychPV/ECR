// tests/Ecr.Architecture.Tests/DocumentProjectLevelOwnerRuleTests.cs
using System.Reflection;
using Ecr.Application.Security;
using Ecr.TestKit;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// P-1129-ACCESS (порція 3b, AC-14, огляд R3 MED): обробник документа не бере рівень ролі на ПРОЄКТ напряму
/// (<see cref="AccessProfile.LevelFor"/>) — лише через правило власника (<see cref="AccessProfile.ProjectLevelForDocument"/>)
/// або з причиною в переліку.
/// </summary>
/// <remarks>
/// ⛔ Предмет. У режимі власника рольові гранти діють лише у власному документі або з <c>Document.ViewAll</c>.
/// <c>LevelFor(ResourceKind.Project, …)</c> цього не знає: обробник, що вирішує ним про конкретний документ, у режимі
/// власника пускав би будь-кого з роллю на проєкт (fail-OPEN — так було в зміні ключа, копії аркуша, видаленні,
/// перерахунку). Сторож тримає перелік прямих викликів явним: нове місце — або правило власника, або рядок із причиною.
/// ⚠ IL (як <see cref="OwnerAwareAccessContextTests"/>): виклик <c>AccessProfile::LevelFor</c> у методі типу з простору
/// <c>Ecr.Application.Documents</c> (та обраних проєктних політик), вихідний метод — крізь машини станів і замикання.
/// </remarks>
public sealed class DocumentProjectLevelOwnerRuleTests
{
    private const string ProfileType = "Ecr.Application.Security.AccessProfile";

    /// <summary>Простори/типи, де рівень проєкту вирішує про КОНКРЕТНИЙ документ (або про всі документи проєкту).</summary>
    private static readonly string[] Scopes =
    [
        "Ecr.Application.Documents.",
        "Ecr.Application.Calculations.RecalculationGrantPolicy",
    ];

    /// <summary>Прямі виклики з причиною. Ключ: <c>"Тип::метод"</c>.</summary>
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["Ecr.Application.Documents.CreateDocumentHandler::HandleAsync"] =
            "Створення: документа (і власника) ще немає — рішення рівня проєкту; у режимі власника створює роль на проєкт (MayOwnDocumentsIn).",
        ["Ecr.Application.Documents.GetDocumentTemplateHandler::HandleAsync"] =
            "Шаблон для СТВОРЕННЯ документа в проєкті — рішення рівня проєкту, документа ще немає.",
        ["Ecr.Application.Documents.ListDocumentsHandler::ReadableProjects"] =
            "Перелік «повних» проєктів: у режимі власника проєкт без Document.ViewAll відкидається в тому самому виразі.",
        ["Ecr.Application.Documents.VersionMigration.MigrateDocumentVersionHandler::RequireProjectManage"] =
            "Перенос версії — операція над усіма документами проєкту: у режимі власника лише з Document.ViewAll (той самий вираз).",
        ["Ecr.Application.Calculations.RecalculationGrantPolicy::RequireProjectGrant"] =
            "Перерахунок проєкту — над документами всіх власників: у режимі власника без Document.ViewAll рівень = None.",
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Обробники_документа_беруть_рівень_проєкту_лише_через_правило_власника()
    {
        var violations = Violations(Sites());

        Assert.True(
            violations.Count == 0,
            "LevelFor(ResourceKind.Project, …) в обробнику документа повз правило власника (P-1129-ACCESS AC-14, у режимі "
            + "власника — fail-open). Переходь на AccessProfile.ProjectLevelForDocument(projectId, власник) або допиши місце "
            + "в Allowed з причиною:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Перелік_винятків_не_застарів()
    {
        var sites = Sites().ToHashSet(StringComparer.Ordinal);
        var stale = Allowed.Keys.Where(k => !sites.Contains(k)).Order(StringComparer.Ordinal).ToList();

        Assert.True(stale.Count == 0, "Винятки без відповідного виклику — прибери: " + string.Join(", ", stale));
    }

    /// <summary>Сито бачить виклики — інакше зламаний пошук дав би зелений тест.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Сито_бачить_виклики_і_червоніє_на_новому()
    {
        var sites = Sites().ToList();

        // Дозволені виклики справді знаходяться (ReadableProjects — синхронний метод без машини станів).
        Assert.Contains("Ecr.Application.Documents.ListDocumentsHandler::ReadableProjects", sites);

        // Новий обробник документа з прямим рівнем проєкту — порушення.
        Assert.Contains(
            "  Ecr.Application.Documents.FakeHandler::HandleAsync",
            Violations([.. sites, "Ecr.Application.Documents.FakeHandler::HandleAsync"]));
    }

    private static List<string> Violations(IEnumerable<string> sites)
        => [.. sites.Distinct(StringComparer.Ordinal)
            .Where(s => !Allowed.ContainsKey(s))
            .Order(StringComparer.Ordinal)
            .Select(s => "  " + s)];

    private static IEnumerable<string> Sites()
    {
        Assembly assembly = typeof(AccessProfile).Assembly;
        using var module = ModuleDefinition.ReadModule(assembly.Location);

        foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
        {
            var (owner, name) = Origin(method);
            if (!Scopes.Any(s => owner.StartsWith(s, StringComparison.Ordinal)))
            {
                continue;
            }

            if (method.Body.Instructions.Any(i => i.OpCode.Code is Code.Call or Code.Callvirt
                                                  && i.Operand is MethodReference m
                                                  && m.DeclaringType.FullName == ProfileType
                                                  && m.Name == nameof(AccessProfile.LevelFor)))
            {
                yield return $"{owner}::{name}";
            }
        }
    }

    /// <summary>Тип верхнього рівня і вихідний метод (крізь машини станів і замикання).</summary>
    private static (string Owner, string Method) Origin(MethodDefinition method)
    {
        var type = method.DeclaringType;
        var name = SourceName(method.Name) ?? method.Name;

        while (type.DeclaringType is not null)
        {
            if (SourceName(type.Name) is { Length: > 0 } fromType)
            {
                name = fromType;
            }

            type = type.DeclaringType;
        }

        return (type.FullName, name);
    }

    private static string? SourceName(string name)
    {
        var open = 0;
        while (open < name.Length && name[open] == '<')
        {
            open++;
        }

        var close = name.IndexOf('>', StringComparison.Ordinal);
        return open == 0 || close <= open ? null : name[open..close];
    }
}
