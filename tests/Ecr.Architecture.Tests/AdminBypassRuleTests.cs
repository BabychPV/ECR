// tests/Ecr.Architecture.Tests/AdminBypassRuleTests.cs
using Ecr.Application.Security;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// AC-45 (P-1130-ADMIN-LITERAL): адміністратор усього обходить заборону лише через <see cref="AccessProfile.Bypasses"/> — обхід
/// без сліду в журналі безпеки неможливий. Прямий читач <see cref="AccessProfile.AdministersAll"/> — або похідне ПРАВО, або показ.
/// </summary>
/// <remarks>
/// ⛔ Предмет: <c>if (profile.AdministersAll) …</c> поруч із забороною обходив би її мовчки — без події. Сторож (IL) тримає обидва
/// переліки явними: новий читач правила чи новий обхід — рядок тут; зниклий — теж червоно.
/// </remarks>
public sealed class AdminBypassRuleTests
{
    private const string ProfileType = "Ecr.Application.Security.AccessProfile";

    /// <summary>Читачі правила з причиною: права, які з нього ВИВОДЯТЬСЯ, і показ. Заборон тут немає.</summary>
    private static readonly Dictionary<string, string> Readers = new(StringComparer.Ordinal)
    {
        [$"{ProfileType}::get_Denies"] = "Заборони адміністратора порожні; слід — NoteBypassedDeny.",
        [$"{ProfileType}::get_Scoped"] = "Те саме для ролей з областю.",
        [$"{ProfileType}::SeesDocumentsOf"] = "Видимість (AC-44).",
        [$"{ProfileType}::RoleGrantsApplyIn"] = "Рольові права в кожному документі (AC-44).",
        [$"{ProfileType}::ApprovesAnyIn"] = "Погодження (AC-44).",
        [$"{ProfileType}::ActsAsDeputyIn"] = "Адміністратор — не заступник: слід обходу власної роботи й замок ексклюзивного зрізу лишаються (b25a).",
        [$"{ProfileType}::DocumentRoleLayers"] = "Адміністратор — не звужений заступник чи супервізор (P-1201-LIMITS): його дії йдуть обходом зі слідом.",
        [$"{ProfileType}::LevelFor"] = "Рівень Manage на проєкт; слід знятої заборони — тут же.",
        [$"{ProfileType}::Bypasses"] = "ЄДИНИЙ обхід зі слідом.",
        [$"{ProfileType}::NoteBypassedDeny"] = "Слід знятої заборони.",
        [$"{ProfileType}::ForAdministrator"] = "Профіль запиту: усі проєкти й журнал.",
        ["Ecr.Application.Security.EditRules::Effective"] = "Рівень Manage; слід знятої заборони — тут же.",
        ["Ecr.Application.Documents.EditAssignments.EditAssignmentAccess::HasWriteInAnyProject"] = "Вхід у набори виконавців (право).",
        ["Ecr.Application.Documents.EditAssignments.EditAssignmentAccess::HasReadInAnyProject"] = "Склад набору (право).",
        ["Ecr.Application.Documents.EditAssignments.EditAssignmentAccess::CanIssue"] = "Видача передач (AC-44).",
        ["Ecr.Application.Documents.EditAssignments.ListMyEditAssignmentsHandler::HandleAsync"] = "Показ: «Мої задачі» адміністратора містять усі проєкти режиму власника (слід — дія).",
        ["Ecr.Application.Documents.EditAssignments.ReassignOrphanedEditAssignmentsHandler::HandleAsync"] = "Дія: масова переприв'язка передач вимкнених видавців до власників документів (AC-19) — лише Document.AdministerAll.",
        ["Ecr.Application.Documents.CalcStatus.GetDocumentCalcStatusHandler::HandleAsync"] = "Показ: закритий місяць адміністратор перераховує — «перерахується» в чипі (P-1204-ISSUES-ONE-SOURCE), слід — дія.",
        ["Ecr.Application.Documents.GetDocumentHandler::HandleAsync"] = "Показ: ознака адміністратора на картці документа (AC-38), слід — дія.",
        ["Ecr.Application.Documents.StandIns.OwnerStandInRules::ManagesAll"] = "Action: sets a person in place of any owner; the entry and its event in the journal are the trace.",
        ["Ecr.Application.Workflow.MonthDecisionRights::ApplyAsync"] = "Показ: чи можна повернути закритий місяць (слід — дія).",
        ["Ecr.Application.Workflow.GetSubmissionTargetHandler::ForSheetAsync"] = "Показ: закриті періоди в переліку подання (слід — дія; ✎ perf-live-doc96: спільне тіло одиночного й пакетного запиту).",
        ["Ecr.Application.Security.DocumentReadScope::get_ClosesSomething"] = "The administrator has the level Manage for the project, and no denial of a part counts for them (LevelFor), so nothing is closed and the answer is the same without it; asked part by part it would leave traces of denials that nobody met.",
        ["Ecr.Application.Documents.DocumentSheetVisibility::HasRoleRestrictions"] = "Показ: адміністратора всього гранти нижче проєкту не обмежують (b25a L5, «Роль адміністратора може буквально все»).",
        ["Ecr.Infrastructure.Security.AccessDecisionService::AdministratorAsync"] = "Профіль запиту.",
        ["Ecr.Infrastructure.Security.AccessDecisionService::ReadScopeAsync"] = "Decides nothing: limits already worked out are not given to the administrator a second time, so that each use of them leaves its trace.",
        ["Ecr.Application.Integration.GetJobStatusHandler::SeesAllOfAsync"] = "Display: the whole reason of a job is for a reader who sees every sheet of the documents of its project; the administrator does.",
        ["Ecr.Application.Localization.ReadableNames::OfAsync"] = "Display: keys of many documents of one project, for a reader who sees all of them; the administrator does.",
    };

