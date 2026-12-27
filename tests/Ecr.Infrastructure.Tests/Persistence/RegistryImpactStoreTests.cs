// tests/Ecr.Infrastructure.Tests/Persistence/RegistryImpactStoreTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// «Які документи зачепила правка довідника» (RT-25, §5.10) на справжній базі.
/// </summary>
/// <remarks>
/// Мутаційні докази: прибрати фільтр стану періоду → <see cref="Impact_без_закритих_періодів"/> червоний;
/// прибрати <c>run.Status == Current</c> → <see cref="Застарілий_прогін_не_рахується"/> червоний;
/// прибрати фільтр <c>SourceKind</c> → <see cref="Ребро_правила_не_дає_зачепленості"/> червоний;
/// прибрати <c>run.StartedAt &lt; DataChangedAt</c> → <see cref="Перерахований_після_правки_документ_не_зачеплений"/>
/// і <see cref="Довідник_без_правок_нічого_не_зачепив"/> червоні; прибрати фільтр проєктів у запиті (S18) →
/// <see cref="Фільтр_проєктів_застосовується_до_стелі"/> червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class RegistryImpactStoreTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 9, 29, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відкритий_період_повертає_документ_і_методологію()
    {
        var f = await ArrangeAsync(PeriodState.Open);

        var rows = await ImpactAsync(f.RegistryId);

        var row = Assert.Single(rows);
        Assert.Equal(f.Document.DocumentId, row.DocumentId);
        Assert.Equal(f.Document.ProjectId, row.ProjectId);
        Assert.Equal(f.Document.PeriodKey.Value, row.PeriodKey);
        Assert.Equal(PeriodState.Open, row.PeriodState);
        Assert.Equal(f.MethodologyCode, row.MethodologyCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Грейс_теж_відкритий_період()
    {
        var f = await ArrangeAsync(PeriodState.Grace);

        Assert.Equal(PeriodState.Grace, Assert.Single(await ImpactAsync(f.RegistryId)).PeriodState);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.19")]
    [InlineData(PeriodState.Closed)]
    [InlineData(PeriodState.Scheduled)]
    public async Task Impact_без_закритих_періодів(PeriodState state)
    {
        var f = await ArrangeAsync(state);

        Assert.Empty(await ImpactAsync(f.RegistryId));
    }

    /// <summary>
    /// fx-cascade-skips-closed-months: a closed month is offered while the project window is open; after its end only while the month
    /// is reopened for the document, because nobody would recalculate it.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-cascade-skips-closed-months")]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task A_closed_month_is_offered_while_it_can_be_recalculated(bool windowEnded, bool reopened, bool offered)
    {
        var f = await ArrangeAsync(PeriodState.Closed);
        await using var db = Context();
        await db.Projects.Where(p => p.Id == f.Document.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProjectStatus.Active));
        var end = await db.Projects.Where(p => p.Id == f.Document.ProjectId).Select(p => p.PeriodEnd).SingleAsync();
        var now = windowEnded ? end.AddYears(3).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) : Now;
        if (reopened)
        {
            db.DocumentPeriodReopens.Add(Ecr.Domain.Entities.Documents.DocumentPeriodReopen.Open(
                f.Document.DocumentId, f.Document.PeriodKey.Value, now.AddDays(1), "test", 1, now));
            await db.SaveChangesAsync();
        }

        var clock = new TestClock(now);
        var rows = await new RegistryImpactStore(db, new PeriodStore(db, clock), clock)
            .ListImpactedAsync(f.RegistryId, null, 100, CancellationToken.None);

        Assert.Equal(offered ? 1 : 0, rows.Count);
    }

    /// <summary>A month with every sheet approved is never recalculated, so it is not offered (it would stay in the list for ever).</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-cascade-skips-closed-months")]
    [InlineData(DocumentStatus.Submitted, true, 1)]
    [InlineData(DocumentStatus.Approved, true, 0)]
    [InlineData(DocumentStatus.Approved, false, 0)]
    public async Task A_month_with_every_sheet_approved_is_not_offered(DocumentStatus status, bool composition, int offered)
    {
        var f = await ArrangeAsync(PeriodState.Open);
        await using var db = Context();
        if (composition)
        {
            db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(f.Document.DocumentId, f.Document.SheetDefId));
        }

        var state = new Ecr.Domain.Entities.Workflow.ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Document.PeriodKey.Value);
        state.Submit(userId: 5, Now);
        if (status == DocumentStatus.Approved)
        {
            state.Approve(userId: 6, Now);
        }

        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        Assert.Equal(composition, await db.DocumentSheets.AnyAsync(s => s.DocumentId == f.Document.DocumentId && s.IsIncluded));

        Assert.Equal(offered, (await ImpactAsync(f.RegistryId)).Count);

        // The same for a document asked for by number (review M1 of #1529); the job reads every month and lets the trigger decide.
        var store = new RegistryImpactStore(db);
        long[] named = [f.Document.DocumentId];
        Assert.Equal(offered, (await store.ListOfferedForDocumentsAsync(f.RegistryId, named, CancellationToken.None)).Count);
        Assert.Single(await store.ListImpactedForDocumentsAsync(f.RegistryId, named, CancellationToken.None));
    }

    /// <summary>The screen reads at most <c>MaxRows</c> rows, a recalculation (<c>int.MaxValue</c>) all of them.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-cascade-skips-closed-months")]
    public async Task A_recalculation_reads_all_rows_the_screen_a_limited_number()
    {
        const int Extra = Ecr.Application.Ports.IRegistryImpactStore.MaxRows + 5;
        var f = await ArrangeAsync(PeriodState.Open);
        await using var db = Context();
        var (document, period) = (f.Document.DocumentId, f.Document.PeriodKey.Value);

        await ApproveAsync(f.Document, sheetCopyId: null);
        var few = await StatementsAsync(f.RegistryId);
        await db.ApprovalStates.Where(a => a.DocumentId == document).ExecuteDeleteAsync();

        // The same result of as many methodologies: a row is document x month x methodology.
        var methodologies = Enumerable.Range(1, Extra)
            .Select(i => new Methodology(
                EcrCode.Create($"LIM{_tag}_{i}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" })))
            .ToList();
        db.Methodologies.AddRange(methodologies);
        await db.SaveChangesAsync();
        var added = methodologies.Select(m => new MethodologyVersion(m.Id, "1.0", CalculationLevel.Configuration, 1, Now)).ToList();
        db.MethodologyVersions.AddRange(added);
        await db.SaveChangesAsync();
        var versions = added.Select(v => v.Id).ToList();
        db.RegistryUses.AddRange(versions.Select(v => RegistryUse.ForMethodologyFormula(v, "F1", f.RegistryId, "X")));
        var run = await db.CalculationRuns.Where(r => r.DocumentId == document && r.PeriodKey == period).Select(r => r.Id).SingleAsync();
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await new CalculationResultStore(db, new TestClock(Now)).WriteResultsAsync(
            run,
            [new Ecr.Application.Ports.CalculationOutput(
                document, "R-1", [.. versions.Select(v => new Ecr.Application.Ports.CalculationOutputValue(v, null, "tons", 1m, unit))], [])],
            CancellationToken.None);
        await db.SaveChangesAsync();

        var store = new RegistryImpactStore(db);
        Assert.Equal(
            Ecr.Application.Ports.IRegistryImpactStore.MaxRows, (await store.ListImpactedAsync(f.RegistryId, null, 5_000, CancellationToken.None)).Count);
        Assert.Equal(Extra + 1, (await store.ListImpactedAsync(f.RegistryId, null, int.MaxValue, CancellationToken.None)).Count);

        // Review H1 of #1516: whether a month is approved is found out per month, not per result. As a condition of the query over the
        // results the version function ran for every sheet of every row (one document: 26 s of CPU).
        await ApproveAsync(f.Document, sheetCopyId: null);
        var many = await StatementsAsync(f.RegistryId);
        Assert.Equal(few.Count, many.Count);

        // Eleven: who reads the registry by a formula is three commands and not one (F10: the tables, whether the documents are few, the readers).
        Assert.InRange(many.Count, 2, 11);
        Assert.Contains(many, t => t.Contains("VersionOf", StringComparison.Ordinal));
        Assert.DoesNotContain(
            many,
            t => t.Contains("VersionOf", StringComparison.Ordinal)
                 && (t.Contains("CalculationResult", StringComparison.Ordinal) || t.Contains("SheetDef", StringComparison.Ordinal)));
    }

    /// <summary>A copy of a sheet is approved by itself, and in a version without approval no month is ever "approved".</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-cascade-skips-closed-months")]
    public async Task An_unapproved_copy_or_a_version_without_approval_keeps_the_month_in_the_list()
    {
        var f = await ArrangeAsync(PeriodState.Open);
        await using var db = Context();
        var original = new Ecr.Domain.Entities.Documents.DocumentSheet(f.Document.DocumentId, f.Document.SheetDefId);
        db.DocumentSheets.Add(original);
        await db.SaveChangesAsync();
        await ApproveAsync(f.Document, sheetCopyId: null);
        Assert.Empty(await ImpactAsync(f.RegistryId));

        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        Assert.Single(await ImpactAsync(f.RegistryId));

        await ApproveAsync(f.Document, copy.Id);
        Assert.Empty(await ImpactAsync(f.RegistryId));

        await db.TemplateVersions.Where(v => v.Id == f.Document.TemplateVersionId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.WorkflowMode, WorkflowMode.None));
        Assert.Single(await ImpactAsync(f.RegistryId));
    }

    /// <summary>
    /// A document without a composition: one approved sheet does not make the month approved while another state of the month is open;
    /// it does when every state the month has is approved.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-cascade-skips-closed-months")]
    public async Task Without_a_composition_one_open_sheet_keeps_the_month_in_the_list()
    {
        var f = await ArrangeAsync(PeriodState.Open);
        await using var db = Context();
        Assert.False(await db.DocumentSheets.AnyAsync(s => s.DocumentId == f.Document.DocumentId));
        var second = new SheetDef(
            f.Document.TemplateVersionId, EcrCode.Create($"S2_{_tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Second" }), 2);
        db.SheetDefs.Add(second);
        await db.SaveChangesAsync();

        await ApproveAsync(f.Document, sheetCopyId: null);
        var open = new Ecr.Domain.Entities.Workflow.ApprovalState(f.Document.DocumentId, second.Id, f.Document.PeriodKey.Value);
        open.Submit(userId: 5, Now);
        db.ApprovalStates.Add(open);
        await db.SaveChangesAsync();
        Assert.Single(await ImpactAsync(f.RegistryId));

        open.Approve(userId: 6, Now);
        await db.SaveChangesAsync();
        Assert.Empty(await ImpactAsync(f.RegistryId));
    }

    private async Task ApproveAsync(TestDocument document, long? sheetCopyId)
    {
        await using var db = Context();
        var state = new Ecr.Domain.Entities.Workflow.ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value, sheetCopyId);
        state.Submit(userId: 5, Now);
        state.Approve(userId: 6, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private async Task<List<string>> StatementsAsync(int registryId)
    {
        await using var db = Context();
        var store = new RegistryImpactStore(db);
        var texts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using (new SqlClientCommandCounter(new CommandTally(), command =>
               {
                   texts.Enqueue(command.CommandText ?? string.Empty);
                   return true;
               }))
        {
            Assert.Empty(await store.ListImpactedAsync(registryId, null, int.MaxValue, CancellationToken.None));
        }

        return [.. texts];
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Застарілий_прогін_не_рахується()
    {
        var f = await ArrangeAsync(PeriodState.Open, runStatus: CalculationRun.SupersededStatus);

        Assert.Empty(await ImpactAsync(f.RegistryId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Ребро_правила_не_дає_зачепленості()
    {
        var f = await ArrangeAsync(PeriodState.Open, useKind: RegistryUse.RegistryRuleSource);

        // The use names a formula by the number of the methodology version: the results of that version are not its results.
        Assert.DoesNotContain(await ImpactAsync(f.RegistryId), r => r.DocumentId == f.Document.DocumentId);
    }

    /// <summary>
    /// Прогін почався ПІСЛЯ правки довідника — результати вже свіжі: «Перерахувати зачеплені» не має
    /// лишати документ у переліку (той самий критерій, що й банер свіжості).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Перерахований_після_правки_документ_не_зачеплений()
    {
        var f = await ArrangeAsync(PeriodState.Open, registryChangedMinutesAfterRun: -5);

        Assert.Empty(await ImpactAsync(f.RegistryId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Довідник_без_правок_нічого_не_зачепив()
    {
        var f = await ArrangeAsync(PeriodState.Open, registryChanged: false);

        Assert.Empty(await ImpactAsync(f.RegistryId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Інший_довідник_не_зачеплений()
    {
        var f = await ArrangeAsync(PeriodState.Open);
        await using var db = Context();
        var other = new RegistryDef(
            EcrCode.Create($"IO{_tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Other" }),
            isTemporal: false);
        other.MarkDataChanged(Now.AddHours(1));
        db.RegistryDefs.Add(other);
        await db.SaveChangesAsync();

        Assert.Empty(await ImpactAsync(other.Id));
        Assert.NotEmpty(await ImpactAsync(f.RegistryId));
    }

    /// <summary>
    /// S18: фільтр проєктів — у SQL, до стелі. Документ невидимого проєкту стоїть ПЕРШИМ у порядку
    /// (менший Id), тож обрізання до фільтра з <c>take = 1</c> дало б порожній перелік.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Фільтр_проєктів_застосовується_до_стелі()
    {
        var hidden = await ArrangeAsync(PeriodState.Open);
        var visible = await ArrangeAsync(PeriodState.Open, registryId: hidden.RegistryId);
        Assert.True(hidden.Document.DocumentId < visible.Document.DocumentId);
        Assert.NotEqual(hidden.Document.ProjectId, visible.Document.ProjectId);

        await using var db = Context();
        var rows = await new RegistryImpactStore(db).ListImpactedAsync(
            visible.RegistryId, [visible.Document.ProjectId], 1, CancellationToken.None);

        Assert.Equal(visible.Document.DocumentId, Assert.Single(rows).DocumentId);
        Assert.Empty(await new RegistryImpactStore(db).ListImpactedAsync(
            visible.RegistryId, [], 100, CancellationToken.None));
    }

    private async Task<IReadOnlyList<Ecr.Application.Ports.RegistryImpactRow>> ImpactAsync(int registryId)
    {
        await using var db = Context();
        return await new RegistryImpactStore(db).ListImpactedAsync(registryId, null, 100, CancellationToken.None);
    }

    private sealed record Fixture(TestDocument Document, int RegistryId, string MethodologyCode);

    // registryChangedMinutesAfterRun — правка довідника відносно старту прогону (за замовчуванням після:
    // документ застарів); registryChanged = false — довідник не правили жодного разу (DataChangedAt = null).
    private async Task<Fixture> ArrangeAsync(
        PeriodState state,
        string runStatus = CalculationRun.CurrentStatus,
        byte useKind = RegistryUse.MethodologyVersionSource,
        int registryChangedMinutesAfterRun = 60,
        bool registryChanged = true,
        int? registryId = null)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await using var db = builder.CreateContext();

        var period = await db.Periods.SingleAsync(
            p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value);
        if (state != PeriodState.Scheduled)
        {
            period.TransitionTo(PeriodState.Open, Now);
        }

        if (state == PeriodState.Grace)
        {
            period.TransitionTo(PeriodState.Grace, Now);
        }
        else if (state == PeriodState.Closed)
        {
            period.TransitionTo(PeriodState.Closed, Now);
        }

        // registryId — другий документ того самого довідника (власний проєкт і методологія).
        var registry = registryId is { } existing
            ? await db.RegistryDefs.SingleAsync(r => r.Id == existing)
            : new RegistryDef(
                EcrCode.Create($"IR{_tag}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Registry" }),
                isTemporal: false);
        if (registryId is null)
        {
            if (registryChanged)
            {
                registry.MarkDataChanged(Now.AddMinutes(registryChangedMinutesAfterRun));
            }

            db.RegistryDefs.Add(registry);
        }

        var methodology = new Methodology(
            EcrCode.Create($"IM_{_tag}{(registryId is null ? string.Empty : "_2")}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        db.RegistryUses.Add(useKind switch
        {
            RegistryUse.RegistryRuleSource => RegistryUse.ForRegistryRule(version.Id, registry.Id, "X"),
            _ => RegistryUse.ForMethodologyFormula(version.Id, "F1", registry.Id, "X"),
        });

        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, Now, document.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();

        run.Complete("Succeeded", Now, null, null);
        if (runStatus == CalculationRun.CurrentStatus)
        {
            run.MakeCurrent();
        }


        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        // Id результату — з SEQUENCE: пишемо тим самим шляхом, що й прогін.
        await new CalculationResultStore(db, new TestClock(Now)).WriteResultsAsync(
            run.Id,
            [new Ecr.Application.Ports.CalculationOutput(
                document.DocumentId, "R-1",
                [new Ecr.Application.Ports.CalculationOutputValue(version.Id, null, "tons", 1m, unitId)],
                [])],
            CancellationToken.None);
        await db.SaveChangesAsync();

        return new Fixture(document, registry.Id, methodology.Code);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
