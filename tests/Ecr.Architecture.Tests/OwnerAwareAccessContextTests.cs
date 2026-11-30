// tests/Ecr.Architecture.Tests/OwnerAwareAccessContextTests.cs
using System.Reflection;
using Ecr.Application.Security;
using Ecr.TestKit;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// P-1129-ACCESS (дизайн §10-v2.1): кожне місце, що будує умови доступу до документа, знає ВЛАСНИКА документа — або
/// стоїть у переліку з причиною.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Предмет. У проєкті режиму власника рольові гранти діють лише у власному документі
/// (<see cref="AccessProfile.RoleGrantsApplyIn"/>). Умови без власника (<see cref="CellAccessContext.DocumentOwnerUserId"/>
/// = <c>null</c>) закриті — це безпечний бік, але й тихий дефект: власник раптом не бачить власного документа. Сторож
/// тримає перелік таких місць явним, щоб нове місце не з'явилося непоміченим.
/// </para>
/// <para>
/// ⚠ Правила (IL, як <see cref="ProjectPermissionCheckTests"/>): (1) метод, що СТВОРЮЄ <see cref="CellAccessContext"/>
/// (<c>newobj</c>/<c>initobj</c>), у тому самому вихідному методі задає <c>DocumentOwnerUserId</c>; (2) перевантаження без
/// власника (<c>DocumentReadScope.For/ForParticipant</c> без <c>documentOwnerUserId</c>, <c>EditRules.CanReadIn</c> на 8
/// параметрів, <c>EditRules.CanRead</c>) кличуть лише місця з <see cref="OwnerlessSites"/>.
/// </para>
/// </remarks>
public sealed class OwnerAwareAccessContextTests
{
    private const string ContextType = "Ecr.Application.Security.CellAccessContext";

    /// <summary>Перевантаження без власника: тип, ім'я, кількість параметрів.</summary>
    private static readonly (string Type, string Method, int Parameters)[] OwnerlessSinks =
    [
        ("Ecr.Application.Security.DocumentReadScope", "For", 3),
        ("Ecr.Application.Security.DocumentReadScope", "ForParticipant", 4),
        ("Ecr.Application.Security.EditRules", "CanReadIn", 8),
        ("Ecr.Application.Security.EditRules", "CanRead", 5),
    ];

    /// <summary>Самі правила: перевантаження без власника делегують у повні (власник = <c>null</c>, закрито).</summary>
    private static readonly HashSet<string> RuleTypes = new(StringComparer.Ordinal)
    {
        "Ecr.Application.Security.DocumentReadScope",
        "Ecr.Application.Security.EditRules",
    };

