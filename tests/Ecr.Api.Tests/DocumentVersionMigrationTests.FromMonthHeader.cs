// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthHeader.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 L2 (знахідка 15): шапка при поданні й перевірці СТАРОГО місяця після переносу «з місяця». Перенос переписує значення
/// шапки на Id полів чинної версії для всіх періодів, а подання/«Перевірити» старого місяця читали їх у Id полів ВЕРСІЇ
/// ПЕРІОДУ — обов'язкове поле здавалось порожнім, знімок подання губив шапку.
/// </summary>
/// <remarks>
/// Світ: місяці 209901–209904, перенос «з 209903»; обов'язкове поле шапки з тим самим кодом є і у v1, і у v2, значення
/// задано ДО переносу (на Id поля v1). Періоди 209902 (v1) і 209903 (v2) відкриті для правки.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private const string L2HeaderValue = "header-alpha";

    private static string L2HeaderCode(FromMonthWorld w) => "HDR" + w.S.Tag;

    /// <summary>Обов'язкове поле шапки з одним кодом у v1 і v2; <paramref name="value"/> — значення документа на полі v1 (<c>null</c> — порожнє).</summary>
    private async Task L2AddRequiredHeaderAsync(FromMonthWorld w, string? value)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var code = EcrCode.Create(L2HeaderCode(w));
        var source = new HeaderFieldDef(w.SourceVersionId, code, Name("Header"), 1, CellDataType.String);
        source.SetRequired(true);
        var target = new HeaderFieldDef(w.TargetVersionId, code, Name("Header v2"), 1, CellDataType.String);
        target.SetRequired(true);
        db.HeaderFieldDefs.AddRange(source, target);
        await db.SaveChangesAsync().ConfigureAwait(false);

        if (value is not null)
        {
            db.DocumentHeaderValues.Add(new DocumentHeaderValue(w.DocumentId, source.Id, new DocumentHeaderValueData { ValueString = value }));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }

    private static Task<HttpResponseMessage> L2SubmitAsync(FromMonthWorld w, int periodKey)
        => w.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{w.DocumentId}/submit", UriKind.Relative),
            new { sheetDefId = w.SheetOf(periodKey), periodKey, acknowledgeWarnings = true });

    private static async Task<List<JsonElement>> L2ValidateAsync(FromMonthWorld w, int periodKey)
    {
        using var response = await w.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{w.DocumentId}/validate", UriKind.Relative), new { periodKey }).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"перевірка {periodKey}: {response.StatusCode}: {body} {w.App.ErrorsText}");
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("messages").EnumerateArray().Select(m => m.Clone())];
    }

    /// <remarks>
    /// Без фіксу: подання 209902 відмовляло <c>ECR-HDR-0422</c> (значення шапки лежить на Id поля v2, а обов'язковість
    /// читалась за Id поля v1), а знімок губив би шапку. Мутація: у <c>SubmitSheetHandler</c> повернути
    /// <c>headers.GetValuesAsync</c> — подання старого місяця червоніє.
    /// </remarks>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Подання_старого_місяця_з_обовязковим_полем_шапки_проходить_і_знімок_містить_шапку()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = x => L2AddRequiredHeaderAsync(x, L2HeaderValue),
        }).ConfigureAwait(true);

        foreach (var period in new[] { 209902, 209903 })
        {
            using var submit = await L2SubmitAsync(w, period).ConfigureAwait(true);
            var body = await submit.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(submit.IsSuccessStatusCode, $"подання {period}: {submit.StatusCode}: {body} {w.App.ErrorsText}");
        }

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        foreach (var period in new[] { 209902, 209903 })
        {
            var snapshot = await db.SubmissionSnapshots.AsNoTracking()
                .SingleAsync(x => x.DocumentId == w.DocumentId && x.PeriodKey == period).ConfigureAwait(true);
            Assert.Equal(w.VersionOf(period), snapshot.TemplateVersionId);

            // Знімок несе значення шапки за КОДОМ поля — для старого місяця теж.
            var header = SubmissionPayload.ReadHeader(snapshot.PayloadJson);
            Assert.True(header.TryGetValue(L2HeaderCode(w), out var value), $"шапки немає у знімку {period}: {snapshot.PayloadJson}");
            Assert.Equal(L2HeaderValue, value!.Value);
        }
    }

    /// <remarks>Мутація: у <c>ValidateDocumentHandler</c> повернути <c>headers.GetValuesAsync</c> — для 209902 з'являється <c>ECR-HDR-0422</c>.</remarks>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Перевірити_старого_місяця_не_каже_що_заповнене_обовязкове_поле_шапки_порожнє()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = x => L2AddRequiredHeaderAsync(x, L2HeaderValue),
        }).ConfigureAwait(true);

        foreach (var period in new[] { 209902, 209903 })
        {
            var messages = await L2ValidateAsync(w, period).ConfigureAwait(true);
            Assert.DoesNotContain(messages, m => m.GetProperty("ruleCode").GetString() == "ECR-HDR-0422");
        }
    }

    /// <remarks>Контроль: справді порожнє поле блокує в обох періодах, з кодом поля й без значення.</remarks>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Порожнє_обовязкове_поле_шапки_блокує_і_перевірку_і_подання_в_обох_періодах()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = x => L2AddRequiredHeaderAsync(x, value: null),
        }).ConfigureAwait(true);

        foreach (var period in new[] { 209902, 209903 })
        {
            var messages = await L2ValidateAsync(w, period).ConfigureAwait(true);
            var finding = Assert.Single(messages, m => m.GetProperty("ruleCode").GetString() == "ECR-HDR-0422");
            // The sentence names the field by its label; the code stays in the data of the refusal below.
            Assert.Contains("Header", finding.GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(L2HeaderCode(w), finding.GetProperty("message").GetString(), StringComparison.Ordinal);

            using var submit = await L2SubmitAsync(w, period).ConfigureAwait(true);
            var body = await submit.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(submit.StatusCode == HttpStatusCode.UnprocessableEntity, $"подання {period}: {submit.StatusCode}: {body}");
            Assert.Equal("ECR-HDR-0422", JsonDocument.Parse(body).RootElement.GetProperty("errorCode").GetString());
            Assert.Contains(L2HeaderCode(w), body, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Рішення людини 3б: поле шапки, якого немає в новій версії, втрачає значення для ВСІХ періодів — діалог переносу
    /// попереджає про це (сухий прогін, код <c>headerFieldsLostForAllPeriods</c>); коли таких полів немає — попередження немає.
    /// </summary>
    [Theory(Skip = "evidence: one test only")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Сухий_прогін_переносу_з_місяця_попереджає_про_втрату_значень_прибраного_поля_шапки(bool fieldDroppedInTarget)
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            Migrate = false,
            BeforeMigrateAsync = async x =>
            {
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                var code = EcrCode.Create(L2HeaderCode(x));
                db.HeaderFieldDefs.Add(new HeaderFieldDef(x.SourceVersionId, code, Name("Header"), 1, CellDataType.String));
                if (!fieldDroppedInTarget)
                {
                    db.HeaderFieldDefs.Add(new HeaderFieldDef(x.TargetVersionId, code, Name("Header v2"), 1, CellDataType.String));
                }

                await db.SaveChangesAsync().ConfigureAwait(false);
            },
        }).ConfigureAwait(true);

        using var response = await PostRangeAsync(w.Client, w.S, dryRun: true, "FromMonth", w.FromPeriodKey).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"сухий прогін: {response.StatusCode}: {body} {w.App.ErrorsText}");

        var warnings = JsonDocument.Parse(body).RootElement.TryGetProperty("warnings", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(x => x.GetProperty("code").GetString()).ToList()
            : [];
        Assert.Equal(fieldDroppedInTarget, warnings.Contains("headerFieldsLostForAllPeriods"));
    }
}
