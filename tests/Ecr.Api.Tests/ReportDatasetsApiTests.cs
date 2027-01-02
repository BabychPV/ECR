// tests/Ecr.Api.Tests/ReportDatasetsApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// <c>/api/v1/report-datasets</c> через справжній конвеєр і справжню базу (docs/design/report-datasets/PLAN.md, етап 1):
/// кожна дія вимагає СВОГО права; повний цикл «створити → перевірити → опублікувати → вʼюха <c>rpt.ds_*</c> віддає рядки»;
/// перегляд даних — окреме право, обовʼязковий проєкт і слід у журналі безпеки.
/// </summary>
/// <remarks>
/// Джерело — підставна стабільна вʼюха <c>rpt.v_&lt;Шаблон&gt;_S_T</c> з унікальним кодом шаблону на тест (база колекції
/// спільна). Семантику генератора (межі місяців, відбір, гонки) тримає <c>ReportDatasetViewTests</c> в Infrastructure.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "RDS")]
public sealed partial class ReportDatasetsApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Report-Dataset-2026!";

    private static readonly string[] Author = ["ReportDataset.View", "ReportDataset.Edit", "ReportDataset.Publish"];

    private static readonly Uri Root = new("/api/v1/report-datasets", UriKind.Relative);

    [Fact]
    public async Task Кожна_дія_вимагає_свого_права()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var author = await SignedInAsync(app, Author).ConfigureAwait(true);
        var created = await CreateAsync(author, s, app).ConfigureAwait(true);

        using var stranger = await SignedInAsync(app, ["Document.View"]).ConfigureAwait(true);
        using var reader = await SignedInAsync(app, ["ReportDataset.View"]).ConfigureAwait(true);
        using var editor = await SignedInAsync(app, ["ReportDataset.View", "ReportDataset.Edit"]).ConfigureAwait(true);

        // Без жодного права набору — ні переліку, ні опису, ні експорту.
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(Root).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(At(created.DatasetId, "draft")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(At(created.DatasetId, "export")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(At(created.DatasetId, "revisions")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(SourceColumns(s)).ConfigureAwait(true)).StatusCode);

        // Читач бачить, але не створює, не зберігає й не публікує.
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync(Root).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync(SourceColumns(s)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await reader.PostAsJsonAsync(Root, Spec(s, s.Code + "X")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await reader.PutAsJsonAsync(At(created.DatasetId, "draft"), new { spec = Spec(s, s.Code), rowVersion = created.RowVersion })
                .ConfigureAwait(true)).StatusCode);

        // Редактор зберігає, але не публікує; автор із трьома правами не бачить рядків.
        var publish = new { rowVersion = created.RowVersion, reason = "first" };
        Assert.Equal(HttpStatusCode.Forbidden,
            (await editor.PostAsJsonAsync(At(created.DatasetId, "draft/publish"), publish).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await author.PostAsJsonAsync(At(created.DatasetId, "draft/preview"), new { projectId = 1 }).ConfigureAwait(true)).StatusCode);

        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM cfg.ReportDatasetRevision AS r JOIN cfg.ReportDataset AS d ON d.Id = r.DatasetId WHERE d.Code = N'{s.Code}' AND r.Status <> 0").ConfigureAwait(true));
        Assert.Equal(0, await PreviewEventsAsync(s.Code).ConfigureAwait(true));
    }

    [Fact]
    public async Task Створити_перевірити_опублікувати_і_вʼюха_віддає_рядки()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Author).ConfigureAwait(true);

        var created = await CreateAsync(client, s, app).ConfigureAwait(true);

        var editor = await JsonAsync(await client.GetAsync(At(created.DatasetId, "draft")).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.True(editor.GetProperty("isDraft").GetBoolean());
        Assert.Equal($"ds_{s.Code}", editor.GetProperty("viewName").GetString());
        Assert.Equal(created.RowVersion, editor.GetProperty("rowVersion").GetString());
        Assert.Equal(2, editor.GetProperty("spec").GetProperty("columns").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, editor.GetProperty("publishedSpec").ValueKind);

        var check = await JsonAsync(
            await client.PostAsJsonAsync(At(created.DatasetId, "draft/validate"), Spec(s, s.Code)).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.True(check.GetProperty("canPublish").GetBoolean(), check.GetRawText());

        // Причина обовʼязкова.
        var noReason = await client.PostAsJsonAsync(At(created.DatasetId, "draft/publish"), new { rowVersion = created.RowVersion, reason = " " })
            .ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noReason.StatusCode);

        var published = await JsonAsync(
            await client.PostAsJsonAsync(At(created.DatasetId, "draft/publish"), new { rowVersion = created.RowVersion, reason = "first revision" })
                .ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal(1, published.GetProperty("revision").GetInt32());
        Assert.Equal("Created", published.GetProperty("viewAction").GetString());

        Assert.Equal(3, await ScalarAsync($"SELECT COUNT(*) FROM rpt.[ds_{s.Code}] WHERE Volume IS NOT NULL AND Note = N'n'").ConfigureAwait(true));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.PublicationEvent WHERE EntityType = N'ReportDatasetRevision' AND ChangeReason = N'first revision' AND ResultDiffJson LIKE N'%\"{s.Code}\"%'")
            .ConfigureAwait(true));

        // Після публікації редактор показує діючу редакцію і віддає її ж опис для порівняння з майбутньою чернеткою.
        var after = await JsonAsync(await client.GetAsync(At(created.DatasetId, "draft")).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.False(after.GetProperty("isDraft").GetBoolean());
        Assert.Equal(1, after.GetProperty("publishedRevision").GetInt32());
        Assert.Equal(2, after.GetProperty("publishedSpec").GetProperty("columns").GetArrayLength());

        var revisions = await JsonAsync(await client.GetAsync(At(created.DatasetId, "revisions")).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal(1, revisions.GetArrayLength());
        Assert.Equal("first revision", revisions[0].GetProperty("publishReason").GetString());

        var export = await client.GetAsync(At(created.DatasetId, "export")).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal($"{s.Code}.ecr-report-dataset.json", export.Content.Headers.ContentDisposition?.FileNameStar);
        using var file = JsonDocument.Parse(await export.Content.ReadAsByteArrayAsync().ConfigureAwait(true));
        Assert.Equal(s.Code, file.RootElement.GetProperty("code").GetString());
        Assert.Equal(s.Template, file.RootElement.GetProperty("sources")[0].GetProperty("templateCode").GetString());

        var listed = await JsonAsync(await client.GetAsync(new Uri($"{Root}?templateCode={s.Template}", UriKind.Relative)).ConfigureAwait(true))
            .ConfigureAwait(true);
        var item = Assert.Single(listed.EnumerateArray());
        Assert.Equal(1, item.GetProperty("publishedRevision").GetInt32());
        Assert.False(item.GetProperty("hasDraft").GetBoolean());

        // F442: a draft that says the same makes no new revision, and the answer says so.
        var same = await JsonAsync(
            await client.PutAsJsonAsync(At(created.DatasetId, "draft"), new { spec = Spec(s, s.Code), rowVersion = (string?)null })
                .ConfigureAwait(true)).ConfigureAwait(true);
        var again = await JsonAsync(
            await client.PostAsJsonAsync(At(created.DatasetId, "draft/publish"), new { rowVersion = same.GetProperty("rowVersion").GetString(), reason = "same" })
                .ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal((1, "Unchanged"), (again.GetProperty("revision").GetInt32(), again.GetProperty("viewAction").GetString()));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM aud.PublicationEvent WHERE ChangeReason = N'same' AND ResultDiffJson LIKE N'%\"{s.Code}\"%'")
            .ConfigureAwait(true));
    }

    [Fact]
    public async Task Зайнятий_код_застаріла_чернетка_і_хибний_опис_мають_свої_відповіді()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Author).ConfigureAwait(true);
        var created = await CreateAsync(client, s, app).ConfigureAwait(true);

        // Той самий код удруге.
        var again = await client.PostAsJsonAsync(Root, Spec(s, s.Code)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("ECR-RDS-0409", await again.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);

        // Збереження з поточною позначкою — нова позначка; зі старою — 409, опис лишається від першого збереження.
        var saved = await JsonAsync(
            await client.PutAsJsonAsync(At(created.DatasetId, "draft"), new { spec = Spec(s, s.Code, to: 202606), rowVersion = created.RowVersion })
                .ConfigureAwait(true)).ConfigureAwait(true);
        Assert.NotEqual(created.RowVersion, saved.GetProperty("rowVersion").GetString());

        var stale = await client.PutAsJsonAsync(At(created.DatasetId, "draft"), new { spec = Spec(s, s.Code, to: 202612), rowVersion = created.RowVersion })
            .ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var editor = await JsonAsync(await client.GetAsync(At(created.DatasetId, "draft")).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal(202606, editor.GetProperty("spec").GetProperty("sources")[0].GetProperty("toYearMonth").GetInt32());

        // Опис, що посилається на колонку, якої в джерелі немає: перевірка називає проблему, публікація — 422, вʼюхи немає.
        var broken = Spec(s, s.Code, column: "NoSuchColumn");
        var rowVersion = saved.GetProperty("rowVersion").GetString();
        var savedBroken = await JsonAsync(
            await client.PutAsJsonAsync(At(created.DatasetId, "draft"), new { spec = broken, rowVersion }).ConfigureAwait(true)).ConfigureAwait(true);
        var check = await JsonAsync(await client.PostAsJsonAsync(At(created.DatasetId, "draft/validate"), broken).ConfigureAwait(true))
            .ConfigureAwait(true);
        Assert.False(check.GetProperty("canPublish").GetBoolean());
        Assert.Contains(check.GetProperty("diagnostics").EnumerateArray(),
            d => d.GetProperty("messageKey").GetString() == "rds.check.sourceColumnMissing");

        var publish = await client.PostAsJsonAsync(
            At(created.DatasetId, "draft/publish"), new { rowVersion = savedBroken.GetProperty("rowVersion").GetString(), reason = "broken" })
            .ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, publish.StatusCode);
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM sys.views WHERE schema_id = SCHEMA_ID(N'rpt') AND name = N'ds_{s.Code}'").ConfigureAwait(true));

        // Невідомий набір.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(At(int.MaxValue, "draft")).ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    public async Task Перегляд_даних_вимагає_проєкту_і_лишає_слід_у_журналі_безпеки()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, [.. Author, "ReportDataset.PreviewData"]).ConfigureAwait(true);
        var created = await CreateAsync(client, s, app).ConfigureAwait(true);

        var noProject = await client.PostAsJsonAsync(At(created.DatasetId, "draft/preview"), new { top = 10 }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noProject.StatusCode);
        Assert.Equal(0, await PreviewEventsAsync(s.Code).ConfigureAwait(true));

        var preview = await JsonAsync(
            await client.PostAsJsonAsync(At(created.DatasetId, "draft/preview"), new { projectId = s.ProjectId, top = 2 }).ConfigureAwait(true))
            .ConfigureAwait(true);
        Assert.Equal(2, preview.GetProperty("rows").GetArrayLength());
        Assert.Contains(preview.GetProperty("columns").EnumerateArray(), c => c.GetString() == "Volume");

        var other = await JsonAsync(
            await client.PostAsJsonAsync(At(created.DatasetId, "draft/preview"), new { projectId = s.ProjectId + 1 }).ConfigureAwait(true))
            .ConfigureAwait(true);
        Assert.Equal(0, other.GetProperty("rows").GetArrayLength());

        Assert.Equal(2, await PreviewEventsAsync(s.Code).ConfigureAwait(true));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'ReportDatasetPreviewed' AND DetailsJson LIKE N'%\"{s.Code}\"%' AND DetailsJson LIKE N'%\"rows\":2%'")
            .ConfigureAwait(true));
    }

    /// <summary>
    /// Файл обміну: експорт набору, створення з цього файла під іншим кодом, експорт удруге — описи збігаються поле в
    /// поле (усі види мапінгу, межі, перелік версій, відбір рядків, підписи, примітки). Імпорт — той самий POST.
    /// </summary>
    [Fact]
    public async Task Експорт_і_створення_з_файла_не_гублять_жодного_поля()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Author).ConfigureAwait(true);

        var rich = new
        {
            schema = 1,
            code = s.Code,
            name = new Dictionary<string, string> { ["en"] = "Water", ["ru"] = "Вода", ["kz"] = "Су" },
            description = new Dictionary<string, string> { ["en"] = "Intake by month" },
            consumer = "SSRS: Water intake",
            columns = new object[]
            {
                new { code = "Volume", kind = 1, name = new Dictionary<string, string> { ["en"] = "Volume", ["ru"] = "Объём" }, note = "m3" },
                new { code = "Note", kind = 0 },
                new { code = "Origin", kind = 0 },
                new { code = "Period", kind = 4 },
                new { code = "Spare", kind = 2 },
            },
            sources = new object[]
            {
                new
                {
                    label = "old",
                    templateCode = s.Template,
                    sheetCode = "S",
                    tableCode = "T",
                    shape = 0,
                    toYearMonth = 202606,
                    templateVersions = new[] { "1", "2" },
                    rowFilter = new object[] { new { column = "Note", op = "notEmpty" }, new { column = "_RowKey", op = "in", values = new[] { "r", "q" } } },
                    map = new Dictionary<string, object>
                    {
                        ["Volume"] = new { kind = 0, column = "Vol" },
                        ["Note"] = new { kind = 3, columns = new[] { "Note", "_RowKey" } },
                        ["Origin"] = new { kind = 1, value = "o'ld \"quoted\"" },
                        ["Period"] = new { kind = 4, service = "periodKey" },
                        ["Spare"] = new { kind = 2 },
                    },
                },
                new
                {
                    label = "new",
                    templateCode = s.Template,
                    sheetCode = "S",
                    tableCode = "T",
                    shape = 0,
                    fromYearMonth = 202607,
                    succeeds = 1,
                    map = new Dictionary<string, object>
                    {
                        ["Volume"] = new { kind = 0, column = "Vol" },
                        ["Note"] = new { kind = 0, column = "Note" },
                        ["Origin"] = new { kind = 1, value = "new" },
                        ["Period"] = new { kind = 4, service = "periodKey" },
                    },
                },
            },
        };

        var created = await JsonAsync(await client.PostAsJsonAsync(Root, rich).ConfigureAwait(true)).ConfigureAwait(true);
        var first = await client.GetByteArrayAsync(At(created.GetProperty("datasetId").GetInt32(), "export")).ConfigureAwait(true);

        // Файл як є, лише код інший (набір із цим кодом уже є).
        var text = System.Text.Encoding.UTF8.GetString(first);
        Assert.Contains($"\"{s.Code}\"", text, StringComparison.Ordinal);
        var copyCode = s.Code + "Copy";
        using var body = new StringContent(
            text.Replace($"\"{s.Code}\"", $"\"{copyCode}\"", StringComparison.Ordinal), System.Text.Encoding.UTF8, "application/json");
        var copy = await JsonAsync(await client.PostAsync(Root, body).ConfigureAwait(true)).ConfigureAwait(true);
        var second = await client.GetByteArrayAsync(At(copy.GetProperty("datasetId").GetInt32(), "export")).ConfigureAwait(true);

        Assert.Equal(
            text.Replace($"\"{s.Code}\"", "\"X\"", StringComparison.Ordinal),
            System.Text.Encoding.UTF8.GetString(second).Replace($"\"{copyCode}\"", "\"X\"", StringComparison.Ordinal));

        // І саме те, що просили: поля першого файла — з опису вище.
        using var file = JsonDocument.Parse(first);
        var root = file.RootElement;
        Assert.Equal("Су", root.GetProperty("name").GetProperty("kz").GetString());
        Assert.Equal("Intake by month", root.GetProperty("description").GetProperty("en").GetString());
        Assert.Equal("m3", root.GetProperty("columns")[0].GetProperty("note").GetString());
        var old = root.GetProperty("sources")[0];
        Assert.Equal(202606, old.GetProperty("toYearMonth").GetInt32());
        Assert.Equal(2, old.GetProperty("templateVersions").GetArrayLength());
        Assert.Equal("in", old.GetProperty("rowFilter")[1].GetProperty("op").GetString());
        Assert.Equal("o'ld \"quoted\"", old.GetProperty("map").GetProperty("Origin").GetProperty("value").GetString());
        Assert.Equal(2, old.GetProperty("map").GetProperty("Note").GetProperty("columns").GetArrayLength());
        Assert.Equal(1, root.GetProperty("sources")[1].GetProperty("succeeds").GetInt32());

        // У файлі немає ідентифікаторів бази.
        Assert.DoesNotContain("\"id\"", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rowVersion", text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Автомапінг через API: той самий код — Exact, без кандидата — None; без права — 403; джерела немає — порожньо.</summary>
    [Fact]
    public async Task Автомапінг_пропонує_колонки_джерела_з_позначкою_впевненості()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, ["ReportDataset.View"]).ConfigureAwait(true);
        using var stranger = await SignedInAsync(app, ["Document.View"]).ConfigureAwait(true);
        var uri = new Uri($"{Root}/source-columns/automap", UriKind.Relative);
        object Request(string table) => new
        {
            columns = new object[]
            {
                new { code = "note", kind = 0 },          // той самий код в іншому регістрі
                new { code = "Volume", kind = 1 },        // у джерелі Vol — надто коротка для схожості
                new { code = "Notes", kind = 0 },         // схожа на Note, але Note вже взято точним збігом
                new { code = "_RowKey", kind = 0 },       // службову колонку не пропонує
            },
            templateCode = s.Template,
            sheetCode = "S",
            tableCode = table,
            shape = 0,
        };

        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostAsJsonAsync(uri, Request("T")).ConfigureAwait(true)).StatusCode);

        var answer = await client.PostAsJsonAsync(uri, Request("T")).ConfigureAwait(true);
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{answer.StatusCode}: {app.ErrorsText}");
        var found = await JsonAsync(answer).ConfigureAwait(true);
        Assert.True(found.GetProperty("sourceExists").GetBoolean());
        Assert.Equal(
            ["note|Note|Exact", "Volume||None", "Notes||None", "_RowKey||None"],
            found.GetProperty("proposals").EnumerateArray()
                .Select(p => $"{p.GetProperty("columnCode").GetString()}|{p.GetProperty("sourceColumn").GetString()}|{p.GetProperty("confidence").GetString()}")
                .ToList());

        var missing = await JsonAsync(await client.PostAsJsonAsync(uri, Request("Gone")).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.False(missing.GetProperty("sourceExists").GetBoolean());
        Assert.All(missing.GetProperty("proposals").EnumerateArray(), p => Assert.Equal("None", p.GetProperty("confidence").GetString()));
    }

    /// <summary>Покриття через API: без права — 403; набір поверх таблиці, якої немає в шаблонах, — попередження.</summary>
    [Fact]
    public async Task Покриття_називає_набір_чия_таблиця_не_з_шаблону()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, ["ReportDataset.View", "ReportDataset.Edit", "ReportDataset.Publish"]).ConfigureAwait(true);
        using var stranger = await SignedInAsync(app, ["Document.View"]).ConfigureAwait(true);
        var created = await CreateAsync(client, s, app).ConfigureAwait(true);
        var published = await client.PostAsJsonAsync(
            At(created.DatasetId, "draft/publish"), new { rowVersion = created.RowVersion, reason = "first revision" }).ConfigureAwait(true);
        Assert.True(published.StatusCode == HttpStatusCode.OK, $"{published.StatusCode}: {app.ErrorsText}");
        var uri = new Uri($"{Root}/coverage?datasetId={created.DatasetId}", UriKind.Relative);

        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(uri).ConfigureAwait(true)).StatusCode);

        var answer = await client.GetAsync(uri).ConfigureAwait(true);
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{answer.StatusCode}: {app.ErrorsText}");
        var item = Assert.Single((await JsonAsync(answer).ConfigureAwait(true)).EnumerateArray());
        Assert.Equal(created.DatasetId, item.GetProperty("datasetId").GetInt32());
        Assert.Equal(s.Code, item.GetProperty("datasetCode").GetString());
        Assert.Equal("rds.coverage.tableUnknown", item.GetProperty("messageKey").GetString());
        Assert.Equal("Warning", item.GetProperty("level").GetString());
        Assert.Equal(1, item.GetProperty("sourceOrdinal").GetInt32());

        // Рядки поза межею: набір без межі — порожньо; чужому — 403; набору немає — 404.
        var outOfRange = await client.GetAsync(At(created.DatasetId, "out-of-range-rows")).ConfigureAwait(true);
        Assert.True(outOfRange.StatusCode == HttpStatusCode.OK, $"{outOfRange.StatusCode}: {app.ErrorsText}");
        Assert.Empty((await JsonAsync(outOfRange).ConfigureAwait(true)).EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(At(created.DatasetId, "out-of-range-rows")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(At(2147483000, "out-of-range-rows")).ConfigureAwait(true)).StatusCode);

        // Нічна перевірка ще не йшла: відповідь є, але «ще не перевірявся».
        var nightly = await client.GetAsync(At(created.DatasetId, "range-check")).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, nightly.StatusCode);
        Assert.Contains("\"checkedAt\":null", await nightly.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(At(created.DatasetId, "range-check")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(At(2147483000, "range-check")).ConfigureAwait(true)).StatusCode);

        // Наслідки публікації версії шаблону: право публікації шаблону, а не права на набори.
        using var publisher = await SignedInAsync(app, ["Template.Publish"]).ConfigureAwait(true);
        var impact = new Uri($"{Root}/template-version-impact/2147483000", UriKind.Relative);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(impact).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await publisher.GetAsync(uri).ConfigureAwait(true)).StatusCode);
        var impactAnswer = await publisher.GetAsync(impact).ConfigureAwait(true);
        Assert.True(impactAnswer.StatusCode == HttpStatusCode.OK, $"{impactAnswer.StatusCode}: {app.ErrorsText}");
        Assert.Empty((await JsonAsync(impactAnswer).ConfigureAwait(true)).EnumerateArray());

        // Версії-кандидата немає — немає й наборів, яких вона стосується.
        var none = await client.GetAsync(new Uri($"{Root}/coverage?templateVersionId=2147483000", UriKind.Relative)).ConfigureAwait(true);
        Assert.Empty((await JsonAsync(none).ConfigureAwait(true)).EnumerateArray());
    }

    /// <summary>
    /// Приєднання крізь API: колонки вʼюхи приєднання, перевірка опису (вʼюхи реєстру вона не лишає), кратність під
    /// правом редагування, і опублікована вʼюха, що читає реєстр через шапку документа.
    /// </summary>
    [Fact]
    public async Task Приєднання_реєстру_через_шапку_документа_перевіряється_лічиться_і_потрапляє_у_вʼюху()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        var registry = "RDSR" + s.Template[4..];
        await ExecuteAsync(
            $"INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'{registry}', N'{L10n}');" +
            $"DECLARE @r int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'{registry}');" +
            $"INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal) VALUES (@r, N'Title', N'{L10n}', 0, 1);" +
            $"INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, IsActive, IsDeleted, Ordinal, CreatedAt, CreatedByUserId) " +
            $"VALUES (@r, N'SITE1', N'{L10n}', 1, 0, 0, SYSUTCDATETIME(), 0);" +
            "INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueString) " +
            "SELECT e.Id, f.Id, N'North' FROM dic.RegistryEntry AS e JOIN cfg.RegistryFieldDef AS f ON f.RegistryDefId = e.RegistryDefId " +
            "WHERE e.RegistryDefId = @r;").ConfigureAwait(true);
        var site = await ScalarAsync(
            $"SELECT e.Id FROM dic.RegistryEntry AS e JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId WHERE d.Code = N'{registry}'").ConfigureAwait(true);
        // Підставна вʼюха шапки документа шаблону: документ 10 (той самий, що в рядках джерела) стоїть на сайті реєстру.
        await ExecuteAsync(
            $"CREATE VIEW rpt.[hdr_{s.Template}] AS SELECT CAST(10 AS bigint) AS _DocumentId, CAST({site} AS int) AS Site, " +
            "CAST(N'Op' AS nvarchar(1000)) AS Operator;").ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, [.. Author, "Registry.View"]).ConfigureAwait(true);
        using var reader = await SignedInAsync(app, ["ReportDataset.View", "Registry.View"]).ConfigureAwait(true);
        using var narrow = await SignedInAsync(app, ["ReportDataset.View"]).ConfigureAwait(true);
        using var stranger = await SignedInAsync(app, ["Document.View"]).ConfigureAwait(true);
        var created = await CreateAsync(client, s, app).ConfigureAwait(true);

        object joined = new
        {
            schema = 1,
            code = s.Code,
            name = new Dictionary<string, string> { ["en"] = "Water" },
            columns = new object[]
            {
                new { code = "Volume", kind = 1 }, new { code = "Note", kind = 0 }, new { code = "SiteTitle", kind = 0 },
                new { code = "Operator", kind = 0 },
            },
            sources = new object[]
            {
                new
                {
                    templateCode = s.Template,
                    sheetCode = "S",
                    tableCode = "T",
                    shape = 0,
                    joins = new object[]
                    {
                        new
                        {
                            alias = "site",
                            kind = "Registry",
                            target = new { registry },
                            keys = new object[] { new { source = "Site", target = "_EntryId", from = "header" } },
                        },
                    },
                    map = new Dictionary<string, object>
                    {
                        ["Volume"] = new { kind = 0, column = "Vol" },
                        ["Note"] = new { kind = 0, column = "Note" },
                        ["SiteTitle"] = new { kind = 0, column = "Title", join = "site" },
                        ["Operator"] = new { kind = 0, column = "Operator", join = "header" },
                    },
                },
            },
        };

        // F421: a check describes a registry without a view and leaves none; the view comes with the publication.
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM sys.views WHERE name = N'reg_{registry}'").ConfigureAwait(true));
        var check = await JsonAsync(await client.PostAsJsonAsync(At(created.DatasetId, "draft/validate"), joined).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.True(check.GetProperty("canPublish").GetBoolean(), check.GetRawText());
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM sys.views WHERE name = N'reg_{registry}'").ConfigureAwait(true));

        // Колонки приєднання: реєстр, шапка документа; неповна ціль — 422; без права — 403.
        var columns = await JsonAsync(
            await reader.GetAsync(new Uri($"{Root}/join-columns?kind=Registry&code={registry}", UriKind.Relative)).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal($"reg_{registry}", columns.GetProperty("viewName").GetString());
        Assert.True(columns.GetProperty("exists").GetBoolean());
        Assert.Contains(columns.GetProperty("columns").EnumerateArray(), c => c.GetProperty("name").GetString() == "Title");
        // Without the right to the registry: the answer of one that does not exist.
        var closed = await narrow.GetStringAsync(new Uri($"{Root}/join-columns?kind=Registry&code={registry}", UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(await narrow.GetStringAsync(new Uri($"{Root}/join-columns?kind=Registry&code=NO_SUCH", UriKind.Relative)).ConfigureAwait(true), closed);
        Assert.DoesNotContain(registry, closed, StringComparison.Ordinal);
        var header = await JsonAsync(
            await reader.GetAsync(new Uri($"{Root}/join-columns?code={s.Template}", UriKind.Relative)).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal($"hdr_{s.Template}", header.GetProperty("viewName").GetString());
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            (await reader.GetAsync(new Uri($"{Root}/join-columns?kind=PermitTable&code=AIR", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await stranger.GetAsync(new Uri($"{Root}/join-columns?kind=Registry&code={registry}", UriKind.Relative)).ConfigureAwait(true)).StatusCode);

        // Кратність — на збереженій чернетці: до збереження приєднання в ній немає.
        var probe = new { sourceOrdinal = 1, alias = "site" };
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            (await client.PostAsJsonAsync(At(created.DatasetId, "draft/check-join"), probe).ConfigureAwait(true)).StatusCode);
        var saved = await JsonAsync(
            await client.PutAsJsonAsync(At(created.DatasetId, "draft"), new { spec = joined, rowVersion = created.RowVersion }).ConfigureAwait(true))
            .ConfigureAwait(true);
        var cardinality = await JsonAsync(
            await client.PostAsJsonAsync(At(created.DatasetId, "draft/check-join"), probe).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal(
            (3, 0, 0),
            (cardinality.GetProperty("sourceRows").GetInt32(), cardinality.GetProperty("unmatched").GetInt32(),
             cardinality.GetProperty("duplicated").GetInt32()));
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await reader.PostAsJsonAsync(At(created.DatasetId, "draft/check-join"), probe).ConfigureAwait(true)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync(At(2147483000, "draft/check-join"), probe).ConfigureAwait(true)).StatusCode);

        // Редактор отримує опис із приєднанням назад; опублікована вʼюха читає реєстр і шапку.
        var editor = await JsonAsync(await client.GetAsync(At(created.DatasetId, "draft")).ConfigureAwait(true)).ConfigureAwait(true);
        var source = editor.GetProperty("spec").GetProperty("sources")[0];
        Assert.Equal("Registry", source.GetProperty("joins")[0].GetProperty("kind").GetString());
        Assert.Equal("site", source.GetProperty("map").GetProperty("SiteTitle").GetProperty("join").GetString());

        var published = await JsonAsync(
            await client.PostAsJsonAsync(
                At(created.DatasetId, "draft/publish"), new { rowVersion = saved.GetProperty("rowVersion").GetString(), reason = "joins" })
                .ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal("Created", published.GetProperty("viewAction").GetString());
        Assert.Equal(
            3, await ScalarAsync($"SELECT COUNT(*) FROM rpt.[ds_{s.Code}] WHERE SiteTitle = N'North' AND Operator = N'Op'").ConfigureAwait(true));
    }

    // ─────────────────────── видалення й архів (картка rds-dataset-delete-archive) ───────────────────────

    [Fact]
    public async Task Чернетку_що_ніколи_не_публікувалась_видаляють_цілком_і_лише_з_правом_редагування()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var author = await SignedInAsync(app, Author).ConfigureAwait(true);
        using var reader = await SignedInAsync(app, ["ReportDataset.View"]).ConfigureAwait(true);
        using var stranger = await SignedInAsync(app, ["Document.View"]).ConfigureAwait(true);
        var created = await CreateAsync(author, s, app).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Forbidden, (await reader.DeleteAsync(Item(created.DatasetId)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.DeleteAsync(Item(created.DatasetId)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.ReportDataset WHERE Code = N'{s.Code}'").ConfigureAwait(true));

        var deleted = await author.DeleteAsync(Item(created.DatasetId)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        // Нічого не лишилось: ні набору, ні редакцій, колонок, джерел, мапінгу. Код вільний — набір створюється знову.
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM cfg.ReportDataset WHERE Code = N'{s.Code}'").ConfigureAwait(true));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM cfg.ReportDatasetRevision WHERE DatasetId = {created.DatasetId}").ConfigureAwait(true));
        Assert.Equal(0, await ScalarAsync(
            $"SELECT COUNT(*) FROM cfg.ReportDatasetMap AS m JOIN cfg.ReportDatasetSource AS so ON so.Id = m.SourceId WHERE so.TemplateCode = N'{s.Template}'")
            .ConfigureAwait(true));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.PublicationEvent WHERE EntityType = N'ReportDataset' AND EntityId = {created.DatasetId} AND ResultDiffJson LIKE N'%\"delete\"%'")
            .ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.NotFound, (await author.DeleteAsync(Item(created.DatasetId)).ConfigureAwait(true)).StatusCode);
        await CreateAsync(author, s, app).ConfigureAwait(true);
    }

    [Fact]
    public async Task Опублікований_набір_не_видаляється_а_архівується_вʼюха_зникає_редакції_й_журнал_лишаються()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var author = await SignedInAsync(app, Author).ConfigureAwait(true);
        using var editor = await SignedInAsync(app, ["ReportDataset.View", "ReportDataset.Edit"]).ConfigureAwait(true);
        using var reader = await SignedInAsync(app, ["ReportDataset.View"]).ConfigureAwait(true);
        var created = await CreateAsync(author, s, app).ConfigureAwait(true);
        await JsonAsync(await author.PostAsJsonAsync(At(created.DatasetId, "draft/publish"), new { rowVersion = created.RowVersion, reason = "first" })
            .ConfigureAwait(true)).ConfigureAwait(true);
        var viewExists = $"SELECT COUNT(*) FROM sys.views WHERE name = N'ds_{s.Code}' AND schema_id = SCHEMA_ID(N'rpt')";
        Assert.Equal(1, await ScalarAsync(viewExists).ConfigureAwait(true));

        // Видалення опублікованого — 409, нічого не змінено.
        var refused = await author.DeleteAsync(Item(created.DatasetId)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("err.ECR-RDS-0409.published", await refused.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync(viewExists).ConfigureAwait(true));

        // Архів: потрібне право редагування й причина.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await reader.PostAsJsonAsync(At(created.DatasetId, "archive"), new { reason = "obsolete" }).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await editor.PostAsJsonAsync(At(created.DatasetId, "archive"), new { reason = " " }).ConfigureAwait(true)).StatusCode);
        Assert.Equal(1, await ScalarAsync(viewExists).ConfigureAwait(true));

        var archived = await JsonAsync(
            await editor.PostAsJsonAsync(At(created.DatasetId, "archive"), new { reason = "obsolete" }).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal($"ds_{s.Code}", archived.GetProperty("viewName").GetString());
        Assert.Equal(0, await ScalarAsync(viewExists).ConfigureAwait(true));
        Assert.Equal(0, await ScalarAsync($"SELECT CAST(IsActive AS int) FROM cfg.ReportDataset WHERE Id = {created.DatasetId}").ConfigureAwait(true));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM cfg.ReportDatasetRevision WHERE DatasetId = {created.DatasetId} AND Status = 1").ConfigureAwait(true));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.PublicationEvent WHERE EntityType = N'ReportDataset' AND EntityId = {created.DatasetId} AND ChangeReason = N'obsolete' AND ResultDiffJson LIKE N'%\"archive\"%'")
            .ConfigureAwait(true));

        // Перелік: за замовчуванням архівних немає, з прапорцем — є й позначені виведеними з ужитку.
        var shown = await JsonAsync(await reader.GetAsync(new Uri($"{Root}?templateCode={s.Template}", UriKind.Relative)).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal(0, shown.GetArrayLength());
        var all = await JsonAsync(await reader.GetAsync(new Uri($"{Root}?templateCode={s.Template}&includeArchived=true", UriKind.Relative)).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.False(Assert.Single(all.EnumerateArray()).GetProperty("isActive").GetBoolean());

        // Архівний набір не редагують, не публікують і вдруге не архівують; генератор його вʼюху не відновлює.
        var save = await editor.PutAsJsonAsync(At(created.DatasetId, "draft"), new { spec = Spec(s, s.Code, to: 202606), rowVersion = (string?)null }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, save.StatusCode);
        Assert.Contains("err.ECR-RDS-0409.archived", await save.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);
        await ExecuteAsync("EXEC rpt.usp_GenerateDatasetViews;").ConfigureAwait(true);
        Assert.Equal(0, await ScalarAsync(viewExists).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.Conflict, (await author.PostAsJsonAsync(Root, Spec(s, s.Code)).ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    public async Task Архів_із_залежним_обєктом_бази_відмовляє_409_зі_списком_і_нічого_не_змінює()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var author = await SignedInAsync(app, Author).ConfigureAwait(true);
        var created = await CreateAsync(author, s, app).ConfigureAwait(true);
        await JsonAsync(await author.PostAsJsonAsync(At(created.DatasetId, "draft/publish"), new { rowVersion = created.RowVersion, reason = "first" })
            .ConfigureAwait(true)).ConfigureAwait(true);

        var dependant = $"dbo.Dep_{s.Code}";
        var viewExists = $"SELECT COUNT(*) FROM sys.views WHERE name = N'ds_{s.Code}' AND schema_id = SCHEMA_ID(N'rpt')";
        await ExecuteAsync($"CREATE VIEW {dependant} AS SELECT Volume FROM rpt.[ds_{s.Code}];").ConfigureAwait(true);
        try
        {
            var blocked = await author.PostAsJsonAsync(At(created.DatasetId, "archive"), new { reason = "obsolete" }).ConfigureAwait(true);
            var text = await blocked.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
            Assert.Contains("ECR-RDS-0409", text, StringComparison.Ordinal);
            Assert.Contains("err.ECR-RDS-0409.inUse", text, StringComparison.Ordinal);
            Assert.Contains($"Dep_{s.Code}", text, StringComparison.Ordinal);

            // Нічого не змінено: вʼюха на місці, набір діє, у журналі немає запису про архів.
            Assert.Equal(1, await ScalarAsync(viewExists).ConfigureAwait(true));
            Assert.Equal(1, await ScalarAsync($"SELECT CAST(IsActive AS int) FROM cfg.ReportDataset WHERE Id = {created.DatasetId}").ConfigureAwait(true));
            Assert.Equal(0, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.PublicationEvent WHERE EntityType = N'ReportDataset' AND EntityId = {created.DatasetId}").ConfigureAwait(true));
        }
        finally
        {
            await ExecuteAsync($"DROP VIEW {dependant};").ConfigureAwait(true);
        }

        // Залежного немає — архів проходить.
        await JsonAsync(await author.PostAsJsonAsync(At(created.DatasetId, "archive"), new { reason = "obsolete" }).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.Equal(0, await ScalarAsync(viewExists).ConfigureAwait(true));
    }

    [Fact]
    public async Task Архів_ніколи_не_опублікованого_набору_відмовляє_а_відсутній_набір_дає_404()
    {
        var s = await SeedAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var author = await SignedInAsync(app, Author).ConfigureAwait(true);
        var created = await CreateAsync(author, s, app).ConfigureAwait(true);

        var never = await author.PostAsJsonAsync(At(created.DatasetId, "archive"), new { reason = "x" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, never.StatusCode);
        Assert.Contains("err.ECR-RDS-0409.neverPublished", await never.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await author.PostAsJsonAsync(At(2147483000, "archive"), new { reason = "x" }).ConfigureAwait(true)).StatusCode);
    }

    private static Uri Item(int id) => new($"{Root}/{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}", UriKind.Relative);

    private const string L10n = """{"en":"x"}""";

    // ─────────────────────────────── підготовка ───────────────────────────────

    private sealed record Seeded(string Template, string Code, int ProjectId);

    private sealed record Created(int DatasetId, string RowVersion);

    private static Uri At(int id, string tail)
        => new($"{Root}/{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}/{tail}", UriKind.Relative);

    private static Uri SourceColumns(Seeded s)
        => new($"{Root}/source-columns?templateCode={s.Template}&sheetCode=S&tableCode=T&shape=0", UriKind.Relative);

    /// <summary>Опис набору: дві колонки, одне широке джерело — підставна вʼюха тесту.</summary>
    private static object Spec(Seeded s, string code, int? to = null, string column = "Vol") => new
    {
        schema = 1,
        code,
        name = new Dictionary<string, string> { ["en"] = "Water" },
        consumer = "SSRS",
        columns = new object[]
        {
            new { code = "Volume", kind = 1, name = new Dictionary<string, string> { ["en"] = "Volume" } },
            new { code = "Note", kind = 0 },
        },
        sources = new object[]
        {
            new
            {
                label = "all",
                templateCode = s.Template,
                sheetCode = "S",
                tableCode = "T",
                shape = 0,
                toYearMonth = to,
                map = new Dictionary<string, object>
                {
                    ["Volume"] = new { kind = 0, column },
                    ["Note"] = new { kind = 0, column = "Note" },
                },
            },
        },
    };

    /// <summary>Підставна стабільна вʼюха таблиці: три періоди одного проєкту.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var tag = $"{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        var template = $"RDSA{tag}";
        const int Project = 1;
        await ExecuteAsync(
            $"""
            CREATE VIEW rpt.[v_{template}_S_T] AS
            SELECT {Project} AS _ProjectId, CAST(N'P1' AS nvarchar(64)) AS _ProjectCode, CAST(10 AS bigint) AS _DocumentId, CAST(N'D' AS nvarchar(200)) AS _DocumentKey,
                   v.pk AS _PeriodKey, CAST(2 AS tinyint) AS _Status, CAST(v.pk AS bigint) AS _RowId, CAST(N'r' AS nvarchar(100)) AS _RowKey, 1 AS _RowOrdinal,
                   CAST(N'1' AS nvarchar(20)) AS _TemplateVersion,
                   CAST(v.pk AS decimal(34,16)) AS Vol, CAST(N'n' AS nvarchar(1000)) AS Note,
                   CAST(0 AS smallint) AS _SheetCopyOrdinal, CAST(N's' AS nvarchar(4000)) AS _SheetDisplayName, CAST(0 AS bit) AS _IsArchived,
                   CAST(0 AS tinyint) AS _WorkflowMode, CAST(0 AS tinyint) AS _RecalculatedAfterSubmission
              FROM (VALUES (202605), (202606), (202607)) AS v(pk);
            """).ConfigureAwait(false);
        return new Seeded(template, $"Api{tag}", Project);
    }

    private static async Task<Created> CreateAsync(HttpClient client, Seeded s, EcrApiFactory app)
    {
        var response = await client.PostAsJsonAsync(Root, Spec(s, s.Code)).ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {app.ErrorsText}");
        var json = await JsonAsync(response).ConfigureAwait(false);
        return new Created(json.GetProperty("datasetId").GetInt32(), json.GetProperty("rowVersion").GetString()!);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private Task<int> PreviewEventsAsync(string code)
        => ScalarAsync($"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'ReportDatasetPreviewed' AND DetailsJson LIKE N'%\"{code}\"%'");

    private async Task<int> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, IReadOnlyList<string> permissions)
    {
        var name = $"rds_{Guid.NewGuid():N}"[..20];

        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var role = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Report dataset test" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName = name, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return client;
    }
}
