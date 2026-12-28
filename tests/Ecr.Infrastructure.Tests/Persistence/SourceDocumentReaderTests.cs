// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentReaderTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P1 (P-1130-HSE400-PROJ / -NOSRC; AC-4, AC-10, AC-13): <see cref="SourceDocumentReader"/> на справжньому
/// SQL Server — документ HSE400 того самого шаблону у двох проєктах: кожен проєкт читає СВІЙ, проєкт без HSE400 — «немає
/// даних», проєкт золотих тестів — не джерело; ворота подання блокують документ із <c>DOCVALUE</c> у проєкті без HSE400.
/// </summary>
/// <remarks>
/// Мутаційні докази (AC-13, локально): (1) у <c>Hse400CompositionSnapshotLoader.ReadDocumentsAsync</c> прибрати
/// <c>where projectId == null || doc.ProjectId == projectId</c> (читання без фільтра проєкту) — червоніють
/// <see cref="Кожен_проєкт_читає_свій_HSE400"/> (проєкт A отримує 0.55 документа B — більший id) і
/// <see cref="Проєкт_без_HSE400_не_отримує_чужого_документа"/>; (2) прибрати проєкт з <c>CacheScope</c> — червоніє
/// <see cref="Кеш_не_змішує_проєкти"/>; (3) у <c>DocumentSourceMonthGate</c> прибрати виклик <c>DirectSourceProjectCheck</c> —
/// червоніє <see cref="Подання_документа_з_DOCVALUE_у_проєкті_без_HSE400_заблоковано_з_причиною"/>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "hse400-direct-ref")]
public sealed partial class SourceDocumentReaderTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output)
{
    private const int Year = 2096;
    private const int Month = 10;
    private const int PeriodKeyValue = (Year * 100) + Month;
    private const string Stream = "FG_Internal";
    private const string RowKeyValue = "Vddg";
    private const string MonthCode = "M10";

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-10")]
    public async Task Кожен_проєкт_читає_свій_HSE400()
    {
        var s = await ArrangeAsync();

        Assert.Equal(0.81m, Single(await ReadAsync(s, s.ProjectA)));
        Assert.Equal(0.55m, Single(await ReadAsync(s, s.ProjectB)));

        await using var db = sql.CreateContext();
        Assert.Equal(s.ProjectA, await Reader(db).ProjectOfDocumentAsync(s.DocumentA, CancellationToken.None));
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-4")]
    public async Task Проєкт_без_HSE400_не_отримує_чужого_документа()
    {
        var s = await ArrangeAsync();

        Assert.Null(await ReadAsync(s, s.ProjectWithout));

        // Рік без документа в проєкті A — теж «немає даних», а не документ іншого року.
        await using var db = sql.CreateContext();
        Assert.Null(await Reader(db).GetAsync(s.ProjectA, s.TemplateCode, Year + 1, CancellationToken.None));
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-10")]
    public async Task Кеш_не_змішує_проєкти()
    {
        var s = await ArrangeAsync();
        var cache = new SourceDocumentCompositionCache();

        foreach (var (project, value) in new[] { (s.ProjectA, 0.81m), (s.ProjectB, 0.55m), (s.ProjectA, 0.81m) })
        {
            Assert.Equal(value, Single(await ReadAsync(s, project, cache)));
        }

        Assert.Equal(1, cache.Hits);
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-10")]
    public async Task Документ_проєкту_золотих_тестів_не_є_джерелом()
    {
        var s = await ArrangeAsync();
        await using (var db = sql.CreateContext())
        {
            // ✎ no-hardcode-templates PR6: «золотий» — прапор ExcludeFromSources, не код проєкту.
            await db.Projects
                .Where(p => p.Id == s.ProjectB)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.ExcludeFromSources, true));
        }

        Assert.Null(await ReadAsync(s, s.ProjectB));
        Assert.Equal(0.81m, Single(await ReadAsync(s, s.ProjectA)));
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-4")]
    public async Task Подання_документа_з_DOCVALUE_у_проєкті_без_HSE400_заблоковано_з_причиною()
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();
        foreach (var (tableId, columnId) in new[] { (s.ConsumerTableWithout, s.ConsumerColumnWithout), (s.ConsumerTableA, s.ConsumerColumnA) })
        {
            var formula = new FormulaDef(
                tableId, FormulaScope.Column, $"DOCVALUE('{s.TemplateCode}', '{Stream}', 'Vddg')", ExpressionDialect.Template);
            formula.AssignColumn(columnId);
            db.FormulaDefs.Add(formula);
        }

        await db.SaveChangesAsync();

        var gate = new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db));

