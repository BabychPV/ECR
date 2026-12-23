// tests/Ecr.Infrastructure.Tests/Persistence/OwnerModeStoresTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// P-1129-ACCESS порція 3a (AC-1, AC-13 «переліки»): предикат власника в ЗАПИТАХ переліку, зведення, вибору власників і
/// пошуку — власні документи читача в проєкті режиму власника так, чужі ні; без нього (Legacy) запит рівно попередній.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ (окремий прогін, «build OK»): M20 <c>DocumentStore.VisibleDocuments</c> без <c>CreatedByUserId = reader</c> —
/// червоніє перелік; M21 <c>DocumentListSummaryStore</c> без умови власника в WHERE — червоніє зведення;
/// M22 <c>SearchStore</c> без умови власника — червоніє пошук.
/// </remarks>
[Collection("SqlServer")]
public sealed class OwnerModeStoresTests(SqlServerFixture sql)
{
    private const int Owner = 1;
    private const int Other = 2;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Перелік_і_власники_предикат_власника_лише_свої_Legacy_обидва()
    {
        var (doc, foreign) = await TwoOwnersAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var store = new DocumentStore(db);
        var period = new PeriodKeyFilter(doc.PeriodKey.Value);

        var owned = new DocumentListFilter(null, null, ReaderUserId: Owner, OwnedProjectIds: [doc.ProjectId]);
        var mine = await store.ListAsync(null, period, owned, new CursorRequest(Limit: 50), [], CancellationToken.None);
        Assert.Equal([doc.DocumentId], mine.Items.Select(d => d.Id));

        var owners = await store.ListOwnersAsync(null, owned, [], null, 50, CancellationToken.None);
        Assert.Equal([Owner], owners.Select(o => o.UserId));

        var legacy = await store.ListAsync(
            null, period, new DocumentListFilter(null, null), new CursorRequest(Limit: 50), [doc.ProjectId], CancellationToken.None);
        Assert.Equal([doc.DocumentId, foreign], legacy.Items.Select(d => d.Id).Order());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Зведення_рахує_лише_власні_документи_Legacy_обидва()
    {
        var (doc, _) = await TwoOwnersAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var store = new DocumentListSummaryStore(db);

        var owned = await store.SummarizeAsync(
            doc.ProjectId, doc.PeriodKey.Value, [], new SummaryRestrictions([], [], null, [doc.ProjectId]), Owner,
            CancellationToken.None);
        Assert.Equal(1, owned.Draft);

        var legacy = await store.SummarizeAsync(
            doc.ProjectId, doc.PeriodKey.Value, [doc.ProjectId], null, Owner, CancellationToken.None);
        Assert.Equal(2, legacy.Draft);

        var year = await store.SummarizeYearAsync(
            doc.ProjectId, doc.PeriodKey.Year, [], new SummaryRestrictions([], [], null, [doc.ProjectId]), Owner,
            CancellationToken.None);
        var yearLegacy = await store.SummarizeYearAsync(
            doc.ProjectId, doc.PeriodKey.Year, [doc.ProjectId], null, Owner, CancellationToken.None);
        Assert.Equal(yearLegacy.Draft - 1, year.Draft);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Пошук_знаходить_лише_власний_документ_у_проєкті_режиму_власника()
    {
        var (doc, foreign) = await TwoOwnersAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var store = new SearchStore(db);
        var term = $"OWN{doc.ProjectId}";

        var owned = await store.SearchAsync(
            term, new SearchScope([], false, false, OwnedProjects: [doc.ProjectId], OwnerUserId: Owner), 20, CancellationToken.None);
        Assert.Equal([doc.DocumentId], owned.Select(r => r.Id));

        var legacy = await store.SearchAsync(term, new SearchScope([doc.ProjectId], false, false), 20, CancellationToken.None);
        Assert.Equal([doc.DocumentId, foreign], legacy.Select(r => r.Id).Order());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Зразок_меж_власного_документа_лише_свій()
    {
        var (doc, _) = await TwoOwnersAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        var sample = await new DocumentListSummaryStore(db)
            .SampleOwnDocumentPerSliceAsync([doc.ProjectId], Other, CancellationToken.None);

        Assert.NotEqual(doc.DocumentId, sample[new DocumentSlice(doc.ProjectId, null)]);
    }

    /// <summary>
    /// P-1201-VERIFY-LIVE (AC-3): проєкт із двома шаблонами, КОД аркуша в них однаковий. Сховане й звужене одного шаблону не
    /// чіпає документ іншого — ні стану, ні «з зауваженнями», ні вибору власника; за місяць і за рік.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутації: зведення без <c>h.t = ISNULL(d.TemplateId, -1)</c> чи без <c>n.t</c> у звуженому — червоне; <c>WhereOwnerDisclosed</c>
    /// за проєктом замість зрізу — червоне; зразок на проєкт — червоне «по зразку на зріз».
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-VERIFY-LIVE")]
    public async Task Межі_одного_шаблону_не_чіпають_документ_іншого_шаблону_проєкту(bool hideSecond)
    {
        var (doc, sameOwner) = await TwoOwnersAsync();
        var second = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.SheetDef SET Code = {doc.SheetCode} WHERE Id = {second.SheetDefId}");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Period SET State = 1 WHERE ProjectId = {doc.ProjectId} AND PeriodKey = {doc.PeriodKey.Value}");
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        var other = new Document(doc.ProjectId, $"OWN{doc.ProjectId}C", Other, DateTime.UtcNow, second.TemplateId);
        other.IncludeSheet(second.SheetDefId);
        db.Documents.Add(other);
        await db.SaveChangesAsync();
        foreach (var (id, sheet) in new[] { (doc.DocumentId, doc.SheetDefId), (other.Id, second.SheetDefId) })
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, SubmittedAt, SubmittedByUserId)
                VALUES ({id}, {sheet}, {doc.PeriodKey.Value}, 1, SYSUTCDATETIME(), 1)
                """);
            db.ValidationResults.Add(new Ecr.Domain.Entities.Workflow.ValidationResult(
                id, doc.PeriodKey.Value, DateTime.UtcNow, 1, 0, 0,
                """[{"Severity":2,"RuleCode":"CAP","Message":"over the cap","TableDefId":2147483647,"RowKey":"R1"}]"""));
        }

        await db.SaveChangesAsync();
        var store = new DocumentListSummaryStore(db);
        var first = new DocumentSlice(doc.ProjectId, null);
        var foreign = new DocumentSlice(doc.ProjectId, second.TemplateId);
        Assert.Equal(
            new Dictionary<DocumentSlice, long> { [first] = doc.DocumentId, [foreign] = other.Id },
            await store.SampleDocumentPerSliceAsync([doc.ProjectId], CancellationToken.None));

        var slice = hideSecond ? foreign : first;
        var restrictions = new SummaryRestrictions([(slice, doc.SheetCode)], [slice]);
        var month = await store.SummarizeAsync(
            doc.ProjectId, doc.PeriodKey.Value, [doc.ProjectId], restrictions, 1, CancellationToken.None);
        var year = await store.SummarizeYearAsync(
            doc.ProjectId, doc.PeriodKey.Year, [doc.ProjectId], restrictions, 1, CancellationToken.None);
        Assert.Equal((1, 1, 1), (month.Submitted, month.WithIssues, month.SheetsTotal - (hideSecond ? 1 : 0)));
        Assert.Equal((1, 1), (year.Submitted, year.WithIssues));

        var filter = new DocumentListFilter(
            null, null, OwnerUserId: Other,
            HiddenTableDefIds: [(doc.ProjectId, hideSecond ? second.TableDefId : doc.TableDefId)],
            WideHiddenSlices: [slice]);
        async Task<IEnumerable<long>> OwnedByOtherAsync(DocumentListFilter f)
            => (await new DocumentStore(db).ListAsync(
                doc.ProjectId, new PeriodKeyFilter(null), f, new CursorRequest(Limit: 50), [doc.ProjectId], CancellationToken.None))
                .Items.Select(d => d.Id);
        Assert.Equal([hideSecond ? sameOwner : other.Id], await OwnedByOtherAsync(filter));

        // Не пораховано зрізів — закрито весь проєкт, у якому щось сховано.
        Assert.Empty(await OwnedByOtherAsync(filter with { WideHiddenSlices = null }));
    }

    /// <summary>Документ будівника (власник 1, ключ <c>OWN{проєкт}A</c>) і другий документ того самого проєкту власника 2.</summary>
    private async Task<(TestDocument Doc, long Foreign)> TwoOwnersAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Document SET BusinessKey = {"OWN" + doc.ProjectId + "A"}, CreatedByUserId = {Owner} WHERE Id = {doc.DocumentId}");

        var foreign = new Document(doc.ProjectId, $"OWN{doc.ProjectId}B", Other, DateTime.UtcNow);
        foreign.IncludeSheet(doc.SheetDefId);
        db.Documents.Add(foreign);
        await db.SaveChangesAsync();
        return (doc, foreign.Id);
    }
}
