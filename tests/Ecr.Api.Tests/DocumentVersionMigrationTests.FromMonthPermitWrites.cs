// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthPermitWrites.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 (L5, дефекти 2 і 3): ЗАПИС історії дозволу рядка й перевірка покриття в старому місяці після переносу «з місяця».
/// Сегменти (<c>doc.PermitSegment</c>) перенос переписує на Id ЧИННОЇ версії для всіх періодів, а екземпляр, комірки й
/// знімок місяця до X лишаються на старій: запис і перевірка, що брали таблицю/колонку версії періоду, історії не бачили.
/// </summary>
/// <remarks>
/// Світ: місяці 209901–209904, перенос «з 209903». Колонка дозволу <c>PRM&lt;tag&gt;</c> (Lookup на заголовок
/// опублікованого типу дозволу) — з тим самим кодом у таблиці v1 і v2. Рядок 1: базовий дозвіл JAN (01.01–14.02.2099) у
/// 209902 і 209903, історія ДО переносу — REST від 15.02.2099 (чинний 15.02.2099–01.01.2100). Лютий (209902) спільний для
/// двох дозволів, а в рядку є число (C2 = 902) — його треба поділити (<c>PERMIT-SPLIT</c>).
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private static readonly DateOnly L5RestFrom = new(2099, 2, 15);

    internal sealed record L5PermitArrange(int SourceColumnId, int TargetColumnId, string ColumnCode, long LateId);

    /// <summary>Тип дозволу, записи, колонка дозволу в v1 і v2, базовий дозвіл і сегмент рядка 1 (до переносу — на Id v1).</summary>
    internal async Task<L5PermitArrange> L5ArrangeRowPermitHistoryAsync(FromMonthWorld w, int year = 2099, string? targetCode = null)
    {
        var restFrom = new DateOnly(year, 2, 15);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tag = w.S.Tag;
        var registry = new RegistryDef(EcrCode.Create("PRM_L5" + tag), Name("L5 permit"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var type = new PermitTypeDef(EcrCode.Create("L5T" + tag), Name("L5 type"), PermitCategory.Water, registry.Id);
        type.Publish(null, new DateTime(2099, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        db.PermitTypeDefs.Add(type);

        RegistryEntry Entry(string code, DateOnly from, DateOnly to)
        {
            var e = new RegistryEntry(registry.Id, EcrCode.Create(code + tag), Name("KZ-" + code));
            e.SetValidity(from, to);
            return e;
        }

        var jan = Entry("L5JAN", new DateOnly(year, 1, 1), new DateOnly(year, 2, 14));
        var rest = Entry("L5REST", restFrom, new DateOnly(year + 1, 1, 1));
        var late = Entry("L5LATE", restFrom, new DateOnly(year + 1, 1, 1));
        db.RegistryEntries.AddRange(jan, rest, late);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var code = "PRM" + tag;
        var source = new ColumnDef(w.S.Doc.TableDefId, EcrCode.Create(code), Name("Permit"), 9, CellDataType.Lookup);
        source.SetLookup(registry.Id);
        var target = new ColumnDef(w.S.TargetTableDefId, EcrCode.Create(targetCode ?? code), Name("Permit v2"), 9, CellDataType.Lookup);
        target.SetLookup(registry.Id);

        // Обидві версії світу вже опубліковані, а тригер не дає дописати колонку в заморожену версію (ECR-TMPL-0409). Колонка
        // дозволу потрібна ДО переносу в обох версіях, тож на час вставки статуси знімаємо в чернетку й повертаємо назад.
        var statuses = new Dictionary<int, int>();
        foreach (var versionId in new[] { w.SourceVersionId, w.TargetVersionId })
        {
            statuses[versionId] = await db.Database
                .SqlQuery<int>($"SELECT CAST(Status AS int) AS Value FROM cfg.TemplateVersion WHERE Id = {versionId}")
                .SingleAsync().ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id IN ({w.SourceVersionId}, {w.TargetVersionId})")
            .ConfigureAwait(false);
        db.ColumnDefs.AddRange(source, target);
        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var (versionId, status) in statuses)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE cfg.TemplateVersion SET Status = {status} WHERE Id = {versionId}")
                .ConfigureAwait(false);
        }

        foreach (var period in new[] { (year * 100) + 2, (year * 100) + 3 })
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(period), w.Instances[period].RowIds[0], source.Id), w.S.Doc.TableDefId,
                new CellValueData { ValueRegistryEntryId = jan.Id }));
        }

        db.PermitSegments.Add(PermitSegment.ForRow(
            w.DocumentId, w.S.Doc.TableDefId, null, w.Instances[(year * 100) + 2].RowKeys[0], source.Id, restFrom, rest.Id, w.S.UserId,
            DateTime.UtcNow));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return new L5PermitArrange(source.Id, target.Id, code, late.Id);
    }

    /// <summary>Світ із історією дозволу рядка; індекс цілей дозволу скинуто (застосунок уже стартував до підготовки).</summary>
    private async Task<(FromMonthWorld World, L5PermitArrange Permit)> L5ArrangePermitWorldAsync()
    {
        L5PermitArrange? permit = null;
        var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = async x =>
            {
                await L2GrantAsync(x, "Registry.View", "Document.Import").ConfigureAwait(false);
                permit = await L5ArrangeRowPermitHistoryAsync(x).ConfigureAwait(false);
                x.App.Services.GetRequiredService<IPermitRegistryIndex>().Invalidate();
            },
        }).ConfigureAwait(false);

        // Самоперевірка світу: сегмент переїхав на Id v2 (для ВСІХ періодів), базовий дозвіл 209902 — на колонці v1.
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var segment = await db.PermitSegments.AsNoTracking().SingleAsync(x => x.DocumentId == w.DocumentId).ConfigureAwait(false);
        Assert.Equal((w.S.TargetTableDefId, permit!.TargetColumnId), (segment.TableDefId!.Value, segment.ColumnDefId!.Value));
        return (w, permit);
    }

    internal static async Task<List<JsonElement>> L5FindingsAsync(FromMonthWorld w, int periodKey)
    {
        using var response = await w.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{w.DocumentId.ToString(CultureInfo.InvariantCulture)}/validate", UriKind.Relative),
            new { periodKey }).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"перевірка {periodKey}: {response.StatusCode}: {body} {w.App.ErrorsText}");
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("messages").EnumerateArray().Select(f => f.Clone())];
    }

    /// <remarks>
    /// Без фіксу (дефект 3): у 209902 (v1) сегменти з Id v2 не зіставлялись із колонкою v1 — історію пропущено, лютий
    /// рахувався лише за базовим JAN (частковий місяць — попередження), і знахідки <c>PERMIT-SPLIT</c> не було. Мутація: у
    /// <c>PermitCoverageIssues.RowFindingsAsync</c> групувати сегменти за <c>s.TableDefId</c>/<c>s.ColumnDefId</c> — знахідка
    /// зникає. Контроль: у 209903 (v2) історія видна й без фіксу — березень покриває REST, помилки покриття немає.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Перевірка_покриття_дозволу_у_старому_місяці_бачить_історію_рядка()
    {
        var (w, _) = await L5ArrangePermitWorldAsync().ConfigureAwait(true);
        using (w)
        {
            var rowKey = w.Instances[209902].RowKeys[0];

            var february = await L5FindingsAsync(w, 209902).ConfigureAwait(true);
            Assert.Contains(february, f => f.GetProperty("ruleCode").GetString() == "PERMIT-SPLIT"
                                           && f.GetProperty("rowKey").GetString() == rowKey);
            Assert.DoesNotContain(february, f => f.GetProperty("ruleCode").GetString() == "PERMIT-VALIDITY"
                                                 && f.GetProperty("severity").GetString() == "Error");

            var march = await L5FindingsAsync(w, 209903).ConfigureAwait(true);
            Assert.DoesNotContain(march, f => f.GetProperty("ruleCode").GetString() == "PERMIT-VALIDITY"
                                              && f.GetProperty("severity").GetString() == "Error");
        }
    }

    /// <remarks>
    /// Без фіксу (дефект 2): запис у 209902 шукав сегменти за таблицею/колонкою v1 — не бачив REST, рахував розрив від JAN
    /// (до 14.02) до LATE (з 20.02) і відмовляв <c>422 permitGap</c>; а без розриву поклав би новий сегмент на Id v1, яких
    /// читання вже не шукає. Із фіксом: попередній — REST, розриву немає, новий сегмент — на Id v2 поруч із наявним.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Запис_історії_дозволу_рядка_у_старому_місяці_бачить_наявні_сегменти_і_пише_на_id_чинної_версії()
    {
        var (w, permit) = await L5ArrangePermitWorldAsync().ConfigureAwait(true);
        using (w)
        {
            var rowKey = w.Instances[209902].RowKeys[0];
            using (var response = await w.Client.PostAsJsonAsync(
                       new Uri($"/api/v1/documents/{w.DocumentId.ToString(CultureInfo.InvariantCulture)}/permit-history/rows", UriKind.Relative),
                       new
                       {
                           tableInstanceId = w.Instances[209902].TableInstanceId,
                           rowKey,
                           columnCode = permit.ColumnCode,
                           registryEntryId = permit.LateId,
                           validFrom = "2099-02-20",
                       }).ConfigureAwait(true))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"запис 209902: {response.StatusCode}: {body} {w.App.ErrorsText}");

                // Відповідь — історія рядка: базовий дозвіл і обидва сегменти.
                Assert.Equal(3, JsonDocument.Parse(body).RootElement.GetProperty("permits").GetArrayLength());
            }

            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var segments = await db.PermitSegments.AsNoTracking()
                .Where(x => x.DocumentId == w.DocumentId)
                .OrderBy(x => x.ValidFrom)
                .Select(x => new { x.TableDefId, x.ColumnDefId, x.ValidFrom, x.RegistryEntryId })
                .ToListAsync().ConfigureAwait(true);
            Assert.Equal(2, segments.Count);
            Assert.All(segments, x => Assert.Equal((w.S.TargetTableDefId, permit.TargetColumnId), (x.TableDefId!.Value, x.ColumnDefId!.Value)));
            Assert.Equal((new DateOnly(2099, 2, 20), permit.LateId), (segments[1].ValidFrom, segments[1].RegistryEntryId));
        }
    }
}
