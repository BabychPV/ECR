// tests/Ecr.Infrastructure.Tests/Persistence/MonthColumnRouterPeriodVersionTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ B2 L4 (знахідка 2, A-2): версія маршрутизованого документа й екземпляра — версія ПЕРІОДУ (шкала версій пари
/// проєкт × шаблон), а не чинна версія пари. На справжньому SQL Server.
/// </summary>
/// <remarks>
/// <para>
/// Світ: шаблон T — v1 з 202601, v2 з 202603 (перенос «з 03»); чинна версія основного шаблону проєкту — v2. Другий
/// документ — власного шаблону T2: w1 з 202601, w2 з 202604 (гілка <c>doc.fn_TemplateVersionOf</c>). Екземпляри таблиць
/// документа 1 у 202602 (таблиця v1) і 202603 (таблиця v2).
/// </para>
/// <para>
/// Мутаційні докази: у <see cref="MonthColumnRouter.GetDocumentAsync(long, PeriodKey, CancellationToken)"/> віддавати
/// чинну версію (як виклик без періоду) — червоніють перші три тести; в <c>ResolveInstancesAsync</c> повернути версію
/// пари замість <c>VersionOf/TemplateVersionOf</c> за періодом екземпляра — червоніє тест екземплярів.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class MonthColumnRouterPeriodVersionTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    private static readonly int[] Periods = [202601, 202602, 202603, 202604, 202612];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Документ_основного_шаблону_отримує_версію_періоду_а_виклик_без_періоду_чинну()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var router = Router(db, yearVersions: [w.V1, w.V2, w.W1, w.W2]);

        Assert.Equal(w.V1, (await router.GetDocumentAsync(w.Document1, new PeriodKey(202602), CancellationToken.None))!.TemplateVersionId);
        Assert.Equal(w.V2, (await router.GetDocumentAsync(w.Document1, new PeriodKey(202603), CancellationToken.None))!.TemplateVersionId);
        Assert.Equal(w.V2, (await router.GetDocumentAsync(w.Document1, new PeriodKey(202612), CancellationToken.None))!.TemplateVersionId);

        // Кеш — за (документ, період): повторний запит старого періоду після нового не віддає версію нового.
        Assert.Equal(w.V1, (await router.GetDocumentAsync(w.Document1, new PeriodKey(202601), CancellationToken.None))!.TemplateVersionId);

        // Без періоду — чинна версія, як і до L4.
        Assert.Equal(w.V2, (await router.GetDocumentAsync(w.Document1, CancellationToken.None))!.TemplateVersionId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Документ_власного_шаблону_отримує_версію_за_шкалою_свого_шаблону()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var router = Router(db, yearVersions: [w.V1, w.V2, w.W1, w.W2]);

        Assert.Equal(w.W1, (await router.GetDocumentAsync(w.Document2, new PeriodKey(202603), CancellationToken.None))!.TemplateVersionId);
        Assert.Equal(w.W2, (await router.GetDocumentAsync(w.Document2, new PeriodKey(202604), CancellationToken.None))!.TemplateVersionId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Маршрутизація_вирішується_за_версією_періоду_а_не_чинною()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();

        // Річну розкладку має лише v2: період до X (на v1) не маршрутизується, період з X — так.
        var router = Router(db, yearVersions: [w.V2]);

        Assert.Null(await router.GetDocumentAsync(w.Document1, new PeriodKey(202602), CancellationToken.None));
        Assert.NotNull(await router.GetDocumentAsync(w.Document1, new PeriodKey(202603), CancellationToken.None));
        Assert.NotNull(await router.GetDocumentAsync(w.Document1, CancellationToken.None));

        // І навпаки: річна лише v1 — чинна версія не маршрутизується, а старий період — так.
        var reverse = Router(db, yearVersions: [w.V1]);
        Assert.NotNull(await reverse.GetDocumentAsync(w.Document1, new PeriodKey(202602), CancellationToken.None));
        Assert.Null(await reverse.GetDocumentAsync(w.Document1, new PeriodKey(202603), CancellationToken.None));
        Assert.Null(await reverse.GetDocumentAsync(w.Document1, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Екземпляри_несуть_версію_свого_періоду_і_з_відомим_періодом_і_без_нього()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();

        // Пакет без періоду (скан без ключа партиції).
        var batch = await Router(db, yearVersions: [w.V1, w.V2, w.W1, w.W2])
            .ResolveInstancesAsync([w.Instance202602, w.Instance202603], null, CancellationToken.None);
        Assert.Equal(w.V1, batch[w.Instance202602].Document.TemplateVersionId);
        Assert.Equal(w.V2, batch[w.Instance202603].Document.TemplateVersionId);
        Assert.Equal(w.TableV1, batch[w.Instance202602].TableDefId);
        Assert.Equal(w.TableV2, batch[w.Instance202603].TableDefId);

        // Один екземпляр із відомим періодом (seek у партиції) — свіжий роутер, без кешу.
        var single = await Router(db, yearVersions: [w.V1, w.V2, w.W1, w.W2])
            .ResolveInstancesAsync([w.Instance202602], new PeriodKey(202602), CancellationToken.None);
        Assert.Equal(w.V1, single[w.Instance202602].Document.TemplateVersionId);

        // Версія, що не маршрутизується, екземпляр у результат не пускає — за версією ПЕРІОДУ екземпляра.
        var onlyNew = await Router(db, yearVersions: [w.V2])
            .ResolveInstancesAsync([w.Instance202602, w.Instance202603], null, CancellationToken.None);
        Assert.False(onlyNew.ContainsKey(w.Instance202602));
        Assert.True(onlyNew.ContainsKey(w.Instance202603));
    }

    /// <summary>
    /// An instance the caller has read with a plain version is answered from memory: the database, where its version is yearly here, is
    /// not asked. The other month of the same document, on a yearly version, is still read.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Known_instance_of_a_plain_version_is_not_read_again_and_a_yearly_month_is()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();
        TableInstanceRef[] known =
        [
            new(w.Instance202602, w.Document1, w.TableV1, w.W1, 202602),
            new(w.Instance202603, w.Document1, w.TableV2, w.V2, 202603),
        ];
        var router = Router(db, yearVersions: [w.V1, w.V2]);
        router.RememberUnrouted(known);

        Assert.Empty(await router.ResolveInstancesAsync([w.Instance202602], new PeriodKey(202602), CancellationToken.None));
        Assert.Null(await router.GetDocumentAsync(w.Document1, new PeriodKey(202602), CancellationToken.None));
        Assert.Equal(w.V2, (await router.GetDocumentAsync(w.Document1, new PeriodKey(202603), CancellationToken.None))!.TemplateVersionId);
        Assert.Equal(
            w.Instance202603,
            Assert.Single(await router.ResolveInstancesAsync([w.Instance202602, w.Instance202603], null, CancellationToken.None)).Key);
    }

    private static MonthColumnRouter Router(EcrDbContext db, int[] yearVersions)
    {
        var registry = Substitute.For<ITemplateLayoutRegistry>();
        registry.HasAny.Returns(true);
        registry.IsYearVersion(Arg.Any<int>()).Returns(call => yearVersions.Contains(call.Arg<int>()));
        return new MonthColumnRouter(db, new ConfigurationBuilder().Build(), registry);
    }

    private async Task<World> ArrangeAsync()
    {
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var (_, v1, v2) = await TemplateAsync(db, "MRP" + tag);
        var (template2, w1, w2) = await TemplateAsync(db, "MRQ" + tag);

        var tableV1 = await TableAsync(db, v1, "S" + tag);
        var tableV2 = await TableAsync(db, v2, "S" + tag);
        await TableAsync(db, w1, "S" + tag);
        await TableAsync(db, w2, "S" + tag);

        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var project = new Project(
            EcrCode.Create("MRP" + tag), Name(tag), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            v2.Id, PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();

        foreach (var period in Periods)
        {
            var key = new PeriodKey(period);
            db.Periods.Add(new Period(project.Id, key, (byte)key.Sequence, new DateOnly(key.Year, key.Sequence, 1),
                new DateOnly(key.Year, key.Sequence, DateTime.DaysInMonth(key.Year, key.Sequence))));
        }

        db.ProjectTemplates.Add(new ProjectTemplate(project.Id, template2.Id, w2.Id));
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(project.Id, v1.TemplateId, 202601, v1.Id),
            new ProjectTemplateVersion(project.Id, v1.TemplateId, 202603, v2.Id),
            new ProjectTemplateVersion(project.Id, template2.Id, 202601, w1.Id),
            new ProjectTemplateVersion(project.Id, template2.Id, 202604, w2.Id));

        var document1 = new Document(project.Id, "MRD1" + tag, 1, Now);
        var document2 = new Document(project.Id, "MRD2" + tag, 1, Now, template2.Id);
        db.Documents.AddRange(document1, document2);
        await db.SaveChangesAsync();

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var first = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 2, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(202602), first, document1.Id, tableV1, Now));
        db.TableInstances.Add(new TableInstance(new PeriodKey(202603), first + 1, document1.Id, tableV2, Now));
        await db.SaveChangesAsync();

        return new World(document1.Id, document2.Id, v1.Id, v2.Id, w1.Id, w2.Id, tableV1, tableV2, first, first + 1);
    }

    private static async Task<(Template Template, TemplateVersion V1, TemplateVersion V2)> TemplateAsync(EcrDbContext db, string code)
    {
        var template = new Template(EcrCode.Create(code), Name(code), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var v1 = new TemplateVersion(template.Id, "1", 1, Now);
        db.TemplateVersions.Add(v1);
        await db.SaveChangesAsync();
        var v2 = new TemplateVersion(template.Id, "2", 1, Now, v1.Id);
        db.TemplateVersions.Add(v2);
        await db.SaveChangesAsync();
        return (template, v1, v2);
    }

    /// <summary>Аркуш із таблицею «місяці в колонках» у версії; повертає Id таблиці.</summary>
    private static async Task<int> TableAsync(EcrDbContext db, TemplateVersion version, string sheetCode)
    {
        var sheet = new SheetDef(version.Id, EcrCode.Create(sheetCode), Name(sheetCode), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(
            sheet.Id, EcrCode.Create("T" + sheetCode), Name("T" + sheetCode), 1,
            TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        return table.Id;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record World(
        long Document1, long Document2, int V1, int V2, int W1, int W2, int TableV1, int TableV2,
        long Instance202602, long Instance202603);
}
