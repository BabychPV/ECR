// tests/Ecr.Infrastructure.Tests/Jobs/MappingTargetResolverTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// B2 (знахідка 16): <see cref="MappingTargetResolver"/> — колонка відображення збору (НОВОЇ версії після переносу
/// «з місяця X») → колонка таблиці екземпляра СТАРОЇ версії (період &lt; X): той самий шлях, родовід перейменувань
/// (лише пари проєкту документа), колонки без відповідника — відсутні; і пари таблиць <see cref="MappingTargetResolver.Correspondences"/>.
/// </summary>
/// <remarks>
/// Світ: документ будівника на v1 (таблиця <c>T</c>, колонки C1..C3); v2 того самого шаблону — той самий аркуш і таблиця,
/// C1 як є, C2 перейменовано в C2X (пара <c>cfg.ColumnRename</c> + <c>ColumnRenameProject</c> проєкту документа), C3 як є,
/// C4 — нова. Окремо — таблиця, перейменована у v2 (<c>T_NEW</c>), зі своєю парою колонок.
/// <para>
/// Мутаційні докази (локально): (1) у <c>ResolveAsync</c> прибрати крок «родовід перейменувань» — червоніє
/// <see cref="Перейменована_колонка_знаходиться_родоводом_лише_для_проєкту_що_її_застосував"/>; (2) у
/// <c>Correspondences</c> прибрати гілку перейменувань — червоніє
/// <see cref="Пари_таблиць_за_шляхом_і_за_перейменуванням_без_тотожної_і_без_чужого_шаблону"/>.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class MappingTargetResolverTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B2-16")]
    public async Task Колонка_нової_версії_відображається_на_колонку_старої_за_шляхом_а_нова_колонка_відсутня()
    {
        var w = await ArrangeAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var resolver = new MappingTargetResolver(db);

        var mapped = await resolver.MapColumnsAsync(
            [w.V2["C1"], w.V2["C3"], w.V2["C4"]], w.Doc.TableDefId, w.Doc.DocumentId, CancellationToken.None);

        Assert.Equal(w.Doc.ColumnDefIds[0], mapped[w.V2["C1"]].ColumnDefId);
        Assert.Equal(w.Codes["C1"], mapped[w.V2["C1"]].Code);
        Assert.Equal(w.Doc.ColumnDefIds[2], mapped[w.V2["C3"]].ColumnDefId);

        // C4 додано у v2: у версії періоду її немає — відсутня, без помилки.
        Assert.False(mapped.ContainsKey(w.V2["C4"]));

        // Колонка самої таблиці екземпляра — вона сама; повтор — з кешу, без звернень.
        var own = await resolver.MapColumnsAsync([w.Doc.ColumnDefIds[1]], w.Doc.TableDefId, w.Doc.DocumentId, CancellationToken.None);
        Assert.Equal(w.Doc.ColumnDefIds[1], own[w.Doc.ColumnDefIds[1]].ColumnDefId);
        var lookups = resolver.Lookups;
        await resolver.MapColumnsAsync(
            [w.V2["C1"], w.V2["C3"], w.V2["C4"], w.Doc.ColumnDefIds[1]], w.Doc.TableDefId, w.Doc.DocumentId, CancellationToken.None);
        Assert.Equal(lookups, resolver.Lookups);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B2-16")]
    public async Task Перейменована_колонка_знаходиться_родоводом_лише_для_проєкту_що_її_застосував()
    {
        var w = await ArrangeAsync();

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var mapped = await new MappingTargetResolver(db).MapColumnsAsync(
                [w.V2["C2X"]], w.Doc.TableDefId, w.Doc.DocumentId, CancellationToken.None);
            var c2 = Assert.Single(mapped);
            Assert.Equal((w.Doc.ColumnDefIds[1], w.Codes["C2"]), (c2.Value.ColumnDefId, c2.Value.Code));
        }

        // ✎ B127: документ ІНШОГО проєкту (перейменування той перенос не застосовував) — відповідника немає.
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 1, rowCount: 1);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var mapped = await new MappingTargetResolver(db).MapColumnsAsync(
                [w.V2["C2X"]], w.Doc.TableDefId, other.DocumentId, CancellationToken.None);
            Assert.Empty(mapped);
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B2-16")]
    public async Task Пари_таблиць_за_шляхом_і_за_перейменуванням_без_тотожної_і_без_чужого_шаблону()
    {
        var w = await ArrangeAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        var mapTables = new[] { w.V2Table, w.V2RenamedTable, w.Doc.TableDefId };
        var pairs = await MappingTargetResolver.Correspondences(db)
            .Where(k => mapTables.Contains(k.MapTableDefId))
            .Select(k => new { k.MapTableDefId, k.TableDefId, k.MapVersionId })
            .ToListAsync();
        var set = pairs.Select(p => (p.MapTableDefId, p.TableDefId, p.MapVersionId)).Distinct().ToList();

        // За шляхом — в обидва боки; за перейменуванням таблиці — лише від нової до старої (пара From → To).
        Assert.Contains((w.V2Table, w.Doc.TableDefId, w.V2Version), set);
        Assert.Contains((w.Doc.TableDefId, w.V2Table, w.Doc.TemplateVersionId), set);
        Assert.Contains((w.V2RenamedTable, w.RenamedSourceTable, w.V2Version), set);
        Assert.DoesNotContain(set, p => p.MapTableDefId == p.TableDefId);

        // Чужий шаблон з тими самими кодами (інший документ будівника має свої коди — перевіряємо, що пар з ним немає).
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 1, rowCount: 1);
        Assert.DoesNotContain(set, p => p.TableDefId == other.TableDefId);
    }

    /// <summary>
    /// F183: v2 has a new column under the code the renamed one gave up. A mapping made on v1 writes into the renamed column of v2, not into the new one,
    /// and a mapping of the new column writes nowhere in v1.
    /// </summary>
    /// <remarks>Mutation: ask for the same path first - the number of the source goes into the wrong column.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task A_new_column_under_the_old_code_does_not_take_the_numbers_of_the_renamed_one()
    {
        var w = await ArrangeAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var added = new ColumnDef(w.V2Table, EcrCode.Create(w.Codes["C2"]), Name("new"), 9, CellDataType.Decimal);
        db.ColumnDefs.Add(added);
        await db.SaveChangesAsync();
        var old = w.Doc.ColumnDefIds[1];

        var newer = await new MappingTargetResolver(db).MapColumnsAsync([old], w.V2Table, w.Doc.DocumentId, CancellationToken.None);
        var older = await new MappingTargetResolver(db).MapColumnsAsync([w.V2["C2X"], added.Id], w.Doc.TableDefId, w.Doc.DocumentId, CancellationToken.None);

        Assert.Equal((w.V2["C2X"], old), (newer[old].ColumnDefId, older[w.V2["C2X"]].ColumnDefId));
        Assert.False(older.ContainsKey(added.Id));
    }

    /// <summary>
    /// F183: one project has renamed C2 to C2X; another one kept C2, and its early months stand on the first version. The window map names C2 of the second
    /// version, so an edit of C2 on the first one asks the source again, whatever the first project did.
    /// </summary>
    /// <remarks>Mutation: let the renames of all projects decide - the edit queues nothing.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task A_rename_of_one_project_does_not_hide_the_window_column_of_another()
    {
        var w = await ArrangeAsync();
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 1, rowCount: 1);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var kept = new ColumnDef(w.V2Table, EcrCode.Create(w.Codes["C2"]), Name("kept"), 9, CellDataType.Date);
        db.ColumnDefs.Add(kept);
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(other.ProjectId, w.Doc.TemplateId, 202601, w.Doc.TemplateVersionId),
            new ProjectTemplateVersion(other.ProjectId, w.Doc.TemplateId, 202606, w.V2Version));
        await db.SaveChangesAsync();
        var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ext.RowWindowMap (TableDefId, TargetColumnDefId, StartColumnDefId, EndColumnDefId, Summary, TargetUnitId)
            VALUES ({w.V2Table}, {w.V2["C4"]}, {kept.Id}, {w.V2["C3"]}, 0, {unit})
            """);
        try
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => new TestDocumentBuilder(sql.ConnectionString).CreateContext());
            await using var provider = services.BuildServiceProvider();
            var index = new RowWindowColumnIndex(provider.GetRequiredService<IServiceScopeFactory>(), new TestClock(Now));

            var columns = await index.WindowColumnsAsync(w.Doc.TableDefId, CancellationToken.None);

            Assert.Equal(new[] { w.Doc.ColumnDefIds[1], w.Doc.ColumnDefIds[2] }.Order(), columns.Order());
        }
        finally
        {
            await db.RowWindowMaps.Where(m => m.TableDefId == w.V2Table).ExecuteDeleteAsync();
        }
    }

    /// <summary>Світ тесту: v1 (документ будівника) і v2 того самого шаблону з перейменуваннями.</summary>
    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 3, rowCount: 1);
        await using var db = builder.CreateContext();

        var tableCode = await db.TableDefs.AsNoTracking().Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var codes = await db.ColumnDefs.AsNoTracking()
            .Where(c => doc.ColumnDefIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code);
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        // Друга таблиця v1, яку v2 перейменує.
        var renamedSource = new TableDef(
            doc.SheetDefId, EcrCode.Create($"RT{tag}"), Name("renamed v1"), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(renamedSource);
        await db.SaveChangesAsync();
        var renamedSourceColumn = new ColumnDef(renamedSource.Id, EcrCode.Create($"RC{tag}"), Name("rc"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(renamedSourceColumn);
        await db.SaveChangesAsync();

        var version = new TemplateVersion(doc.TemplateId, "2.0.0.1", 1, Now, doc.TemplateVersionId);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create(doc.SheetCode), Name("sheet v2"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create(tableCode), Name("table v2"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        var renamed = new TableDef(sheet.Id, EcrCode.Create($"RT{tag}_NEW"), Name("renamed v2"), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.AddRange(table, renamed);
        await db.SaveChangesAsync();

        var v2 = new Dictionary<string, ColumnDef>(StringComparer.Ordinal)
        {
            ["C1"] = new(table.Id, EcrCode.Create(codes[doc.ColumnDefIds[0]]), Name("c1"), 1, CellDataType.String),
            ["C2X"] = new(table.Id, EcrCode.Create($"C2X{tag}"), Name("c2x"), 2, CellDataType.Decimal),
            ["C3"] = new(table.Id, EcrCode.Create(codes[doc.ColumnDefIds[2]]), Name("c3"), 3, CellDataType.Decimal),
            ["C4"] = new(table.Id, EcrCode.Create($"C4{tag}"), Name("c4"), 4, CellDataType.Decimal),
            ["RC"] = new(renamed.Id, EcrCode.Create($"RC{tag}"), Name("rc"), 1, CellDataType.Decimal),
        };
        db.ColumnDefs.AddRange(v2.Values);
        await db.SaveChangesAsync();

        // Перенос проєкту документа застосував обидва перейменування (B127: пара + проєкт).
        db.ColumnRenames.AddRange(
            new ColumnRename(doc.ColumnDefIds[1], v2["C2X"].Id),
            new ColumnRename(renamedSourceColumn.Id, v2["RC"].Id));
        db.ColumnRenameProjects.AddRange(
            new ColumnRenameProject(doc.ColumnDefIds[1], v2["C2X"].Id, doc.ProjectId),
            new ColumnRenameProject(renamedSourceColumn.Id, v2["RC"].Id, doc.ProjectId));
        await db.SaveChangesAsync();

        return new World(
            doc,
            version.Id,
            table.Id,
            renamed.Id,
            renamedSource.Id,
            v2.ToDictionary(p => p.Key, p => p.Value.Id, StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["C1"] = codes[doc.ColumnDefIds[0]],
                ["C2"] = codes[doc.ColumnDefIds[1]],
                ["C3"] = codes[doc.ColumnDefIds[2]],
            });
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record World(
        TestDocument Doc,
        int V2Version,
        int V2Table,
        int V2RenamedTable,
        int RenamedSourceTable,
        IReadOnlyDictionary<string, int> V2,
        IReadOnlyDictionary<string, string> Codes);
}
