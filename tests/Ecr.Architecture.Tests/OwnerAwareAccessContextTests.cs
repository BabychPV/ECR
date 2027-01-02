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
/// (<c>newobj</c>/<c>initobj</c>), у тому самому вихідному методі задає <c>DocumentOwnerUserId</c> і
/// <c>DocumentId</c>; (2) перевантаження без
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

    /// <summary>The overloads without an owner themselves: they hand over to the full ones and are not looked at.</summary>
    private static bool IsOwnerlessSink(MethodReference method)
        => OwnerlessSinks.Any(s => s.Type == method.DeclaringType.FullName && s.Method == method.Name && s.Parameters == method.Parameters.Count);

    /// <summary>
    /// Місця без власника документа — з причиною. Ключ: <c>"Тип::метод"</c>. У режимі власника вони ЗАКРИТІ (лише надання
    /// учасника): прибирай рядок разом із переходом на перевантаження з власником.
    /// </summary>
    private static readonly Dictionary<string, string> OwnerlessSites = new(StringComparer.Ordinal)
    {
        // ✎ 30.11 (порція 3a): черги «До погодження» й «Повернуті мені» задають власника (рядки прибрано).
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

    /// <summary>
    /// ✎ AC-16: гранулярність до місця створення — метод, що задає власника одним умовам і пропускає в інших, —
    /// порушення; метод, що задає обом, — ні. Справжній IL зразків нижче (не підроблені факти).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Один_з_двох_умов_без_власника_порушення()
    {
        using var module = ModuleDefinition.ReadModule(typeof(OwnerAwareSamples).Assembly.Location);
        var samples = module.GetType(typeof(OwnerAwareSamples).FullName!.Replace('+', '/'));

        var facts = FactsOf(samples.Methods).ToDictionary(f => f.Site.Split("::")[1], StringComparer.Ordinal);

        Assert.True(facts[nameof(OwnerAwareSamples.OneOfTwoWithoutOwner)].CreatesContext);
        Assert.False(facts[nameof(OwnerAwareSamples.OneOfTwoWithoutOwner)].SetsOwner);
        Assert.False(facts[nameof(OwnerAwareSamples.SecondWithoutOwner)].SetsOwner);
        Assert.True(facts[nameof(OwnerAwareSamples.BothWithOwner)].SetsOwner);
        Assert.True(facts[nameof(OwnerAwareSamples.OwnerWithoutDocument)].CreatesContext);
        Assert.False(facts[nameof(OwnerAwareSamples.OwnerWithoutDocument)].SetsOwner);
        Assert.True(facts[nameof(OwnerAwareSamples.DefaultWithOwner)].SetsOwner);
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
                $"  {site.Key}: " + (ownerless ? "перевантаження без власника" : "умови доступу без DocumentOwnerUserId чи DocumentId"));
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

            foreach (var fact in FactsOf(module.GetTypes().SelectMany(t => t.Methods)))
            {
                yield return fact;
            }
        }
    }

    /// <summary>
    /// ✎ AC-16 (огляд R3 LOW): факти по КОЖНОМУ місцю створення умов, а не по методу цілком — метод, що задає власника
    /// одним умовам і пропускає в інших, тепер порушення (раніше «хоч одне задання власника в методі» прикривало решту).
    /// </summary>
    /// <remarks>
    /// ⚠ Структуру в локальну змінну компілятор будує <c>call .ctor</c> за адресою (не <c>newobj</c>); <c>initobj</c> пише і
    /// <c>default(CellAccessContext) with { ProjectId = … }</c>, і обнулення полів машини станів — тому <c>initobj</c>
    /// рахується створенням лише разом із заданням <c>ProjectId</c> до наступного створення. Власник належить ОСТАННІМ
    /// створеним умовам (ініціалізатор об'єкта йде одразу за конструктором). Метод «задає власника» лише тоді, коли
    /// його задано КОЖНИМ умовам, створеним у ньому.
    /// </remarks>
    private static IEnumerable<SiteFact> FactsOf(IEnumerable<MethodDefinition> methods)
    {
        foreach (var method in methods.Where(m => m.HasBody))
        {
            var (owner, name) = Origin(method);
            if (IsOwnerlessSink(method))
            {
                continue;
            }

            var created = 0;
            var owned = 0;
            var hasOwner = false;     // the last conditions made have the owner
            var hasDocument = false;  // and the document itself
            var pendingZero = false;  // initobj, ще не підтверджений set_ProjectId
            var setsOwnerAnywhere = false;
            var ownerless = false;

            void Create()
            {
                created++;
                hasOwner = hasDocument = false;
            }

            void Set(ref bool part, bool other)
            {
                if (created > 0 && !part)
                {
                    part = true;
                    owned += other ? 1 : 0;
                }
            }

            foreach (var instruction in method.Body.Instructions)
            {
                switch (instruction.Operand)
                {
                    case MethodReference m when instruction.OpCode.Code is Code.Newobj or Code.Call
                                                && m.Name == ".ctor"
                                                && m.DeclaringType.FullName == ContextType:
                        pendingZero = false;
                        Create();
                        break;
                    case TypeReference t when instruction.OpCode.Code == Code.Initobj && t.FullName == ContextType:
                        pendingZero = true;
                        break;
                    case MethodReference m when m.DeclaringType.FullName == ContextType && m.Name == "set_ProjectId":
                        if (pendingZero)
                        {
                            pendingZero = false;
                            Create();
                        }

                        break;
                    case MethodReference m when m.DeclaringType.FullName == ContextType
                                                && m.Name == "set_DocumentOwnerUserId":
                        setsOwnerAnywhere = true;
                        Set(ref hasOwner, hasDocument);
                        break;
                    case MethodReference m when m.DeclaringType.FullName == ContextType && m.Name == "set_DocumentId":
                        Set(ref hasDocument, hasOwner);
                        break;
                    case MethodReference m when IsOwnerlessSink(m):
                        ownerless = true;
                        break;
                }
            }

            var creates = created > 0;
            if (creates || setsOwnerAnywhere || ownerless)
            {
                yield return new SiteFact($"{owner}::{name}", creates, creates ? owned == created : setsOwnerAnywhere, ownerless);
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

    /// <summary>Зразки IL для <see cref="Один_з_двох_умов_без_власника_порушення"/> (не викликаються).</summary>
    internal static class OwnerAwareSamples
    {
        public static (CellAccessContext A, CellAccessContext B) OneOfTwoWithoutOwner(int project, int owner)
            => (new CellAccessContext(project, 1, 0, 0, default, false, default, default, false, false, false) { SheetCode = "S" },
                new CellAccessContext(project, 2, 0, 0, default, false, default, default, false, false, false) { DocumentOwnerUserId = owner, DocumentId = 1 });

        public static (CellAccessContext A, CellAccessContext B) SecondWithoutOwner(int project, int owner)
            => (new CellAccessContext(project, 1, 0, 0, default, false, default, default, false, false, false) { DocumentOwnerUserId = owner, DocumentId = 1 },
                new CellAccessContext(project, 2, 0, 0, default, false, default, default, false, false, false) { SheetCode = "S" });

        public static (CellAccessContext A, CellAccessContext B) BothWithOwner(int project, int owner)
            => (new CellAccessContext(project, 1, 0, 0, default, false, default, default, false, false, false) { DocumentOwnerUserId = owner, DocumentId = 1 },
                new CellAccessContext(project, 2, 0, 0, default, false, default, default, false, false, false) { SheetCode = "S", DocumentOwnerUserId = owner, DocumentId = 2 });

        public static CellAccessContext DefaultWithOwner(int project, int owner)
            => default(CellAccessContext) with { ProjectId = project, DocumentOwnerUserId = owner, DocumentId = 1 };

        public static CellAccessContext OwnerWithoutDocument(int project, int owner)
            => default(CellAccessContext) with { ProjectId = project, DocumentOwnerUserId = owner };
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
