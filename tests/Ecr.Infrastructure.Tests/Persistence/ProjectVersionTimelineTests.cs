// tests/Ecr.Infrastructure.Tests/Persistence/ProjectVersionTimelineTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// RPT-STABLE Part B: ОДНА функція «версія за період» — чиста <see cref="ProjectVersionTimeline.VersionOf"/>, її кешований
/// сервіс і SQL-відповідник <c>doc.fn_VersionOf</c> дають однакову відповідь на всіх межах.
/// </summary>
/// <remarks>
/// Мутаційний доказ: у <c>ProjectVersionTimeline.VersionOf</c> замінити <c>&lt;=</c> на <c>&lt;</c> — червоніють «рівно на межі»
/// (чиста функція) і паритет із SQL.
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectVersionTimelineTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public void Чиста_функція_бере_найбільший_початок_не_пізніший_за_період_включно_з_межею()
    {
        TimelineEntry[] line = [new(202601, 10), new(202604, 20), new(202610, 30)];

        Assert.Equal(10, ProjectVersionTimeline.VersionOf(line, 202601, 99));   // рівно на першому початку
        Assert.Equal(10, ProjectVersionTimeline.VersionOf(line, 202603, 99));
        Assert.Equal(20, ProjectVersionTimeline.VersionOf(line, 202604, 99));   // рівно на межі - вже нова версія
        Assert.Equal(20, ProjectVersionTimeline.VersionOf(line, 202609, 99));
        Assert.Equal(30, ProjectVersionTimeline.VersionOf(line, 202610, 99));
        Assert.Equal(30, ProjectVersionTimeline.VersionOf(line, 203001, 99));
        Assert.Equal(10, ProjectVersionTimeline.VersionOf(line, 202512, 99));   // раніше першого рядка - перший рядок
        Assert.Equal(99, ProjectVersionTimeline.VersionOf([], 202604, 99));     // шкали немає - чинна версія
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public void Ефективний_початок_зсувається_на_січень_лише_для_сімейства_місяців_у_колонках()
    {
        Assert.Equal((202604, false), ProjectVersionTimeline.EffectiveFrom(202604, hasMonthsInColumns: false));
        Assert.Equal((202601, true), ProjectVersionTimeline.EffectiveFrom(202604, hasMonthsInColumns: true));
        Assert.Equal((202601, false), ProjectVersionTimeline.EffectiveFrom(202601, hasMonthsInColumns: true));   // січень - без зсуву
        Assert.Equal((202612, false), ProjectVersionTimeline.EffectiveFrom(202612, hasMonthsInColumns: false));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task SQL_функція_і_сервіс_дають_ту_саму_версію_на_всіх_межах_і_без_шкали()
    {
        var (v1, v2, v3) = await ThreeVersionsAsync();
        var projectId = await NewProjectAsync(v3, 202601, 202612);   // чинна = v3

        // Шкали немає: усі періоди - чинна версія (поведінка до Part B).
        await AssertParityAsync(projectId, [202601, 202606, 202612], expected: v3);

        // Шкала v1 (з січня), v2 (з квітня), v3 (з жовтня).
        var templateId = await TemplateOfAsync(v1);
        await using (var db = sql.CreateContext())
        {
            db.ProjectTemplateVersions.AddRange(
                new ProjectTemplateVersion(projectId, templateId, 202601, v1),
                new ProjectTemplateVersion(projectId, templateId, 202604, v2),
                new ProjectTemplateVersion(projectId, templateId, 202610, v3));
            await db.SaveChangesAsync();
        }

        var cases = new Dictionary<int, int>
        {
            [202512] = v1, [202601] = v1, [202603] = v1, [202604] = v2, [202609] = v2, [202610] = v3, [202612] = v3, [203001] = v3,
        };
        foreach (var (period, expected) in cases)
        {
            await AssertParityAsync(projectId, [period], expected);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Скидання_кешу_показує_нову_шкалу_а_свіже_читання_її_бачить_одразу()
    {
        var (v1, v2, _) = await ThreeVersionsAsync();
        var projectId = await NewProjectAsync(v2, 202601, 202612);
        var cache = new MemoryCache(new MemoryCacheOptions());
        await using var db = sql.CreateContext();
        var timeline = new ProjectVersionTimelineService(cache, db);

        Assert.Equal(v2, await timeline.VersionOfAsync(projectId, null, 202605, CancellationToken.None));   // кешовано: шкали немає

        var templateId = await TemplateOfAsync(v1);
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(projectId, templateId, 202601, v1), new ProjectTemplateVersion(projectId, templateId, 202604, v2));
        await db.SaveChangesAsync();

        Assert.Equal(v2, await timeline.VersionOfAsync(projectId, null, 202602, CancellationToken.None));          // кеш ще старий
        Assert.Equal(v1, await timeline.VersionOfFreshAsync(projectId, null, 202602, CancellationToken.None));     // писар бачить одразу
        timeline.Invalidate(projectId);
        Assert.Equal(v1, await timeline.VersionOfAsync(projectId, null, 202602, CancellationToken.None));
    }

    /// <summary>
    /// ✎ B2 L0 (A-1, знахідка 1): шкала — ПАРИ (проєкт, шаблон). Проєкт із двома шаблонами: сервіс із шаблоном дає те саме, що
    /// <c>doc.fn_TemplateVersionOf</c>, без шаблону — те саме, що <c>doc.fn_VersionOf</c> (основний шаблон), на всіх межах і
    /// в запасних гілках (чинна версія пари, <c>Project.TemplateVersionId</c>, шаблону в проєкті немає).
    /// </summary>
    /// <remarks>
    /// Мутаційний доказ: у <c>ProjectVersionTimelineService.LoadAsync</c> прибрати <c>t.TemplateId == template</c> — червоніє
    /// основний шаблон (рядки шаблону B «перебивають» A з 202603).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Сервіс_з_шаблоном_і_fn_TemplateVersionOf_дають_ту_саму_версію_для_кожного_шаблону_проєкту()
    {
        var (a1, a2, a3) = await ThreeVersionsAsync();
        var (b1, b2, b3) = await ThreeVersionsAsync();
        var (c1, _, _) = await ThreeVersionsAsync();
        var templateA = await TemplateOfAsync(a1);
        var templateB = await TemplateOfAsync(b1);
        var templateC = await TemplateOfAsync(c1);
        var projectId = await NewProjectAsync(a3, 202601, 202612);   // основний шаблон - A, чинна - a3

        // Без шкали й без рядків ProjectTemplate: A - Project.TemplateVersionId; B - нічого (0 / NULL).
        await AssertTemplateParityAsync(projectId, templateA, [202601, 202612], expected: a3);
        await AssertTemplateParityAsync(projectId, templateB, [202601, 202612], expected: 0);

        // B приєднано з чинною b3, шкали ще немає - b3 на всі періоди; A не змінилась.
        await using (var db = sql.CreateContext())
        {
            db.ProjectTemplates.Add(new ProjectTemplate(projectId, templateB, b3));
            await db.SaveChangesAsync();
        }

        await AssertTemplateParityAsync(projectId, templateB, [202601, 202606], expected: b3);
        await AssertTemplateParityAsync(projectId, templateA, [202606], expected: a3);

        // Шкали обох шаблонів: A - a1 (з 01), a2 (з 05); B - b1 (з 02), b2 (з 03), b3 (з 08).
        await using (var db = sql.CreateContext())
        {
            db.ProjectTemplateVersions.AddRange(
                new ProjectTemplateVersion(projectId, templateA, 202601, a1),
                new ProjectTemplateVersion(projectId, templateA, 202605, a2),
                new ProjectTemplateVersion(projectId, templateB, 202602, b1),
                new ProjectTemplateVersion(projectId, templateB, 202603, b2),
                new ProjectTemplateVersion(projectId, templateB, 202608, b3));
            await db.SaveChangesAsync();
        }

        var casesA = new Dictionary<int, int>
        {
            [202512] = a1, [202601] = a1, [202603] = a1, [202604] = a1, [202605] = a2, [202608] = a2, [203001] = a2,
        };
        var casesB = new Dictionary<int, int>
        {
            [202512] = b1, [202601] = b1, [202602] = b1, [202603] = b2, [202607] = b2, [202608] = b3, [203001] = b3,
        };
        foreach (var (period, expected) in casesA)
        {
            await AssertTemplateParityAsync(projectId, templateA, [period], expected);
        }

        foreach (var (period, expected) in casesB)
        {
            await AssertTemplateParityAsync(projectId, templateB, [period], expected);
        }

        // Шаблону в проєкті немає - 0 / NULL.
        await AssertTemplateParityAsync(projectId, templateC, [202606], expected: 0);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Чинна_версія_пари_з_ProjectTemplate_перемагає_Project_TemplateVersionId_як_у_SQL()
    {
        var (a1, a2, _) = await ThreeVersionsAsync();
        var templateA = await TemplateOfAsync(a1);
        var projectId = await NewProjectAsync(a1, 202601, 202612);
        await using (var db = sql.CreateContext())
        {
            db.ProjectTemplates.Add(new ProjectTemplate(projectId, templateA, a2));
            await db.SaveChangesAsync();
        }

        await AssertTemplateParityAsync(projectId, templateA, [202601, 202612], expected: a2);
        await using var context = sql.CreateContext();
        var service = new ProjectVersionTimelineService(new MemoryCache(new MemoryCacheOptions()), context);
        Assert.Equal(a2, await service.CurrentVersionAsync(projectId, null, CancellationToken.None));
        Assert.Equal(a2, await service.CurrentVersionAsync(projectId, templateA, CancellationToken.None));
        Assert.Null(await service.CurrentVersionAsync(int.MaxValue, null, CancellationToken.None));
    }

    /// <summary>
    /// ✎ B2 L0 (A-1): кеш ключується парою — відповідь для шаблону A не віддається для B; <c>Invalidate(projectId)</c> скидає
    /// ОБИДВА шаблони проєкту, а кеш іншого проєкту не чіпає.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Кеш_окремий_на_шаблон_а_Invalidate_скидає_всі_шаблони_проєкту()
    {
        var (a1, a2, _) = await ThreeVersionsAsync();
        var (b1, b2, _) = await ThreeVersionsAsync();
        var templateA = await TemplateOfAsync(a1);
        var templateB = await TemplateOfAsync(b1);
        var projectId = await NewProjectAsync(a1, 202601, 202612);
        var otherId = await NewProjectAsync(a1, 202601);
        var cache = new MemoryCache(new MemoryCacheOptions());
        await using var db = sql.CreateContext();
        db.ProjectTemplates.Add(new ProjectTemplate(projectId, templateB, b1));
        await db.SaveChangesAsync();
        var timeline = new ProjectVersionTimelineService(cache, db);

        Assert.Equal(a1, await timeline.VersionOfAsync(projectId, null, 202606, CancellationToken.None));
        Assert.Equal(a1, await timeline.VersionOfAsync(projectId, templateA, 202606, CancellationToken.None));
        Assert.Equal(b1, await timeline.VersionOfAsync(projectId, templateB, 202606, CancellationToken.None));
        Assert.Equal(a1, await timeline.VersionOfAsync(otherId, null, 202606, CancellationToken.None));

        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(projectId, templateA, 202601, a1), new ProjectTemplateVersion(projectId, templateA, 202604, a2),
            new ProjectTemplateVersion(projectId, templateB, 202601, b1), new ProjectTemplateVersion(projectId, templateB, 202605, b2),
            new ProjectTemplateVersion(otherId, templateA, 202601, a2));
        await db.SaveChangesAsync();

        // Кеш ще старий для всіх ключів проєкту.
        Assert.Equal(a1, await timeline.VersionOfAsync(projectId, null, 202606, CancellationToken.None));
        Assert.Equal(b1, await timeline.VersionOfAsync(projectId, templateB, 202606, CancellationToken.None));
        Assert.Empty(await timeline.GetAsync(projectId, templateB, CancellationToken.None));

        timeline.Invalidate(projectId);

        Assert.Equal(a2, await timeline.VersionOfAsync(projectId, null, 202606, CancellationToken.None));
        Assert.Equal(a2, await timeline.VersionOfAsync(projectId, templateA, 202606, CancellationToken.None));
        Assert.Equal(b2, await timeline.VersionOfAsync(projectId, templateB, 202606, CancellationToken.None));
        Assert.Equal(
            [new TimelineEntry(202601, b1), new TimelineEntry(202605, b2)],
            await timeline.GetAsync(projectId, templateB, CancellationToken.None));
        Assert.Equal(a1, await timeline.VersionOfAsync(otherId, null, 202606, CancellationToken.None));   // інший проєкт - кеш живий

        timeline.Invalidate(int.MaxValue);   // нічого не кешовано - не кидає
    }

    /// <summary>Сервіс із шаблоном (свіжо й через кеш) і <c>doc.fn_TemplateVersionOf</c> (NULL → 0) дають <paramref name="expected"/>.</summary>
    private async Task AssertTemplateParityAsync(int projectId, int templateId, int[] periods, int expected)
    {
        await using var db = sql.CreateContext();
        var service = new ProjectVersionTimelineService(new MemoryCache(new MemoryCacheOptions()), db);
        var mainTemplate = await db.Projects.Where(p => p.Id == projectId)
            .Select(p => db.TemplateVersions.Where(v => v.Id == p.TemplateVersionId).Select(v => v.TemplateId).First())
            .SingleAsync();
        foreach (var period in periods)
        {
            var viaService = await service.VersionOfFreshAsync(projectId, templateId, period, CancellationToken.None);
            var viaCache = await service.VersionOfAsync(projectId, templateId, period, CancellationToken.None);
            var viaSql = await db.Projects
                .Where(p => p.Id == projectId)
                .Select(p => (int?)EcrDbContext.TemplateVersionOf(p.Id, templateId, period))
                .FirstAsync() ?? 0;
            Assert.True(expected == viaService, $"шаблон {templateId}, період {period}: сервіс {viaService}, очікувалось {expected}");
            Assert.Equal(expected, viaCache);
            Assert.True(expected == viaSql, $"шаблон {templateId}, період {period}: SQL {viaSql}, очікувалось {expected}");

            if (templateId == mainTemplate)
            {
                // Основний шаблон: «без шаблону» (null) = doc.fn_VersionOf = той самий результат.
                Assert.Equal(expected, await service.VersionOfFreshAsync(projectId, null, period, CancellationToken.None));
                var viaCompat = await db.Projects
                    .Where(p => p.Id == projectId)
                    .Select(p => (int?)EcrDbContext.VersionOf(p.Id, period))
                    .FirstAsync() ?? 0;
                Assert.Equal(expected, viaCompat);
            }
        }
    }

    /// <summary>Шаблон версії (B74 PT01: рядок шкали несе TemplateId).</summary>
    private async Task<int> TemplateOfAsync(int versionId)
    {
        await using var db = sql.CreateContext();
        return await db.TemplateVersions.Where(v => v.Id == versionId).Select(v => v.TemplateId).SingleAsync();
    }

    private async Task AssertParityAsync(int projectId, int[] periods, int expected)
    {
        await using var db = sql.CreateContext();
        var service = new ProjectVersionTimelineService(new MemoryCache(new MemoryCacheOptions()), db);
        foreach (var period in periods)
        {
            var viaService = await service.VersionOfFreshAsync(projectId, null, period, CancellationToken.None);
            var viaSql = await db.Projects
                .Where(p => p.Id == projectId)
                .Select(p => EcrDbContext.VersionOf(p.Id, period))
                .FirstAsync();
            Assert.Equal(expected, viaService);
            Assert.Equal(expected, viaSql);
        }
    }

    private async Task<(int V1, int V2, int V3)> ThreeVersionsAsync()
    {
        await using var db = sql.CreateContext();
        var code = "PTL" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var template = new Template(EcrCode.Create(code), Name(code), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();

        var ids = new List<int>();
        foreach (var text in new[] { "1", "2", "3" })
        {
            var version = new TemplateVersion(template.Id, text, 1, Now);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            version.Publish(1, Now);
            await db.SaveChangesAsync();
            ids.Add(version.Id);
        }

        return (ids[0], ids[1], ids[2]);
    }

    private async Task<int> NewProjectAsync(int versionId, params int[] periods)
    {
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var project = new Project(
            EcrCode.Create("PRJ" + tag), Name(tag), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            versionId, PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        foreach (var period in periods)
        {
            var key = new PeriodKey(period);
            db.Periods.Add(new Period(project.Id, key, (byte)key.Sequence, new DateOnly(key.Year, key.Sequence, 1),
                new DateOnly(key.Year, key.Sequence, DateTime.DaysInMonth(key.Year, key.Sequence))));
        }

        await db.SaveChangesAsync();
        return project.Id;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
