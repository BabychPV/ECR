// tests/Ecr.Application.Tests/Templates/TemplateImportPlannerTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates.Package;
using Ecr.Application.Templates.Package.Import;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// План імпорту пакета шаблону (<see cref="TemplateImportPlanner"/>): статуси залежностей (<c>same</c>/<c>missing</c>/
/// <c>differs</c>/<c>incompatible</c>), «нічого не прийнято наперед», одиниці й методології посиланнями, вирази, номер
/// версії, вплив на SSRS, повтор тотожної чернетки і хеш плану.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально): прибрати блокер у <c>Accept</c> для <c>missing</c> → червоний
/// <see cref="Нічого_не_прийнято_наперед_обовязкова_відсутня_залежність_блокує"/>; порівнювати родину типу за самим типом →
/// червоний <see cref="Вплив_на_SSRS_нові_зниклі_й_зміна_родини"/>.
/// </remarks>
public sealed class TemplateImportPlannerTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private static readonly RealFormulaEngine Engine = new();

    // ⚠ Реєстри типу й групи (PRM_PT1…, PRMG_GRP) згоди на довідники не потребують: їх пише ручний шлях власника.
    private static readonly TemplateImportAcceptDto AcceptAll = new(["STATUSES"], ["STATUSES"], ["PT1", "GRP"], ["PT1", "GRP"]);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Нічого_не_прийнято_наперед_обовязкова_відсутня_залежність_блокує()
    {
        var package = Package();

        var report = TemplateImportPlanner.Plan(package, EmptyState(), accept: null, Engine);

        Assert.Equal("blocked", report.Outcome);
        Assert.Equal("new", report.Template.Mode);
        var statuses = report.Registries.Single(r => r.Code == "STATUSES");
        Assert.Equal("missing", statuses.Status);
        Assert.True(statuses.Required);
        Assert.Contains(statuses.RequiredBy, b => b.StartsWith("column S1/T1/STATUS", StringComparison.Ordinal));
        Assert.Contains(report.Blockers, b => b is { Kind: "dependencyNotAccepted", Location: "registry STATUSES" });
        Assert.Contains(report.Blockers, b => b is { Kind: "dependencyNotAccepted", Location: "permitType PT1" });
        Assert.Contains(report.Blockers, b => b is { Kind: "missingUnit", Location: "t" });
        Assert.Contains(report.Blockers, b => b is { Kind: "missingMethodology", Location: "M1" });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Згода_на_створення_знімає_блокер_і_план_готовий()
    {
        var report = TemplateImportPlanner.Plan(Package(), EmptyState() with { UnitCodes = ["t"], MethodologyCodes = ["M1", "M2"] }, AcceptAll, Engine);

        Assert.True(report.Blockers.Count == 0, string.Join("; ", report.Blockers.Select(b => $"{b.Kind} {b.Location} {b.Detail}")));
        Assert.Equal("planned", report.Outcome);
        Assert.Equal(3, report.Registries.Single(r => r.Code == "STATUSES").Additions!.Items.Count(i => i.StartsWith("field:", StringComparison.Ordinal)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Наявні_тотожні_залежності_same_без_згод()
    {
        var package = Package();
        var report = TemplateImportPlanner.Plan(package, SameState(package), accept: null, Engine);

        Assert.All(report.Registries.Concat(report.PermitTypes).Concat(report.PermitGroups), d => Assert.Equal("same", d.Status));
        Assert.Equal("planned", report.Outcome);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Наявний_довідник_інший_доповнення_окремо_розбіжності_лише_попередження()
    {
        var package = Package();
        var statuses = package.Dependencies.Registries.Single(r => r.Code == "STATUSES");
        var act = statuses.Entries.Single(e => e.Code == "ACT");
        var existing = statuses with
        {
            // Без IDLE (доповнення, шаблону не потрібне) і з іншим значенням COLOR в ACT (розбіжність наявного).
            Entries = [act with { Values = [.. act.Values.Select(v => v.Field == "COLOR" ? v with { Text = "red" } : v)] }],
        };
        var state = SameState(package) with
        {
            Registries = [.. SameState(package).Registries.Where(r => r.Code != "STATUSES"), existing],
        };

        var report = TemplateImportPlanner.Plan(package, state, accept: null, Engine);

        var plan = report.Registries.Single(r => r.Code == "STATUSES");
        Assert.Equal("differs", plan.Status);
        Assert.Equal(["entry:IDLE"], plan.Additions!.Items);
        Assert.Empty(plan.RequiredAdditions);
        Assert.Equal(["entry:ACT"], plan.ExistingDifferences);
        Assert.Empty(report.Blockers);
        Assert.Contains(report.Warnings, w => w.Kind == "additionsSkipped");
        Assert.Contains(report.Warnings, w => w.Kind == "existingDiffers");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Бракує_потрібного_запису_без_згоди_на_доповнення_блокер()
    {
        var package = Package();
        var statuses = package.Dependencies.Registries.Single(r => r.Code == "STATUSES");
        var state = SameState(package) with
        {
            Registries = [.. SameState(package).Registries.Where(r => r.Code != "STATUSES"),
                statuses with { Entries = [.. statuses.Entries.Where(e => e.Code != "ACT")] }],
        };

        var refused = TemplateImportPlanner.Plan(package, state, accept: null, Engine);
        var accepted = TemplateImportPlanner.Plan(package, state, AcceptAll, Engine);

        Assert.Equal(["entry:ACT"], refused.Registries.Single(r => r.Code == "STATUSES").RequiredAdditions);
        Assert.Contains(refused.Blockers, b => b is { Kind: "dependencyNotAccepted", Location: "registry STATUSES" });
        Assert.DoesNotContain(accepted.Blockers, b => b.Kind == "dependencyNotAccepted");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Поле_з_іншим_типом_несумісне_блокер_з_причиною()
    {
        var package = Package();
        var statuses = package.Dependencies.Registries.Single(r => r.Code == "STATUSES");
        var state = SameState(package) with
        {
            Registries = [.. SameState(package).Registries.Where(r => r.Code != "STATUSES"),
                statuses with { Fields = [.. statuses.Fields.Select(f => f.Code == "COLOR" ? f with { DataType = CellDataType.Int } : f)] }],
        };

        var report = TemplateImportPlanner.Plan(package, state, AcceptAll, Engine);

        var plan = report.Registries.Single(r => r.Code == "STATUSES");
        Assert.Equal("incompatible", plan.Status);
        Assert.Contains("COLOR", plan.Reason, StringComparison.Ordinal);
        Assert.Contains(report.Blockers, b => b is { Kind: "incompatibleDependency", Location: "STATUSES" });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Запис_видалений_у_джерелі_а_потрібний_шаблону_несумісність()
    {
        // Граф мапера несе в правилі «рядки, що не рахуються» видалений запис OLD — його немає в записах пакета.
        var package = TemplatePackageMapper.Map(TemplatePackageMapperTests.Source(), Now, null);

        var report = TemplateImportPlanner.Plan(package, EmptyState(), AcceptAll, Engine);

        var plan = report.Registries.Single(r => r.Code == "STATUSES");
        Assert.Equal("incompatible", plan.Status);
        Assert.Contains("OLD", plan.Reason, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Хибний_вираз_блокер_з_місцем()
    {
        var package = Package();
        var sheet = package.TemplateVersion.Sheets.Single();
        var t1 = sheet.Tables.Single(t => t.Code == "T1");
        var broken = package with
        {
            TemplateVersion = package.TemplateVersion with
            {
                Sheets = [sheet with { Tables = [.. sheet.Tables.Select(t => t.Code == "T1" ? t with { Formulas = [.. t1.Formulas, t1.Formulas[0] with { Expression = "1 +" }] } : t)] }],
            },
        };

        var report = TemplateImportPlanner.Plan(broken, SameState(broken), accept: null, Engine);

        Assert.Contains(report.Blockers, b => b.Kind == "expressionInvalid" && b.Location.StartsWith("S1/T1", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Зайнятий_номер_версії_замінюється_наступним_вільним()
    {
        var package = Package();
        var state = SameState(package) with
        {
            TemplateExists = true,
            Versions = [new TemplateImportExistingVersion("1.0.0.0", TemplateVersionStatus.Published, package.TemplateVersion)],
        };

        var report = TemplateImportPlanner.Plan(package, state, accept: null, Engine);

        Assert.Equal("newVersionOfExisting", report.Template.Mode);
        Assert.Equal("1.0.0.1", report.Template.Version);
        Assert.Equal("1.0.0.0", report.Template.RequestedVersion);
        Assert.Contains(report.Renames, r => r is { Kind: "version", From: "1.0.0.0", To: "1.0.0.1" });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Вплив_на_SSRS_нові_зниклі_й_зміна_родини()
    {
        var package = Package();
        var sheet = package.TemplateVersion.Sheets.Single();
        var t1 = sheet.Tables.Single(t => t.Code == "T1");

        // Опублікована: QTY текстова (родина 0 → у пакеті число), є колонка OLDCOL і таблиця GONE, немає CITY.
        var publishedT1 = t1 with
        {
            Columns = [.. t1.Columns.Where(c => c.Code != "CITY").Select(c => c.Code == "QTY" ? c with { DataType = CellDataType.String } : c),
                t1.Columns[0] with { Code = "OLDCOL" }],
        };
        var published = package.TemplateVersion with
        {
            Sheets = [sheet with { Tables = [.. sheet.Tables.Select(t => t.Code == "T1" ? publishedT1 : t), t1 with { Code = "GONE" }] }],
        };
        var state = SameState(package) with
        {
            TemplateExists = true,
            Versions = [new TemplateImportExistingVersion("0.9", TemplateVersionStatus.Published, published)],
        };

        var report = TemplateImportPlanner.Plan(package, state, accept: null, Engine);

        Assert.NotNull(report.SsrsImpact);
        Assert.Contains("S1/T1/CITY", report.SsrsImpact.NewColumns);
        Assert.Contains("S1/T1/OLDCOL", report.SsrsImpact.RemovedColumns);
        Assert.Contains(report.SsrsImpact.TypeFamilyChanges, c => c.StartsWith("S1/T1/QTY", StringComparison.Ordinal));
        Assert.Contains("S1/GONE", report.SsrsImpact.RemovedTables);
        Assert.Contains(report.Warnings, w => w.Kind == "publishWillFail");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Тотожна_чернетка_того_самого_номера_unchanged()
    {
        var package = Package();
        var state = SameState(package) with
        {
            TemplateExists = true,
            Versions = [new TemplateImportExistingVersion("1.0.0.0", TemplateVersionStatus.Draft, package.TemplateVersion)],
        };

        var report = TemplateImportPlanner.Plan(package, state, accept: null, Engine);

        Assert.Equal("unchanged", report.Outcome);
        Assert.Empty(report.Renames);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Хеш_плану_стабільний_і_залежить_від_стану()
    {
        var package = Package();
        var first = TemplateImportPlanner.Plan(package, SameState(package), null, Engine).PlanHash;
        var again = TemplateImportPlanner.Plan(package, SameState(package), null, Engine).PlanHash;
        var changed = TemplateImportPlanner.Plan(package, SameState(package) with { TakenRelationCodes = ["REL1"] }, null, Engine).PlanHash;

        Assert.Equal(first, again);
        Assert.NotEqual(first, changed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Зайнятий_код_звязку_буде_перейменовано()
    {
        var package = Package();

        var report = TemplateImportPlanner.Plan(package, SameState(package) with { TakenRelationCodes = ["REL1"] }, null, Engine);

        Assert.Contains(report.Renames, r => r is { Kind: "relation", From: "REL1" });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Невідомий_формат_і_перевищена_межа_422()
    {
        var package = Package();

        var format = Assert.Throws<BusinessRuleException>(() => TemplatePackageLimits.Validate(package with { Version = 2 }));
        Assert.Equal("err.ECR-REQ-0422.templatePackageFormat", format.Details!["messageKey"]);

        var sheet = package.TemplateVersion.Sheets.Single();
        var many = package with
        {
            TemplateVersion = package.TemplateVersion with
            {
                Sheets = [.. Enumerable.Range(0, TemplatePackageLimits.MaxSheets + 1).Select(i => sheet with { Code = "S" + i })],
            },
        };
        var limit = Assert.Throws<BusinessRuleException>(() => TemplatePackageLimits.Validate(many));
        Assert.Equal("err.ECR-REQ-0422.templatePackageLimit", limit.Details!["messageKey"]);
        Assert.Equal("sheets", limit.Details["limit"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Неактивний_запис_не_імпортується_а_потрібний_шаблону_несумісність()
    {
        var optional = WithEntry(Package(), "IDLE", e => e with { IsActive = false });
        var optionalReport = TemplateImportPlanner.Plan(optional, EmptyState() with { UnitCodes = ["t"], MethodologyCodes = ["M1", "M2"] }, AcceptAll, Engine);
        var plan = optionalReport.Registries.Single(r => r.Code == "STATUSES");
        Assert.Equal("missing", plan.Status);
        Assert.DoesNotContain("entry:IDLE", plan.Additions!.Items);
        Assert.Contains(optionalReport.Warnings, w => w is { Kind: "inactiveEntriesSkipped", Location: "registry STATUSES" } && w.Detail.Contains("IDLE", StringComparison.Ordinal));

        // ACT потрібен правилу «рядки, що не рахуються» — неактивним він не з'явиться, тож шаблон не імпортується.
        var required = WithEntry(Package(), "ACT", e => e with { IsActive = false });
        var requiredReport = TemplateImportPlanner.Plan(required, EmptyState() with { UnitCodes = ["t"], MethodologyCodes = ["M1", "M2"] }, AcceptAll, Engine);
        var requiredPlan = requiredReport.Registries.Single(r => r.Code == "STATUSES");
        Assert.Equal("incompatible", requiredPlan.Status);
        Assert.Contains("inactiveEntryRequired", requiredPlan.Reason, StringComparison.Ordinal);
        Assert.Contains(requiredReport.Blockers, b => b is { Kind: "incompatibleDependency", Location: "STATUSES" });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Порядок_нових_записів_не_зберігається_і_це_видно_в_плані()
    {
        var report = TemplateImportPlanner.Plan(Package(), EmptyState() with { UnitCodes = ["t"], MethodologyCodes = ["M1", "M2"] }, AcceptAll, Engine);

        Assert.Contains(report.Warnings, w => w is { Kind: "entryOrderNotPreserved", Location: "registry STATUSES" });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Одиниця_значення_інша_за_одиницю_поля_несумісність()
    {
        var package = WithEntry(Package(), "IDLE", e => e with
        {
            Values = [.. e.Values.Select(v => v.Field == "RATE" ? v with { Unit = "kg" } : v)],
        });

        var report = TemplateImportPlanner.Plan(package, EmptyState() with { UnitCodes = ["t", "kg"], MethodologyCodes = ["M1", "M2"] }, AcceptAll, Engine);

        var plan = report.Registries.Single(r => r.Code == "STATUSES");
        Assert.Equal("incompatible", plan.Status);
        Assert.Contains("entryValueUnitUnsupported", plan.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⛔ Правила наявного довідника не додаються й не змінюються: інше чи відсутнє — лише розбіжність наявного; новий довідник
    /// бере всі правила (у доповненнях).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Правила_наявного_довідника_лише_розбіжність_нового_у_доповненнях()
    {
        var package = Package();
        var statuses = package.Dependencies.Registries.Single(r => r.Code == "STATUSES");
        var state = SameState(package) with
        {
            Registries = [.. SameState(package).Registries.Where(r => r.Code != "STATUSES"), statuses with { Rules = [] }],
        };

        var existing = TemplateImportPlanner.Plan(package, state, AcceptAll, Engine).Registries.Single(r => r.Code == "STATUSES");
        var created = TemplateImportPlanner.Plan(package, EmptyState() with { UnitCodes = ["t"], MethodologyCodes = ["M1", "M2"] }, AcceptAll, Engine)
            .Registries.Single(r => r.Code == "STATUSES");

        Assert.Equal("differs", existing.Status);
        Assert.Contains("rule:R1", existing.ExistingDifferences);
        Assert.Null(existing.Additions);
        Assert.Contains("rule:R1", created.Additions!.Items);
    }

    private static TemplatePackageDto WithEntry(
        TemplatePackageDto package, string code, Func<TemplatePackageRegistryEntryDto, TemplatePackageRegistryEntryDto> change)
        => package with
        {
            Dependencies = package.Dependencies with
            {
                Registries = [.. package.Dependencies.Registries.Select(r => r.Code != "STATUSES"
                    ? r
                    : r with { Entries = [.. r.Entries.Select(e => e.Code == code ? change(e) : e)] })],
            },
        };

    // ── Типи й групи дозволів ─────────────────────────────────────────────

    /// <summary>
    /// Відсутній тип: план складу (таблиця, стовпці, значення списку, перевірка шапки); його реєстри позначені власником і згоди
    /// на довідники не потребують — лише згода на тип.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Відсутній_тип_план_складу_а_його_реєстри_належать_типу()
    {
        var state = EmptyState() with { UnitCodes = ["t"], MethodologyCodes = ["M1", "M2"] };
        var withoutAccept = TemplateImportPlanner.Plan(Package(), state, new(["STATUSES"], null, null, null), Engine);
        var report = TemplateImportPlanner.Plan(Package(), state, AcceptAll, Engine);

        var type = report.PermitTypes.Single();
        Assert.Equal("missing", type.Status);
        Assert.Equal(
            ["table:TBL", "column:TBL.NUM", "column:TBL.KIND", "choice:TBL.KIND=Stack", "rule:H1"],
            type.Additions!.Items);
        Assert.All(
            report.Registries.Where(r => r.Code.StartsWith("PRM_PT1", StringComparison.Ordinal)),
            r => Assert.Equal("permitType PT1", r.OwnedBy));
        Assert.Equal("permitGroup GRP", report.Registries.Single(r => r.Code == "PRMG_GRP").OwnedBy);
        Assert.True(report.Blockers.Count == 0, string.Join("; ", report.Blockers.Select(b => $"{b.Kind} {b.Location} {b.Detail}")));
        Assert.DoesNotContain(withoutAccept.Blockers, b => b.Location.StartsWith("registry PRM", StringComparison.Ordinal));
        Assert.Contains(withoutAccept.Blockers, b => b is { Kind: "dependencyNotAccepted", Location: "permitType PT1" });
    }

    /// <summary>Код реєстру не той, що дасть публікація, — несумісність із кодом причини (не вгадування й не перейменування).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Код_реєстру_не_той_що_дасть_публікація_несумісність()
    {
        var (registries, type) = Permit(header: "PTHDR");
        var package = Package();
        package = package with
        {
            Dependencies = package.Dependencies with
            {
                Registries = [.. package.Dependencies.Registries.Where(r => !r.Code.StartsWith("PRM_PT1", StringComparison.Ordinal)), .. registries],
                PermitTypes = [type],
            },
        };

        var report = TemplateImportPlanner.Plan(package, EmptyState(), AcceptAll, Engine);

        var plan = report.PermitTypes.Single();
        Assert.Equal("incompatible", plan.Status);
        Assert.Contains("permitRegistryCodeMismatch", plan.Reason, StringComparison.Ordinal);
        Assert.Contains(report.Blockers, b => b is { Kind: "incompatibleDependency", Location: "PT1" });
    }

    /// <summary>Реєстр типу вже є, а типу немає (і група так само) — несумісність, без часткового «ремонту».</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Реєстр_типу_є_без_типу_несумісність()
    {
        var package = Package();
        var state = EmptyState() with
        {
            Registries = [.. package.Dependencies.Registries.Where(r => r.Code is "PRM_PT1_TBL" or "PRMG_GRP")],
        };

        var report = TemplateImportPlanner.Plan(package, state, AcceptAll, Engine);

        Assert.Contains("permitRegistryExists: реєстр PRM_PT1_TBL", report.PermitTypes.Single().Reason, StringComparison.Ordinal);
        Assert.Contains("permitRegistryExists: реєстр PRMG_GRP", report.PermitGroups.Single().Reason, StringComparison.Ordinal);
    }

    /// <summary>Склад, якого ручний шлях не прийме (таблиця без ключа), — несумісність ще в плані, не 422 посеред запису.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Склад_який_ручний_шлях_не_прийме_несумісність_у_плані()
    {
        var (registries, type) = Permit(fields: f => [.. f.Select(x => x.Code == "NUM" ? x with { IsKey = false } : x)]);
        var package = Package();
        package = package with
        {
            Dependencies = package.Dependencies with
            {
                Registries = [.. package.Dependencies.Registries.Where(r => !r.Code.StartsWith("PRM_PT1", StringComparison.Ordinal)), .. registries],
                PermitTypes = [type],
            },
        };

        var plan = TemplateImportPlanner.Plan(package, EmptyState(), AcceptAll, Engine).PermitTypes.Single();

        Assert.Equal("incompatible", plan.Status);
        Assert.Contains("permitDefinitionInvalid", plan.Reason, StringComparison.Ordinal);
        Assert.Contains("tableWithoutKey", plan.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// Доповнення наявного типу: відсутні стовпець і значення списку — у доповненнях; інший підпис наявного стовпця й неактивне
    /// наявне значення — лише розбіжності (не змінюються й не вмикаються).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Доповнення_типу_лише_додає_а_наявне_розбіжність()
    {
        var package = Package();
        var (packageRegistries, type) = Permit(
            fields: f => [.. f, Field("NOTE", CellDataType.String, 3)],
            choices: [Choice("V001", "Stack", 1), Choice("V002", "Flare", 2), Choice("V003", "Old", 3)]);
        package = package with
        {
            Dependencies = package.Dependencies with
            {
                Registries = [.. package.Dependencies.Registries.Where(r => !r.Code.StartsWith("PRM_PT1", StringComparison.Ordinal)), .. packageRegistries],
                PermitTypes = [type],
            },
        };
        var (existingRegistries, existingType) = Permit(
            fields: f => [.. f.Select(x => x.Code == "NUM" ? x with { NameL10n = L("Number") } : x)],
            choices: [Choice("V001", "Stack", 1), Choice("V002", "Old", 2, active: false)]);
        var state = SameState(package) with { Registries = [.. package.Dependencies.Registries.Where(r => !r.Code.StartsWith("PRM_PT1", StringComparison.Ordinal)), .. existingRegistries], PermitTypes = [existingType] };

        var report = TemplateImportPlanner.Plan(package, state, AcceptAll, Engine);

        var plan = report.PermitTypes.Single();
        Assert.True(plan.Status == "differs", plan.Reason);
        Assert.Equal(["choice:TBL.KIND=Flare", "column:TBL.NOTE"], plan.Additions!.Items);
        Assert.Equal(["column:TBL.NUM", "choice:TBL.KIND=Old (inactive)"], plan.ExistingDifferences);
        Assert.Empty(plan.RequiredAdditions);
        Assert.Contains(report.Warnings, w => w is { Kind: "existingDiffers", Location: "permitType PT1" });
        Assert.Equal("planned", report.Outcome);

        // Без згоди на доповнення — лише попередження: шаблон посилається на шапку, вона є.
        var declined = TemplateImportPlanner.Plan(package, state, new(["STATUSES"], ["STATUSES"], null, null), Engine);
        Assert.Contains(declined.Warnings, w => w is { Kind: "additionsSkipped", Location: "permitType PT1" });
        Assert.DoesNotContain(declined.Blockers, b => b.Location == "permitType PT1");
    }

    /// <summary>Відкрита чернетка нової версії в наявного типу — доповнення її не перезапише: несумісність.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Доповнення_типу_з_відкритою_чернеткою_несумісність()
    {
        var package = Package();
        var (registries, type) = Permit(fields: f => [.. f, Field("NOTE", CellDataType.String, 3)]);
        package = package with
        {
            Dependencies = package.Dependencies with
            {
                Registries = [.. package.Dependencies.Registries.Where(r => !r.Code.StartsWith("PRM_PT1", StringComparison.Ordinal)), .. registries],
                PermitTypes = [type],
            },
        };
        var (existingRegistries, existingType) = Permit();
        var state = SameState(package) with
        {
            Registries = [.. package.Dependencies.Registries.Where(r => !r.Code.StartsWith("PRM_PT1", StringComparison.Ordinal)), .. existingRegistries],
            PermitTypes = [existingType],
            OpenDraftPermitTypes = ["PT1"],
        };

        var plan = TemplateImportPlanner.Plan(package, state, AcceptAll, Engine).PermitTypes.Single();

        Assert.Equal("incompatible", plan.Status);
        Assert.Contains("permitTypeDraftOpen", plan.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// Групи: створення групи, тип складу якої не погоджено створити, — блокер; доповнення наявної групи новим типом —
    /// необов'язкове; тип складу, не опублікований у базі, — несумісність.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Група_склад_погоджений_опублікований_і_лише_додається()
    {
        var package = Package();

        var groupOnly = TemplateImportPlanner.Plan(package, EmptyState(), new(["STATUSES"], null, ["GRP"], null), Engine);
        Assert.Contains(groupOnly.Blockers, b => b is { Kind: "permitGroupMemberNotAccepted", Location: "permitGroup GRP" });

        var group = package.Dependencies.PermitGroups.Single();
        var existing = SameState(package) with { PermitGroups = [group with { Members = [] }] };
        var extend = TemplateImportPlanner.Plan(package, existing, null, Engine).PermitGroups.Single();
        Assert.Equal("differs", extend.Status);
        Assert.Equal(["member:PT1"], extend.Additions!.Items);
        Assert.Empty(extend.RequiredAdditions);

        var draft = existing with { PermitTypes = [.. existing.PermitTypes.Select(t => t with { Status = PermitTypeStatus.Draft })] };
        var notPublished = TemplateImportPlanner.Plan(package, draft, AcceptAll, Engine).PermitGroups.Single();
        Assert.Equal("incompatible", notPublished.Status);
        Assert.Contains("permitGroupMemberNotPublished", notPublished.Reason, StringComparison.Ordinal);
    }

    /// <summary>Злиття «лише додавання» не вмикає знову неактивну наявну перевірку з тим самим кодом.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Злиття_не_вмикає_неактивну_наявну_перевірку()
    {
        var existing = new Ecr.Application.Permits.Dto.PermitTypeContent(new() { ["en"] = "P" }, "Air", [], []);
        var package = existing with { Rules = [new("R9", new() { ["en"] = "R" }, "1 = 1", "Warn")] };
        var inactive = TemplateImportPermits.Inactive.None with { HeaderRules = new HashSet<string>(["R9"]) };

        var merged = TemplateImportPermits.Merge(existing, package, inactive);

        Assert.Empty(merged.Additions);
        Assert.Empty(merged.Content.Rules);
        Assert.Equal(["rule:R9 (inactive)"], merged.Differences);
    }

    /// <summary>Наявний довідник під забороною: один статус <c>inaccessible</c>, без вмісту, порівнянь і попереджень про нього.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Заборонений_наявний_довідник_inaccessible_без_вмісту_і_блокер()
    {
        var package = Package();
        var statuses = package.Dependencies.Registries.Single(r => r.Code == "STATUSES");
        var existing = statuses with { Entries = [.. statuses.Entries, Choice("SECRET", "Secret", 9)] };
        var baseState = SameState(package);
        var state = baseState with { Registries = [.. baseState.Registries.Where(r => r.Code != "STATUSES"), existing] };
        var denied = new TemplateImportInaccessible(
            new HashSet<string>(["STATUSES"], StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var report = TemplateImportPlanner.Plan(package, state, AcceptAll, Engine, denied);

        var dependency = report.Registries.Single(r => r.Code == "STATUSES");
        Assert.Equal("inaccessible", dependency.Status);
        Assert.Null(dependency.Additions);
        Assert.Empty(dependency.RequiredAdditions);
        Assert.Empty(dependency.ExistingDifferences);
        Assert.Equal(0, dependency.ExistingDifferencesTotal);
        Assert.Contains(report.Blockers, b => b is { Kind: "dependencyInaccessible", Location: "STATUSES" });
        Assert.Equal("blocked", report.Outcome);
        Assert.DoesNotContain("SECRET", System.Text.Json.JsonSerializer.Serialize(report), StringComparison.Ordinal);

        // Хеш плану не залежить від вмісту забороненого довідника.
        var other = baseState with { Registries = [.. baseState.Registries.Where(r => r.Code != "STATUSES")] };
        Assert.Equal(report.PlanHash, TemplateImportPlanner.Plan(package, other, AcceptAll, Engine, denied).PlanHash);
    }

    /// <summary>Правила довідника, що створюється, перевіряє запис, а не план: про це — попередження для кожного такого довідника.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Правила_створюваного_довідника_перевіряє_запис_і_план_про_це_попереджає()
    {
        var state = EmptyState() with { UnitCodes = ["t"], MethodologyCodes = ["M1", "M2"] };

        var created = TemplateImportPlanner.Plan(Package(), state, AcceptAll, Engine);
        var package = Package();
        var same = TemplateImportPlanner.Plan(package, SameState(package), accept: null, Engine);

        Assert.Contains(created.Warnings, w => w is { Kind: "registryRulesValidatedOnApply", Location: "registry STATUSES" });
        Assert.DoesNotContain(same.Warnings, w => w.Kind == "registryRulesValidatedOnApply");
    }

    /// <summary>Неактивні перевірки й значення «лише для типу» не переносяться: попередження з лічильниками.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Неактивне_у_типі_дозволу_не_переноситься_і_план_рахує_його()
    {
        var package = Package();
        var (registries, type) = Permit(choices: [Choice("V001", "Stack", 1), Choice("V002", "Old", 2, active: false)]);
        registries[0] = registries[0] with
        {
            Rules = [.. registries[0].Rules!, new("H2", RegistryRuleKind.Expression, "1 = 1", ValidationSeverity.Warning, L("Off"), null, false)],
        };
        package = package with
        {
            Dependencies = package.Dependencies with
            {
                Registries = [.. package.Dependencies.Registries.Where(r => !r.Code.StartsWith("PRM_PT1", StringComparison.Ordinal)), .. registries],
                PermitTypes = [type],
            },
        };
        var state = EmptyState() with { UnitCodes = ["t"], MethodologyCodes = ["M1", "M2"] };

        var report = TemplateImportPlanner.Plan(package, state, AcceptAll, Engine);

        var warning = Assert.Single(report.Warnings, w => w.Kind == "permitInactiveItemsSkipped");
        Assert.Equal("permitType PT1", warning.Location);
        Assert.Contains("перевірок — 1", warning.Detail, StringComparison.Ordinal);
        Assert.Contains("значень списків «лише для типу» — 1", warning.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(
            TemplateImportPlanner.Plan(Package(), state, AcceptAll, Engine).Warnings,
            w => w.Kind == "permitInactiveItemsSkipped");
    }

    /// <summary>Кожне зауваження звіту несе ключ каталогу й параметри (дані, не проза), кожна причина — код, ключ і параметри.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Кожне_зауваження_і_причина_звіту_мають_ключ_каталогу_і_параметри()
    {
        var package = Package();
        var reports = new[]
        {
            TemplateImportPlanner.Plan(package, EmptyState(), accept: null, Engine),
            TemplateImportPlanner.Plan(package, EmptyState() with { UnitCodes = ["t"], MethodologyCodes = ["M1", "M2"] }, AcceptAll, Engine),
            TemplateImportPlanner.Plan(package, SameState(package), accept: null, formulaEngine: null),
        };
        var issues = reports.SelectMany(r => r.Blockers.Concat(r.Warnings)).ToList();
        var reasons = reports.SelectMany(r => r.Registries.Concat(r.PermitTypes).Concat(r.PermitGroups)).SelectMany(d => d.Reasons).ToList();

        Assert.NotEmpty(issues);
        Assert.All(issues, i =>
        {
            Assert.StartsWith(TemplateImportMessages.IssuePrefix, i.MessageKey, StringComparison.Ordinal);
            Assert.Contains(i.MessageKey![TemplateImportMessages.IssuePrefix.Length..], TemplateImportMessages.IssueNames);
            Assert.NotNull(i.Params);
        });
        Assert.All(reasons, r => Assert.Contains(r.Code, TemplateImportMessages.ReasonCodes));
    }

    /// <summary>Причина несумісності розбирається у код, ключ і параметри; запасний текст лишається у <c>Reason</c>.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Несумісність_має_структуровані_причини_а_reason_лишається_запасним_текстом()
    {
        var package = Package();
        var statuses = package.Dependencies.Registries.Single(r => r.Code == "STATUSES");
        var changed = statuses with { Fields = [.. statuses.Fields.Select(f => f with { DataType = f.DataType == CellDataType.String ? CellDataType.Decimal : f.DataType })] };
        var baseState = SameState(package);
        var state = baseState with { Registries = [.. baseState.Registries.Where(r => r.Code != "STATUSES"), changed] };

        var report = TemplateImportPlanner.Plan(package, state, AcceptAll, Engine);

        var dependency = report.Registries.Single(r => r.Code == "STATUSES");
        Assert.Equal("incompatible", dependency.Status);
        var reason = Assert.Single(dependency.Reasons, r => r.Code == "registryFieldTypeDiffers");
        Assert.Equal(TemplateImportMessages.ReasonPrefix + "registryFieldTypeDiffers", reason.MessageKey);
        Assert.True(reason.Params.ContainsKey("field") && reason.Params.ContainsKey("existing") && reason.Params.ContainsKey("package"));
        Assert.DoesNotContain('', dependency.Reason!);
        Assert.Contains("поле", dependency.Reason!, StringComparison.Ordinal);
    }

    // ── F228: texts of the reasons ────────────────────────────────────────

    /// <summary>The field of the database refers to another registry than the field of the package.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F228_text_of_a_field_that_refers_elsewhere(bool sees)
    {
        var package = WithField("PARENTA");
        var state = SameState(WithField("PARENTB"));

        var text = Text(await DryRunAsync(package, state, "PARENTB", sees));

        Assert.Contains(sees ? "registryFieldRefDiffers\"" : "registryFieldRefDiffersHidden\"", text, StringComparison.Ordinal);
        Assert.Contains("PARENTA", text, StringComparison.Ordinal);
        Assert.Equal(sees, text.Contains("PARENTB", StringComparison.Ordinal));
    }

    /// <summary>The table of the permit type in the database has another registry than in the package.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F228_text_of_a_table_with_another_registry(bool sees)
    {
        var package = Package();
        var same = SameState(package);
        var state = same with
        {
            Registries = [.. same.Registries, same.Registries.Single(r => r.Code == "PRM_PT1_TBL") with { Code = "OTHERTBL" }],
            PermitTypes = [.. same.PermitTypes.Select(t => t with { Tables = [.. t.Tables.Select(x => x with { Registry = "OTHERTBL" })] })],
        };

        var text = Text(await DryRunAsync(package, state, "OTHERTBL", sees));

        Assert.Contains(sees ? "permitRegistryCodeMismatch\"" : "permitRegistryCodeMismatchHidden\"", text, StringComparison.Ordinal);
        Assert.Equal(sees, text.Contains("OTHERTBL", StringComparison.Ordinal));
    }

    /// <summary>Entries of the list that the database lacks are told only with the list itself; without it the import stays blocked.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F228_text_of_a_list_without_an_entry(bool sees)
    {
        const string list = "PRM_PT1_TBL_KIND";
        var package = Package();
        var sheet = package.TemplateVersion.Sheets.Single();
        package = package with
        {
            TemplateVersion = package.TemplateVersion with
            {
                Sheets = [sheet with
                {
                    Tables = [.. sheet.Tables.Select(t => t.RowExclusion is null
                        ? t
                        : t with { RowExclusion = t.RowExclusion with { CountedEntries = [.. t.RowExclusion.CountedEntries, new(list, "V001")] } })],
                }],
            },
        };
        var same = SameState(package);
        var state = same with { Registries = [.. same.Registries.Select(r => r.Code == list ? r with { Entries = [] } : r)] };

        var report = await DryRunAsync(package, state, list, sees);

        Assert.Equal(sees, Text(report).Contains("permitChoiceMissingInBase", StringComparison.Ordinal));
        Assert.Equal("blocked", report.Outcome);
        Assert.Equal(!sees, report.Blockers.Any(b => b is { Kind: "dependencyInaccessible", Location: list }));
    }

    /// <summary>F427: which values the list of the database lacks or has switched off is told only with the list itself.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task F427_values_of_a_list_are_told_with_the_list_only(bool sees, bool switchedOff)
    {
        const string list = "PRM_PT1_TBL_KIND";
        var package = Package();
        var same = SameState(package);
        var state = same with
        {
            Registries = [.. same.Registries.Select(r => r.Code != list
                ? r
                : r with { Entries = switchedOff ? [.. r.Entries.Select(e => e with { IsActive = false })] : [] })],
        };

        var report = await DryRunAsync(package, state, list, sees);

        Assert.Equal(sees, Text(report).Contains("choice:TBL.KIND=", StringComparison.Ordinal));
        Assert.Equal(!sees, report.Blockers.Any(b => b is { Kind: "dependencyInaccessible", Location: list }));
    }

    private static TemplatePackageDto WithField(string refRegistry)
    {
        var package = Package();
        return package with
        {
            Dependencies = package.Dependencies with
            {
                Registries = [.. package.Dependencies.Registries.Select(r => r.Code != "STATUSES"
                    ? r
                    : r with { Fields = [.. r.Fields, Field("OWNER", CellDataType.Lookup, 90, refRegistry: refRegistry)] })],
            },
        };
    }

    private static string Text(TemplateImportReportDto report) => System.Text.Json.JsonSerializer.Serialize(report);

    /// <summary>A dry run by a person who may or may not see the registry <paramref name="code"/>.</summary>
    private static Task<TemplateImportReportDto> DryRunAsync(
        TemplatePackageDto package, TemplateImportState state, string code, bool sees)
    {
        const int registryId = 71;
        var reader = Substitute.For<ITemplateImportStateReader>();
        reader.ReadAsync(package, Arg.Any<CancellationToken>()).Returns(state);
        var definition = new RegistryDef(EcrCode.Create(code), L(code), isTemporal: false);
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(definition, registryId);
        var registries = Substitute.For<IRegistryStore>();
        registries.FindDefinitionAsync(code, Arg.Any<CancellationToken>()).Returns(definition);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var profile = new AccessBuilder { UserId = 9 }.Permission("Template.Import").Permission("Registry.View");
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns((sees ? profile : profile.Deny(ResourceKind.Registry, registryId)).Build());

        // A dry run writes nothing, so it touches none of the writers.
        return new ImportTemplatePackageHandler(
            reader, null!, null!, null!, registries, Substitute.For<IPermitTypeStore>(), Substitute.For<IPermitGroupStore>(), null!, null!,
            null!, null!, null!, access, user, null!, Engine)
            .HandleAsync(new TemplateImportRequest(package, AcceptAll, null), dryRun: true, CancellationToken.None);
    }

    // ── Опора ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Пакет графа мапера без видаленого запису OLD у правилі «рядки, що не рахуються»; тип PT1 і група GRP — у формі, яку дає
    /// публікація типу (реєстри <c>PRM_PT1</c>, <c>PRM_PT1_TBL</c>, список <c>PRM_PT1_TBL_KIND</c>, <c>PRMG_GRP</c>).
    /// </summary>
    internal static TemplatePackageDto Package()
    {
        var package = TemplatePackageMapper.Map(TemplatePackageMapperTests.Source(), Now, null);
        var sheet = package.TemplateVersion.Sheets.Single();
        var (permitRegistries, type) = Permit();
        return package with
        {
            Warnings = [],
            Dependencies = package.Dependencies with
            {
                Registries = [.. package.Dependencies.Registries.Where(r => r.Code != "PTHDR"), .. permitRegistries],
                PermitTypes = [type],
                PermitGroups = [.. package.Dependencies.PermitGroups.Select(g => g with { Members = [new("PT1", 1)] })],
            },
            TemplateVersion = package.TemplateVersion with
            {
                Sheets = [sheet with
                {
                    Tables = [.. sheet.Tables.Select(t => t.RowExclusion is null
                        ? t
                        : t with { RowExclusion = t.RowExclusion with { CountedEntries = [.. t.RowExclusion.CountedEntries.Where(e => e.Entry != "OLD")] } })],
                }],
            },
        };
    }

    private static LocalizedText L(string en) => new(new Dictionary<string, string> { ["en"] = en });

    private static TemplatePackageRegistryFieldDto Field(
        string code, CellDataType type, int ordinal, bool key = false, string? refRegistry = null, bool composition = false)
        => new(code, L(code), type, ordinal, key, key, null, refRegistry,
            composition ? RegistryRelationKind.Composition : RegistryRelationKind.Reference, ParentDeletePolicy.Restrict, null);

    private static TemplatePackageRegistryDto Reg(
        string code,
        IReadOnlyList<TemplatePackageRegistryFieldDto> fields,
        IReadOnlyList<TemplatePackageRegistryEntryDto>? entries = null,
        IReadOnlyList<TemplatePackageRegistryRuleDto>? rules = null,
        bool omitted = false)
        => new(code, L(code), false, RegistrySourceKind.Local, false, RegistryCodeMode.Manual, true, fields, [], [],
            entries ?? [], omitted ? TemplatePackageMapper.PermitDataOmitted : null, rules ?? []);

    private static TemplatePackageRegistryEntryDto Choice(string code, string text, int ordinal, bool active = true)
        => new(code, L(text), null, null, ordinal, active, null, null, []);

    /// <summary>Тип PT1: таблиця TBL (ключ NUM, список «лише для типу» KIND зі значенням «Stack»), перевірка шапки H1.</summary>
    private static (List<TemplatePackageRegistryDto> Registries, TemplatePackagePermitTypeDto Type) Permit(
        Func<List<TemplatePackageRegistryFieldDto>, List<TemplatePackageRegistryFieldDto>>? fields = null,
        IReadOnlyList<TemplatePackageRegistryEntryDto>? choices = null,
        string header = "PRM_PT1")
    {
        var tableFields = new List<TemplatePackageRegistryFieldDto>
        {
            Field("PERMIT", CellDataType.Lookup, 0, refRegistry: "PRM_PT1", composition: true),
            Field("NUM", CellDataType.String, 1, key: true),
            Field("KIND", CellDataType.Lookup, 2, refRegistry: "PRM_PT1_TBL_KIND"),
        };
        tableFields = fields?.Invoke(tableFields) ?? tableFields;
        List<TemplatePackageRegistryDto> registries =
        [
            Reg(header, [Field("Permit_Number", CellDataType.String, 1, key: true)], omitted: true,
                rules: [new("H1", RegistryRuleKind.Expression, "1 = 1", ValidationSeverity.Warning, L("Always"), null, true)]),
            Reg("PRM_PT1_TBL", tableFields, omitted: true),
            Reg("PRM_PT1_TBL_KIND", [Field("Name", CellDataType.String, 1, key: true)], choices ?? [Choice("V001", "Stack", 1)]),
        ];
        var type = new TemplatePackagePermitTypeDto(
            "PT1", L("Permit"), PermitCategory.Air, header, 1, PermitTypeStatus.Published,
            [new("TBL", L("Table"), 1, "PRM_PT1_TBL")],
            [new("PRM_PT1_TBL", "KIND", null, null, null, PermitListScope.TypeOnly, "PRM_PT1_TBL_KIND", null)]);
        return (registries, type);
    }

    private static TemplateImportState EmptyState()
        => new(false, [], [], [], [], [], [], []);

    internal static TemplateImportState SameState(TemplatePackageDto package)
        => new(
            false,
            [],
            package.Dependencies.Registries,
            package.Dependencies.PermitTypes,
            package.Dependencies.PermitGroups,
            [.. package.Dependencies.Units.Select(u => u.Code)],
            [.. package.Dependencies.Methodologies.Select(m => m.Code)],
            []);
}