    /// <summary>Обійдені заборони: кожна — окремий виклик <see cref="AccessProfile.Bypasses"/>.</summary>
    private static readonly string[] Bypassed =
    [
        $"{ProfileType}::NoteBypassedDeny",
        "Ecr.Application.Security.EditRules::BypassesClosed",
        "Ecr.Application.Security.EditRules::HoldsStepRole",
        "Ecr.Application.Security.EditRules::IsOwnerModeApprover",
        "Ecr.Application.Documents.EditAssignments.EditAssignmentAccess::RequireReviewer",
        "Ecr.Application.Documents.DeleteDocumentHandler::EnsureNotFrozenAsync",
        "Ecr.Application.Documents.DeleteRowHandler::DeleteUnderLockAsync",
        "Ecr.Application.Documents.RecalculateDocumentHandler::RequestAsync",
        "Ecr.Application.Documents.RowLocks.RowLockRules::StateDenial",
        "Ecr.Application.Workflow.ClosedPeriodGuard::RequireNotClosedAsync",
        "Ecr.Infrastructure.Security.AccessDecisionService::Decide",
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Правило_адміністратора_читають_лише_права_з_нього_й_показ()
        => Assert.Equal(
            Readers.Keys.Order(StringComparer.Ordinal).ToList(),
            Callers("get_" + nameof(AccessProfile.AdministersAll)));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Кожна_обійдена_заборона_йде_через_обхід_зі_слідом()
        => Assert.Equal(
            Bypassed.Order(StringComparer.Ordinal).ToList(),
            Callers(nameof(AccessProfile.Bypasses)));

    /// <summary>Слід справді пишеться: одиниця роботи кличе рекордер перед комітом, контейнер його дає, читання — без нього.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Слід_пише_одиниця_роботи_і_конвеєр_його_вмикає()
    {
        Assert.Contains(
            "Ecr.Infrastructure.Persistence.UnitOfWork::BeforeCommitAsync",
            Callers(nameof(AdminBypassRecorder.WriteAsync), "Ecr.Application.Security.AdminBypassRecorder"));
        Assert.Contains(typeof(UnitOfWork).GetConstructors().Single().GetParameters(), p => p.ParameterType == typeof(AdminBypassRecorder));
        Assert.Contains(
            typeof(Ecr.Infrastructure.Security.AccessDecisionService).GetConstructors().Single().GetParameters(),
            p => p.ParameterType == typeof(AdminBypassJournal));

        var root = RepositoryRoot();
        var program = File.ReadAllText(Path.Combine(root, "src", "Ecr.Api", "Program.cs"));
        Assert.Contains("app.UseMiddleware<AdminBypassReadMiddleware>();", program, StringComparison.Ordinal);
        var di = File.ReadAllText(Path.Combine(root, "src", "Ecr.Infrastructure", "DependencyInjection.cs"));
        Assert.Contains("AddScoped<Application.Security.AdminBypassJournal>()", di, StringComparison.Ordinal);
        Assert.Contains("AddScoped<Application.Security.AdminBypassRecorder>()", di, StringComparison.Ordinal);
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

    private static List<string> Callers(string method, string type = ProfileType)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { "Ecr.Application", "Ecr.Infrastructure", "Ecr.Adapters.Excel", "Ecr.Api" })
        {
            using var module = ModuleDefinition.ReadModule(Path.Combine(AppContext.BaseDirectory, file + ".dll"));
            foreach (var m in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
            {
                if (m.Body.Instructions.Any(i => i.OpCode.Code is Code.Call or Code.Callvirt or Code.Ldftn
                                                 && i.Operand is MethodReference r
                                                 && r.DeclaringType.FullName == type
                                                 && r.Name == method))
                {
                    found.Add(Origin(m));
                }
            }
        }

        return [.. found];
    }

    /// <summary>Тип верхнього рівня і вихідний метод (крізь машини станів, замикання й локальні функції).</summary>
    private static string Origin(MethodDefinition method)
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

        return $"{type.FullName}::{name}";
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
