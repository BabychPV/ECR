// tests/Ecr.Infrastructure.Tests/Jobs/SourceDirectReferenceCascadeTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ hse400-direct-ref P2 (DESIGN §3, AC-3/AC-7): каскад B80 ключований шаблоном-джерелом на справжній черзі в базі —
/// зміна документа-джерела, який споживач читає напряму (<c>DOCVALUE</c>, без зв'язки), будить споживачів ЛИШЕ проєкту
/// джерела; поки зв'язка є (Land v24 із REGFIND, до P4), її споживачі будяться як доти — у всіх проєктах (не замовкають).
/// </summary>
/// <remarks>
/// <para>
/// Світ: документ-джерело (шаблон S) і два споживачі з <c>DOCVALUE('S', …)</c> у різних проєктах; документ-джерело
/// переноситься в проєкт першого споживача (той самий проєкт). Граф — справжній (AST-запасний шлях).
/// </para>
/// <para>
/// Мутації (локально, build OK): у хуку не брати прямі джерела (<c>SourceLinks.LoadAsync</c> лише зі зв'язками) →
/// <see cref="Правка_джерела_без_зв_язки_будить_лише_споживача_свого_проєкту"/> червоний; у <c>SourceCascadeRouting</c>
/// фільтрувати проєкт і для ребер зі зв'язкою → <see cref="Зі_зв_язкою_REGFIND_споживач_іншого_проєкту_не_замовкає_AC7"/>
/// червоний; у воротах <c>DirectSourceChange</c> не звіряти проєкт → <see cref="Ворота_тримають_лише_споживача_проєкту_джерела"/>
/// червоний.
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Directive", "hse400-direct-ref")]
public sealed class SourceDirectReferenceCascadeTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const int Month = 10;

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-3")]
    public async Task Правка_джерела_без_зв_язки_будить_лише_споживача_свого_проєкту()
    {
        var w = await ArrangeAsync();

        await RunHookAsync(w.Source, [Month]);

        var parent = Assert.Single(await ParentRowsAsync($"src-t{w.Source.TemplateId}"));
        Assert.Equal(
            $"{nameof(IRegistryImpactRecalculationJob)}~{RegistryImpactRecalculationTarget.ForDirectSourceChange(w.Source.TemplateId, SourceDependencyWorld.Year, Month, w.Own.ProjectId)}",
            parent.TargetKey);
        Assert.Contains($"\"sourceTemplateId\":{w.Source.TemplateId}", parent.Payload, StringComparison.Ordinal);
        Assert.Contains($"\"sourceProjectId\":{w.Own.ProjectId}", parent.Payload, StringComparison.Ordinal);

        await RunParentAsync(parent.Payload!);

        Assert.Single(await RecalculationRowsAsync(w.Own));
        Assert.Empty(await RecalculationRowsAsync(w.Foreign));
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-7")]
    public async Task Зі_зв_язкою_REGFIND_споживач_іншого_проєкту_не_замовкає_AC7()
    {
        var w = await ArrangeAsync();
        var world = new SourceDependencyWorld(Sql);
        var (registryId, code) = await world.RegistryAsync();
        var legacy = await world.DocumentAsync([9, Month, 11], code);
        var bindingId = await world.BindingAsync(w.Source.TemplateId, registryId);

        await RunHookAsync(w.Source, [Month]);

        // Зв'язка — своя ціль, як доти (без проєкту); пряме посилання — своя.
        var parent = Assert.Single(await ParentRowsAsync($"source-change-b{bindingId}"));
        Assert.Equal(
            $"{nameof(IRegistryImpactRecalculationJob)}~{RegistryImpactRecalculationTarget.ForSourceChange(bindingId, SourceDependencyWorld.Year, Month)}",
            parent.TargetKey);
        await RunParentAsync(parent.Payload!);
        await RunParentAsync(Assert.Single(await ParentRowsAsync($"src-t{w.Source.TemplateId}")).Payload!);

        // REGFIND-споживач зв'язки (інший проєкт) — як доти; DOCVALUE-споживач свого проєкту — теж; чужий DOCVALUE — ні.
        Assert.Single(await RecalculationRowsAsync(legacy));
        Assert.Single(await RecalculationRowsAsync(w.Own));
        Assert.Empty(await RecalculationRowsAsync(w.Foreign));
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-3")]
    public async Task Ворота_тримають_лише_споживача_проєкту_джерела()
    {
        var w = await ArrangeAsync();
        await RunHookAsync(w.Source, [Month]);
        Assert.Single(await ParentRowsAsync($"src-t{w.Source.TemplateId}"));

        Assert.True(await PendingAsync(w.Own));
        Assert.False(await PendingAsync(w.Foreign));
    }

    /// <summary>
    /// Живий шлях після конвертера (огляд R3 H3): публікація пише ребро виду 6 (<c>cfg.FormulaDependency</c>), граф бере його
    /// з бази (не з AST), і зміна документа-джерела будить документ Land свого проєкту.
    /// </summary>
    /// <remarks>
    /// Мутації (локально, build OK): <c>BindSourceTemplate</c> не ставить шаблон → червоний; у
    /// <c>DependencyGraphProvider</c> гілка збережених ребер порожня (лишається AST) або бере не шаблон-джерело → червоний.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-3")]
    public async Task Опублікована_версія_ребро_виду_6_граф_з_бази_і_каскад_будить_Land()
    {
        var w = await ArrangeAsync();
        await PublishAsync(w.Own);
        await PublishAsync(w.Foreign);

        await using (var db = Sql.CreateContext())
        {
            var edge = Assert.Single(await (
                    from d in db.FormulaDependencies.AsNoTracking()
                    join f in db.FormulaDefs.AsNoTracking() on d.FormulaDefId equals (int?)f.Id
                    where f.TableDefId == w.Own.TableDefId && d.DependsOnKind == FormulaDependency.SourceDocumentKind
                    select d)
                .ToListAsync());
            Assert.Equal(w.Source.TemplateId, edge.SourceTemplateId);

            var graph = await SourceDependencyWorld.Graph(db).GetAsync(CancellationToken.None);
            var reference = Assert.Single(graph.Edges, e =>
                e.Kind == DependencyEdgeKind.DocumentReference
                && e.From == new DependencyNodeRef(DependencyNodeKind.Template, w.Source.TemplateId)
                && e.To == new DependencyNodeRef(DependencyNodeKind.Template, w.Own.TemplateId));
            Assert.Equal(["formulaDependency"], reference.Evidence.Select(e => e.Source).Distinct());
        }

        await RunHookAsync(w.Source, [Month]);
        await RunParentAsync(Assert.Single(await ParentRowsAsync($"src-t{w.Source.TemplateId}")).Payload!);

        Assert.Single(await RecalculationRowsAsync(w.Own));
        Assert.Empty(await RecalculationRowsAsync(w.Foreign));
    }

    /// <summary>Публікація тим самим шляхом, що в обробника: видобування → збереження ребер → перевірка циклу → стан.</summary>
    private async Task PublishAsync(TestDocument consumer)
    {
        await using var db = Sql.CreateContext();
        var store = new TemplateVersionStore(db);
        var version = await store.GetWithStructureAsync(consumer.TemplateVersionId, CancellationToken.None);
        var dependencies = PublishChecks.Dependencies(version, new RealFormulaEngine());
        await store.ReplaceFormulaDependenciesAsync(consumer.TemplateVersionId, dependencies, CancellationToken.None);
        await DependencyCyclePublishCheck.RefuseAsync(SourceDependencyWorld.Graph(db), version, dependencies, CancellationToken.None);
        version.Publish(1, DateTime.UtcNow);
        await db.SaveChangesAsync();
    }

    private sealed record World(TestDocument Source, TestDocument Own, TestDocument Foreign);

    private async Task<World> ArrangeAsync()
    {
        var world = new SourceDependencyWorld(Sql);
        var source = await world.DocumentAsync([Month]);
        string code;
        await using (var db = Sql.CreateContext())
        {
            code = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        }

        var own = await world.DocumentAsync([9, Month, 11]);
        var foreign = await world.DocumentAsync([9, Month, 11]);
        await using (var db = Sql.CreateContext())
        {
            foreach (var consumer in new[] { own, foreign })
            {
                var formula = new FormulaDef(
                    consumer.TableDefId, FormulaScope.Column, $"DOCVALUE('{code}', 'FG_Internal', 'Density20')", ExpressionDialect.Template);
                formula.AssignColumn(consumer.ColumnDefIds[1]);
                db.FormulaDefs.Add(formula);
            }

            await db.SaveChangesAsync();

            // Шаблон-джерело, як його бачить DOCVALUE: один документ на проєкт і таблиця-потік.
            await db.Templates.Where(x => x.Id == source.TemplateId).ExecuteUpdateAsync(x => x.SetProperty(y => y.SingleDocumentPerProject, true));
            await db.TableDefs.Where(x => x.Id == source.TableDefId).ExecuteUpdateAsync(x => x.SetProperty(y => y.Code, "FG_Internal"));

            // Документ-джерело — у проєкті першого споживача (той самий проєкт).
            await db.Documents.Where(d => d.Id == source.DocumentId)
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.ProjectId, own.ProjectId));
        }

        return new World(source with { ProjectId = own.ProjectId }, own, foreign);
    }

    private async Task RunHookAsync(TestDocument document, int[] months)
    {
        await using var host = NewHost();
        await new SourceDocumentChangeHook(host.Db, Scheduler(host))
            .OnSucceededAsync(
                new Dictionary<long, int[]> { [document.DocumentId] = [.. months.Select(SourceDependencyWorld.Period)] },
                0,
                CancellationToken.None);
    }

    private async Task RunParentAsync(string payload)
    {
        await using var host = NewHost();
        var jobs = Scheduler(host);
        await new RegistryImpactRecalculationJob(
                new RegistryImpactStore(host.Db),
                new CalculationTrigger(
                    jobs, new PeriodStore(host.Db), new WorkflowStore(host.Db), new DocumentStore(host.Db),
                    new DocumentSheetCopyStore(host.Db)),
                graph: SourceDependencyWorld.Graph(host.Db))
            .ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    private async Task<bool> PendingAsync(TestDocument consumer)
    {
        await using var db = Sql.CreateContext();
        var gate = new SourceCascadePendingGate(db, gateCache: new SourceBindingGateCache(), SourceDependencyWorld.Graph(db));
        return await gate.IsPendingAsync(consumer.DocumentId, SourceDependencyWorld.Period(Month), CancellationToken.None);
    }

    private static DbBackgroundJobScheduler Scheduler(Host host)
        => new(
            host.Queue,
            new QuartzJobScheduler(null, new JobProgressStore(host.Db), new SystemClock()),
            new JobQueueSignal());

    private async Task<List<JobProgress>> ParentRowsAsync(string source)
    {
        var prefix = $"{nameof(IRegistryImpactRecalculationJob)}~{source}-";
        await using var db = Sql.CreateContext();
        return await db.JobProgresses.AsNoTracking().Where(p => p.TargetKey!.StartsWith(prefix) && p.State == "Queued").ToListAsync();
    }

    private async Task<List<JobProgress>> RecalculationRowsAsync(TestDocument document)
    {
        var prefix = $"{nameof(IRecalculationJob)}~doc{document.DocumentId}-";
        await using var db = Sql.CreateContext();
        return await db.JobProgresses.AsNoTracking().Where(p => p.TargetKey!.StartsWith(prefix)).ToListAsync();
    }
}
