using System.Reflection;
using System.Text.RegularExpressions;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Цілісність контракту: те, що оголошене, має існувати, а те, що існує, —
/// бути оголошеним.
/// </summary>
public sealed class ContractIntegrityTests
{
    /// <summary>
    /// Порти, у яких реалізацій свідомо більше однієї.
    /// </summary>
    /// <remarks>
    /// Резолвляться як колекція, а не як одиничний сервіс: транспортів
    /// зовнішніх даних два (SQL-клієнт і Web API), а модулів розрахунку може
    /// не бути жодного — і відсутність не має ламати систему (K-1).
    ///
    /// <c>IBackgroundJob</c> тут за іншою причиною: це точка розширення за
    /// побудовою. Кожна фонова задача — окрема реалізація, і їх рівно стільки,
    /// скільки задач (архівація, збір, перевірка інваріантів, стан періодів,
    /// сповіщення, запас партицій, пошук осиротілих рядків).
    ///
    /// ✎ P-1126-SRCCRED: <c>IConnectionPoolReset</c> — по реалізації на кожен драйвер (SqlClient і ODBC), резолвиться
    /// колекцією: після заміни пароля джерела скидаються пули ВСІХ драйверів процесу (R-20).
    ///
    /// integ-recalc-self-heal: <c>IRecalcIntentHandler</c> — one handler per recalculation intent kind (A1–A4), resolved as
    /// a collection by the outbox dispatcher.
    /// </remarks>
    private static readonly string[] Plural =
        ["IExternalDataSource", "ICalculationModule", "IBackgroundJob", "IConnectionPoolReset", "IRecalcIntentHandler"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Кожен_порт_має_рівно_одну_реалізацію_окрім_явно_множинних()
    {
        var ports = SourceTree.Production("Ecr.Application")
            .Where(f => f.Path.Contains("/Ports/", StringComparison.Ordinal))
            .SelectMany(f => Regex.Matches(f.Text, @"public interface (I\w+)")
                                  .Select(m => m.Groups[1].Value))
            .ToList();

        Assert.NotEmpty(ports);

        // ⚠ Шукаються саме ОГОЛОШЕННЯ КЛАСІВ, а не згадки імені. Наївне
        // «двокрапка і десь поруч ім'я» ловить XML-документацію і
        // перелічення в коментарях: IBackgroundJob давав 11 «реалізацій»,
        // жодної з яких не існує.
        var declarations = SourceTree
            .Production("Ecr.Infrastructure", "Ecr.Adapters.PiAf", "Ecr.Adapters.Sql",
                        "Ecr.Adapters.Excel", "Ecr.Expressions", "Ecr.Calculations", "Ecr.Api")
            .SelectMany(f => Regex.Matches(f.Text, @"(?m)^\s*(?:public|internal)\s+(?:sealed\s+)?class\s+\w+[^\n{{]*:\s*([^\n{{]+)")
                                  .Select(m => m.Groups[1].Value))
            .ToList();

        var counts = ports.ToDictionary(
            port => port,
            port => declarations.Count(
                d => Regex.IsMatch(d, $@"\b{port}\b")));

        // ⚠ ДВІ реалізації одного порту без явного дозволу — це або забутий
        // прототип, або дві правди про одне й те саме. DI резолвить останню
        // зареєстровану, і яку саме — залежить від порядку рядків.
        var duplicated = counts
            .Where(kv => kv.Value > 1 && !Plural.Contains(kv.Key, StringComparer.Ordinal))
            .Select(kv => $"{kv.Key}: {kv.Value}")
            .ToList();

        Assert.Empty(duplicated);
    }

    /// <summary>
    /// Коди, названі в контракті, яких сьогодні не кидає жоден шлях.
    /// </summary>
    /// <remarks>
    /// ⛔ Це НЕ виняток «щоб зелене». Кожен рядок — визнаний факт із причиною,
    /// і сторож стежить за списком у ДВА боки: код звідси, який почали
    /// кидати, зобов'язаний зі списку зникнути. Без цього бронь тихо
    /// перетворилася б на дірку, крізь яку пролізе будь-який мертвий код.
    ///
    /// ⚠ Причини різні і їх не можна плутати:
    /// <list type="bullet">
    /// <item><c>ECR-CELL-4222</c> — сценарій живий, але доїжджає іншим кодом:
    /// межі довідника перевіряє <c>ColumnDef.ValidateValue</c>
    /// (<c>ECR-CELL-0422</c>). Кандидат на вилучення з контракту.</item>
    /// </list>
    ///
    /// ⚠ <c>ECR-UOM-4221</c> зі списку ПІШОВ (AN-13, ФВ-16.5): порушення
    /// <c>CK_Conv_SameDimension</c> тепер віддається як 422 з цим кодом
    /// (арм <c>DbUpdateException</c> у <c>ExceptionHandlingMiddleware</c>).
    ///
    /// ⚠ <c>ECR-SIM-0403</c> зі списку ПІШОВ (V-06): запис під симуляцією тепер
    /// відхиляє <c>SimulationReadOnlyMiddleware</c> саме цим кодом, до обробника.
    ///
    /// ⚠ <c>ECR-SCHM-0422</c> зі списку ПІШОВ: ФВ-7.5 має свою операцію —
    /// <c>MigrateDocumentVersionHandler</c> кидає його, коли режим переносу не
    /// має стратегії для змін (втрата даних, змінене тлумачення значень).
    ///
    /// ⚠ <c>ECR-SCHM-0409</c> зі списку ПІШОВ: ФВ-7.4 доведена до відмови
    /// операції в <c>PatchPresentationHandler</c>. Саме так цей список і має
    /// коротшати — не правкою «щоб зелене», а виконаною вимогою.
    ///
    /// ✎ P-1124-3 (D-609, людина 24.11): коди <c>ECR-RPT-*</c> прибрано з каталогу разом із конструктором звітів і зрізами.
    /// </remarks>
    private static readonly string[] ReservedCodes =
        ["ECR-CELL-4222"];

    /// <summary>Шлях каталогу констант відносно кореня репозиторію.</summary>
    private const string CatalogFile = "src/Ecr.Domain/Errors/ErrorCodes.cs";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Коди_помилок_унікальні_і_відповідають_формату()
    {
        // ⚠ Читається ТЕКСТ каталогу, а не рефлексія по типу. Рефлексія
        // повертає вже розібрані константи і тому не бачить ані друкарської
        // помилки у форматі (`ECR-USR-422` з трьома цифрами так само стане
        // рядком), ані того, що каталог узагалі переїхав чи зник.
        var constants = Regex.Matches(Catalog().Text, @"public const string (\w+)\s*=\s*""([^""]*)""")
            .Select(m => (Name: m.Groups[1].Value, Value: m.Groups[2].Value))
            .ToList();

        Assert.NotEmpty(constants);
        Assert.All(constants, c => Assert.Matches(@"^ECR-[A-Z]{3,4}-\d{4}$", c.Value));

        // Один код на два стани означає, що клієнт не може їх розрізнити —
        // а весь сенс коду саме в цьому.
        var duplicates = constants.GroupBy(c => c.Value, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}: {string.Join(", ", g.Select(x => x.Name))}")
            .ToList();

        Assert.Empty(duplicates);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Каталог_кодів_помилок_збігається_з_контрактом_в_обидва_боки()
    {
        // ⛔ Сторож сканує ЛІТЕРАЛИ в `src/`, а не константи каталогу. Доки
        // він рефлексував `ErrorCodes`, чотири коди (`ECR-INT-0404`,
        // `ECR-PRJ-0422`, `ECR-RPT-0404`, `ECR-RPT-0409`) жили рядками повз
        // каталог і були для нього невидимі: друкарська помилка в них не
        // спіймалася б нічим. Каталог розійшовся у три боки — 48 кодів у
        // контракті, 44 в константах, 55 у коді — і жодне з трьох чисел не
        // збігалося з тим, що писали журнали.
        var contract = ContractCodes();
        var thrown = ThrownCodes();

        Assert.NotEmpty(contract);
        Assert.NotEmpty(thrown);

        // Бік перший: код доїжджає до клієнта, а в контракті його немає.
        // Клієнт розрізняє причини САМЕ за кодом — і не знаходить його.
        var undocumented = thrown.Except(contract, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Empty(undocumented);

        // ⛔ Бік другий, і він не менш важливий: код названий у контракті, а
        // не кидає його ніхто. Це означає, що сценарій, який його породжував,
        // зник непомітно — разом із вимогою, яку він закривав.
        var dead = contract
            .Except(thrown, StringComparer.Ordinal)
            .Except(ReservedCodes, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Empty(dead);

        // Бронь, яку почали кидати, зобов'язана зі списку зникнути: інакше
        // список поволі накрив би собою весь другий бік перевірки.
        var revived = ReservedCodes.Intersect(thrown, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Empty(revived);

        // І константа каталогу, якої немає в контракті: каталог — не місце,
        // де код заводять тихо.
        var catalogOnly = Regex.Matches(Catalog().Text, @"""(ECR-[A-Z]{3,4}-\d{4})""")
            .Select(m => m.Groups[1].Value)
            .Except(contract, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Empty(catalogOnly);
    }

    /// <summary>Файл каталогу констант.</summary>
    private static SourceFile Catalog()
        => SourceTree.Production().Single(
            f => string.Equals(f.Path, CatalogFile, StringComparison.Ordinal));

    /// <summary>Коди з таблиці `02-contracts.md` §7.</summary>
    private static HashSet<string> ContractCodes()
    {
        var path = Path.Combine(SourceTree.Root, "docs", "build", "02-contracts.md");
        var text = File.ReadAllText(path);

        var start = text.IndexOf("## 7. Каталог кодів помилок", StringComparison.Ordinal);
        var section = text[start..text.IndexOf("## 8.", start, StringComparison.Ordinal)];

        return Regex.Matches(section, @"^\|\s*`(ECR-[A-Z]{3,4}-\d{4})`\s*\|", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Коди, які справді кидає код у <c>src/</c>.</summary>
    /// <remarks>
    /// ⛔ Файл каталогу з цього перегляду ВИКЛЮЧЕНИЙ. Інакше константа
    /// виправдовувала б саму себе: оголошення `= "ECR-…"` — теж літерал, і
    /// другий бік перевірки («у контракті є, ніхто не кидає») перестав би
    /// спрацьовувати назавжди.
    ///
    /// ⚠ Тому звертання виду <c>ErrorCodes.Ім'я</c> доводиться зводити до
    /// значення окремо — після переїзду каталогу нижче за <c>Ecr.Api</c>
    /// саме так пишуться місця, які раніше писали літерал.
    ///
    /// ⚠ У полі зору лише <c>.cs</c>: коди **породжує** сервер, і саме його
    /// перелік має збігатися з контрактом. Клієнт коди СПОЖИВАЄ, і його
    /// власна розбіжність — інший дефект з іншою ціною; вона названа окремо
    /// (`P-25`, `ECR-PER-0409` у демо-сторінці), бо ловити її тут означало б
    /// зробити червоним контракт сервера через вигаданий рядок у макеті.
    /// </remarks>
    private static HashSet<string> ThrownCodes()
    {
        var files = SourceTree.Production();
        var codes = files
            .Where(f => !string.Equals(f.Path, CatalogFile, StringComparison.Ordinal))
            .SelectMany(f => Regex.Matches(f.Text, @"""(ECR-[A-Z]{3,4}-\d{4})""")
                                  .Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);

        var catalog = Catalog();
        foreach (Match declaration in Regex.Matches(
            catalog.Text, @"public const string (\w+)\s*=\s*""(ECR-[A-Z]{3,4}-\d{4})"""))
        {
            var name = declaration.Groups[1].Value;
            var referenced = files.Any(
                f => f.Path != catalog.Path
                     && Regex.IsMatch(f.Text, $@"\bErrorCodes\.{name}\b"));

            if (referenced)
            {
                codes.Add(declaration.Groups[2].Value);
            }
        }

        return codes;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Кожне_значення_EditDenyReason_повертається_хоча_б_одним_шляхом()
    {
        // ⚠ Причина, яку не повертає жоден шлях, — гірше за її відсутність:
        // вона є в контракті, клієнт готує для неї текст, а користувач цього
        // тексту не побачить ніколи. Перевіряється саме ПОВЕДІНКА: кожен
        // сценарій нижче проганяється через EditRules, і зібрані причини
        // звіряються з переліком.
        var profile = new AccessBuilder()
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage)
            .Build();

        var stranger = new AccessBuilder { UserId = 8 }.Build();

        var simulation = new AccessBuilder()
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage)
            .Build(simulation: true, simulatedFor: 42);

        var produced = new HashSet<EditDenyReason>
        {
            EditDenyReason.None,

            EditRules.CanEdit(simulation, AccessBuilder.Cell()).Reason,
            EditRules.CanEdit(profile, AccessBuilder.Cell(project: ProjectStatus.Archived)).Reason,
            EditRules.CanEdit(profile, AccessBuilder.Cell(archiving: true)).Reason,
            EditRules.CanEdit(profile, AccessBuilder.Cell(period: PeriodState.Scheduled)).Reason,
            EditRules.CanEdit(profile, AccessBuilder.Cell(period: PeriodState.Closed)).Reason,
            AccessWindowReason(),
            EditRules.CanEdit(profile, AccessBuilder.Cell(sheet: DocumentStatus.Submitted)).Reason,
            EditRules.CanEdit(profile, AccessBuilder.Cell(sheet: DocumentStatus.Approved)).Reason,
            EditRules.CanEdit(profile, AccessBuilder.Cell(computed: true)).Reason,
            EditRules.CanEdit(profile, AccessBuilder.Cell(columnReadOnly: true)).Reason,
            EditRules.CanEdit(profile, AccessBuilder.Cell(rowReadOnly: true)).Reason,
            EditRules.CanEdit(stranger, AccessBuilder.Cell()).Reason,

            // BusinessRule приходить не з доступу, а з валідації: подання з
            // незакритими помилками (ФВ-5.19).
            EditRules.CanSubmit(profile, AccessBuilder.Cell(), hasBlockingErrors: true).Reason,

            // ⚠ InsufficientGrantLevel: грант Є (Write, без права Document.Submit,
            // D-285 — з правом Write подає), але нижчий за Submit
            // — окрема причина від NoGrant (справжньої відсутності гранта,
            // уже покрита вище через `stranger`).
            EditRules.CanSubmit(
                new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Write).Build(),
                AccessBuilder.Cell(),
                hasBlockingErrors: false).Reason,

            // ⛔ OutsidePermitWindow приходить з ІНШОГО рушія — правил доступу
            // до періоду (`ФВ-5.20`). Перелічити його тут константою означало б
            // довести лише те, що я вмію писати назву причини; сценарій нижче
            // доводить, що її повертає код.
            PermitWindowReason(),
        };

        // ⛔ EA-B: причини «передачі місяця» повертає лише ланцюг
        // EditAssignmentGuard → CellAccessContext.AssignmentLock → EditRules;
        // перелічувати їх константою означало б довести лише написання назви.
        foreach (var progress in new[] { AssigneeProgress.Filled, AssigneeProgress.Assigned })
        {
            foreach (var validated in new[] { false, true })
            {
                produced.Add(AssignmentReason(progress, validated, mine: true));
            }
        }

        produced.Add(AssignmentReason(AssigneeProgress.Assigned, validated: false, mine: false));
        produced.Add(AssignmentReason(AssigneeProgress.Assigned, validated: false, mine: true, expired: true));

        // RC20 D-3: виконавець (Read за роллю) у частині, яку йому не передано, — окрема причина.
        produced.Add(NotAssignedReason());

        // ✎ B75: рядок, заблокований іншою людиною (ознаку ставить AccessDecisionService з doc.RowLock).
        produced.Add(EditRules.CanEdit(profile, AccessBuilder.Cell() with { RowLockedByOther = true }).Reason);

        // ✎ B79: затверджений місяць року відхиляє правку загального стовпця, від якого залежать розрахунки місяців —
        // правило поверх дозволу решти (AccessDecisionService.Decide і повторна перевірка під блокуванням).
        produced.Add(DependentMonthsRule
            .Apply(
                EditRules.CanEdit(profile, AccessBuilder.Cell()),
                DependentMonthsRule.BlockingMonths([209901, 209902], p => p == 209901 ? DocumentStatus.Approved : DocumentStatus.Submitted))
            .Reason);

        // F384: an approved sheet, and a person who works in place of the owner without the right to approve.
        produced.Add(StandInReopenReason());

        var unreachable = Enum.GetValues<EditDenyReason>()
            .Except(produced)
            .Select(r => r.ToString())
            .ToList();

        Assert.Empty(unreachable);
    }

    /// <summary>The answer of the rule itself to returning an approved sheet in place of its owner.</summary>
    private static EditDenyReason StandInReopenReason()
    {
        const int Owner = 99;
        const long Document = 501;
        var ownerDecides = new HashSet<int> { AccessBuilder.ProjectId };
        var owner = new AccessBuilder { UserId = Owner, OwnerScopedProjects = ownerDecides }
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Submit)
            .Build();
        var person = new AccessBuilder { OwnerScopedProjects = ownerDecides }.Build().WithStandIns(
        [
            new StandInRight(
                1, "v1", AccessBuilder.ProjectId, Owner, DocumentIds: null, MayApprove: false, new DateOnly(2027, 1, 15), owner),
        ]);

        return EditRules.CanReopen(
            person,
            AccessBuilder.Cell(sheet: DocumentStatus.Approved) with { DocumentOwnerUserId = Owner, DocumentId = Document }).Reason;
    }

    /// <summary>Виконавець із Read у місяці, якого його передача не стосується (RC20 D-3).</summary>
    private static EditDenyReason NotAssignedReason()
    {
        var fact = new EditAssignmentFact(
            SheetCode: null, TableCode: null, MonthNumber: 1, Period: null,
            IsExclusive: true, IsValidated: false, DelegatorActive: true,
            DelegatedByUserId: 2, ExpiresAt: null, MyProgress: AssigneeProgress.Assigned);

        var facts = EditAssignmentGuard.Evaluate(
            userId: 7, documentOwnerUserId: 1, isIntegrationWriter: false, [fact],
            new EditSliceFacts("F1", "T1", new Ecr.Domain.ValueObjects.PeriodKey(202602), ColumnIsMonth: true, ColumnMonthNumber: 2),
            new DateTime(2026, 10, 11, 0, 0, 0, DateTimeKind.Utc));

        var reader = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build();

        return EditRules.CanEdit(
            reader,
            AccessBuilder.Cell() with
            {
                DelegatedWrite = facts.DelegatedWrite,
                AssignmentLock = facts.Lock,
                IsAssignmentExecutor = facts.IsExecutor,
            }).Reason;
    }

    /// <summary>Причина відмови запису від передачі зрізу (EA-B) через правило й <c>EditRules</c>.</summary>
    private static EditDenyReason AssignmentReason(
        AssigneeProgress progress, bool validated, bool mine, bool expired = false)
    {
        var fact = new EditAssignmentFact(
            SheetCode: null, TableCode: null, MonthNumber: 1, Period: null,
            IsExclusive: true, IsValidated: validated, DelegatorActive: true,
            DelegatedByUserId: 2,
            ExpiresAt: expired ? new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) : null,
            MyProgress: mine ? progress : null);

        var facts = EditAssignmentGuard.Evaluate(
            userId: 7, documentOwnerUserId: 1, isIntegrationWriter: false, [fact],
            new EditSliceFacts("F1", "T1", new Ecr.Domain.ValueObjects.PeriodKey(202601), ColumnIsMonth: true, ColumnMonthNumber: 1),
            new DateTime(2026, 10, 11, 0, 0, 0, DateTimeKind.Utc));

        var writer = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Write).Build();

        return EditRules.CanEdit(
            writer, AccessBuilder.Cell() with { DelegatedWrite = facts.DelegatedWrite, AssignmentLock = facts.Lock }).Reason;
    }

    /// <summary>
    /// Причина, яку повертає вікно доступу за номером періоду (<c>ФВ-2.16</c>, <c>EditablePeriodOnly</c>): з B106 її
    /// дає лише <c>PeriodAccessRules</c>, а не ознака умов <c>EditRules</c>.
    /// </summary>
    private static EditDenyReason AccessWindowReason()
    {
        var rule = PeriodAccessRuleDef.EditablePeriodOnly(
            templateVersionId: 1, OutOfWindowBehavior.ReadOnly, fromSequence: 2, toSequence: 4);

        // Вікно — періоди 2..4; комірка — за п'ятий.
        var facts = new PeriodRuleFacts(
            SheetDefId: 0,
            TableDefId: 0,
            RowKind: RowKind.Item,
            PeriodSequence: 5,
            PeriodYear: 2026,
            CurrentSequence: null,
            ColumnMonthNumber: null,
            SourceValues: new Dictionary<int, SourceValidity>(),
            ExpressionResults: new Dictionary<string, bool>(StringComparer.Ordinal));

        return PeriodAccessRules.Evaluate([rule], facts, new HashSet<int>()).Reason;
    }

    /// <summary>Причина, яку повертає правило вікна довідника (<c>ФВ-5.20</c>).</summary>
    private static EditDenyReason PermitWindowReason()
    {
        var rule = PeriodAccessRuleDef.ForSourceWindow(
            templateVersionId: 1, sourceColumnDefId: 5, OutOfWindowBehavior.ReadOnly);

        // Дозвіл діяв до кінця травня; комірка — за червень.
        var facts = new PeriodRuleFacts(
            SheetDefId: 0,
            TableDefId: 0,
            RowKind: RowKind.Item,
            PeriodSequence: 6,
            PeriodYear: 2026,
            CurrentSequence: null,
            ColumnMonthNumber: 6,
            SourceValues: new Dictionary<int, SourceValidity>
            {
                [5] = new(null, new DateOnly(2026, 5, 31)),
            },
            ExpressionResults: new Dictionary<string, bool>(StringComparer.Ordinal));

        return PeriodAccessRules.Evaluate([rule], facts, new HashSet<int>()).Reason;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Кожен_ендпоінт_із_таблиці_бюджету_має_метрику()
    {
        // Правило контракту (`02-contracts.md` §11): операція з таблиці
        // бюджету зобов'язана мати метрику. Без вимірювання «вкладаємося»
        // означає «здається швидким тому, хто це писав».
        var operations = BudgetOperations();
        Assert.NotEmpty(operations);

        var mapped = typeof(Ecr.Api.Observability.BudgetMetrics)
            .GetProperty(nameof(Ecr.Api.Observability.BudgetMetrics.ByOperation))!
            .GetValue(null) as IReadOnlyDictionary<string, string>;

        Assert.NotNull(mapped);

        var unmeasured = operations
            .Where(op => !mapped!.Keys.Any(key => op.StartsWith(key, StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Empty(unmeasured);

        // ⛔ І зворотний бік: метрика, названа в зіставленні, мусить існувати
        // в таблиці метрик контракту. Інакше зіставлення посилалося б на
        // лічильник, якого ніхто не створює, і перевірка була б формальністю.
        var declared = DeclaredMetrics();
        Assert.NotEmpty(declared);

        Assert.Empty(mapped!.Values.Distinct().Except(declared, StringComparer.Ordinal));
    }

    /// <summary>Операції з таблиць бюджету `tz/08` §8.2 і §8.3.</summary>
    private static List<string> BudgetOperations()
    {
        var path = Path.Combine(SourceTree.Root, "docs", "tz", "08-nfr.md");
        var text = File.ReadAllText(path);

        var section = text[text.IndexOf("## 8.2", StringComparison.Ordinal)..
                           text.IndexOf("## 8.4", StringComparison.Ordinal)];

        return Regex.Matches(section, @"^\|\s*(?:\*\*)?([^|*][^|]*?)(?:\*\*)?\s*\|", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value.Trim())
            .Where(op => op.Length > 0
                         && !op.StartsWith("Операція", StringComparison.Ordinal)
                         && !op.StartsWith("---", StringComparison.Ordinal))
            .Select(op => op.Replace("ПРД-13. ", string.Empty, StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>Метрики, оголошені в таблиці `02-contracts.md` §11.</summary>
    private static HashSet<string> DeclaredMetrics()
    {
        var path = Path.Combine(SourceTree.Root, "docs", "build", "02-contracts.md");

        return Regex.Matches(File.ReadAllText(path), @"^\|\s*`(ecr\.[a-z_.]+)`\s*\|", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Публічні_типи_мають_XML_документацію()
    {
        // XML-doc тут не формальність: `GenerateDocumentationFile` увімкнений,
        // і без коментаря збірка дає CS1591. Тест фіксує, що послаблення
        // NoWarn не розповзлося на продуктивні проєкти.
        var projects = Directory.EnumerateFiles(
            Path.Combine(SourceTree.Root, "src"), "*.csproj", SearchOption.AllDirectories);

        var offenders = new List<string>();
        foreach (var project in projects)
        {
            var text = File.ReadAllText(project);
            if (text.Contains("CS1591", StringComparison.Ordinal))
            {
                offenders.Add(Path.GetFileName(project));
            }
        }

        Assert.Empty(offenders);
    }
}
