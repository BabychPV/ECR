// tests/Ecr.Infrastructure.Tests/Persistence/DirectSourceProjectCheckTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P2 (огляд R3 P1, AC-17/AC-18): блок подання «у проєкті немає документа-джерела» бачить
/// <c>DOCVALUE</c> і в методологіях (формули, скрипт), прив'язаних до таблиць версії документа; ознака — без регістру; усі
/// періоди — сталою кількістю запитів; рішення щодо проєкту золотих тестів — блок (він джерелом не буває, AC-10).
/// </summary>
/// <remarks>
/// Мутації (локально, build OK): прибрати з <c>DirectSourceProjectCheck.FindManyAsync</c> тексти методологій →
/// <see cref="DOCVALUE_у_скрипті_прив_язаної_методології_блокує_подання"/> червоний; прибрати <c>RegexOptions.IgnoreCase</c> з
/// літерала → <see cref="DOCVALUE_будь_яким_регістром_блокує_подання"/> червоний; повернути цикл «FindAsync на період» в
/// <c>IssuesAsync</c> → <see cref="Проблеми_12_періодів_не_дорожчі_за_один"/> червоний; прибрати виключення золотого проєкту з
/// наявності → <see cref="Споживач_золотого_проєкту_заблокований_бо_золотий_проєкт_не_джерело"/> червоний.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "hse400-direct-ref")]
public sealed class DirectSourceProjectCheckTests(SqlServerFixture sql)
{
    private const int Year = 2095;
    private const int Month = 4;
    private const int PeriodKeyValue = (Year * 100) + Month;
    private static readonly DateTime Now = new(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-18")]
    public async Task DOCVALUE_будь_яким_регістром_блокує_подання()
    {
        var consumer = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue);
        await FormulaAsync(consumer, $"docvalue('NOSRC{_tag}', 'FG_Internal', 'Density20')");

        await using var db = sql.CreateContext();
        var (_, missing) = await DirectSourceProjectCheck.FindAsync(db, consumer.DocumentId, PeriodKeyValue, CancellationToken.None);

        Assert.Equal([$"NOSRC{_tag}"], missing);
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-17")]
    public async Task DOCVALUE_у_скрипті_прив_язаної_методології_блокує_подання()
    {
        var consumer = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue);
        await ScriptMethodologyAsync(consumer, $"rows from T1;\noutput OUT_A : one = DOCVALUE(\"SCRSRC{_tag}\", \"FG_Internal\", \"Density20\");");

        await using var db = sql.CreateContext();
        var gate = new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db));
        var blocked = await gate.FindUnapprovedSourceMonthAsync(consumer.DocumentId, PeriodKeyValue, CancellationToken.None);

        Assert.NotNull(blocked);
        Assert.True(blocked.SourceProjectMissing);
        Assert.Equal($"SCRSRC{_tag}", blocked.SourceDocumentKey);
    }

    /// <summary>
    /// F242: "no source document in this project" for period 2 of a project of quarters is about April, its first month, and not about
    /// February. One row for the period, as for a month.
    /// </summary>
    [Fact]
    [Trait("Finding", "F242")]
    public async Task A_missing_source_of_the_second_quarter_is_reported_for_April()
    {
        const int quarter = (Year * 100) + 2;
        var consumer = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(quarter);
        await FormulaAsync(consumer, $"DOCVALUE('QSRC{_tag}', 'FG_Internal', 'Density20')");

        await using var db = sql.CreateContext();
        await db.Projects.Where(p => p.Id == consumer.ProjectId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly));

        var row = Assert.Single(await DirectSourceProjectCheck.IssuesAsync(db, consumer.DocumentId, [quarter], CancellationToken.None));
        Assert.Equal((quarter, 4, (Year * 100) + 4), (row.PeriodKey, row.MonthNumber, row.SourcePeriodKey));

        var gate = new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db));
        Assert.Equal([row], await gate.ListSourceIssuesAsync(consumer.DocumentId, [quarter], CancellationToken.None));
    }

    /// <summary>R4: the results of an approved month came from the methodology it was approved with, so its source still counts there.</summary>
    /// <remarks>Mutation: drop the approvals from the query - the approved month is red.</remarks>
    [Fact]
    public async Task A_source_of_a_binding_switched_off_later_still_counts_in_the_approved_month()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var consumer = await builder.BuildAsync(PeriodKeyValue);
        await builder.AddPeriodInstanceAsync(consumer, new PeriodKey(PeriodKeyValue + 1));
        await ScriptMethodologyAsync(consumer, $"rows from T1;\noutput OUT_A : one = DOCVALUE(\"APPSRC{_tag}\", \"FG_Internal\", \"Density20\");");
        await ApproveAndSwitchOffAsync(consumer);

        await using var read = sql.CreateContext();
        Assert.Equal([$"APPSRC{_tag}"], (await DirectSourceProjectCheck.FindAsync(read, consumer.DocumentId, PeriodKeyValue, CancellationToken.None)).Missing);
        Assert.Empty((await DirectSourceProjectCheck.FindAsync(read, consumer.DocumentId, PeriodKeyValue + 1, CancellationToken.None)).Missing);
    }

    /// <summary>
    /// R4 and the document list: a source of the methodology a month was approved with belongs to that document and that month. Another
    /// document of the template, and another month asked together with it, keep the present methodologies; the list and the counter count
    /// what the panel shows, although no present formula of the template reads a source any more.
    /// </summary>
    [Fact]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    public async Task A_source_of_an_approval_belongs_to_its_document_and_month_in_the_panel_and_in_the_list()
    {
        const int next = PeriodKeyValue + 1;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var consumer = await builder.BuildAsync(PeriodKeyValue);
        await builder.AddPeriodInstanceAsync(consumer, new PeriodKey(next));
        var code = $"APPSRC{_tag}";
        await ScriptMethodologyAsync(consumer, $"rows from T1;\noutput OUT_A : one = DOCVALUE(\"{code}\", \"FG_Internal\", \"Density20\");");
        long other;
        await using (var db = sql.CreateContext())
        {
            var document = new Ecr.Domain.Entities.Documents.Document(consumer.ProjectId, $"B{_tag}", 1, Now);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            other = document.Id;
        }

        // A published version: the texts of a draft are never taken from the cache.
        await using (var db = sql.CreateContext())
        {
            (await db.TemplateVersions.SingleAsync(v => v.Id == consumer.TemplateVersionId)).Publish(1, Now);
            await db.SaveChangesAsync();
        }

        await ApproveAndSwitchOffAsync(consumer);

        // The panel names the revision of the graph, so the texts of the methodologies may come from the cache.
        var revision = $"rev{_tag}";
        List<(long Document, List<int> Expected)> panels = [(consumer.DocumentId, [PeriodKeyValue]), (other, []), (consumer.DocumentId, [PeriodKeyValue])];
        foreach (var (document, expected) in panels)
        {
            await using var db = sql.CreateContext();
            var (found, _) = await DirectSourceProjectCheck.ReadAsync(
                db, document, [PeriodKeyValue, next], CancellationToken.None, revision: revision);
            Assert.Equal(expected, found.Where(f => f.Value.Missing.Count > 0).Select(f => f.Key).Order());
        }

        await using var read = sql.CreateContext();
        var graph = DependencyGraphTestKit.Provider(read);
        foreach (var (period, year, errors) in new (int?, int?, int)[] { (PeriodKeyValue, null, 1), (next, null, 0), (null, Year, 1) })
        {
            var page = await new DocumentStore(read, graph: graph).ListAsync(
                consumer.ProjectId, new PeriodKeyFilter(period), new DocumentListFilter(null, null, Year: year),
                new Ecr.Application.Common.CursorRequest(200), [consumer.ProjectId], CancellationToken.None);
            Assert.Equal(errors, page.Items.Single(i => i.Id == consumer.DocumentId).ErrorCount ?? 0);
            Assert.Equal(0, page.Items.Single(i => i.Id == other).ErrorCount ?? 0);
        }

        var counted = await new DocumentListSummaryStore(read, graph: graph).SummarizeYearAsync(
            consumer.ProjectId, Year, [consumer.ProjectId], restrictions: null, currentUserId: null, CancellationToken.None);
        Assert.Equal(1, counted.WithIssues);
    }

    /// <summary>Approves the sheet of the document with its bindings, then switches the bindings of the table off.</summary>
    private async Task ApproveAndSwitchOffAsync(TestDocument consumer)
    {
        await using var db = sql.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var content = await new ApprovedContentStore(db).CaptureAsync(consumer.SheetDefId, CancellationToken.None);
        var state = new Ecr.Domain.Entities.Workflow.ApprovalState(consumer.DocumentId, consumer.SheetDefId, PeriodKeyValue);
        state.Submit(1, Now);
        state.Approve(1, Now);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE TableDefId = {consumer.TableDefId}");
        await tx.CommitAsync();
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-18")]
    public async Task Проблеми_12_періодів_не_дорожчі_за_один()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var consumer = await builder.BuildAsync((Year * 100) + 1);
        foreach (var month in Enumerable.Range(2, 11))
        {
            await builder.AddPeriodInstanceAsync(consumer, new PeriodKey((Year * 100) + month));
        }

        await FormulaAsync(consumer, $"DOCVALUE('NOSRC{_tag}', 'FG_Internal', 'Density20')");

        var one = await IssuesCountAsync(consumer, [(Year * 100) + 1]);
        var twelve = await IssuesCountAsync(consumer, [.. Enumerable.Range(1, 12).Select(m => (Year * 100) + m)]);

        Assert.Equal(1, one.Rows);
        Assert.Equal(12, twelve.Rows);
        Assert.True(twelve.Queries <= one.Queries, $"12 періодів: {twelve.Queries} звернень, 1 період: {one.Queries}.");
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-18")]
    public async Task Споживач_золотого_проєкту_заблокований_бо_золотий_проєкт_не_джерело()
    {
        // Документ читає шаблон, документ якого в проєкті Є (власний шаблон — екземпляр за рік) — перешкоди немає.
        var consumer = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue);
        string code;
        await using (var db = sql.CreateContext())
        {
            code = await db.Templates.Where(t => t.Id == consumer.TemplateId).Select(t => t.Code).SingleAsync();
        }

        await FormulaAsync(consumer, $"DOCVALUE('{code}', 'FG_Internal', 'Density20')");
        await using (var db = sql.CreateContext())
        {
            Assert.Empty((await DirectSourceProjectCheck.FindAsync(db, consumer.DocumentId, PeriodKeyValue, CancellationToken.None)).Missing);

            // ⛔ Рішення AC-18: той самий проєкт як ЗОЛОТИЙ — джерелом не буває (AC-10), споживач заблокований з причиною.
            // ✎ no-hardcode-templates PR6: «золотий» — прапор ExcludeFromSources, не код проєкту.
            await db.Projects.Where(p => p.Id == consumer.ProjectId)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.ExcludeFromSources, true));
        }

        await using (var db = sql.CreateContext())
        {
            try
            {
                Assert.Equal([code], (await DirectSourceProjectCheck.FindAsync(db, consumer.DocumentId, PeriodKeyValue, CancellationToken.None)).Missing);
            }
            finally
            {
                await db.Projects.Where(p => p.Id == consumer.ProjectId)
                    .ExecuteUpdateAsync(x => x.SetProperty(p => p.ExcludeFromSources, false));
            }
        }
    }

    /// <summary>
    /// ✎ P4 AC-5 (L1, AC-17): гілка ФОРМУЛ методології (рушій формул, не скрипт) — <c>DOCVALUE</c> у формулі прив'язаної
    /// опублікованої методології без джерела в проєкті теж блокує подання.
    /// </summary>
    /// <remarks>Мутація: прибрати з <c>FindManyAsync</c> гілку <c>db.MethodologyFormulas</c> — червоний.</remarks>
    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-17")]
    public async Task DOCVALUE_у_формулі_прив_язаної_методології_блокує_подання()
    {
        var consumer = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue);
        await FormulaMethodologyAsync(consumer, $"DOCVALUE('MFSRC{_tag}', 'FG_Internal', 'Density20')");

        await using var db = sql.CreateContext();
        var (_, missing) = await DirectSourceProjectCheck.FindAsync(db, consumer.DocumentId, PeriodKeyValue, CancellationToken.None);

        Assert.Equal([$"MFSRC{_tag}"], missing);
    }

    /// <summary>
    /// ✎ P4 AC-5 (L2): проєкт із приєднаним другим шаблоном — документ без <c>TemplateId</c> бачить формули основної версії, а
    /// документ другого шаблону — лише свої (версію обирає шаблон документа, а не основний шаблон проєкту).
    /// </summary>
    /// <remarks>Мутація: у <c>OwnersQuery</c> брати <c>VersionOf</c> для всіх документів — документ другого шаблону бачить чужі формули, червоний.</remarks>
    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-5")]
    public async Task Документ_другого_шаблону_і_документ_без_TemplateId_бачать_лише_свої_формули()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var main = await builder.BuildAsync(PeriodKeyValue);
        var second = await builder.BuildAsync(PeriodKeyValue);
        long secondDocument;
        await using (var db = sql.CreateContext())
        {
            db.ProjectTemplates.Add(new Ecr.Domain.Entities.Documents.ProjectTemplate(main.ProjectId, main.TemplateId, main.TemplateVersionId));
            db.ProjectTemplates.Add(new Ecr.Domain.Entities.Documents.ProjectTemplate(main.ProjectId, second.TemplateId, second.TemplateVersionId));
            var document = new Ecr.Domain.Entities.Documents.Document(
                main.ProjectId, $"S{_tag}", 1, Now, second.TemplateId);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            secondDocument = document.Id;
        }

        await FormulaAsync(main, $"DOCVALUE('MAINSRC{_tag}', 'FG_Internal', 'Density20')");
        await FormulaAsync(second, $"DOCVALUE('SECSRC{_tag}', 'FG_Internal', 'Density20')");

        await using var read = sql.CreateContext();
        Assert.Equal(
            [$"MAINSRC{_tag}"],
            (await DirectSourceProjectCheck.FindAsync(read, main.DocumentId, PeriodKeyValue, CancellationToken.None)).Missing);
        Assert.Equal(
            [$"SECSRC{_tag}"],
            (await DirectSourceProjectCheck.FindAsync(read, secondDocument, PeriodKeyValue, CancellationToken.None)).Missing);
    }

    private async Task FormulaMethodologyAsync(TestDocument target, string expression)
    {
        await using var db = sql.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"DMF{_tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.MethodologyFormulas.Add(new MethodologyFormula(version.Id, EcrCode.Create("OUT_A"), expression));
        await db.SaveChangesAsync();
        version.Publish(1, "hse400-direct-ref", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.CalculationBindings.Add(new CalculationBinding(target.TableDefId, target.ColumnDefIds[2], methodology.Id, "OUT_A", "{}"));
        await db.SaveChangesAsync();
    }

    private async Task<(int Rows, int Queries)> IssuesCountAsync(TestDocument consumer, IReadOnlyCollection<int> periods)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        counter.Tally.Reset();
        var rows = await DirectSourceProjectCheck.IssuesAsync(db, consumer.DocumentId, periods, CancellationToken.None);
        return (rows.Count, counter.Tally.Snapshot().Total);
    }

    private async Task FormulaAsync(TestDocument document, string expression)
    {
        await using var db = sql.CreateContext();
        var formula = new FormulaDef(document.TableDefId, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
    }

    /// <summary>Опублікована скриптова методологія з активною прив'язкою до колонки таблиці документа.</summary>
    private async Task ScriptMethodologyAsync(TestDocument target, string text)
    {
        await using var db = sql.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"DSRC{_tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetScript(text, ScriptCompiler.Hash(text));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        version.Publish(1, "hse400-direct-ref", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.CalculationBindings.Add(new CalculationBinding(target.TableDefId, target.ColumnDefIds[2], methodology.Id, "OUT_A", "{}"));
        await db.SaveChangesAsync();
    }
}
