// tests/Ecr.Infrastructure.Tests/Persistence/DocumentHeaderStoreVersionTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ B2 L0 (B-2): <see cref="DocumentHeaderStore.GetValuesForVersionAsync"/> — значення шапки, ключовані Id полів ЗАДАНОЇ
/// версії (зіставлення за кодом), на справжньому SQL Server.
/// </summary>
/// <remarks>
/// Світ: v1 — поля X, Y, D (D пізніше видалене логічно); v2 — X, Z. Після переносу «з місяця» значення шапки — на полях
/// v2 (X), а Y лишилось на v1 (у v2 його немає). Мутаційні докази: прибрати <c>!target.IsDeleted</c> — червоніє D; замінити
/// перевагу «поле самої версії» на довільний вибір — червоніє дубль X.
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentHeaderStoreVersionTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Значення_шапки_віддаються_під_Id_полів_версії_за_кодом_а_полів_яких_у_версії_немає_немає()
    {
        var w = await ArrangeAsync(duplicateX: false);
        await using var db = sql.CreateContext();
        var store = new DocumentHeaderStore(db);

        // Стара версія (період < X): X - під Id поля v1, Y - своє; D видалене у v1 - не віддається; Z у v1 немає.
        var old = await store.GetValuesForVersionAsync(w.DocumentId, w.V1, CancellationToken.None);
        Assert.Equal(new[] { w.X1, w.Y1 }.Order().ToList(), old.Keys.Order().ToList());
        Assert.Equal("x-current", old[w.X1].ValueString);
        Assert.Equal("y-old", old[w.Y1].ValueString);

        // Чинна версія: лише X (Y у v2 немає; Z без значення).
        var current = await store.GetValuesForVersionAsync(w.DocumentId, w.V2, CancellationToken.None);
        Assert.Equal([w.X2], current.Keys.ToList());
        Assert.Equal("x-current", current[w.X2].ValueString);

        // Версія, якої документ ніколи не бачив (інший шаблон із тими самими кодами), - її поля, теж за кодом.
        var foreign = await store.GetValuesForVersionAsync(w.DocumentId, w.Foreign, CancellationToken.None);
        Assert.Equal([w.ForeignX], foreign.Keys.ToList());

        // Без версії (екрани шапки самого документа) - як доти: сирі Id значень.
        var raw = await store.GetValuesAsync(w.DocumentId, CancellationToken.None);
        Assert.Equal(new[] { w.X2, w.Y1, w.D1 }.Order().ToList(), raw.Keys.Order().ToList());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Два_значення_під_одним_кодом_перемагає_значення_поля_самої_версії()
    {
        var w = await ArrangeAsync(duplicateX: true);
        await using var db = sql.CreateContext();
        var store = new DocumentHeaderStore(db);

        Assert.Equal("x-old", (await store.GetValuesForVersionAsync(w.DocumentId, w.V1, CancellationToken.None))[w.X1].ValueString);
        Assert.Equal("x-current", (await store.GetValuesForVersionAsync(w.DocumentId, w.V2, CancellationToken.None))[w.X2].ValueString);
    }

    private async Task<World> ArrangeAsync(bool duplicateX)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
        await using var db = sql.CreateContext();
        var tag = doc.SheetCode["SHEET".Length..];

        var v2 = new TemplateVersion(doc.TemplateId, $"2.0.0.{tag}", 1, Now, doc.TemplateVersionId);
        var otherTemplate = new Template(EcrCode.Create($"HDRF{tag}"), Name("foreign"), 1, Now);
        db.TemplateVersions.Add(v2);
        db.Templates.Add(otherTemplate);
        await db.SaveChangesAsync();
        var foreign = new TemplateVersion(otherTemplate.Id, "1", 1, Now);
        db.TemplateVersions.Add(foreign);
        await db.SaveChangesAsync();

        var x1 = Field(db, doc.TemplateVersionId, "X" + tag, 1);
        var y1 = Field(db, doc.TemplateVersionId, "Y" + tag, 2);
        var d1 = Field(db, doc.TemplateVersionId, "D" + tag, 3);
        var x2 = Field(db, v2.Id, "X" + tag, 1);
        Field(db, v2.Id, "Z" + tag, 2);
        var foreignX = Field(db, foreign.Id, "X" + tag, 1);
        await db.SaveChangesAsync();
        d1.SoftDelete(1, Now);

        db.DocumentHeaderValues.AddRange(
            new DocumentHeaderValue(doc.DocumentId, x2.Id, new DocumentHeaderValueData { ValueString = "x-current" }),
            new DocumentHeaderValue(doc.DocumentId, y1.Id, new DocumentHeaderValueData { ValueString = "y-old" }),
            new DocumentHeaderValue(doc.DocumentId, d1.Id, new DocumentHeaderValueData { ValueString = "gone" }));
        if (duplicateX)
        {
            db.DocumentHeaderValues.Add(new DocumentHeaderValue(doc.DocumentId, x1.Id, new DocumentHeaderValueData { ValueString = "x-old" }));
        }

        await db.SaveChangesAsync();
        return new World(doc.DocumentId, doc.TemplateVersionId, v2.Id, foreign.Id, x1.Id, y1.Id, d1.Id, x2.Id, foreignX.Id);
    }

    private static HeaderFieldDef Field(EcrDbContext db, int versionId, string code, int ordinal)
    {
        var field = new HeaderFieldDef(versionId, EcrCode.Create(code), Name(code), ordinal, CellDataType.String);
        db.HeaderFieldDefs.Add(field);
        return field;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record World(
        long DocumentId, int V1, int V2, int Foreign, int X1, int Y1, int D1, int X2, int ForeignX);
}