    /// <summary>
    /// Місця без власника документа — з причиною. Ключ: <c>"Тип::метод"</c>. У режимі власника вони ЗАКРИТІ (лише надання
    /// учасника): прибирай рядок разом із переходом на перевантаження з власником.
    /// </summary>
    private static readonly Dictionary<string, string> OwnerlessSites = new(StringComparer.Ordinal)
    {
        ["Ecr.Application.Workflow.ApprovalQueue.ListMyApprovalQueueHandler::Evaluate"] =
            "Порція 3a: черга «До погодження» в режимі власника (предикат store + ключ кешу меж з документом, B2). Доти — закрито.",
        ["Ecr.Application.Workflow.ReturnedSheets.ListMyReturnedSheetsHandler::Evaluate"] =
            "Порція 3a: «Повернуті мені» в режимі власника (межі й ключ кешу з документом). Доти — закрито.",
        ["Ecr.Application.Workflow.ReturnedSheets.ListMyReturnedSheetsHandler::RolesWriteSheet"] =
            "Порція 3a: «Повернуті мені» — чи пише роль аркуш (рішення черги). Доти — закрито.",
        ["Ecr.Application.Consistency.GetConsistencyIssuesHandler::WithVisibleWhereAsync"] =
            "Дизайн §2: консистентність у режимі власника — лише ViewAll (вхід `SeesDocumentsOf`); власник — follow-up [debt]. Закрито.",
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Умови_доступу_будуються_з_власником_документа()
    {
        var (violations, _) = Scan(Facts());

        Assert.True(
            violations.Count == 0,
            "Умови доступу без власника документа (P-1129-ACCESS, режим власника — закрито). Передай власника "
            + "(`DocumentOwnerUserId`, перевантаження з `documentOwnerUserId`) або допиши місце в OwnerlessSites з причиною:"
            + Environment.NewLine + string.Join(Environment.NewLine, violations.Order(StringComparer.Ordinal)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Перелік_винятків_не_застарів()
    {
        var (_, hits) = Scan(Facts());

        var stale = OwnerlessSites.Keys.Where(k => !hits.Contains(k)).Order(StringComparer.Ordinal).ToList();
        Assert.True(stale.Count == 0, "Винятки без відповідного місця — прибери: " + string.Join(", ", stale));
    }

    /// <summary>Сито бачить і створення умов, і виклики без власника — інакше зламаний пошук дав би зелений тест.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Сито_бачить_місця_і_червоніє_без_власника()
    {
        var facts = Facts().ToList();

        // Бойова служба будує умови й задає власника.
        Assert.Contains(facts, f => f.Site.StartsWith("Ecr.Infrastructure.Security.AccessDecisionService::", StringComparison.Ordinal)
                                    && f.CreatesContext && f.SetsOwner);
        Assert.True(facts.Count(f => f.CreatesContext) >= 5, "сито не бачить створення умов");

        // Мутація правила: те саме місце без задання власника — порушення.
        var mutated = facts
            .Select(f => f.Site.StartsWith("Ecr.Infrastructure.Security.AccessDecisionService::", StringComparison.Ordinal)
                ? f with { SetsOwner = false }
                : f)
            .ToList();
        Assert.Contains(Scan(mutated).Violations, v => v.Contains("AccessDecisionService::", StringComparison.Ordinal));

        var withOwnerless = facts.Append(new SiteFact("Ecr.Application.Fake::HandleAsync", false, false, true)).ToList();
        Assert.Contains(Scan(withOwnerless).Violations, v => v.Contains("Ecr.Application.Fake::HandleAsync", StringComparison.Ordinal));
    }

    /// <summary>Одне вихідне місце: чи створює умови, чи задає власника, чи кличе перевантаження без власника.</summary>
    private sealed record SiteFact(string Site, bool CreatesContext, bool SetsOwner, bool CallsOwnerless);

    private static (List<string> Violations, HashSet<string> Hits) Scan(IEnumerable<SiteFact> facts)
    {
        var violations = new List<string>();
        var hits = new HashSet<string>(StringComparer.Ordinal);

        foreach (var site in facts.GroupBy(f => f.Site, StringComparer.Ordinal))
        {
            var creates = site.Any(f => f.CreatesContext);
            var setsOwner = site.Any(f => f.SetsOwner);
            var ownerless = site.Any(f => f.CallsOwnerless);
            if (!(creates && !setsOwner) && !ownerless)
            {
                continue;
            }

            if (OwnerlessSites.ContainsKey(site.Key))
            {
                hits.Add(site.Key);
                continue;
            }

            violations.Add(
                $"  {site.Key}: " + (ownerless ? "перевантаження без власника" : "умови доступу без DocumentOwnerUserId"));
        }

        return (violations, hits);
    }

    private static IEnumerable<SiteFact> Facts()
    {
        Assembly[] assemblies =
        [
            typeof(AccessProfile).Assembly,
            typeof(Ecr.Infrastructure.Persistence.EcrDbContext).Assembly,
            typeof(Ecr.Api.Controllers.SecurityController).Assembly,
            typeof(Ecr.Adapters.Excel.ExcelImporter).Assembly,
        ];

        foreach (var assembly in assemblies)
        {
            using var module = ModuleDefinition.ReadModule(assembly.Location);

            foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
            {
                var (owner, name) = Origin(method);
                if (RuleTypes.Contains(owner))
                {
                    continue;
                }

                // ⚠ Структуру в локальну змінну компілятор будує `call .ctor` за адресою (не `newobj`); `initobj` пише і
                // `default(CellAccessContext) with { ProjectId = … }`, і обнулення полів машини станів — тому `initobj`
                // рахується створенням лише разом із заданням `ProjectId` у тому самому методі.
                var creates = false;
                var zeroed = false;
                var setsProject = false;
                var setsOwner = false;
                var ownerless = false;
                foreach (var instruction in method.Body.Instructions)
                {
                    switch (instruction.Operand)
                    {
                        case MethodReference m when instruction.OpCode.Code is Code.Newobj or Code.Call
                                                    && m.Name == ".ctor"
                                                    && m.DeclaringType.FullName == ContextType:
                            creates = true;
                            break;
                        case TypeReference t when instruction.OpCode.Code == Code.Initobj && t.FullName == ContextType:
                            zeroed = true;
                            break;
                        case MethodReference m when m.DeclaringType.FullName == ContextType && m.Name == "set_ProjectId":
                            setsProject = true;
                            break;
                        case MethodReference m when m.DeclaringType.FullName == ContextType
                                                    && m.Name == "set_DocumentOwnerUserId":
                            setsOwner = true;
                            break;
                        case MethodReference m when OwnerlessSinks.Any(s => s.Type == m.DeclaringType.FullName
                                                                             && s.Method == m.Name
                                                                             && s.Parameters == m.Parameters.Count):
                            ownerless = true;
                            break;
                    }
                }

                creates |= zeroed && setsProject;
                if (creates || setsOwner || ownerless)
                {
                    yield return new SiteFact($"{owner}::{name}", creates, setsOwner, ownerless);
                }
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
