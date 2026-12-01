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
            .SampleOwnDocumentPerProjectAsync([doc.ProjectId], Other, CancellationToken.None);

        Assert.NotEqual(doc.DocumentId, sample[doc.ProjectId]);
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
