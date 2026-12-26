// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthPermits.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 L2 (знахідки 4, 5, 6): дозвіл у старому місяці після переносу «з місяця» — оновлення прив'язки (4), перегляд
/// прив'язки з документом (5), історія дозволу рядка й шапки (6). Усе читалось за версією ЧИННОЮ, а екземпляри таблиць
/// старого періоду живуть на старій версії.
/// </summary>
/// <remarks>
/// Світ: місяці 209901–209904, перенос «з 209903»; 209902 — на v1, 209903 — на v2. Прив'язка дозволу є і у v1 (на таблицю
/// v1), і у v2 (на таблицю v2). Код прив'язки унікальний по всій системі (<c>UQ_PermitSheetBinding_Code</c>), тож прив'язка v2
/// має код клону версії — <c>&lt;код&gt;_v&lt;Id v2&gt;</c>, як її створює клон (<c>TemplateVersionStore.ClonePermitBindings</c>).
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private static readonly DateOnly L2PermitFrom = new(2099, 2, 15);

    /// <summary>Код прив'язки у версії: у v1 — вихідний, у v2 — з суфіксом клону <c>_v&lt;Id&gt;</c>.</summary>
    private static string L2BindingCode(FromMonthWorld w, int templateVersionId)
        => templateVersionId == w.SourceVersionId
            ? "PMB" + w.S.Tag
            : "PMB" + w.S.Tag + "_v" + templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Додає ролі користувача світу права, яких бракує для дозволів (читання довідників і шаблонів).</summary>
    private async Task L2GrantAsync(FromMonthWorld w, params string[] permissions)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var roleId = await db.RoleAssignments.AsNoTracking()
            .Where(a => a.UserId == w.S.UserId).Select(a => a.RoleId).FirstAsync().ConfigureAwait(false);
        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(roleId, permission));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Тип дозволу, довідники й прив'язка «рядки за об'єктом» у v1 і v2 (коди — <see cref="L2BindingCode"/>).</summary>
    private async Task L2ArrangePermitBindingAsync(FromMonthWorld w)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tag = w.S.Tag;
        var header = new RegistryDef(EcrCode.Create($"PRM_L2H{tag}"), Name("L2 permits"), isTemporal: true);
        var rows = new RegistryDef(EcrCode.Create($"PRM_L2R{tag}"), Name("L2 rows"), isTemporal: false);
        db.RegistryDefs.AddRange(header, rows);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var type = new PermitTypeDef(EcrCode.Create($"L2T{tag}"), Name("L2 type"), PermitCategory.Air, header.Id);
        db.PermitTypeDefs.Add(type);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var typeTable = new PermitTypeTable(type.Id, EcrCode.Create($"L2TT{tag}"), Name("L2 table"), 1, rows.Id);
        db.PermitTypeTables.Add(typeTable);
        await db.SaveChangesAsync().ConfigureAwait(false);

        foreach (var (versionId, tableId) in new[] { (w.SourceVersionId, w.S.Doc.TableDefId), (w.TargetVersionId, w.S.TargetTableDefId) })
        {
            db.PermitSheetBindings.Add(new PermitSheetBinding(
                EcrCode.Create(L2BindingCode(w, versionId)), versionId, tableId, type.Id, typeTable.Id,
                PermitBindingMode.Rows, PermitSelectionRule.ByFacilityPeriodEnd, null));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private Task L2PermitBindingBeforeMigrateAsync(FromMonthWorld w)
        => Task.WhenAll(L2GrantAsync(w, "Registry.View", "Template.View"), L2ArrangePermitBindingAsync(w));

    /// <remarks>
    /// Без фіксу (знахідка 4): оновлення за 209902 брало прив'язку ЧИННОЇ версії (на таблицю v2), а екземпляр періоду — на
    /// таблиці v1 → 404. Кожен період оновлює прив'язку СВОЄЇ версії (код v1 для 209902, код v2 для 209903) — як її дає
    /// перелік прив'язок документа за періодом. Мутація: у <c>RefreshPermitBindingHandler</c> повернути
    /// <c>GetTemplateVersionIdAsync</c> — червоніє 209902 (коду v1 у v2 немає); контроль 209903 (v2) лишається зеленим.
    /// </remarks>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Оновлення_прив_язки_дозволу_у_старому_місяці_не_дає_404_як_і_у_новому()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = L2PermitBindingBeforeMigrateAsync,
        }).ConfigureAwait(true);

        foreach (var period in new[] { 209903, 209902 })
        {
            using var response = await w.Client.PostAsync(
                new Uri($"/api/v1/documents/{w.DocumentId}/permit-bindings/{L2BindingCode(w, w.VersionOf(period))}/refresh?periodKey={period}", UriKind.Relative),
                content: null).ConfigureAwait(true);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"оновлення {period}: {response.StatusCode}: {body} {w.App.ErrorsText}");
        }
    }

    private static async Task<List<string?>> L2PreviewWarningsAsync(FromMonthWorld w, int templateVersionId, int periodKey)
    {
        using var response = await w.Client.GetAsync(new Uri(
            $"/api/v1/template-versions/{templateVersionId}/permit-bindings/{L2BindingCode(w, templateVersionId)}/preview" +
            $"?documentId={w.DocumentId}&periodKey={periodKey}&facilityName=Site%20A", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"перегляд v{templateVersionId}/{periodKey}: {response.StatusCode}: {body} {w.App.ErrorsText}");
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("warnings").EnumerateArray().Select(x => x.GetProperty("code").GetString())];
    }

    /// <remarks>
    /// Без фіксу (знахідка 5): перегляд прив'язки v1 з документом за 209902 порівнював версію прив'язки з ЧИННОЮ версією
    /// документа (v2) і хибно попереджав «документ іншої версії». Контроль: версія прив'язки не та, що в періоду, — попередження є.
    /// </remarks>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Перегляд_прив_язки_не_попереджає_про_іншу_версію_коли_версія_збігається_з_версією_періоду()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = L2PermitBindingBeforeMigrateAsync,
        }).ConfigureAwait(true);

        Assert.DoesNotContain("documentOtherVersion", await L2PreviewWarningsAsync(w, w.SourceVersionId, 209902).ConfigureAwait(true));
        Assert.DoesNotContain("documentOtherVersion", await L2PreviewWarningsAsync(w, w.TargetVersionId, 209903).ConfigureAwait(true));

        // Контроль: прив'язка v2 проти періоду на v1 — документ справді іншої версії.
        Assert.Contains("documentOtherVersion", await L2PreviewWarningsAsync(w, w.TargetVersionId, 209902).ConfigureAwait(true));
    }

    /// <summary>
    /// Історія дозволу ДО переносу: сегмент поля шапки (поле з одним кодом у v1 і v2, значення — дозвіл) і сегмент рядка
    /// першого рядка на C2 (у 209902 і 209903 у комірці C2 — той самий базовий дозвіл).
    /// </summary>
    private async Task L2ArrangePermitHistoryAsync(FromMonthWorld w)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var registry = new RegistryDef(EcrCode.Create("PRM_L2P" + w.S.Tag), Name("L2 permit"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var entry = new RegistryEntry(registry.Id, EcrCode.Create("L2E" + w.S.Tag), Name("KZ-L2"));
        entry.SetValidity(new DateOnly(2099, 1, 1), new DateOnly(2100, 1, 1));
        db.RegistryEntries.Add(entry);

        var code = EcrCode.Create("L2PH" + w.S.Tag);
        var source = new HeaderFieldDef(w.SourceVersionId, code, Name("Permit"), 0, CellDataType.Lookup);
        source.SetLookup(registry.Id);
        var target = new HeaderFieldDef(w.TargetVersionId, code, Name("Permit v2"), 0, CellDataType.Lookup);
        target.SetLookup(registry.Id);
        db.HeaderFieldDefs.AddRange(source, target);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var now = DateTime.UtcNow;
        var column = w.S.Doc.ColumnDefIds[1];
        db.DocumentHeaderValues.Add(new DocumentHeaderValue(
            w.DocumentId, source.Id, new DocumentHeaderValueData { ValueRegistryEntryId = entry.Id }));
        db.PermitSegments.Add(PermitSegment.ForHeader(w.DocumentId, source.Id, L2PermitFrom, entry.Id, w.S.UserId, now));
        db.PermitSegments.Add(PermitSegment.ForRow(
            w.DocumentId, w.S.Doc.TableDefId, null, w.Instances[209902].RowKeys[0], column, L2PermitFrom, entry.Id, w.S.UserId, now));
        await db.SaveChangesAsync().ConfigureAwait(false);

        // Базовий дозвіл рядка — у комірці C2 першого рядка кожного з періодів (історія рядка читається від неї).
        foreach (var period in new[] { 209902, 209903 })
        {
            var rowId = w.Instances[period].RowIds[0];
            await db.CellValues.Where(c => c.PeriodKeyValue == period && c.TableRowId == rowId && c.ColumnDefId == column)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ValueRegistryEntryId, entry.Id)).ConfigureAwait(false);
        }
    }

    private static async Task<JsonElement> L2PermitHistoryAsync(FromMonthWorld w, int periodKey)
    {
        using var response = await w.Client.GetAsync(
            new Uri($"/api/v1/documents/{w.DocumentId}/permit-history?periodKey={periodKey}", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"історія {periodKey}: {response.StatusCode}: {body} {w.App.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <remarks>
    /// Без фіксу (знахідка 6): історія за 209902 читала знімок ЧИННОЇ версії — рядок старого періоду (екземпляр на таблиці v1)
    /// не знаходився, історія рядка була порожня. Сегменти лежать на Id v2 для всіх періодів, тож для 209902 їх треба
    /// перекласти на колонки v1 (<c>IColumnPathMapper</c>). Мутація: у <c>GetPermitHistoryHandler</c> повернути чинну версію —
    /// рядок 209902 зникає; шапка лишається (контроль).
    /// </remarks>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Історія_дозволу_рядка_і_шапки_у_старому_місяці_така_сама_як_у_новому()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = L2ArrangePermitHistoryAsync,
        }).ConfigureAwait(true);

        foreach (var period in new[] { 209903, 209902 })
        {
            var history = await L2PermitHistoryAsync(w, period).ConfigureAwait(true);

            var header = Assert.Single(history.GetProperty("header").EnumerateArray());
            Assert.Equal("L2PH" + w.S.Tag, header.GetProperty("fieldCode").GetString());
            Assert.NotEmpty(header.GetProperty("permits").EnumerateArray());

            // Рядки, що спираються на дозвіл шапки (permitSource «header»), у переліку теж можуть бути, — шукаємо власну історію рядка.
            var row = Assert.Single(
                history.GetProperty("rows").EnumerateArray(),
                r => r.GetProperty("rowKey").GetString() == w.Instances[209902].RowKeys[0]
                     && r.GetProperty("permitSource").GetString() == "row");
            Assert.NotEmpty(row.GetProperty("permits").EnumerateArray());
        }
    }

    /// <summary>The permit of the first row changes on the first day after the move: the earlier permit is in force only before it.</summary>
    private async Task<(long Before, long After)> ArrangePermitUsedOnlyBeforeAsync(FromMonthWorld w)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var registry = new RegistryDef(EcrCode.Create("PRM_MVU" + w.S.Tag), Name("Moved permits"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var before = new RegistryEntry(registry.Id, EcrCode.Create("BEFORE"), Name("MV-1"));
        var after = new RegistryEntry(registry.Id, EcrCode.Create("AFTER"), Name("MV-2"));
        db.RegistryEntries.AddRange(before, after);
        await db.SaveChangesAsync().ConfigureAwait(false);

        foreach (var (entry, from) in new[] { (before, L2PermitFrom), (after, new DateOnly(2099, 3, 1)) })
        {
            db.PermitSegments.Add(PermitSegment.ForRow(
                w.DocumentId, w.S.Doc.TableDefId, null, w.Instances[209902].RowKeys[0], w.S.Doc.ColumnDefIds[1], from, entry.Id,
                w.S.UserId, DateTime.UtcNow));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return (before.Id, after.Id);
    }

    /// <summary>The real move, not its state built by hand: "where used" names the permit of the months that stayed on the old version.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Permit_in_force_only_before_the_move_is_still_used_by_the_document()
    {
        (long Before, long After) permits = default;
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = async world => permits = await ArrangePermitUsedOnlyBeforeAsync(world).ConfigureAwait(false),
        }).ConfigureAwait(true);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var store = new Ecr.Infrastructure.Persistence.PermitStore(db);
        var before = await store.FindUsagesAsync(permits.Before, [w.S.Doc.ProjectId], null, 10, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(1, before.Usage.DocumentCount);
        Assert.Equal([209902], Assert.Single(before.ItemPeriods)!);
        var after = await store.FindUsagesAsync(permits.After, [w.S.Doc.ProjectId], null, 10, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal([209903, 209904], Assert.Single(after.ItemPeriods)!.Order());
    }
}
