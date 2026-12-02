// tests/Ecr.Application.Tests/Templates/TemplateImportPlannerTests.cs
using Ecr.Application.Errors;
using Ecr.Application.Templates.Package;
using Ecr.Application.Templates.Package.Import;
using Ecr.Domain.Enums;
using Ecr.TestKit;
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

    private static readonly TemplateImportAcceptDto AcceptAll = new(
        ["STATUSES", "PTHDR", "PRMG_GRP"], ["STATUSES", "PTHDR", "PRMG_GRP"], ["PT1", "GRP"], ["PT1", "GRP"]);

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

    // ── Опора ─────────────────────────────────────────────────────────────

    /// <summary>Пакет графа мапера без видаленого запису OLD у правилі «рядки, що не рахуються».</summary>
    private static TemplatePackageDto Package()
    {
        var package = TemplatePackageMapper.Map(TemplatePackageMapperTests.Source(), Now, null);
        var sheet = package.TemplateVersion.Sheets.Single();
        return package with
        {
            Warnings = [],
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

    private static TemplateImportState EmptyState()
        => new(false, [], [], [], [], [], [], []);

    private static TemplateImportState SameState(TemplatePackageDto package)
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
