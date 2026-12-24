// tests/Ecr.Infrastructure.Tests/Persistence/GasCompositionStoreLockTests.cs
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Templates;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Замкнені періоди складу газу (D-NEW) на справжній базі: актуальний прогін методології, що читає довідник складу, у
/// ЗАКРИТОМУ періоді або на ЗАТВЕРДЖЕНОМУ аркуші — замикає; відкритий і незатверджений — лише залежний (перерахунок).
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не в коміті): (1) прибрати <c>r.Closed ||</c> у <see cref="GasCompositionStore.ListLockedPeriodsAsync(GasRegistryIds, CancellationToken)"/> →
/// <c>Закритий_період_замикає</c> червоний; (2) прибрати <c>|| r.Approved</c> → <c>Затверджений_аркуш_замикає_відкритий_період</c>
/// червоний; (3) прибрати <c>run.Status == Current</c> → <c>Застарілий_прогін_не_замикає</c> червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class GasCompositionStoreLockTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTime Now = new(2026, 11, 24, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task Закритий_період_замикає()
    {
        var f = await ArrangeAsync(PeriodState.Closed);

        var locked = await LockedAsync(f.Ids);

        var period = Assert.Single(locked);
        Assert.Equal(f.PeriodKey, period.PeriodKey);
        Assert.Equal(GasLockedPeriod.Closed, period.Reason);
        Assert.Empty(await DependentsAsync(f.Ids));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task Відкритий_незатверджений_не_замикає_а_дає_рік_перерахунку()
    {
        var f = await ArrangeAsync(PeriodState.Open);

        Assert.Empty(await LockedAsync(f.Ids));
        var dependents = await DependentsAsync(f.Ids);
        Assert.Equal([f.PeriodKey / 100], dependents[f.Ids.Composition]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task Затверджений_аркуш_замикає_відкритий_період()
    {
        var f = await ArrangeAsync(PeriodState.Open, approve: true);

        var period = Assert.Single(await LockedAsync(f.Ids));
        Assert.Equal(GasLockedPeriod.Approved, period.Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task Застарілий_прогін_не_замикає()
    {
        var f = await ArrangeAsync(PeriodState.Closed, current: false);

        Assert.Empty(await LockedAsync(f.Ids));
    }

    /// <summary>
    /// ✎ SGF AC-6 (C4(a), D4): перевантаження за id довідника — той самий зв'язок, а вікно періоду — з
    /// <c>doc.Period.PeriodStart/PeriodEnd</c>, не з арифметики ключа.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SGF-AC-6")]
    public async Task Перевантаження_за_id_довідника_дає_вікно_з_doc_Period()
    {
        var f = await ArrangeAsync(PeriodState.Closed);
        await using var db = Context();
        var bounds = f.Bounds;

        var locked = await new GasCompositionStore(db).ListLockedPeriodsAsync([f.Ids.Composition], CancellationToken.None);

        var period = Assert.Single(locked);
        Assert.Equal(f.PeriodKey, period.PeriodKey);
        Assert.Equal(bounds.PeriodStart, period.PeriodStart);
        Assert.Equal(bounds.PeriodEnd, period.PeriodEnd);
        Assert.Equal(bounds.PeriodStart, period.Start);
        Assert.Equal(bounds.PeriodEnd.AddDays(1), period.EndExclusive);

        // Чужий довідник — нічого не замкнено.
        Assert.Empty(await new GasCompositionStore(db).ListLockedPeriodsAsync([-77], CancellationToken.None));
    }

    /// <summary>
    /// fx-methodology-substance-registry-use: a methodology that only has a gas component in its substance list (or its registry in the
    /// row activity filter) reads no composition value: its closed and approved months do not lock a composition edit, and an edit does
    /// not queue its years. The same methodology naming the registry in a formula locks and queues as before.
    /// </summary>
    [Theory]
    [InlineData(PeriodState.Closed, false, false)]
    [InlineData(PeriodState.Open, true, false)]
    [InlineData(PeriodState.Closed, false, true)]
    [InlineData(PeriodState.Open, true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-methodology-substance-registry-use")]
    public async Task Component_in_a_substance_list_only_does_not_lock_a_composition_edit(PeriodState state, bool approve, bool rowFilter)
    {
        var f = await ArrangeAsync(state, approve, names: false);
        await PublishImplicitUseAsync(f, rowFilter, named: false);
        var ids = new GasRegistryIds(-1, -2, -3, f.Ids.Composition);
        var edit = new GasDateRange(DateOnly.MinValue, null);

        var locked = await LockedAsync(ids);
        Assert.Empty(locked);
        GasCompositionRules.RequireUnlocked(edit, locked);
        await using (var db = Context())
        {
            // The same read as FlaringRegistryLock.
            Assert.Empty(await new GasCompositionStore(db).ListLockedPeriodsAsync([ids.Component], CancellationToken.None));
        }

        Assert.Empty(await DependentsAsync(ids));

        await PublishImplicitUseAsync(f, rowFilter, named: true);
        locked = await LockedAsync(ids);
        Assert.Equal(f.PeriodKey, Assert.Single(locked).PeriodKey);
        Assert.Throws<Ecr.Application.Errors.BusinessRuleException>(() => GasCompositionRules.RequireUnlocked(edit, locked));
        Assert.Equal(state == PeriodState.Open, (await DependentsAsync(ids)).ContainsKey(ids.Component));
    }

    /// <summary>
    /// integ-recalc-self-heal: a document that reads the composition only by a formula of its template is a dependent too, in one
    /// command whatever the number of documents. A closed month is not.
    /// </summary>
    [Theory]
    [InlineData(PeriodState.Open, 1)]
    [InlineData(PeriodState.Open, 300)]
    [InlineData(PeriodState.Closed, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Reader_by_a_template_formula_is_a_dependent(PeriodState state, int documents)
    {
        var f = await ArrangeAsync(state, current: false, names: false);
        await using (var db = Context())
        {
            var instance = await db.TableInstances.AsNoTracking().SingleAsync(i => i.DocumentId == f.DocumentId);
            var formula = new FormulaDef(instance.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
            db.FormulaDefs.Add(formula);
            var project = await db.Documents.Where(d => d.Id == f.DocumentId).Select(d => d.ProjectId).SingleAsync();
            var others = Enumerable.Range(1, documents - 1).Select(n => new Document(project, $"GD{_tag}{n}", 1, Now)).ToList();
            db.Documents.AddRange(others);
            await db.SaveChangesAsync();
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, f.Ids.Composition, "X"));
            if (others.Count > 0)
            {
                var first = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", others.Count, CancellationToken.None);
                db.TableInstances.AddRange(others.Select((d, n) => new TableInstance(new PeriodKey(f.PeriodKey), first + n, d.Id, instance.TableDefId, Now)));
            }

            await db.SaveChangesAsync();
        }

        var cost = new Jobs.StatementCost();
        await using var read = cost.Context(sql.ConnectionString);
        var dependents = await new GasCompositionStore(read).ListDependentDocumentsAsync(f.Ids, CancellationToken.None);

        output.WriteLine($"documents {documents}: {cost}");
        Assert.Equal(1, cost.Commands);
        Assert.Equal(state == PeriodState.Open ? documents : 0, dependents.Count);
        Assert.All(dependents, d => Assert.Equal((f.Ids.Composition, f.PeriodKey), (d.RegistryDefId, d.PeriodKey)));
        Assert.Equal(state == PeriodState.Open, (await DependentsAsync(f.Ids)).ContainsKey(f.Ids.Composition));
    }

    /// <summary>The registry part of a publication: the implicit use through the substance list or the row filter, plus the named one.</summary>
    private async Task PublishImplicitUseAsync(Fixture f, bool rowFilter, bool named)
    {
        await using var db = Context();
        var version = await db.MethodologyVersions.SingleAsync(v => v.Id == f.VersionId);
        var registry = await db.RegistryDefs.SingleAsync(r => r.Id == f.Ids.Composition);
        if (rowFilter)
        {
            (await db.Methodologies.SingleAsync(m => m.Id == version.MethodologyId)).SetRowActivityFilter($"{registry.Code}:E1");
        }
        else if (!await db.MethodologySubstances.AnyAsync(x => x.MethodologyVersionId == version.Id))
        {
            var entry = new Ecr.Domain.Entities.Dictionaries.RegistryEntry(registry.Id, EcrCode.Create("E1"), registry.NameL10n);
            db.RegistryEntries.Add(entry);
            await db.SaveChangesAsync();
            db.MethodologySubstances.Add(new MethodologySubstance(version.Id, entry.Id));
        }

        await db.SaveChangesAsync();
        await new RegistryUseStore(db).ReplaceMethodologyUsesAsync(
            version.Id, named ? [RegistryUse.ForMethodologyFormula(version.Id, "F1", registry.Id, "X")] : [], CancellationToken.None);
        await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None);
        Assert.Contains(
            await db.RegistryUses.AsNoTracking().Where(u => u.SourceKind == 1 && u.SourceId == version.Id).ToListAsync(),
            u => u.FormulaCode!.Contains('(', StringComparison.Ordinal));
    }

    private async Task<IReadOnlyList<GasLockedPeriod>> LockedAsync(GasRegistryIds ids)
    {
        await using var db = Context();
        return await new GasCompositionStore(db).ListLockedPeriodsAsync(ids, CancellationToken.None);
    }

    private async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> DependentsAsync(GasRegistryIds ids)
    {
        await using var db = Context();
        return await new GasCompositionStore(db).ListDependentYearsAsync(ids, CancellationToken.None);
    }

    private sealed record Fixture(GasRegistryIds Ids, int PeriodKey, int VersionId, (DateOnly PeriodStart, DateOnly PeriodEnd) Bounds, long DocumentId);

    /// <summary>Документ, методологія, що читає «склад» (власний довідник тесту), і актуальний прогін за період документа.</summary>
    private async Task<Fixture> ArrangeAsync(PeriodState state, bool approve = false, bool current = true, bool names = true)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await using var db = builder.CreateContext();
        var period = await db.Periods.SingleAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value);
        period.TransitionTo(PeriodState.Open, Now);
        if (state == PeriodState.Closed)
        {
            period.TransitionTo(PeriodState.Closed, Now);
        }

        var registry = new RegistryDef(EcrCode.Create($"GC{_tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "gc" }), false);
        db.RegistryDefs.Add(registry);
        var methodology = new Methodology(EcrCode.Create($"GM_{_tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        if (names)
        {
            db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "F1", registry.Id, "X"));
        }

        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, Now, document.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        run.Complete("Succeeded", Now, null, null);
        if (current)
        {
            run.MakeCurrent();
        }

        if (approve)
        {
            var approval = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value);
            approval.Submit(1, Now);
            approval.Approve(1, Now);
            db.ApprovalStates.Add(approval);
        }

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await new CalculationResultStore(db, new TestClock(Now)).WriteResultsAsync(
            run.Id,
            [new CalculationOutput(document.DocumentId, "R-1", [new CalculationOutputValue(version.Id, null, "tons", 1m, unitId)], [])],
            CancellationToken.None);
        await db.SaveChangesAsync();

        // Інші три Id — неіснуючі довідники: залежність тримає лише «склад».
        return new Fixture(new GasRegistryIds(-1, -2, registry.Id, -3), document.PeriodKey.Value, version.Id, (period.PeriodStart, period.PeriodEnd), document.DocumentId);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
