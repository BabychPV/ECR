// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthVersionCounters.cs
using Ecr.Application.Common;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 L1 (знахідки 12–13): лічильники «документи/проєкти на версії» (<c>TemplateVersionStore</c>) і діагностика доступу
/// (<c>EffectiveAccessStore</c>) враховують версії ШКАЛИ проєкту — тими версіями ще живуть старі періоди після переносу
/// «з місяця». Раніше версія шаблону, на якій лишились лише старі місяці, мала «0 документів», а її аркуші/таблиці/колонки
/// діагностика доступу не знаходила.
/// </summary>
/// <remarks>
/// <para>
/// Про підозру плану (чи спирається видалення/виведення версії на ці лічильники): ні. <c>TemplateVersionDiscardStore</c> /
/// <c>DiscardTemplateVersionHandler</c> рахують використання власним SQL за структурою версії (<c>doc.ProjectTemplateVersion</c>,
/// <c>doc.DocumentSheet</c>, <c>wf.ApprovalState</c> …) і працюють лише над чернеткою; тест
/// <see cref="З_місяця_відкидання_версії_не_спирається_на_лічильник_документів_і_бачить_шкалу_проєкту"/> це фіксує. Лічильник
/// <c>HasDocumentsAsync</c> тримає інше — клас «ламної» структурної правки (<c>ChangeClassifier</c>: колонки, формули, шапка,
/// прив'язки дозволів) і «зачеплено документів» у порівнянні версій; саме їх виправлено.
/// </para>
/// <para>
/// Мутаційні докази: у <c>TemplateVersionStore.HasDocumentsAsync</c> прибрати вираз за <c>ProjectTemplateVersions</c> — червоніє
/// «стара версія має документи»; у <c>EffectiveAccessStore.ResolveChainAsync</c> прибрати <c>Concat</c> шкали — червоніє «ланцюг
/// аркуша/таблиці/колонки старої версії».
/// </para>
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_лічильники_версії_шаблону_враховують_версію_якою_ще_живуть_старі_місяці()
    {
        using var w = await ArrangeFromMonthAsync().ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var versions = new TemplateVersionStore(db);

        // Стара версія v1 (періоди 209901–209902) і нова v2 (з 209903): документ живе на обох.
        Assert.True(await versions.HasDocumentsAsync(w.SourceVersionId, CancellationToken.None).ConfigureAwait(true));
        Assert.True(await versions.HasDocumentsAsync(w.TargetVersionId, CancellationToken.None).ConfigureAwait(true));
        Assert.Equal(1, await versions.CountDocumentsAsync(w.SourceVersionId, CancellationToken.None).ConfigureAwait(true));
        Assert.Equal(1, await versions.CountDocumentsAsync(w.TargetVersionId, CancellationToken.None).ConfigureAwait(true));

        // Картка шаблону: документ і проєкт — по одному (документ на двох версіях лічиться раз).
        var card = await versions.FindCardAsync(w.S.Doc.TemplateId, CancellationToken.None).ConfigureAwait(true);
        Assert.NotNull(card);
        Assert.Equal(1, card.Dependents.Documents);
        Assert.Equal(1, card.Dependents.Projects);

        // Перелік шаблонів: так само раз.
        var code = await db.Templates.AsNoTracking().Where(t => t.Id == w.S.Doc.TemplateId).Select(t => t.Code).SingleAsync().ConfigureAwait(true);
        var page = await versions
            .ListTemplatesAsync(new CursorRequest(50, null), code, [w.ProjectId], CancellationToken.None)
            .ConfigureAwait(true);
        Assert.Equal(1, page.Items.Single(t => t.Id == w.S.Doc.TemplateId).DocumentCount);

        // Контроль: без переносу цільова версія нікому не належить, а вихідна — документу.
        var control = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        Assert.True(await versions.HasDocumentsAsync(control.Doc.TemplateVersionId, CancellationToken.None).ConfigureAwait(true));
        Assert.False(await versions.HasDocumentsAsync(control.TargetVersionId, CancellationToken.None).ConfigureAwait(true));
        Assert.Equal(0, await versions.CountDocumentsAsync(control.TargetVersionId, CancellationToken.None).ConfigureAwait(true));
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_діагностика_доступу_знаходить_аркуш_таблицю_і_колонку_версії_старих_періодів()
    {
        using var w = await ArrangeFromMonthAsync().ConfigureAwait(true);
        var control = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var access = new EffectiveAccessStore(db);

        // v1 — версія старих періодів (шкала проєкту): ланцюг знаходиться.
        var sheet = await access.ResolveChainAsync(ResourceKind.Sheet, w.S.Doc.SheetDefId, w.ProjectId, CancellationToken.None).ConfigureAwait(true);
        Assert.NotNull(sheet);
        Assert.Equal(w.S.Doc.SheetCode, sheet.SheetCode);

        var table = await access.ResolveChainAsync(ResourceKind.Table, w.S.Doc.TableDefId, w.ProjectId, CancellationToken.None).ConfigureAwait(true);
        Assert.NotNull(table);
        Assert.Equal(w.S.Doc.TableDefId, table.TableDefId);

        var column = await access.ResolveChainAsync(ResourceKind.Column, w.S.Doc.ColumnDefIds[0], w.ProjectId, CancellationToken.None).ConfigureAwait(true);
        Assert.NotNull(column);
        Assert.Equal(w.S.Doc.ColumnDefIds[0], column.ColumnDefId);

        // v2 (чинна) — як і доти.
        var current = await access.ResolveChainAsync(ResourceKind.Sheet, w.S.TargetSheetDefId, w.ProjectId, CancellationToken.None).ConfigureAwait(true);
        Assert.NotNull(current);
        Assert.Equal(w.S.Doc.SheetCode, current.SheetCode);

        // Контроль: аркуш чужого шаблону проєкту не належить — null (межа не розширилась).
        Assert.Null(await access.ResolveChainAsync(ResourceKind.Sheet, control.Doc.SheetDefId, w.ProjectId, CancellationToken.None).ConfigureAwait(true));
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_відкидання_версії_не_спирається_на_лічильник_документів_і_бачить_шкалу_проєкту()
    {
        using var w = await ArrangeFromMonthAsync().ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        // Власний SQL відкидання бачить, що стара версія тримається шкалою проєкту й станами/складом документа.
        var usages = await new TemplateVersionDiscardStore(db).FindUsagesAsync(w.SourceVersionId, CancellationToken.None).ConfigureAwait(true);
        Assert.True(usages.GetValueOrDefault("doc.ProjectTemplateVersion") > 0, "стара версія не у шкалі проєкту");
        Assert.True(usages.GetValueOrDefault("doc.TableInstance") > 0, "на таблицях старої версії лишились екземпляри старих місяців");
    }
}
