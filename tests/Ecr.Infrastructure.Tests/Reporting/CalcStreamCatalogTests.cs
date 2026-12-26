// tests/Ecr.Infrastructure.Tests/Reporting/CalcStreamCatalogTests.cs
using System.Data;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// calc-pi-2b (integ-calc-pi-2 AC-S): <c>tools/calc-streams/apply-streams.sql</c> застосовує каталог потоків ідемпотентно за
/// кодом — новий потік додає, повтор того самого каталогу нічого не змінює, а потік без джерела/методології пропускає з
/// причиною. ✎ fx-calc-streams-live-ready: запит каталогу — у визначенні потоку (SourceQuery, AC-1); режим Shadow не чіпає
/// старий суб'єкт без потоку (як живі 11–15), а пише тіньовий <c>&lt;код&gt;_PI</c>; Switch — окремий крок: старий стає
/// потоком, тіньовий вимикається; "projects" привʼязує потік до проєктів (AC-3).
/// </summary>
/// <remarks>
/// Каталог — <c>tools/calc-streams/example/streams.json</c> (вигаданий; справжній — поза git) з кодами, суфіксованими на
/// прогін. Мутації (докази): MERGE без збігу за <c>Code</c> (завжди INSERT) — другий прогін падає на унікальному коді;
/// порівняння «до/після» завжди «Updated» — червоніє «Unchanged». ✎ fx-calc-streams-live-ready: ціль завжди <c>@code</c>
/// (без тіньового) — червоніє «старий не чіпається»; Switch без вимкнення тіньового — червоніє <c>IsActive</c>; звʼязки поза
/// знімком «до/після» — червоніє «Unchanged» після зміни зміщення.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcStreamCatalogTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-S")]
    public async Task Каталог_потоків_застосовується_за_кодом_ідемпотентно_а_старий_суб_єкт_отримує_тіньовий_потік()
    {
        var catalog = await ArrangeAsync();

        var first = await ApplyAsync(catalog);
        Assert.Equal("Inserted", first[Code("EX_EVENTS")].Action);
        Assert.Equal("Inserted", first[Shadow("EX_UNITS")].Action);   // старий суб'єкт із тим самим кодом — тіньовий потік
        Assert.False(first.ContainsKey(Code("EX_UNITS")));
        Assert.Contains($"shadow of {Code("EX_UNITS")}", first[Shadow("EX_UNITS")].Message, StringComparison.Ordinal);
        Assert.Contains("Created", first[Code("EX_EVENTS")].Message, StringComparison.Ordinal);
        Assert.Equal("Inserted", first[Code("EX_LIMITS")].Action);   // довідковий потік (без методології) — після міграції CalcSubjectReferenceStreams

        await using (var db = Context())
        {
            Assert.Null((await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Code("EX_LIMITS"))).MethodologyId);
            var legacy = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Code("EX_UNITS"));
            Assert.Equal(("SELECT 1 AS Legacy", (int?)null, "legacy"), (legacy.SourceQuery, legacy.SourceEntityId, legacy.Name)); // не чіпано
            var units = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Shadow("EX_UNITS"));
            Assert.Equal(string.Empty, units.SourceQuery);   // у каталозі запиту немає — типовий запит вʼюхи
            Assert.EndsWith("(PI shadow)", units.Name, StringComparison.Ordinal);
            Assert.NotNull(units.SourceEntityId);
            Assert.Equal(CalcSubjectUnpackKind.SplitSlots, units.UnpackKind);
            Assert.Equal("EFID;Unit", units.RowKeyColumns);
            Assert.Equal(3, await db.CalcSubjectSlots.CountAsync(x => x.CalcSubjectId == units.Id));

            var events = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Code("EX_EVENTS"));
            Assert.StartsWith("SELECT ID AS EFID", events.SourceQuery, StringComparison.Ordinal);   // AC-1: запит — у визначенні потоку
            var rules = await db.CalcSubjectPermitRules.AsNoTracking().Where(x => x.CalcSubjectId == events.Id)
                .OrderBy(x => x.Ordinal).Select(x => new { x.Op, x.Value, x.PermitFlagField }).ToListAsync();
            Assert.Equal(
                [new { Op = CalcSubjectRuleOp.StartsWith, Value = (string?)"North", PermitFlagField = "Form_N" },
                 new { Op = CalcSubjectRuleOp.StartsWith, Value = (string?)"South", PermitFlagField = "Form_S" }],
                rules);
            var columns = await db.CalcSubjectViewColumns.AsNoTracking().Where(x => x.CalcSubjectId == events.Id)
                .OrderBy(x => x.Ordinal).Select(x => x.ColumnName).ToListAsync();
            Assert.Equal(["Category", "StartTime", "Volume", "E_CO2", "Permit"], columns);
        }

        // Повтор того самого каталогу — нічого не змінено.
        var second = await ApplyAsync(catalog);
        Assert.Equal("Unchanged", second[Code("EX_EVENTS")].Action);
        Assert.Equal("Unchanged", second[Shadow("EX_UNITS")].Action);

        // Зміна в каталозі (друге правило дозволу прибрано) — Updated, частини замінено цілком.
        var changed = catalog.Replace(
            ",\n        { \"op\": \"StartsWith\", \"value\": \"South\", \"flag\": \"Form_S\" }", string.Empty, StringComparison.Ordinal);
        Assert.NotEqual(catalog, changed);
        var third = await ApplyAsync(changed);
        Assert.Equal("Updated", third[Code("EX_EVENTS")].Action);
        Assert.Equal("Unchanged", third[Shadow("EX_UNITS")].Action);
        await using (var db = Context())
        {
            var id = await db.CalcSubjects.Where(s => s.Code == Code("EX_EVENTS")).Select(s => s.Id).SingleAsync();
            Assert.Equal(1, await db.CalcSubjectPermitRules.CountAsync(x => x.CalcSubjectId == id));
            Assert.Equal(1, await db.CalcSubjects.CountAsync(s => s.Code == Code("EX_EVENTS")));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-S")]
    public async Task Потік_із_невідомою_операцією_видом_чи_методологією_правила_пропускається_з_причиною_решта_застосовується()
    {
        _ = await ArrangeAsync();
        string Stream(string code, string parts) => $$"""
            { "code": "{{Code(code)}}", "dataSource": "{{Code("EX_PI")}}", "sourceEntity": "Example_Events_V",
              "methodology": "{{Code("EX_EVENTS_M")}}", "grain": "Event", "keyColumns": ["EFID"], "eventIdColumn": "EFID", {{parts}} }
            """;
        var catalog = $$"""
            { "streams": [
              {{Stream("BAD_RULE_M", "\"rowMethodologies\": [ { \"column\": \"Fluid\", \"op\": \"Equals\", \"value\": \"N2\", \"methodology\": \"NO_SUCH_M\" } ]")}},
              {{Stream("BAD_OP", "\"permitRules\": [ { \"op\": \"Like\", \"value\": \"A\", \"flag\": \"Form_A\" } ]")}},
              {{Stream("BAD_KIND", "\"viewColumns\": [ { \"kind\": \"Formula\", \"source\": \"X\" } ]")}},
              {{Stream("GOOD", "\"permitRules\": [ { \"op\": \"Any\", \"flag\": \"Form_A\" } ]")}}
            ] }
            """;

        var result = await ApplyAsync(catalog);

        Assert.Equal(("Skipped", "rowMethodologies[0]: methodology NO_SUCH_M not found"), result[Code("BAD_RULE_M")]);
        Assert.Equal(("Skipped", "permitRules[0]: op Like is unknown"), result[Code("BAD_OP")]);
        Assert.Equal(("Skipped", "viewColumns[0]: kind Formula is unknown"), result[Code("BAD_KIND")]);
        Assert.Equal("Inserted", result[Code("GOOD")].Action);
        await using var db = Context();
        Assert.Equal(0, await db.CalcSubjects.CountAsync(s => s.Code.StartsWith("BAD_") && s.Code.EndsWith(_tag)));
    }

    /// <summary>
    /// ✎ fx-calc-streams-live-ready (AC-3): Switch — окремий крок після паритету: старий суб'єкт стає потоком із запитом
    /// каталогу, тіньовий вимикається; повтор Switch — Unchanged.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-3")]
    public async Task Switch_переводить_старий_суб_єкт_у_потік_і_вимикає_тіньовий()
    {
        var catalog = await ArrangeAsync();
        _ = await ApplyAsync(catalog);

        var switched = await ApplyAsync(catalog, "Switch");

        Assert.Equal("Updated", switched[Code("EX_UNITS")].Action);
        Assert.Contains($"shadow {Shadow("EX_UNITS")} deactivated", switched[Code("EX_UNITS")].Message, StringComparison.Ordinal);
        Assert.Equal("Unchanged", switched[Code("EX_EVENTS")].Action);   // не мав старого — ціль та сама
        await using (var db = Context())
        {
            var units = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Code("EX_UNITS"));
            Assert.NotNull(units.SourceEntityId);
            Assert.Equal(string.Empty, units.SourceQuery);   // старий T-SQL замінено запитом каталогу (тут — типовий запит вʼюхи)
            Assert.Equal(CalcSubjectUnpackKind.SplitSlots, units.UnpackKind);
            Assert.False((await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Shadow("EX_UNITS"))).IsActive);
        }

        var again = await ApplyAsync(catalog, "Switch");
        Assert.Equal("Unchanged", again[Code("EX_UNITS")].Action);

        // ✎ огляд #1118 MED: код X_PI поруч із X зарезервовано за тінню — каталог не займає його власним потоком.
        var reserved = await ApplyAsync(catalog.Replace($"\"{Code("EX_EVENTS")}\"", $"\"{Shadow("EX_UNITS")}\"", StringComparison.Ordinal), "Switch");
        Assert.Equal(("Skipped", $"stream {Shadow("EX_UNITS")} is a shadow of {Code("EX_UNITS")}: clear its \"Shadow of\" first"), reserved[Shadow("EX_UNITS")]);
    }

    /// <summary>
    /// F198: the catalog finds the shadow by its mark, so one with another code is written again and switched off as before. A stream that only
    /// has the name of a shadow is neither overwritten nor switched off.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-3")]
    public async Task The_catalog_knows_a_shadow_by_its_mark_and_not_by_its_code()
    {
        var catalog = await ArrangeAsync();
        _ = await ApplyAsync(catalog);
        var renamed = Code("UNITS_CHECK");
        await using (var db = Context())
        {
            var units = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Code("EX_UNITS"));
            Assert.Equal(units.Id, (await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == Shadow("EX_UNITS"))).ShadowOfId);
            await db.CalcSubjects.Where(s => s.Code == Shadow("EX_UNITS")).ExecuteUpdateAsync(x => x.SetProperty(s => s.Code, renamed));
        }

        var again = await ApplyAsync(catalog);
        Assert.Equal("Unchanged", again[renamed].Action);
        Assert.False(again.ContainsKey(Shadow("EX_UNITS")));

        await using (var db = Context())
        {
            await db.CalcSubjects.Where(s => s.Code == renamed)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.Code, Shadow("EX_UNITS")).SetProperty(s => s.ShadowOfId, (int?)null));
        }

        var refused = (await ApplyAsync(catalog))[Shadow("EX_UNITS")];
        Assert.Equal("Skipped", refused.Action);
        Assert.Contains("is not marked as the shadow of", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("deactivated", (await ApplyAsync(catalog, "Switch"))[Code("EX_UNITS")].Message ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ fx-shadow-stream-binding (AC-0, живий випадок b64): тінь <c>FLERT_INT_FG_PI</c>/<c>FLERT_CONT_FG_PI</c> записано з
    /// порожнім <c>SourceProjectId</c> — DOCVALUE("HSE400", …) без проєкту порожній, і кожен рядок відхилено
    /// <c>hse400_composition_missing</c>, хоча старий суб'єкт (SourceProjectId = 1) рахує. Тінь бере проєкт старого суб'єкта;
    /// уже записана тінь із порожнім проєктом заповнюється повторним застосуванням (Updated), далі — Unchanged.
    /// </summary>
    /// <remarks>
    /// Мутації (докази): INSERT тіні з <c>NULL</c> замість проєкту старого — червоніє «тінь бере проєкт»; MATCHED без
    /// заповнення — червоніє «порожній проєкт заповнено»; <c>SourceProjectId</c> поза знімком «до/після» — червоніє «Updated».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-3")]
    public async Task Тінь_бере_проєкт_DOCVALUE_старого_суб_єкта_і_заповнює_порожній_повторним_застосуванням()
    {
        var catalog = await ArrangeAsync();
        var projectId = (await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202603, columnCount: 1, rowCount: 1)).ProjectId;
        await SetSourceProjectAsync(Code("EX_UNITS"), projectId);

        // ✎ project-window (§7.7): запуск читає запис на рік — тінь бере й записи років старого суб'єкта.
        await using (var db = Context())
        {
            var oldId = await db.CalcSubjects.Where(s => s.Code == Code("EX_UNITS")).Select(s => s.Id).SingleAsync();
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(oldId, 2026, projectId));
            await db.SaveChangesAsync();
        }

        Assert.Equal("Inserted", (await ApplyAsync(catalog))[Shadow("EX_UNITS")].Action);
        Assert.Equal(projectId, await SourceProjectAsync(Shadow("EX_UNITS")));
        await using (var db = Context())
        {
            var year = await (
                    from x in db.CalcSubjectSourceProjects.AsNoTracking()
                    join s in db.CalcSubjects.AsNoTracking() on x.CalcSubjectId equals s.Id
                    where s.Code == Shadow("EX_UNITS")
                    select new { x.Year, x.ProjectId })
                .SingleAsync();
            Assert.Equal(((short)2026, projectId), (year.Year, year.ProjectId));
        }

        Assert.Null(await SourceProjectAsync(Code("EX_EVENTS")));   // власний потік без старого суб'єкта — проєкту не вигадує

        // Тінь, записана до виправлення (як 17, 18, 20 на live), — порожній проєкт заповнюється повторним застосуванням.
        await SetSourceProjectAsync(Shadow("EX_UNITS"), null);
        var healed = await ApplyAsync(catalog);
        Assert.Equal("Updated", healed[Shadow("EX_UNITS")].Action);
        Assert.Equal(projectId, await SourceProjectAsync(Shadow("EX_UNITS")));
        Assert.Equal("Unchanged", (await ApplyAsync(catalog))[Shadow("EX_UNITS")].Action);

        // Switch: старий суб'єкт стає потоком і свій проєкт зберігає.
        _ = await ApplyAsync(catalog, "Switch");
        Assert.Equal(projectId, await SourceProjectAsync(Code("EX_UNITS")));
    }

    /// <summary>
    /// ✎ fx-calc-streams-live-ready (AC-3): "projects" каталогу привʼязує потік до проєктів (зміщення й фільтри); повтор —
    /// Unchanged, зміна зміщення — Updated, порожній перелік знімає звʼязки, немає ключа — звʼязки не чіпає, невідомий
    /// проєкт — потік пропускається.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-3")]
    public async Task Проєкти_каталогу_привʼязують_потік_ідемпотентно()
    {
        _ = await ArrangeAsync();
        var projectId = (await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202603, columnCount: 1, rowCount: 1)).ProjectId;
        string projectCode;
        await using (var db = Context())
        {
            projectCode = await db.Projects.Where(p => p.Id == projectId).Select(p => p.Code).SingleAsync();
        }

        string Catalog(string projects) => $$"""
            { "streams": [ { "code": "{{Code("LINKED")}}", "dataSource": "{{Code("EX_PI")}}", "sourceEntity": "Example_Events_V",
              "methodology": "{{Code("EX_EVENTS_M")}}", "grain": "Event", "keyColumns": ["EFID"], "eventIdColumn": "EFID"{{projects}} } ] }
            """;
        var linked = Catalog(
            ", \"projects\": [ { \"code\": \"" + projectCode + "\", \"offsetAfterDays\": 5, "
            + "\"filters\": [ { \"column\": \"Category\", \"op\": \"StartsWith\", \"value\": \"North\" } ] } ]");

        Assert.Equal("Inserted", (await ApplyAsync(linked))[Code("LINKED")].Action);
        await using (var db = Context())
        {
            var id = await db.CalcSubjects.Where(s => s.Code == Code("LINKED")).Select(s => s.Id).SingleAsync();
            var link = await db.CalcSubjectProjects.AsNoTracking().SingleAsync(l => l.CalcSubjectId == id);
            Assert.Equal((projectId, (short)0, (short)5), (link.ProjectId, link.OffsetBeforeDays, link.OffsetAfterDays));
            var filter = await db.CalcSubjectProjectFilters.AsNoTracking().SingleAsync(f => f.CalcSubjectId == id);
            Assert.Equal(("Category", CalcSubjectRuleOp.StartsWith, (string?)"North"), (filter.Column, filter.Op, filter.Value));
        }

        Assert.Equal("Unchanged", (await ApplyAsync(linked))[Code("LINKED")].Action);
        Assert.Equal("Updated", (await ApplyAsync(linked.Replace("\"offsetAfterDays\": 5", "\"offsetAfterDays\": 7", StringComparison.Ordinal)))[Code("LINKED")].Action);
        Assert.Equal("Unchanged", (await ApplyAsync(Catalog(string.Empty)))[Code("LINKED")].Action);   // немає ключа — звʼязки лишились
        Assert.Equal("Updated", (await ApplyAsync(Catalog(", \"projects\": []")))[Code("LINKED")].Action);
        await using (var db = Context())
        {
            var id = await db.CalcSubjects.Where(s => s.Code == Code("LINKED")).Select(s => s.Id).SingleAsync();
            Assert.False(await db.CalcSubjectProjects.AnyAsync(l => l.CalcSubjectId == id));
        }

        var missing = await ApplyAsync(Catalog(", \"projects\": [ { \"code\": \"NO_SUCH_PROJECT\" } ]"));
        Assert.Equal(("Skipped", "projects[0]: project NO_SUCH_PROJECT not found"), missing[Code("LINKED")]);
    }

    /// <summary>
    /// ✎ project-window (етап 4, §7.3; рішення 12-A): каталог тримає правило «один потік — один об'єкт» тією ж логікою, що
    /// <c>StreamBindingRule</c> на екрані: пара проєктів прив'язок із перетином дат або в різних поясах відмовляє (потік
    /// пропущено з причиною, звʼязки не змінено), лише коли хоча б один із двох має <c>StreamEnforcement = 1</c>; довідковий
    /// потік (без методології) — без перевірки; правило вимкнене на обох — як доти.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): прибрати <c>a.Enforced = 1 OR b.Enforced = 1</c> — червоніє «правило вимкнене — застосовано»;
    /// прибрати виняток довідкового — червоніє «довідковий застосовано»; прибрати гілку поясів — червоніє «різні пояси».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Каталог_відмовляє_потоку_з_перетином_дат_проєктів_лише_за_ввімкненого_правила()
    {
        _ = await ArrangeAsync();
        var a = await ProjectAsync("A", new DateOnly(2096, 1, 1), new DateOnly(2096, 12, 31));
        var overlap = await ProjectAsync("B", new DateOnly(2096, 7, 1), new DateOnly(2097, 6, 30));
        var next = await ProjectAsync("C", new DateOnly(2097, 7, 1), new DateOnly(2098, 6, 30));

        string Catalog(string code, string? methodology, params string[] projects) => $$"""
            { "streams": [ { "code": "{{Code(code)}}", "dataSource": "{{Code("EX_PI")}}", "sourceEntity": "Example_Events_V",
              "methodology": {{(methodology is null ? "null" : $"\"{Code(methodology)}\"")}}, "grain": "Event", "keyColumns": ["EFID"], "eventIdColumn": "EFID",
              "projects": [ {{string.Join(", ", projects.Select(p => $$"""{ "code": "{{p}}" }"""))}} ] } ] }
            """;

        // Правило вимкнене на обох проєктах — перетин дат дозволено, як доти.
        Assert.Equal("Inserted", (await ApplyAsync(Catalog("ONE", "EX_EVENTS_M", a.Code, overlap.Code)))[Code("ONE")].Action);

        // Правило ввімкнене на одному з пари — відмова; чинні звʼязки не змінено.
        await EnforceAsync(overlap.Id, true);
        var refused = await ApplyAsync(Catalog("ONE", "EX_EVENTS_M", a.Code, overlap.Code, next.Code));
        Assert.Equal(
            ("Skipped", $"projects {a.Code} and {overlap.Code} have overlapping dates: one stream — one object (StreamEnforcement)"),
            refused[Code("ONE")]);
        Assert.Equal(2, await LinkCountAsync(Code("ONE")));

        // Каталог без "projects" перевіряє чинні звʼязки — та сама відмова.
        var kept = await ApplyAsync(Catalog("ONE", "EX_EVENTS_M", a.Code, overlap.Code).Replace("\"projects\"", "\"projectsOff\"", StringComparison.Ordinal));
        Assert.Equal("Skipped", kept[Code("ONE")].Action);

        // Дозволено: сусідні роки без перетину в одному поясі.
        Assert.Equal("Updated", (await ApplyAsync(Catalog("ONE", "EX_EVENTS_M", overlap.Code, next.Code)))[Code("ONE")].Action);
        Assert.Equal(2, await LinkCountAsync(Code("ONE")));

        // Різні пояси — відмова й без перетину дат.
        await SetZoneAsync(next.Id, "Europe/Kyiv");
        var zones = await ApplyAsync(Catalog("ONE", "EX_EVENTS_M", overlap.Code, next.Code));
        Assert.Equal(
            ("Skipped", $"projects {overlap.Code} and {next.Code} are in different time zones: one stream — one object (StreamEnforcement)"),
            zones[Code("ONE")]);

        // Довідковий потік (без методології) — без перевірки, хоч правило ввімкнене.
        Assert.Equal("Inserted", (await ApplyAsync(Catalog("REF", null, a.Code, overlap.Code, next.Code)))[Code("REF")].Action);
        Assert.Equal(3, await LinkCountAsync(Code("REF")));

        await EnforceAsync(overlap.Id, false);
    }

    /// <summary>
    /// Проєкт БЕЗ документів: правило читає лише дати, пояс і рівень правила проєкту. ⛔ Не <c>TestDocumentBuilder</c>: зайві
    /// документи в спільній тестовій базі зсувають статистику <c>doc.*</c>, а від неї залежать межі читань сусідніх класів
    /// (<c>ReportViewMonthOwnershipTests</c>: 9660 читань замість ≤ 9000 у наборі core-reporting) — тест не лишає того, що йому не потрібне.
    /// </summary>
    private async Task<(int Id, string Code)> ProjectAsync(string suffix, DateOnly start, DateOnly end)
    {
        await using var db = Context();
        var code = $"SB{suffix}_{_tag}";

        // Версія шаблону й політика періодів — будь-які наявні (FK); у порожній базі — один документ-фікстура на всі проєкти.
        var templateVersionId = await db.TemplateVersions.AsNoTracking().OrderBy(v => v.Id).Select(v => v.Id).FirstOrDefaultAsync();
        if (templateVersionId == 0)
        {
            templateVersionId = (await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202603, columnCount: 1, rowCount: 1)).TemplateVersionId;
        }

        var policyId = await db.PeriodPolicies.AsNoTracking().OrderBy(x => x.Id).Select(x => x.Id).FirstAsync();
        var project = new Ecr.Domain.Entities.Documents.Project(
            EcrCode.Create(code), Name(code), start, end, templateVersionId, PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();

        // Рік проєкту — з дат (як у проєктів до PW01): перевірка правила читає лише дати, пояс і рівень правила.
        _ = await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET [Year] = NULL WHERE Id = {project.Id}");
        return (project.Id, code);
    }

    private async Task EnforceAsync(int projectId, bool on)
    {
        await using var db = Context();
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET StreamEnforcement = {(on ? 1 : 0)} WHERE Id = {projectId}"));
    }

    private async Task SetZoneAsync(int projectId, string zone)
    {
        await using var db = Context();
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET TimeZoneId = {zone} WHERE Id = {projectId}"));
    }

    private async Task<int> LinkCountAsync(string code)
    {
        await using var db = Context();
        return await db.CalcSubjectProjects.AsNoTracking().CountAsync(l => db.CalcSubjects.Any(s => s.Id == l.CalcSubjectId && s.Code == code));
    }

    private string Code(string code) => $"{code}_{_tag}";

    private string Shadow(string code) => $"{Code(code)}_PI";

    private async Task<string> ArrangeAsync()
    {
        int methodologyId;
        await using (var db = Context())
        {
            var source = new DataSource(EcrCode.Create("EX_PI_" + _tag), Name("pi"), ExternalTransport.Sql, "sql://test", "secret-" + _tag);
            db.DataSources.Add(source);
            var methodology = new Methodology(EcrCode.Create("EX_EVENTS_M_" + _tag), Name("m"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            foreach (var view in new[] { "Example_Events_V", "Example_Units_V", "Example_Limits_V" })
            {
                db.SourceEntities.Add(new SourceEntity(source.Id, view, RegistrySourceKind.External, SourceEntityKind.TemplateView));
            }

            // Старий суб'єкт (без потоку) з кодом із каталогу — як живі FLERT_* 11–15.
            db.CalcSubjects.Add(new CalcSubject(
                Code("EX_UNITS"), "legacy", source.Id, "SELECT 1 AS Legacy", "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event, null));
            await db.SaveChangesAsync();
            methodologyId = methodology.Id;
        }

        Assert.True(methodologyId > 0);
        var text = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tools", "calc-streams", "example", "streams.json"));
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (var code in new[] { "EX_PI", "EX_EVENTS_M", "EX_EVENTS", "EX_UNITS", "EX_LIMITS" })
        {
            text = text.Replace($"\"{code}\"", $"\"{Code(code)}\"", StringComparison.Ordinal);
        }

        return text;
    }

    private async Task<Dictionary<string, (string Action, string Message)>> ApplyAsync(string catalog, string mode = "Shadow")
    {
        var script = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tools", "calc-streams", "apply-streams.sql"));
        var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = script;
        command.CommandTimeout = 120;
        command.Parameters.Add(new SqlParameter("@Catalog", SqlDbType.NVarChar, -1) { Value = catalog });
        command.Parameters.Add(new SqlParameter("@Mode", SqlDbType.NVarChar, 16) { Value = mode });
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = (reader.GetString(2), reader.IsDBNull(3) ? string.Empty : reader.GetString(3));
        }

        return result;
    }

    private async Task SetSourceProjectAsync(string code, int? projectId)
    {
        await using var db = Context();
        var changed = await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalcSubject SET SourceProjectId = {projectId} WHERE Code = {code}");
        Assert.Equal(1, changed);
    }

    private async Task<int?> SourceProjectAsync(string code)
    {
        await using var db = Context();
        return await db.CalcSubjects.AsNoTracking().Where(s => s.Code == code).Select(s => s.SourceProjectId).SingleAsync();
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Корінь репозиторію (Ecr.sln) не знайдено.");
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
