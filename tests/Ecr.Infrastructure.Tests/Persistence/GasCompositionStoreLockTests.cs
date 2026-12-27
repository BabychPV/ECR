// tests/Ecr.Infrastructure.Tests/Persistence/GasCompositionStoreLockTests.cs
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Errors;
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Замкнені періоди складу газу (D-610) на справжній базі: актуальний прогін методології, що читає довідник складу, у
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

    /// <summary>
    /// Only a copy of the sheet is approved, the original is open. A methodology calculates the tables of the original only
    /// (<c>RecalculationJobSheetScopeResultsTests.An_approved_copy_has_no_results_of_a_methodology</c>), so the approved copy holds no number
    /// of this composition and does not lock it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task An_approved_copy_of_a_sheet_does_not_lock_an_open_month()
    {
        var f = await ArrangeAsync(PeriodState.Open);
        await using (var db = Context())
        {
            var sheet = await db.TableInstances.Where(i => i.DocumentId == f.DocumentId)
                .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId).FirstAsync();
            var original = new DocumentSheet(f.DocumentId, sheet);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            var approval = new ApprovalState(f.DocumentId, sheet, f.PeriodKey, copy.Id);
            approval.Submit(1, Now);
            approval.Approve(1, Now);
            db.ApprovalStates.Add(approval);
            await db.SaveChangesAsync();
        }

        Assert.Empty(await LockedAsync(f.Ids));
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
    /// The key of a quarter is not a month: the second quarter has the number 2, and its months are April to June. A change in May is refused and
    /// names them, one in February is not, and the year to be recalculated is that of the quarter.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task An_approved_quarter_locks_its_own_months_and_not_the_month_of_its_number()
    {
        const int secondQuarter = 202602;
        var f = await ArrangeAsync(PeriodState.Open, approve: true, periodKey: secondQuarter);
        await using (var db = Context())
        {
            var projectId = await db.Documents.Where(d => d.Id == f.DocumentId).Select(d => d.ProjectId).SingleAsync();
            await db.Projects.Where(p => p.Id == projectId).ExecuteUpdateAsync(set => set.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly));
            await db.Periods.Where(p => p.ProjectId == projectId && p.PeriodKeyValue == secondQuarter).ExecuteUpdateAsync(set => set
                .SetProperty(p => p.PeriodStart, new DateOnly(2026, 4, 1))
                .SetProperty(p => p.PeriodEnd, new DateOnly(2026, 6, 30)));
        }

        var locked = await LockedAsync(f.Ids);

        var refused = Assert.Throws<BusinessRuleException>(
            () => GasCompositionRules.RequireUnlocked(new GasDateRange(new DateOnly(2026, 5, 1), new DateOnly(2026, 6, 1)), locked));
        Assert.Equal("2026-04 - 2026-06", refused.Details!["periods"]);
        GasCompositionRules.RequireUnlocked(new GasDateRange(new DateOnly(2026, 2, 1), new DateOnly(2026, 3, 1)), locked);
        Assert.Equal([2026], (await DependentsAsync(f.Ids))[f.Ids.Composition]);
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
    /// fx-registry-use-complete: a use recorded without being named (lookup column, path, library, default) does not lock either. Whether
    /// such a script should lock its closed months is a separate decision; until then edits that work today keep working.
    /// </summary>
    [Theory]
    [InlineData(RegistryReadReasons.LookupColumn)]
    [InlineData(RegistryReadReasons.ThroughRegistry)]
    [InlineData(RegistryReadReasons.Library)]
    [InlineData(RegistryReadReasons.ColumnDefault)]
    [InlineData(RegistryReadReasons.PossibleLookupColumn)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task Use_that_nobody_named_does_not_lock(string reason)
    {
        var f = await ArrangeAsync(PeriodState.Open, approve: true, names: false);
        await using (var db = Context())
        {
            db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(f.VersionId, reason, f.Ids.Composition, fieldPath: null));
            await db.SaveChangesAsync();
        }

        Assert.Empty(await LockedAsync(f.Ids));
        Assert.Empty(await DependentsAsync(f.Ids));
    }

    /// <summary>
    /// A document that reads the composition only by a formula of its template is a dependent too, in one
    /// command whatever the number of documents. A closed month and a document without the table are not.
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
            formula.AssignColumn(await db.ColumnDefs.Where(c => c.TableDefId == instance.TableDefId).MinAsync(c => c.Id));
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

                // The rest of a database: 40 more tables of every document, so the reads are not those of an almost empty table.
                var sheet = await db.TableDefs.Where(t => t.Id == instance.TableDefId).Select(t => t.SheetDefId).SingleAsync();
                var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "t" });
                var tables = Enumerable.Range(1, 40).Select(n => new TableDef(
                    sheet, EcrCode.Create($"OT{n}_{_tag}"), name, n + 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed)).ToList();
                db.TableDefs.AddRange(tables);
                await db.SaveChangesAsync();
                first = await new BulkCellLoader(sql.ConnectionString, 1000)
                    .ReserveIdsAsync("doc.TableInstanceSeq", others.Count * tables.Count, CancellationToken.None);
                db.TableInstances.AddRange(others.SelectMany(d => tables.Select(t => (Document: d.Id, Table: t.Id)))
                    .Select((x, n) => new TableInstance(new PeriodKey(f.PeriodKey), first + n, x.Document, x.Table, Now)));
            }

            db.Documents.Add(new Document(project, $"GN{_tag}", 1, Now));
            await db.SaveChangesAsync();
        }

        var cost = new Jobs.StatementCost();
        await using var read = cost.Context(sql.ConnectionString);
        var store = new GasCompositionStore(read);
        await store.ListDependentDocumentsAsync(f.Ids, CancellationToken.None);
        var warm = cost.Reads;
        var dependents = await store.ListDependentDocumentsAsync(f.Ids, CancellationToken.None);

        var reads = cost.Reads - warm;
        output.WriteLine($"documents {documents}: commands {cost.Commands - 1}, logical reads {reads}");
        Assert.True(reads > 0, "The reads were not measured.");
        // Twice: the tables with such a formula, whether their documents are few, the documents.
        Assert.Equal(6, cost.Commands);

        await store.ListLockedPeriodsAsync(f.Ids, CancellationToken.None);
        warm = cost.Reads;
        await store.ListLockedPeriodsAsync(f.Ids, CancellationToken.None);
        output.WriteLine($"documents {documents}: locked months: commands 1, logical reads {cost.Reads - warm}");
        Assert.Equal(state == PeriodState.Open ? documents : 0, dependents.Count);
        Assert.All(dependents, d => Assert.Equal((f.Ids.Composition, f.PeriodKey), (d.RegistryDefId, d.PeriodKey)));
        Assert.Equal(state == PeriodState.Open, (await DependentsAsync(f.Ids)).ContainsKey(f.Ids.Composition));
    }

    /// <summary>
    /// A month that reads the composition only by a formula of its template is locked as one that a methodology calculated: closed, or
    /// with the sheet of the formula approved, also when that is a copy, whose formulas are calculated too. An open month is not locked, nor
    /// one where another sheet is approved: its number stays by itself.
    /// </summary>
    [Theory]
    [InlineData(PeriodState.Closed, "nobody", GasLockedPeriod.Closed)]
    [InlineData(PeriodState.Open, "original", GasLockedPeriod.Approved)]
    [InlineData(PeriodState.Open, "copy", GasLockedPeriod.Approved)]
    [InlineData(PeriodState.Open, "nobody", null)]
    [InlineData(PeriodState.Open, "other", null)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task Reader_by_a_template_formula_locks_its_closed_and_approved_months(PeriodState state, string approved, string? reason)
    {
        var f = await ArrangeAsync(state, approve: approved == "original", current: false, names: false);
        await using (var db = Context())
        {
            var table = await db.TableInstances.Where(i => i.DocumentId == f.DocumentId).Select(i => i.TableDefId).FirstAsync();
            var formula = new FormulaDef(table, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(await db.ColumnDefs.Where(c => c.TableDefId == table).MinAsync(c => c.Id));
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            Assert.Empty(await LockedAsync(f.Ids));
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, f.Ids.Composition, "X"));
            var sheet = await db.SheetDefs.SingleAsync(s => db.TableDefs.Any(t => t.Id == table && t.SheetDefId == s.Id));
            if (approved == "copy")
            {
                var original = new DocumentSheet(f.DocumentId, sheet.Id);
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync();
                var copy = original.CreateCopy(2);
                db.DocumentSheets.Add(copy);
                await db.SaveChangesAsync();
                db.TableInstances.Add(new TableInstance(
                    new PeriodKey(f.PeriodKey),
                    await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None),
                    f.DocumentId, table, Now, copy.Id));
                Approve(sheet.Id, copy.Id);
            }
            else if (approved == "other")
            {
                var other = new SheetDef(sheet.TemplateVersionId, EcrCode.Create($"OS{_tag}"), sheet.NameL10n, 9);
                db.SheetDefs.Add(other);
                await db.SaveChangesAsync();
                Approve(other.Id, null);
            }

            void Approve(int sheetDefId, long? copyId)
            {
                var approval = new ApprovalState(f.DocumentId, sheetDefId, f.PeriodKey, copyId);
                approval.Submit(1, Now);
                approval.Approve(1, Now);
                db.ApprovalStates.Add(approval);
            }

            await db.SaveChangesAsync();
        }

        var cost = new Jobs.StatementCost();
        await using var read = cost.Context(sql.ConnectionString);
        var locked = await new GasCompositionStore(read).ListLockedPeriodsAsync(f.Ids, CancellationToken.None);

        output.WriteLine($"commands {cost.Commands}, logical reads {cost.Reads}");
        // The versions that read the list, the tables with such a formula, whether their documents are few, the live months of the tables, and the
        // months of results together with those of the archive.
        Assert.Equal(5, cost.Commands);
        Assert.Equal(reason is null ? [] : [(f.PeriodKey, reason)], locked.Select(p => (p.PeriodKey, p.Reason)));
    }

    /// <summary>
    /// A value kept once a year, or in the month of its column, is shown in every month of the document. Opening a month creates all its
    /// tables, whoever owns the values, so every opened month is a dependent, not only the owner; a month nobody opened has nothing to approve.
    /// </summary>
    [Theory]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    [InlineData(TableLayoutKind.MonthsInColumns)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task Every_opened_month_that_shows_the_formula_is_a_dependent(TableLayoutKind layout)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(layoutKind: layout, monthColumns: 12);
        PeriodKey march = new(202603), may = new(202605);
        await builder.AddPeriodAsync(document, march);
        await builder.AddPeriodAsync(document, may);
        await using var db = Context();
        var registry = new RegistryDef(EcrCode.Create($"GO{_tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "go" }), false);
        var formula = new FormulaDef(document.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(document.MonthColumnDefIds[0]);
        db.RegistryDefs.Add(registry);
        db.FormulaDefs.Add(formula);
        db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, "X"));
        await db.SaveChangesAsync();
        await db.TemplateVersions.Where(v => v.Id == document.TemplateVersionId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));
        await db.Periods.Where(p => p.ProjectId == document.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        await new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now))
            .EnsureTableInstancesAsync(document.DocumentId, march, CancellationToken.None);

        var dependents = await new GasCompositionStore(db).ListDependentDocumentsAsync(new GasRegistryIds(-1, -2, registry.Id, -3), CancellationToken.None);

        Assert.Equal(
            [(document.DocumentId, document.PeriodKey.Value), (document.DocumentId, march.Value)],
            dependents.Select(d => (d.DocumentId, d.PeriodKey)).Order());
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

    /// <summary>
    /// H06: a sheet in review whose numbers a methodology calculated from the composition. While it is being approved, a change of that month does
    /// not begin and one of a later month does; while the composition is being changed, the approval does not begin, until the change is committed.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H06")]
    public async Task A_change_and_an_approval_of_a_month_that_reads_the_composition_do_not_overlap(bool approvalFirst)
    {
        var f = await ArrangeAsync(PeriodState.Open);
        int sheet;
        await using (var db = Context())
        {
            sheet = await db.TableInstances.Where(i => i.DocumentId == f.DocumentId)
                .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId).FirstAsync();
            var submitted = new ApprovalState(f.DocumentId, sheet, f.PeriodKey);
            submitted.Submit(1, Now);
            db.ApprovalStates.Add(submitted);
            await db.SaveChangesAsync();
        }

        var policy = new SheetEditGatePolicy(TimeSpan.FromMilliseconds(300));
        await using var approving = Context();
        await using var changing = Context();
        await using var approval = await approving.Database.BeginTransactionAsync();
        await using var change = await changing.Database.BeginTransactionAsync();
        var gate = new SheetEditGate(approving, policy);
        var store = new GasCompositionStore(changing, policy);
        var (first, last) = f.Bounds;
        if (approvalFirst)
        {
            await gate.EnterSubmitAsync(f.DocumentId, sheet, new PeriodKey(f.PeriodKey), CancellationToken.None);

            await store.WaitForApprovalsAsync(f.Ids, last.AddDays(1), null, CancellationToken.None);
            var busy = await Assert.ThrowsAsync<ConcurrencyConflictException>(
                () => store.WaitForApprovalsAsync(f.Ids, first, null, CancellationToken.None));
            Assert.Equal(GasCompositionRules.BeingApprovedKey, busy.Details!["messageKey"]);
            await approval.CommitAsync();
            await store.WaitForApprovalsAsync(f.Ids, first, null, CancellationToken.None);
        }
        else
        {
            await store.WaitForApprovalsAsync(f.Ids, first, null, CancellationToken.None);

            await Assert.ThrowsAsync<ConcurrencyConflictException>(
                () => gate.EnterSubmitAsync(f.DocumentId, sheet, new PeriodKey(f.PeriodKey), CancellationToken.None));
            await change.CommitAsync();
            await gate.EnterSubmitAsync(f.DocumentId, sheet, new PeriodKey(f.PeriodKey), CancellationToken.None);
        }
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
    private async Task<Fixture> ArrangeAsync(PeriodState state, bool approve = false, bool current = true, bool names = true, int periodKey = 202601)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey);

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
