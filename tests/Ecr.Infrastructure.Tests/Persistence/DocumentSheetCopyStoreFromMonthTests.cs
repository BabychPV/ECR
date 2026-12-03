// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSheetCopyStoreFromMonthTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ B2 L4 (знахідка 8): копії аркушів документа після переносу версії «з місяця X». Перенос переписав склад документа на
/// аркуш ЧИННОЇ версії (v2), а період до X показує аркуші СТАРОЇ (v1) — клієнт шле Id аркуша v1. Група шукається за Id, а
/// за його відсутності — за кодом аркуша (версії того самого шаблону), як <c>IDocumentStore.HasSheetAsync</c>.
/// </summary>
/// <remarks>
/// Мутаційні докази: у <c>DocumentSheetCopyStore.FindGroupAsync</c> прибрати пошук за кодом — червоніє перший тест (група
/// не знайдена, «додати копію» у старому періоді дає 404); прибрати умову однакового шаблону — червоніє тест чужого шаблону;
/// у <c>ListGroupsAsync</c> не заповнювати <c>SheetCode</c> — червоніє другий тест.
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentSheetCopyStoreFromMonthTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 20, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Id_аркуша_старої_версії_знаходить_групу_складу_за_кодом_і_копія_додається_до_неї()
    {
        var w = await ArrangeAsync();
        await using var db = w.Builder.CreateContext();
        var store = new DocumentSheetCopyStore(db);

        var group = await store.FindGroupAsync(w.Chain.DocumentId, w.OldSheetId, default);

        Assert.NotNull(group);
        Assert.Equal(w.NewSheetId, group.SheetDefId);   // аркуш складу, а не запитаний
        Assert.Equal(0, group.CopyCount);

        // Далі клієнт працює з аркушем складу (так робить обробник): копія додається до тієї самої групи.
        var (copyId, ordinal) = await store.AddCopyAsync(w.Chain.DocumentId, group.SheetDefId, default);
        Assert.Equal((short)2, ordinal);

        db.ChangeTracker.Clear();
        var again = await store.FindGroupAsync(w.Chain.DocumentId, w.OldSheetId, default);
        Assert.Equal(1, again!.CopyCount);
        Assert.Equal(group.OriginalId, again.OriginalId);

        // Перелік груп несе код аркуша: читач періоду на v1 знаходить групу за кодом.
        var listed = Assert.Single(await store.ListGroupsAsync(w.Chain.DocumentId, default));
        Assert.Equal(w.NewSheetId, listed.SheetDefId);
        Assert.Equal(w.Chain.SheetCode, listed.SheetCode);
        Assert.Equal(copyId, Assert.Single(listed.Copies).SheetCopyId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Id_аркуша_складу_знаходить_групу_як_і_раніше_а_чужий_шаблон_і_невідомий_Id_ні()
    {
        var w = await ArrangeAsync();
        await using var db = w.Builder.CreateContext();
        var store = new DocumentSheetCopyStore(db);

        Assert.Equal(w.NewSheetId, (await store.FindGroupAsync(w.Chain.DocumentId, w.NewSheetId, default))!.SheetDefId);

        // Аркуш ІНШОГО шаблону з тим самим кодом — не аркуш цього документа.
        Assert.Null(await store.FindGroupAsync(w.Chain.DocumentId, w.ForeignSheetId, default));
        Assert.Null(await store.FindGroupAsync(w.Chain.DocumentId, int.MaxValue, default));
    }

    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(periodKey: 209903, ct: CancellationToken.None);

        await using var db = builder.CreateContext();
        if (!await db.DocumentSheets.AnyAsync(s => s.DocumentId == chain.DocumentId && s.CopyOfId == null))
        {
            db.DocumentSheets.Add(new DocumentSheet(chain.DocumentId, chain.SheetDefId));
            await db.SaveChangesAsync();
        }

        // v2 того самого шаблону: аркуш з тим самим кодом, але іншим Id.
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var v2 = new TemplateVersion(chain.TemplateId, $"2.0.0.{tag}", 1, Now, chain.TemplateVersionId);
        db.TemplateVersions.Add(v2);
        await db.SaveChangesAsync();
        var newSheet = new SheetDef(v2.Id, EcrCode.Create(chain.SheetCode), Name("Sheet v2"), 1);
        db.SheetDefs.Add(newSheet);

        // Шаблон ІНШОГО документа з аркушем того самого коду.
        var foreignTemplate = new Template(EcrCode.Create("FRT" + tag), Name("Foreign"), 1, Now);
        db.Templates.Add(foreignTemplate);
        await db.SaveChangesAsync();
        var foreignVersion = new TemplateVersion(foreignTemplate.Id, "1", 1, Now);
        db.TemplateVersions.Add(foreignVersion);
        await db.SaveChangesAsync();
        var foreignSheet = new SheetDef(foreignVersion.Id, EcrCode.Create(chain.SheetCode), Name("Sheet foreign"), 1);
        db.SheetDefs.Add(foreignSheet);
        await db.SaveChangesAsync();

        // Як перенос «з місяця»: склад документа переписано на аркуш чинної версії.
        var documentId = chain.DocumentId;
        var oldSheetId = chain.SheetDefId;
        var newSheetId = newSheet.Id;
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.DocumentSheet SET SheetDefId = {newSheetId} WHERE DocumentId = {documentId} AND SheetDefId = {oldSheetId}");

        return new World(builder, chain, oldSheetId, newSheetId, foreignSheet.Id);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record World(TestDocumentBuilder Builder, TestDocument Chain, int OldSheetId, int NewSheetId, int ForeignSheetId);
}