        var blocked = await gate.FindUnapprovedSourceMonthAsync(s.DocumentWithout, PeriodKeyValue, CancellationToken.None);
        Assert.NotNull(blocked);
        Assert.True(blocked.SourceProjectMissing);
        Assert.Equal(s.TemplateCode, blocked.SourceDocumentKey, ignoreCase: true);

        // Причина — у панелі проблем документа.
        var issues = await gate.ListSourceIssuesAsync(s.DocumentWithout, [PeriodKeyValue], CancellationToken.None);
        var issue = Assert.Single(issues, i => i.Kind == ISourceIssueReader.SourceProjectMissing);
        Assert.Equal(PeriodKeyValue, issue.PeriodKey);

        // Проєкт A має HSE400 за рік — перешкоди немає.
        Assert.Null(await gate.FindUnapprovedSourceMonthAsync(s.DocumentA, PeriodKeyValue, CancellationToken.None));
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-5")]
    public async Task Шаблони_джерела_для_редактора_мають_таблиці_й_показники_поточної_версії()
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();
        await db.Templates.Where(t => t.Code == s.TemplateCode)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true));
        await db.TemplateVersions.Where(v => v.Id == s.TemplateVersionId)
            .ExecuteUpdateAsync(x => x
                .SetProperty(v => v.Status, TemplateVersionStatus.Published)
                .SetProperty(v => v.PublishedAt, DateTime.UtcNow)
                .SetProperty(v => v.PublishedByUserId, 1));

        var shapes = await Reader(db).ListSourceTemplatesAsync(CancellationToken.None);

        var shape = Assert.Single(shapes, t => t.Code == s.TemplateCode);
        var table = Assert.Single(shape.Tables);
        Assert.Equal(Stream, table.Code);
        Assert.True(table.HasRow(RowKeyValue));
        Assert.Empty(table.ResultColumns!);
    }

    /// <summary>
    /// direct-ref-2 AC-3: за <c>ApprovedOnly</c> шаблону-джерела <c>DOCVALUE</c> бачить лише затверджені місяці — і крізь кеш,
    /// наповнений за <c>Any</c>; рік документа лишається (порожній, а не «немає документа»).
    /// </summary>
    /// <remarks>Мутація: <c>approvedOnly = false</c> у <c>SourceDocumentReader.GetAsync</c> — червоний.</remarks>
    [Fact]
    [Trait("Requirement", "direct-ref-2-AC-3")]
    public async Task ApprovedOnly_читає_лише_затверджені_місяці()
    {
        var s = await ArrangeAsync();
        var cache = new SourceDocumentCompositionCache();
        Assert.Equal(0.81m, Single(await ReadAsync(s, s.ProjectA, cache)));

        await using (var db = sql.CreateContext())
        {
            await db.Templates.Where(t => t.Code == s.TemplateCode)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.SourceState, DocumentSourceState.ApprovedOnly));
        }

        var draft = await ReadAsync(s, s.ProjectA, cache);
        Assert.DoesNotContain(draft?.Values ?? [], v => v.Row == RowKeyValue);

        await using (var db = sql.CreateContext())
        {
            var sheet = await db.SheetDefs.Where(x => x.TemplateVersionId == s.TemplateVersionId).Select(x => x.Id).FirstAsync();
            var state = new Ecr.Domain.Entities.Workflow.ApprovalState(s.DocumentA, sheet, PeriodKeyValue);
            state.Submit(userId: 5, DateTime.UtcNow);
            state.Approve(userId: 6, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        Assert.Equal(0.81m, Single(await ReadAsync(s, s.ProjectA, cache)));
        var other = await ReadAsync(s, s.ProjectB, cache);
        Assert.DoesNotContain(other?.Values ?? [], v => v.Row == RowKeyValue);
    }

    /// <summary>direct-ref-2 AC-4 (AC-20): «один документ на проєкт» без жодної таблиці-потоку — не джерело <c>DOCVALUE</c>.</summary>
    /// <remarks>Мутація: <c>own.Count &gt; 0</c> → <c>true</c> — червоний.</remarks>
    [Fact]
    [Trait("Requirement", "direct-ref-2-AC-4")]
    public async Task Шаблон_без_таблиць_потоків_не_джерело()
    {
        var s = await ArrangeAsync();
        var plain = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue, columnCount: 1, rowCount: 1);
        await using var db = sql.CreateContext();
        var plainCode = await db.Templates.Where(t => t.Id == plain.TemplateId).Select(t => t.Code).SingleAsync();
        await db.Templates.Where(t => t.Code == s.TemplateCode || t.Code == plainCode)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true));
        await db.TemplateVersions.Where(v => v.Id == s.TemplateVersionId || v.Id == plain.TemplateVersionId)
            .ExecuteUpdateAsync(x => x
                .SetProperty(v => v.Status, TemplateVersionStatus.Published)
                .SetProperty(v => v.PublishedAt, DateTime.UtcNow)
                .SetProperty(v => v.PublishedByUserId, 1));

        var shapes = await Reader(db).ListSourceTemplatesAsync(CancellationToken.None);

        Assert.Contains(shapes, t => t.Code == s.TemplateCode);
        Assert.DoesNotContain(shapes, t => t.Code == plainCode);
        Assert.All(shapes, t => Assert.NotEmpty(t.Tables));
    }

    /// <summary>
    /// ✎ AZ-1: документи, з яких DOCVALUE може взяти значення, — для перевірки доступу читача перегляду скрипта ДО читання:
    /// лише документи шаблону свого проєкту за рік (вибраний читанням — серед них), чужий проєкт і інший рік — ні.
    /// </summary>
    /// <remarks>Мутація: прибрати <c>where doc.ProjectId == projectId</c> — проєкт A бачить і документ B, червоне.</remarks>
    [Fact]
    [Trait("Finding", "AZ-1")]
    public async Task Документи_джерела_для_перевірки_доступу__свій_проєкт_і_рік()
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var reader = Reader(db);

        var ofA = await reader.SourceDocumentIdsAsync(s.ProjectA, s.TemplateCode, Year, CancellationToken.None);
        Assert.Equal([s.DocumentA], ofA!);
        var ofB = await reader.SourceDocumentIdsAsync(s.ProjectB, s.TemplateCode, Year, CancellationToken.None);
        Assert.NotEqual(s.DocumentA, Assert.Single(ofB!));
        Assert.Empty((await reader.SourceDocumentIdsAsync(s.ProjectA, s.TemplateCode, Year + 1, CancellationToken.None))!);
        Assert.Empty((await reader.SourceDocumentIdsAsync(s.ProjectWithout, s.TemplateCode, Year, CancellationToken.None))!);
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private sealed record Scene(
        string TemplateCode, int TemplateVersionId, int ProjectA, int ProjectB, int ProjectWithout,
        long DocumentA, long DocumentWithout, int ConsumerTableA, int ConsumerTableWithout,
        int ConsumerColumnA, int ConsumerColumnWithout);

    private static decimal Single(SourceDocumentData? data)
    {
        Assert.NotNull(data);
        return Assert.Single(data.Values, v => v.Month == Month && v.Table == Stream && v.Row == RowKeyValue).Value;
    }

    /// <summary>
    /// Шаблон з таблицею-потоком <c>FG_Internal</c> (місячна колонка жовтня); документ проєкту A (0.81), документ проєкту
    /// B ТОГО САМОГО шаблону й версії (0.55, створено пізніше — більший id), окремий проєкт без HSE400.
    /// </summary>
    private async Task<Scene> ArrangeAsync(int year = Year)
    {
        var periodKey = (year * 100) + Month;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a = await builder.BuildAsync(periodKey, columnCount: 1, rowCount: 1);
        var without = await builder.BuildAsync(periodKey, columnCount: 1, rowCount: 1);
        var now = DateTime.UtcNow;

        await using var db = builder.CreateContext();
        var table = new TableDef(a.SheetDefId, EcrCode.Create(Stream), Name(Stream), 50, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        // integ-source-doc-reader-generic: a source table as SD01 leaves it (month columns -> the zero-month rule).
        table.SetZeroInputMonthGivesZeroResults(true);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var month = new ColumnDef(table.Id, EcrCode.Create(MonthCode), Name(MonthCode), 1, CellDataType.Decimal);
        month.SetMonth(true, (byte)Month);
        db.ColumnDefs.Add(month);
        db.RowDefs.Add(CalculatedRowFixture.Mark(new RowDef(table.Id, RowKey.Create(RowKeyValue), 1, Name(RowKeyValue), RowKind.Item)));
        await db.SaveChangesAsync();

        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var projectB = new Project(
            EcrCode.Create($"HDR{a.ProjectId}B"), Name("B"), new DateOnly(year, 1, 1), new DateOnly(year, 12, 31),
            a.TemplateVersionId, PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(projectB);
        await db.SaveChangesAsync();
        var documentB = new Document(projectB.Id, $"HDR-B-{a.DocumentId}", 1, now);
        db.Documents.Add(documentB);
        await db.SaveChangesAsync();

        var key = new PeriodKey(periodKey);
        var ids = new BulkCellLoader(sql.ConnectionString, 1000);
        async Task WriteAsync(long documentId, decimal value)
        {
            var instance = await ids.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            var row = await ids.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            await using var w = builder.CreateContext();
            w.TableInstances.Add(new TableInstance(key, instance, documentId, table.Id, now));
            w.TableRows.Add(new TableRow(key, row, instance, RowKey.Create(RowKeyValue), 1, now));
            await w.SaveChangesAsync();
            var store = new NormalizedCellStore(w, new ArchiveAwareCellReader(w));
            await store.ApplyAsync(
                new CellChangeSet(
                    instance,
                    [new CellRecord(new CellAddress(key, row, month.Id), table.Id, new CellValueData { ValueNumeric = value })],
                    [],
                    [row],
                    ChangedByUserId: 1,
                    IsLateEdit: false),
                CancellationToken.None);
        }

        await WriteAsync(a.DocumentId, 0.81m);
        await WriteAsync(documentB.Id, 0.55m);

        var code = await db.Templates.Where(t => t.Id == a.TemplateId).Select(t => t.Code).SingleAsync();
        return new Scene(
            code, a.TemplateVersionId, a.ProjectId, projectB.Id, without.ProjectId, a.DocumentId, without.DocumentId,
            a.TableDefId, without.TableDefId, a.ColumnDefIds[0], without.ColumnDefIds[0]);
    }

    private async Task<SourceDocumentData?> ReadAsync(Scene s, int projectId, SourceDocumentCompositionCache? cache = null)
    {
        await using var db = sql.CreateContext();
        return await Reader(db, cache).GetAsync(projectId, s.TemplateCode, Year, CancellationToken.None);
    }

    private static SourceDocumentReader Reader(EcrDbContext db, SourceDocumentCompositionCache? cache = null)
        => new(db, EmptyResults(), cache);

    private static ICalculationResultStore EmptyResults()
    {
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CalculationResultRow>>([]));
        return results;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
