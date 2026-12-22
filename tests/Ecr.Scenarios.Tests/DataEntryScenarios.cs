using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Scenarios.Tests;

/// <summary>§6.4 директиви — введення даних і права: S-13..S-20.</summary>
/// <remarks>
/// ⛔ Усі вісім спираються на реальну таблицю документа
/// (<c>TableInstanceId</c>), а таблиця існує лише в опублікованій версії
/// шаблону з реальними <c>TableDef</c>/<c>ColumnDef</c>/<c>RowDef</c>. Шляху
/// створити їх через API немає (S-04..S-09), і публікація версії без жодного
/// аркуша відмовляє (S-09). Кожен сценарій тут усе одно виконує РЕАЛЬНИЙ
/// ланцюжок викликів, який довів би факт, якби структура існувала, — і падає
/// на конкретному, поіменованому кроці, а не мовчки.
/// </remarks>
[Collection("SqlServer")]
public sealed class DataEntryScenarios(SqlServerFixture sql)
{
    /// <remarks>
    /// ⛔ Сценарій переписаний із «доказу межі» на доказ РЕАЛЬНОЇ поведінки
    /// (директива №09 `W8` п.2): `W5` дав шлях завести `RowDef` через API, а
    /// `W8` — те, чого бракувало далі. Бракувало двох речей одразу, і кожна
    /// сама по собі робила фіксовану таблицю непридатною:
    /// <list type="number">
    /// <item>`doc.TableRow` за описами `cfg.RowDef` не будував НІХТО —
    /// екземпляр таблиці створювався порожнім назавжди;</item>
    /// <item>зріз збирав перелік рядків із КОМІРОК, тому рядок без жодного
    /// значення в ньому не існував — навіть якби його створили.</item>
    /// </list>
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-13")]
    public async Task Fixed_таблиця_віддає_свої_рядки_без_POST_rows()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S13",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        var doc = await ArrangeRealDocumentAsync(app, admin, "S13");
        admin = doc.Admin;

        var tables = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables?periodKey={doc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);

        var tableArray = await tables.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(
            tableArray.GetArrayLength() > 0,
            $"документ {doc.DocumentId} проєкту {doc.ProjectId} не має жодної таблиці: {app.ErrorsText}");

        // ⚠ Таблиця саме `Fixed`: рядків у неї оператор не додає.
        var table = tableArray[0];
        Assert.False(table.GetProperty("allowsDynamicRows").GetBoolean());

        var tableInstanceId = table.GetProperty("tableInstanceId").GetInt64();
        var slice = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables/{tableInstanceId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, slice.StatusCode);

        var sliceBody = await slice.Content.ReadFromJsonAsync<JsonElement>();
        var rows = sliceBody.GetProperty("rows").EnumerateArray().ToList();

        // ⛔ Доказ сценарію: рядки прийшли БЕЗ жодного `POST …/rows` і
        // без жодного записаного значення — тобто саме з `RowDef`.
        Assert.Equal(doc.RowKeys.Count, rows.Count);
        foreach (var rowKey in doc.RowKeys)
        {
            Assert.Contains(rows, r => r.GetProperty("rowKey").GetString() == rowKey);
        }

        // ⚠ І з підписами: фіксований рядок упізнають за назвою, а не за
        // ключем. Тут стояло `Label: null` на кожному рядку — поле контракту
        // існувало й не несло нічого.
        Assert.All(rows, r => Assert.False(
            string.IsNullOrWhiteSpace(r.GetProperty("label").GetString()),
            "рядок фіксованої таблиці прийшов без підпису з RowDef."));
    }

    /// <summary>
    /// Q-148: <c>PATCH /cells</c> і <c>POST /rows</c> дають ОДНАКОВУ відповідь
    /// на той самий намір — «додати рядок у Fixed».
    /// </summary>
    /// <remarks>
    /// ⛔ Виміряно живим прогоном до фікса: `PATCH` із вигаданим ключем
    /// (`baseVersion: null`) на цій самій таблиці віддавав `200`, а
    /// `POST …/rows` на ту саму таблицю законно відхиляв `409`. Два шляхи
    /// запису відповідали протилежне на те саме питання.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-13")]
    public async Task Fixed_таблиця_відхиляє_вигаданий_ключ_рядка_через_PATCH()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S13b",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        var doc = await ArrangeRealDocumentAsync(app, admin, "S13b");
        admin = doc.Admin;

        var tables = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables?periodKey={doc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableInstanceId = (await tables.Content.ReadFromJsonAsync<JsonElement>())[0]
            .GetProperty("tableInstanceId").GetInt64();

        var patch = await admin.Client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId,
                periodKey = doc.PeriodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = "DYN-vigadanyi", baseVersion = (string?)null,
                        cells = new object[] { new { columnCode = doc.ColumnCode, value = 1m } },
                    },
                },
            });

        Assert.Equal(HttpStatusCode.Conflict, patch.StatusCode);
        var body = await patch.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ECR-ROW-0409", body.GetProperty("errorCode").GetString());
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-14")]
    public async Task Оператор_додає_рядок_у_динамічну_таблицю()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S14",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        var doc = await ArrangeRealDocumentAsync(app, admin, "S14", rowMode: "Dynamic");
        admin = doc.Admin;

        var tables = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables?periodKey={doc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableArray = await tables.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(
            tableArray.EnumerateArray().Any(t => t.GetProperty("allowsDynamicRows").GetBoolean()),
            $"документ {doc.DocumentId} проєкту {doc.ProjectId} не має жодної динамічної таблиці.");

        var tableInstanceId = tableArray.EnumerateArray()
            .First(t => t.GetProperty("allowsDynamicRows").GetBoolean())
            .GetProperty("tableInstanceId").GetInt64();

        var createRow = await admin.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId, rowKey = (string?)null });

        Assert.True(createRow.StatusCode == HttpStatusCode.Created, $"{createRow.StatusCode}: {app.ErrorsText}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-15")]
    public async Task Значення_читається_назад_числом_не_текстом()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S15",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        var doc = await ArrangeRealDocumentAsync(app, admin, "S15");
        admin = doc.Admin;
        var documentId = doc.DocumentId;
        var periodKey = doc.PeriodKey;

        var tables = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{documentId}/tables?periodKey={periodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableArray = await tables.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(tableArray.GetArrayLength() > 0, $"документ {documentId} не має жодної таблиці — нема куди писати число.");
        var tableInstanceId = tableArray[0].GetProperty("tableInstanceId").GetInt64();

        var slice = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{documentId}/tables/{tableInstanceId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, slice.StatusCode);
        var sliceBody = await slice.Content.ReadFromJsonAsync<JsonElement>();
        var columns = sliceBody.GetProperty("columns");
        Assert.True(columns.GetArrayLength() > 0, $"таблиця {tableInstanceId} не має жодної колонки — нема куди писати число.");
        var numericColumn = columns.EnumerateArray()
            .FirstOrDefault(c => string.Equals(c.GetProperty("dataType").GetString(), "Decimal", StringComparison.Ordinal));
        Assert.True(numericColumn.ValueKind != JsonValueKind.Undefined, $"таблиця {tableInstanceId} не має числової колонки.");
        var columnCode = numericColumn.GetProperty("code").GetString()!;

        var rows = sliceBody.GetProperty("rows");
        Assert.True(rows.GetArrayLength() > 0, $"таблиця {tableInstanceId} не має жодного рядка — нема куди писати число.");
        var rowKey = rows[0].GetProperty("rowKey").GetString()!;
        var baseVersion = rows[0].GetProperty("rowVersion").GetString();

        var patch = await admin.Client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{documentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId,
                periodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey,
                        baseVersion,
                        cells = new object[] { new { columnCode, value = 42.5m } },
                    },
                },
            });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        var reread = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{documentId}/tables/{tableInstanceId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, reread.StatusCode);
        var rereadBody = await reread.Content.ReadFromJsonAsync<JsonElement>();
        var writtenRow = rereadBody.GetProperty("rows").EnumerateArray().First(r => r.GetProperty("rowKey").GetString() == rowKey);
        var cellValue = writtenRow.GetProperty("cells").GetProperty(columnCode);

        // ⚠ Доказ сценарію мусив змінитися разом із контрактом: `decimal` їде
        // РЯДКОМ (`D-30`), тож «число проти тексту» більше не видно за типом
        // JSON. Видно за ФОРМОЮ: числова колонка повертає значення з
        // масштабом СВОЄЇ колонки (`decimal(34,16)`), а комірка, що лягла б у
        // `ValueString`, повернулася б тим самим текстом, який надіслав
        // клієнт, — «42.5».
        Assert.Equal(JsonValueKind.String, cellValue.ValueKind);
        Assert.Equal(42.5m, JsonNumber.AsDecimal(cellValue));
        Assert.NotEqual("42.5", cellValue.GetString());
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-16")]
    public async Task Закритий_період_блокує_запис_навіть_власнику_Manage()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S16",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        // ⛔ Реальна структура ЗАВОДИТЬСЯ до проєкту: адреса таблиці має
        // існувати, інакше «закритий період блокує запис» невідрізниме від
        // «адреси не існує» (`NotFound` замість `Forbidden`). Таблиця —
        // `Dynamic`: `POST …/rows` на `Fixed` відмовляє `ECR-ROW-0409` ЩЕ ДО
        // перевірки прав (`CreateRowHandler`, крок 1) — і замаскувала б
        // справжній доказ сценарію, підмінивши його перевіркою режиму.
        var structure = await BuildTemplateStructureAsync(admin.Client, "S16", "Dynamic", null, app);

        // Рік у далекому минулому — усі 12 місячних періодів давно за межею
        // HardClose (45 днів), тому PeriodStateJob неминуче переведе їх у
        // Closed, і не треба чекати на реальний годинник.
        var projectId = await CreateOldProjectAsync(admin.Client, "S16", structure.VersionId);
        // ⚠ Грант Manage вже видано самим створенням проєкту: Activate
        // вимагає його на конкретний projectId, а не лише глобальне
        // Project.Manage.
        admin = await ProjectAndPeriodScenarios.ActivateProjectAsync(admin, projectId);

        var closedPeriodKey = await AwaitPeriodStateAsync(admin.Client, projectId, "Closed", TimeSpan.FromSeconds(20));
        Assert.True(closedPeriodKey.HasValue, $"жоден період проєкту {projectId} (рік 2019) не перейшов у Closed за 20 с.");

        var createDoc = await admin.Client.PostAsJsonAsync(
            new Uri("/api/v1/documents", UriKind.Relative),
            new { projectId, templateVersionId = structure.VersionId, sheetDefIds = new[] { structure.SheetDefId } });
        Assert.Equal(HttpStatusCode.Created, createDoc.StatusCode);
        var documentId = (await createDoc.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documentId").GetInt64();

        // Читання не залежить від стану періоду (`CanReadDocumentAsync`) —
        // адресу таблиці можна взяти й у закритому періоді.
        var tables = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{documentId}/tables?periodKey={closedPeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableArray = await tables.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(tableArray.GetArrayLength() > 0, $"документ {documentId} не має жодної таблиці.");
        var tableInstanceId = tableArray[0].GetProperty("tableInstanceId").GetInt64();

        // ⛔ Доказ сценарію: запис у ЗАКРИТИЙ період відхиляється — і на
        // PATCH, і на створенні рядка, — навіть під роллю з рівнем Manage.
        var patch = await admin.Client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{documentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId,
                periodKey = closedPeriodKey!.Value,
                origin = "UserEdit",
                rows = new[]
                {
                    new { rowKey = "R1", baseVersion = (string?)null, cells = new object[] { new { columnCode = "A", value = 1m } } },
                },
            });
        Assert.True(patch.StatusCode == HttpStatusCode.Forbidden, $"{patch.StatusCode}: {app.ErrorsText}");

        var createRow = await admin.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{documentId}/rows", UriKind.Relative),
            new { tableInstanceId, rowKey = (string?)null });
        Assert.True(createRow.StatusCode == HttpStatusCode.Forbidden, $"{createRow.StatusCode}: {app.ErrorsText}");
    }

    /// <remarks>
    /// ⛔ Директива `DIR-007` (`Q-161`): попередня версія стукала у
    /// <c>/documents/1/rows</c> — адресу, яка НЕ належить щойно збудованому
    /// проєкту. <c>403</c> приходив і тоді, і на справній системі, і на
    /// зламаній: прибери крок архівації — і відповідь лишалася б тією самою,
    /// бо документ №1 просто чужий. Тепер адреса РЕАЛЬНА (той-таки проєкт), а
    /// причина відмови перевіряється явно: без цього <c>PeriodClosed</c>
    /// (період уже закритий на момент запису — `S-16`) видав би той самий
    /// <c>403</c>, і мутаційний доказ нижче саме це й ловить.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-17")]
    public async Task Заархівований_проєкт_блокує_новий_рядок()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S17a", ["Project.Manage", "Document.View", "Document.ViewAll", "Document.Create", "Template.Edit", "Template.Publish"]);
        // ✎ P-1201-LIMITS: у режимі власника архівує лише той, хто бачить документи всіх власників (Document.ViewAll).

        var structure = await BuildTemplateStructureAsync(admin.Client, "S17a", "Dynamic", null, app);
        var projectId = await CreateOldProjectAsync(admin.Client, "S17a", structure.VersionId);
        // ⚠ Грант Manage вже видано самим створенням проєкту: Activate
        // вимагає його на конкретний projectId, а не лише глобальне
        // Project.Manage.
        admin = await ProjectAndPeriodScenarios.ActivateProjectAsync(admin, projectId);

        var closedPeriodKey = await AwaitPeriodStateAsync(admin.Client, projectId, "Closed", TimeSpan.FromSeconds(20));
        Assert.True(closedPeriodKey.HasValue, $"жоден період проєкту {projectId} не закрився — архівацію (яка вимагає всіх закритих) перевірити нема на чому.");

        var createDoc = await admin.Client.PostAsJsonAsync(
            new Uri("/api/v1/documents", UriKind.Relative),
            new { projectId, templateVersionId = structure.VersionId, sheetDefIds = new[] { structure.SheetDefId } });
        Assert.True(createDoc.StatusCode == HttpStatusCode.Created, $"{createDoc.StatusCode}: {app.ErrorsText}");
        var documentId = (await createDoc.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documentId").GetInt64();

        // Читання адреси не залежить від стану періоду чи проєкту — беремо
        // tableInstanceId ДО архівації, як і S-16 бере його в закритому періоді.
        var tables = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{documentId}/tables?periodKey={closedPeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableArray = await tables.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(tableArray.GetArrayLength() > 0, $"документ {documentId} не має жодної таблиці: {app.ErrorsText}");
        var tableInstanceId = tableArray[0].GetProperty("tableInstanceId").GetInt64();

        var archive = await admin.Client.PostAsync(
            new Uri($"/api/v1/projects/{projectId}/archive", UriKind.Relative), content: null);
        Assert.Equal(HttpStatusCode.NoContent, archive.StatusCode);

        var createRow = await admin.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{documentId}/rows", UriKind.Relative),
            new { tableInstanceId, rowKey = (string?)null });

        // ⛔ Доказ сценарію: РЕАЛЬНА адреса (документ і таблиця саме цього
        // проєкту) і причина відмови, названа явно — не лише статус. Період
        // тут теж закритий (`S-16` доводить, що цього досить для 403 самого
        // по собі), тому саме `reason` відрізняє «заархівовано» від «просто
        // закритий період».
        Assert.Equal(HttpStatusCode.Forbidden, createRow.StatusCode);
        var body = await createRow.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ProjectArchived", body.GetProperty("reason").GetString());
    }

    /// <remarks>
    /// ⛔ Директива `DIR-007` (`Q-161`): попередня версія давала забороненому
    /// користувачеві РІВНО ОДИН грант — <c>isDeny</c> на проєкт, у якому він
    /// однаково не мав жодного позитивного дозволу. Приберіть той грант — і
    /// <c>403</c> лишався б тим самим, бо «немає гранта взагалі» і «є явна
    /// заборона» невідрізнимі, коли позитивного гранта нема ніде. Тепер
    /// заборона й дозвіл дані РАЗОМ, точно за прикладом із
    /// <c>EditRules.Effective</c>: «Deny на проєкті перекриває Manage на
    /// аркуші» — тут перекривається Manage на ТАБЛИЦІ.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-17")]
    public async Task IsDeny_грант_блокує_новий_рядок()
    {
        using var app = new EcrApiFactory(sql);
        var owner = await Provisioning.AdministratorAsync(
            app, "S17bOwner",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        var doc = await ArrangeRealDocumentAsync(app, owner, "S17b", rowMode: "Dynamic");
        owner = doc.Admin;

        var tables = await owner.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables?periodKey={doc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableInstanceId = (await tables.Content.ReadFromJsonAsync<JsonElement>())[0]
            .GetProperty("tableInstanceId").GetInt64();

        var denied = await Provisioning.AdministratorAsync(app, "S17bDeny", ["Document.View", "Document.Create"]);

        // ⛔ Обидва гранти ОДНИМ PUT (`GrantManyAsync`): набір грантів ролі
        // замінюється цілком, і другий окремий виклик стер би перший.
        await Provisioning.GrantManyAsync(
            app, denied.RoleId,
            ("Table", doc.TableDefId, "Manage", false),
            ("Project", doc.ProjectId, "Manage", true));
        denied = await Provisioning.ReauthenticateAsync(app, denied);

        var createRow = await denied.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId, rowKey = (string?)null });

        // ⛔ Доказ сценарію: заборона на проєкт перекриває Manage на таблиці.
        //
        // ✎ V-02: відповідь — `404 ECR-DOC-0404`, а не `403 NoGrant`. Заборона
        // на проєкт робить документ НЕВИДИМИМ (`GET /documents/{id}` теж 404),
        // і `CreateRowHandler` тепер перевіряє видимість першою — до того
        // відмова про таблицю (`ECR-ROW-0409`, `NoGrant`) розповідала про
        // документ, якого цей користувач не бачить. Без `IsDeny` (грант
        // Manage на таблиці) рядок створився б — дискримінатор той самий.
        Assert.Equal(HttpStatusCode.NotFound, createRow.StatusCode);
        var body = await createRow.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ECR-DOC-0404", body.GetProperty("errorCode").GetString());
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-17")]
    public async Task Симуляція_блокує_новий_рядок()
    {
        using var app = new EcrApiFactory(sql);

        // ⛔ Реальна адреса, а не `documentId=1`/`tableInstanceId=1`: числові
        // ідентифікатори не гарантовано вільні — інший сценарій, що виконався
        // раніше в тій самій спільній базі (`SqlServerFixture`), міг уже
        // зайняти їх. Тоді відповідь означала б «такого документа не існує»
        // (`404`), а не «симуляція блокує запис» — і саме це сталося, щойно
        // порядок сценаріїв змінився.
        var builder = await Provisioning.AdministratorAsync(
            app, "S17cBuild",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);
        var doc = await ArrangeRealDocumentAsync(app, builder, "S17c", rowMode: "Dynamic");

        var admin = await Provisioning.AdministratorAsync(
            app, "S17c", ["Security.Simulate", "Document.View", "Document.Create"]);
        var subject = await Provisioning.AdministratorAsync(app, "S17cSubject", ["Document.View", "Document.Create"]);

        var start = await admin.Client.PostAsJsonAsync(
            new Uri("/api/v1/security/simulation", UriKind.Relative),
            new { subjectUserId = subject.UserId, reason = "S-17: перевірка read-only симуляції" });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        var tables = await doc.Admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables?periodKey={doc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableInstanceId = (await tables.Content.ReadFromJsonAsync<JsonElement>())[0]
            .GetProperty("tableInstanceId").GetInt64();

        // ⛔ Доказ сценарію: симуляція блокує запис ПЕРШОЮ (`EditRules.CanEdit`),
        // незалежно від грантів адміністратора на цей конкретний проєкт —
        // саме тому `admin` тут не потребує жодного гранта на `doc.ProjectId`.
        var createRow = await admin.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId, rowKey = (string?)null });

        Assert.True(createRow.StatusCode == HttpStatusCode.Forbidden, $"{createRow.StatusCode}: {app.ErrorsText}");

        // ✎ V-06: до виправлення цей `403` приходив як `NoGrant` — адміністратор
        // без гранта на проєкт, — а не від симуляції, яка профілю запиту
        // взагалі не торкалася. Тепер відмова саме симуляції, до обробника.
        var body = await createRow.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ECR-SIM-0403", body.GetProperty("errorCode").GetString());
    }

    /// <remarks>
    /// ⛔ Сценарій переписаний із «замiру відсутньої структури» (`S-04`,
    /// давно закритий `W5`) на доказ РЕАЛЬНОЇ поведінки: подання аркуша
    /// заморожує його на подальші правки (`D-67`) — новий рядок у ВЖЕ
    /// ПОДАНІЙ таблиці має відхилятися, а не мовчки прийматися.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-17")]
    public async Task Подання_аркуша_блокує_новий_рядок()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S17d",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        var doc = await ArrangeRealDocumentAsync(app, admin, "S17d", rowMode: "Dynamic");
        admin = doc.Admin;

        var submit = await admin.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/submit", UriKind.Relative),
            new { sheetDefId = doc.SheetDefId, periodKey = doc.PeriodKey });
        Assert.True(submit.StatusCode == HttpStatusCode.NoContent, $"{submit.StatusCode}: {app.ErrorsText}");

        var tables = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables?periodKey={doc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableInstanceId = (await tables.Content.ReadFromJsonAsync<JsonElement>())[0]
            .GetProperty("tableInstanceId").GetInt64();

        // ⛔ Доказ сценарію: аркуш ПОДАНО, і новий рядок у його таблиці —
        // заборонений, хоч таблиця й динамічна і до подання приймала б рядок
        // без питань (`EditRules.CanEdit`: `DocumentStatus.Submitted`).
        var createRow = await admin.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId, rowKey = (string?)null });
        Assert.True(createRow.StatusCode == HttpStatusCode.Forbidden, $"{createRow.StatusCode}: {app.ErrorsText}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-18")]
    public async Task Чужий_TableInstanceId_у_маршруті_документа()
    {
        using var app = new EcrApiFactory(sql);
        var first = await Provisioning.AdministratorAsync(
            app, "S18a",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);
        var second = await Provisioning.AdministratorAsync(
            app, "S18b",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        var firstDoc = await ArrangeRealDocumentAsync(app, first, "S18a");
        first = firstDoc.Admin;
        var secondDoc = await ArrangeRealDocumentAsync(app, second, "S18b");
        second = secondDoc.Admin;

        var secondTables = await second.Client.GetAsync(
            new Uri($"/api/v1/documents/{secondDoc.DocumentId}/tables?periodKey={secondDoc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, secondTables.StatusCode);
        var secondTableArray = await secondTables.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(secondTableArray.GetArrayLength() > 0, $"документ {secondDoc.DocumentId} не має жодної таблиці — нема чужого TableInstanceId для проби.");
        var foreignTableInstanceId = secondTableArray[0].GetProperty("tableInstanceId").GetInt64();

        // Чужий TableInstanceId у маршруті СВОГО документа — має бути 4xx,
        // а не запис у чужу таблицю.
        var patch = await first.Client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{firstDoc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = foreignTableInstanceId,
                periodKey = firstDoc.PeriodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new { rowKey = firstDoc.RowKeys[0], baseVersion = (string?)null, cells = new object[] { new { columnCode = "A", value = 1m } } },
                },
            });

        Assert.True((int)patch.StatusCode is >= 400 and < 500, $"чужий TableInstanceId мав дати 4xx, а дав {patch.StatusCode}: {app.ErrorsText}");
    }

    /// <remarks>
    /// ⛔ Q-171 (аудит фази 2, авторизація). `GetSlice` перевіряв право на
    /// СВІЙ `documentId` з маршруту і читав `tableInstanceId` без звірки з
    /// ним — на відміну від `Patch`/`CreateRow`, які цю звірку роблять.
    /// Реальний наслідок: чужий `tableInstanceId` у своєму документі
    /// віддавав СПРАВЖНІ значення чужих комірок, а не лише дозволяв запис
    /// (як у сценарії вище).
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-18")]
    public async Task Чужий_TableInstanceId_у_маршруті_документа_на_читанні()
    {
        using var app = new EcrApiFactory(sql);
        var first = await Provisioning.AdministratorAsync(
            app, "S18cFirst",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);
        var second = await Provisioning.AdministratorAsync(
            app, "S18cSecond",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        var firstDoc = await ArrangeRealDocumentAsync(app, first, "S18cFirst");
        first = firstDoc.Admin;
        var secondDoc = await ArrangeRealDocumentAsync(app, second, "S18cSecond");
        second = secondDoc.Admin;

        // Пишемо справжнє число у чужий документ, щоб мати що витягти.
        var secondTables = await second.Client.GetAsync(
            new Uri($"/api/v1/documents/{secondDoc.DocumentId}/tables?periodKey={secondDoc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, secondTables.StatusCode);
        var secondTableArray = await secondTables.Content.ReadFromJsonAsync<JsonElement>();
        var foreignTableInstanceId = secondTableArray[0].GetProperty("tableInstanceId").GetInt64();

        await PatchAsync(app, second, secondDoc, foreignTableInstanceId, 777m);

        // ⛔ Доказ сценарію: чужий tableInstanceId у СВОЄМУ документі має
        // дати 4xx, а не тіло з реальним числом 777.
        var slice = await first.Client.GetAsync(
            new Uri($"/api/v1/documents/{firstDoc.DocumentId}/tables/{foreignTableInstanceId}", UriKind.Relative));

        Assert.True(
            (int)slice.StatusCode is >= 400 and < 500,
            $"чужий TableInstanceId на читанні мав дати 4xx, а дав {slice.StatusCode}: {await slice.Content.ReadAsStringAsync()}");
    }

    /// <remarks>
    /// ⛔ Q-172 (аудит фази 2, авторизація). `GetDocumentTablesHandler`
    /// перевіряв лише загальне право `Document.View`, без гранта на
    /// конкретний `documentId` — а сам ще й МАТЕРІАЛІЗУЄ екземпляри таблиць
    /// (запис на шляху читання). Разом із `Q-171` це давало повний
    /// ланцюжок: перелічити чужі `tableInstanceId` цим маршрутом, тоді
    /// прочитати їх через `GetSlice`.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-18")]
    public async Task Чужий_документ_у_переліку_таблиць_не_читається()
    {
        using var app = new EcrApiFactory(sql);
        var owner = await Provisioning.AdministratorAsync(
            app, "S18dOwner",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);
        var stranger = await Provisioning.AdministratorAsync(
            app, "S18dStranger", ["Document.View"]);

        var ownerDoc = await ArrangeRealDocumentAsync(app, owner, "S18dOwner");
        owner = ownerDoc.Admin;

        // ⛔ Доказ сценарію: `stranger` має загальне `Document.View`, але
        // жодного гранта на проєкт `owner` — перелік таблиць чужого
        // документа має дати 4xx, а не список tableInstanceId.
        var tables = await stranger.Client.GetAsync(
            new Uri($"/api/v1/documents/{ownerDoc.DocumentId}/tables?periodKey={ownerDoc.PeriodKey}", UriKind.Relative));

        Assert.True(
            (int)tables.StatusCode is >= 400 and < 500,
            $"перелік таблиць чужого документа мав дати 4xx, а дав {tables.StatusCode}: {await tables.Content.ReadAsStringAsync()}");
    }

    /// <remarks>
    /// ⛔ Q-176 (аудит фази 2, авторизація). `CreateDocumentHandler`
    /// перевіряв лише загальне право `Document.Create`, без гранта на
    /// `projectId` із тіла запиту. Наслідок: будь-хто з цим правом (виданим
    /// під власний проєкт) міг завести документ-привид у чужому проєкті.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-18")]
    public async Task Документ_не_заводиться_у_чужому_проєкті()
    {
        using var app = new EcrApiFactory(sql);
        var owner = await Provisioning.AdministratorAsync(
            app, "S18eOwner", ["Project.Manage", "Document.View", "Document.Create", "Template.Edit"]);
        var stranger = await Provisioning.AdministratorAsync(app, "S18eStranger", ["Document.Create"]);

        (owner, var ownerProjectId, _, _) = await ArrangeDocumentAsync(app, owner, "S18eOwner");
        var versionId = await StructureScenarios.CreateEmptyDraftVersionAsync(owner.Client, "S18eOwnerV2");

        // ⛔ Доказ сценарію: `stranger` має право заводити документи взагалі,
        // але жодного гранта на проєкт `owner` — створення документа в
        // чужому проєкті має дати 4xx, а не новий documentId.
        var createDoc = await stranger.Client.PostAsJsonAsync(
            new Uri("/api/v1/documents", UriKind.Relative),
            new { projectId = ownerProjectId, templateVersionId = versionId, sheetDefIds = Array.Empty<int>() });

        Assert.True(
            (int)createDoc.StatusCode is >= 400 and < 500,
            $"створення документа в чужому проєкті мало дати 4xx, а дав {createDoc.StatusCode}: {await createDoc.Content.ReadAsStringAsync()}");
    }

    /// <remarks>
    /// ⛔ Сценарій довів дефект, глибший за той, який називала директива.
    /// Повідомлень не було не тому, що правил не було звідки взяти, — правило
    /// заводилося ще з `W5.4`. <c>MetadataCache</c> не вантажив
    /// <c>cfg.ValidationRule</c> ВЗАГАЛІ: <c>ValidateDocumentHandler</c> читає
    /// рівно <c>table.ValidationRules</c> цього знімка, тож
    /// <c>POST …/validate</c> відповідав «зауважень немає» на будь-яких даних
    /// при будь-яких заведених правилах. Другий шар — рівень рядка виконувався
    /// одним проходом і ставив <c>rowKey: null</c> завжди: список повідомляв,
    /// ЩО не так, і не повідомляв, ДЕ.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-19")]
    public async Task Валідація_віддає_повідомлення_а_не_лише_кількість()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S19",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        // Правило рівня рядка: значення колонки `A` не більше за 100.
        var doc = await ArrangeRealDocumentAsync(app, admin, "S19", "[A] <= 100");
        admin = doc.Admin;

        var tables = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables?periodKey={doc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableInstanceId = (await tables.Content.ReadFromJsonAsync<JsonElement>())[0]
            .GetProperty("tableInstanceId").GetInt64();

        // Число, яке правило порушує.
        var recalculationJobId = await PatchAsync(app, admin, doc, tableInstanceId, 101m);

        // ⛔ S-19 flake (CI 50678542788, «Expected 3, Actual 2»): while the PATCH's own formula/recalculation job is live,
        // `POST …/validate` adds the transient gate `ownRecalculationPending`, and `GET …/validation` recounts that gate live
        // (`SheetMonthState.Reconcile`, live b39 A) — after the job it is gone. Both answers are right for their moment; the
        // comparison below is only meaningful for one state, so wait for the condition (the job and any recalculation of the
        // document are over), not for time. Cause test: `ValidateDocumentSubmitParityTests.S19_…`.
        await AwaitDocumentCalculationSettledAsync(admin.Client, doc.DocumentId, doc.PeriodKey, recalculationJobId);

        var validate = await admin.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/validate", UriKind.Relative),
            new { periodKey = doc.PeriodKey });
        Assert.Equal(HttpStatusCode.OK, validate.StatusCode);

        var messages = (await validate.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("messages").EnumerateArray().ToList();

        // ⛔ Доказ сценарію: непорожній список ІЗ адресою рядка, а не число.
        Assert.NotEmpty(messages);
        var violation = messages.Find(m => m.GetProperty("severity").GetString() == "Error");
        Assert.True(violation.ValueKind != JsonValueKind.Undefined, $"жодного Error серед повідомлень: {app.ErrorsText}");
        Assert.Equal(doc.RowKeys[0], violation.GetProperty("rowKey").GetString());

        // ⛔ І другий бік того самого: результат ЧИТАЄТЬСЯ окремим `GET`, тобто
        // переживає перезавантаження сторінки. Доти підсумок зберігався і не
        // мав жодного читача (`IValidationResultStore.GetLatestAsync`), а
        // перелік зауважень жив рівно до оновлення вкладки.
        var read = await admin.Client.GetAsync(new Uri(
            $"/api/v1/documents/{doc.DocumentId}/validation?periodKey={doc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        var stored = (await read.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("messages").EnumerateArray().ToList();
        Assert.True(
            messages.Count == stored.Count,
            $"POST: {JsonSerializer.Serialize(messages)}\nGET: {JsonSerializer.Serialize(stored)}");
        Assert.Contains(stored, m => m.GetProperty("rowKey").GetString() == doc.RowKeys[0]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-19")]
    public async Task Непроведена_перевірка_каже_це_полем_а_не_порожнім_переліком()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S19b",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);

        var doc = await ArrangeRealDocumentAsync(app, admin, "S19b");
        admin = doc.Admin;

        var read = await admin.Client.GetAsync(new Uri(
            $"/api/v1/documents/{doc.DocumentId}/validation?periodKey={doc.PeriodKey}", UriKind.Relative));

        // ⚠ «Зауважень немає» і «ще не перевіряли» — різні відповіді. Показати
        // першу замість другої означає повідомити неправду про готовність
        // документа рівно тоді, коли на неї спираються, подаючи звітність.
        //
        // ✎ `X-32`: цей поділ тепер несе поле `validated`, а не код `404` —
        // «ще не перевіряли» є звичайним станом нового документа, і `404` на
        // кожне його відкриття був червоним шумом у консолі браузера.
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        var body = await read.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("validated").GetBoolean());
        Assert.Empty(body.GetProperty("messages").EnumerateArray());

        // ⛔ І дзеркало: після перевірки те саме поле — `true`. Без нього тест
        // лишався б зеленим на полі, що завжди `false`.
        var validate = await admin.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/validate", UriKind.Relative),
            new { periodKey = doc.PeriodKey });
        Assert.Equal(HttpStatusCode.OK, validate.StatusCode);

        var after = await (await admin.Client.GetAsync(new Uri(
                $"/api/v1/documents/{doc.DocumentId}/validation?periodKey={doc.PeriodKey}", UriKind.Relative)))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(after.GetProperty("validated").GetBoolean());
    }

    /// <remarks>
    /// ⛔ Сценарій довго не міг дійти до головного: без реальної таблиці
    /// (`S-04`…`S-09`) не було що змінювати. Тепер він змінює комірку ДВІЧІ —
    /// і саме друга правка доводить те, заради чого журнал ведуть: «було 7,
    /// стало 9». Перша правка старого значення не має чесно (комірки не
    /// існувало, `ФВ-3.8`), і саме тому одного запису тут замало.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-20")]
    public async Task Аудит_записує_старе_нове_значення_і_RowKey()
    {
        using var app = new EcrApiFactory(sql);
        var admin = await Provisioning.AdministratorAsync(
            app, "S20",
            [
                "Project.Manage", "Document.View", "Document.Create", "Template.Edit",
                "Template.Publish", "Security.ViewAudit",
            ]);

        var doc = await ArrangeRealDocumentAsync(app, admin, "S20");
        admin = doc.Admin;

        var tables = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables?periodKey={doc.PeriodKey}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, tables.StatusCode);
        var tableArray = await tables.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(tableArray.GetArrayLength() > 0, $"документ {doc.DocumentId} не має жодної таблиці: {app.ErrorsText}");
        var tableInstanceId = tableArray[0].GetProperty("tableInstanceId").GetInt64();

        var from = DateTime.UtcNow.AddMinutes(-1);

        // Перша правка: комірки ще не існувало — «було» лишається порожнім.
        await PatchAsync(app, admin, doc, tableInstanceId, 7m);

        // Друга: саме вона має лягти в журнал як «було 7, стало 9».
        await PatchAsync(app, admin, doc, tableInstanceId, 9m);

        var to = DateTime.UtcNow.AddMinutes(1);
        var audit = await admin.Client.GetAsync(new Uri(
            $"/api/v1/audit/cells?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}&documentId={doc.DocumentId}&limit=50",
            UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, audit.StatusCode);

        var items = (await audit.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("items").EnumerateArray().ToList();
        Assert.True(items.Count >= 2, $"журнал аудиту не має двох записів для документа {doc.DocumentId}: {app.ErrorsText}");

        // ⛔ Доказ сценарію: запис із НОВИМ значенням 9 несе і адресу рядка, і
        // старе значення. Обидва поля писалися константами (`RowKey`
        // порожнім рядком, `OldValue` — `null`), тож журнал відповідав «стало
        // 9» і не міг сказати ні де, ні що було до того.
        var second = items.Find(i => i.GetProperty("newValue").GetString() == "9");
        Assert.True(second.ValueKind != JsonValueKind.Undefined, "у журналі немає запису про другу правку.");
        Assert.Equal(doc.RowKeys[0], second.GetProperty("rowKey").GetString());

        // ⚠ Порівняння ЧИСЛОМ, а не рядком: «нове» приходить із запиту
        // (`9`), а «старе» — з бази, де воно лежить із масштабом колонки
        // (`7.0000000000`). Це реальна поведінка, і підганяти під неї
        // очікування рядком означало б зафіксувати спосіб форматування
        // замість факту.
        Assert.Equal(
            7m,
            decimal.Parse(
                second.GetProperty("oldValue").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <remarks>
    /// ⛔ Q-177 (аудит фази 2, авторизація). `GetCellChangesHandler`
    /// перевіряв лише загальне право `Security.ViewAudit`, без гранта на
    /// проєкт документа, коли `documentId` заданий явно. Наслідок: будь-хто
    /// з цим правом читав старі/нові значення комірок чужого документа.
    /// Загальний випадок (без `documentId`, по всіх проєктах) лишається
    /// окремим відкритим питанням — чи `Security.ViewAudit` навмисно
    /// комплаєнс-право поза межами проєктів.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-20")]
    public async Task Чужий_журнал_аудиту_за_documentId_не_читається()
    {
        using var app = new EcrApiFactory(sql);
        var owner = await Provisioning.AdministratorAsync(
            app, "S20bOwner",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);
        var stranger = await Provisioning.AdministratorAsync(app, "S20bStranger", ["Security.ViewAudit"]);

        var doc = await ArrangeRealDocumentAsync(app, owner, "S20bOwner");
        owner = doc.Admin;

        var from = DateTime.UtcNow.AddMinutes(-1);
        var to = DateTime.UtcNow.AddMinutes(1);

        // ⛔ Доказ сценарію: `stranger` має `Security.ViewAudit`, але жодного
        // гранта на проєкт `owner` — запит із конкретним `documentId` чужого
        // проєкту має дати 4xx, а не журнал (навіть порожній 200 приховав би
        // різницю між «немає доступу» і «немає записів»).
        var audit = await stranger.Client.GetAsync(new Uri(
            $"/api/v1/audit/cells?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}&documentId={doc.DocumentId}&limit=50",
            UriKind.Relative));

        Assert.True(
            (int)audit.StatusCode is >= 400 and < 500,
            $"журнал аудиту чужого документа мав дати 4xx, а дав {audit.StatusCode}: {await audit.Content.ReadAsStringAsync()}");
    }

    /// <summary>
    /// Без <c>documentId</c> — <c>Security.ViewAudit</c> навмисно наскрізне.
    /// </summary>
    /// <remarks>
    /// ⛔ Q-177 (залишок) — рішення людини: `Security.ViewAudit` — це
    /// централізоване/комплаєнс-право поза межами проєктів, а не «бачить
    /// лише свої проєкти». Той самий `stranger`, що вище отримує `4xx` на
    /// КОНКРЕТНИЙ чужий документ, тут — без `documentId`, тобто по всій
    /// системі — має отримати `200`: це не діра, а призначення права.
    /// Якби колись хтось «полагодив» це фільтром за грантом, цей тест
    /// упав би першим і назвав би причину зміни.
    /// </remarks>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Scenario", "S-20")]
    public async Task Журнал_аудиту_без_documentId_наскрізний_за_призначенням()
    {
        using var app = new EcrApiFactory(sql);
        var owner = await Provisioning.AdministratorAsync(
            app, "S20cOwner",
            ["Project.Manage", "Document.View", "Document.Create", "Template.Edit", "Template.Publish"]);
        var stranger = await Provisioning.AdministratorAsync(app, "S20cStranger", ["Security.ViewAudit"]);

        var doc = await ArrangeRealDocumentAsync(app, owner, "S20cOwner");
        owner = doc.Admin;

        var from = DateTime.UtcNow.AddMinutes(-1);
        var to = DateTime.UtcNow.AddMinutes(1);

        // `stranger` не має ЖОДНОГО гранта на жоден проєкт — лише
        // `Security.ViewAudit`. Запит БЕЗ `documentId` мусить пройти.
        var audit = await stranger.Client.GetAsync(new Uri(
            $"/api/v1/audit/cells?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}&limit=50",
            UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, audit.StatusCode);
    }

    /// <summary>Пише число в першу комірку першого рядка, звіряючи версію.</summary>
    /// <returns>The formula/recalculation job the PATCH queued (<c>recalculationJobId</c>); <c>null</c> — none.</returns>
    private static async Task<string?> PatchAsync(
        EcrApiFactory app, Provisioning.Administrator admin, RealDocument doc,
        long tableInstanceId, decimal value)
    {
        var slice = await admin.Client.GetAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/tables/{tableInstanceId}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, slice.StatusCode);

        var row = (await slice.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("rows").EnumerateArray()
            .First(r => r.GetProperty("rowKey").GetString() == doc.RowKeys[0]);

        var patch = await admin.Client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId,
                periodKey = doc.PeriodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = doc.RowKeys[0],
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        cells = new object[] { new { columnCode = doc.ColumnCode, value } },
                    },
                },
            });

        Assert.True(patch.StatusCode == HttpStatusCode.OK, $"{patch.StatusCode}: {app.ErrorsText}");
        var body = await patch.Content.ReadFromJsonAsync<JsonElement>();
        return body.TryGetProperty("recalculationJobId", out var job) && job.ValueKind == JsonValueKind.String
            ? job.GetString()
            : null;
    }

    /// <summary>
    /// Waits for a condition, not for time: the given job (if any) is no longer <c>Queued</c>/<c>Running</c>, and the
    /// document has no live recalculation (<c>GET …/calc-status</c> → <c>activeJobs</c> empty).
    /// </summary>
    private static async Task AwaitDocumentCalculationSettledAsync(
        HttpClient client, long documentId, int periodKey, string? jobId)
    {
        var timeout = TimeSpan.FromSeconds(60);
        if (jobId is not null)
        {
            var job = await ScenarioHelpers.AwaitJobAsync(client, jobId, timeout);
            var state = job.ValueKind == JsonValueKind.Object && job.TryGetProperty("state", out var s) ? s.GetString() : null;
            Assert.True(state is not ("Queued" or "Running"), $"job {jobId} still {state} after {timeout}");
        }

        var deadline = DateTime.UtcNow + timeout;
        var address = new Uri($"/api/v1/documents/{documentId}/calc-status?periodKey={periodKey}", UriKind.Relative);
        while (true)
        {
            var status = await client.GetAsync(address);
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
            var active = (await status.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("activeJobs").GetArrayLength();
            if (active == 0)
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, $"document {documentId} still has {active} active recalculation(s) after {timeout}");
            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }
    }

    /// <summary>
    /// Створює проєкт, чернеткову версію і документ; повертає перший ключ
    /// періоду й АДМІНІСТРАТОРА З ОНОВЛЕНОЮ сесією.
    /// </summary>
    /// <remarks>
    /// ⛔ Грант усередині (ФВ-6.7) застаріває клієнта, з яким прийшов
    /// <paramref name="admin"/>: повертається НОВИЙ <see cref="Provisioning.Administrator"/>
    /// з чинною cookie — виклики мають продовжувати роботу саме ним, а не
    /// оригінальним параметром.
    /// </remarks>
    internal static async Task<(Provisioning.Administrator Admin, int ProjectId, long DocumentId, int PeriodKey)> ArrangeDocumentAsync(
        EcrApiFactory app, Provisioning.Administrator admin, string prefix)
    {
        var projectId = await ProjectAndPeriodScenarios.CreateProjectAsync(admin.Client, prefix, "Asia/Atyrau");
        // ⚠ Грант Manage вже видано самим створенням проєкту: Activate
        // вимагає його на конкретний projectId, а не лише глобальне
        // Project.Manage.
        admin = await ProjectAndPeriodScenarios.ActivateProjectAsync(admin, projectId);

        var periodsResponse = await admin.Client.GetAsync(
            new Uri($"/api/v1/projects/{projectId}/periods", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, periodsResponse.StatusCode);
        var calendar = await periodsResponse.Content.ReadFromJsonAsync<JsonElement>();
        var periods = calendar.GetProperty("periods");
        Assert.True(periods.GetArrayLength() > 0, $"календар проєкту {projectId} порожній.");
        var periodKey = periods[0].GetProperty("periodKey").GetInt32();

        // ✎ `V-11`: документ заводиться на версії ПРОЄКТУ, тож версії в запиті
        // немає. Доти тут заводилася ОКРЕМА порожня версія, і документ жив на
        // версії, чужій для свого проєкту, — рівно той стан, у якому документ
        // відкривається без аркушів; сервер його більше не приймає
        // (`err.ECR-DOC-0422.versionNotProject`).
        var createDoc = await admin.Client.PostAsJsonAsync(
            new Uri("/api/v1/documents", UriKind.Relative),
            new { projectId, sheetDefIds = Array.Empty<int>() });
        Assert.Equal(HttpStatusCode.Created, createDoc.StatusCode);
        var documentId = (await createDoc.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documentId").GetInt64();

        return (admin, projectId, documentId, periodKey);
    }

    /// <summary>Реальний документ: аркуш, фіксована таблиця, колонка, два рядки.</summary>
    /// <param name="Admin">Адміністратор із чинною сесією ПІСЛЯ гранта.</param>
    /// <param name="ProjectId">Проєкт.</param>
    /// <param name="DocumentId">Документ.</param>
    /// <param name="PeriodKey">Період, у якому працює сценарій.</param>
    /// <param name="SheetDefId">Аркуш — ним подають і затверджують.</param>
    /// <param name="TableDefId">Опис таблиці.</param>
    /// <param name="ColumnCode">Код першої (і, типово, єдиної) числової колонки.</param>
    /// <param name="RowKeys">Ключі рядків, які шаблон задає фіксованій таблиці.</param>
    /// <param name="VersionId">Опублікована версія шаблону, на якій живе документ.</param>
    /// <param name="FormulaColumnDefId">
    /// Колонка-формула, якщо її замовили (<c>formulaColumn</c>); інакше <c>0</c>.
    /// </param>
    internal sealed record RealDocument(
        Provisioning.Administrator Admin,
        int ProjectId,
        long DocumentId,
        int PeriodKey,
        int SheetDefId,
        int TableDefId,
        string ColumnCode,
        IReadOnlyList<string> RowKeys,
        int VersionId = 0,
        int FormulaColumnDefId = 0);

    /// <summary>Структура шаблону — версія, аркуш, таблиця, (рядки), (колонка-формула).</summary>
    private sealed record TemplateStructure(
        int VersionId, int SheetDefId, int TableDefId, IReadOnlyList<string> RowKeys, int FormulaColumnDefId = 0);

    /// <summary>
    /// Заводить опубліковану версію шаблону з реальною структурою через ті
    /// самі маршрути, якими це робить адміністратор.
    /// </summary>
    /// <param name="client">HTTP-клієнт адміністратора з чинною сесією.</param>
    /// <param name="prefix">Префікс кодів — свій у кожного сценарію.</param>
    /// <param name="rowMode">
    /// <c>"Fixed"</c> — таблиця з двома рядками з `RowDef` (`R1`/`R2`);
    /// <c>"Dynamic"</c> — таблиця без жодного рядка з шаблону, рядки заводить
    /// оператор.
    /// </param>
    /// <param name="validationExpression">
    /// Вираз правила валідації рівня РЯДКА (<c>Scope = 1</c>); <c>null</c> —
    /// правил не заводити.
    /// </param>
    /// <param name="app">Піднятий застосунок — лише для тексту помилки з асерцій.</param>
    /// <param name="extraNumericColumns">Додаткові числові колонки понад <c>A</c>.</param>
    /// <param name="formulaColumn">Колонка типу <c>Formula</c> і вираз на ній.</param>
    /// <param name="calculatedColumns">Колонки типу <c>Calculated</c> — приймачі виходів методологій.</param>
    /// <remarks>
    /// ⛔ Це не «фікстура зручності». До `W5` такого шляху не існувало в API
    /// взагалі, і саме тому `S-13`…`S-21`, `S-25`, `S-28` доводили
    /// відсутність маршруту замість поведінки. Тепер ланцюжок реальний і
    /// повний: шаблон → версія → аркуш → таблиця → колонка → (рядки) →
    /// (правило) → публікація. Жодного <c>SELECT</c> і жодного обходу HTTP
    /// (Правило 1, §3.2).
    /// </remarks>
    /// <param name="headerField">
    /// Поле шапки документа (версія, не таблиця) — заводиться ДО публікації,
    /// тим самим шляхом чернетка→публікація, що й колонка (`PUT
    /// …/header-fields/{code}`); <c>null</c> — шапки не заводити.
    /// </param>
    private static async Task<TemplateStructure> BuildTemplateStructureAsync(
        HttpClient client, string prefix, string rowMode, string? validationExpression, EcrApiFactory app,
        IReadOnlyList<string>? extraNumericColumns = null,
        (string Code, string Expression)? formulaColumn = null,
        IReadOnlyList<string>? calculatedColumns = null,
        (string Code, string DataType)? headerField = null)
    {
        var versionId = await StructureScenarios.CreateEmptyDraftVersionAsync(client, prefix);

        var addSheet = await client.PutAsJsonAsync(
            new Uri($"/api/v1/template-versions/{versionId}/sheets/SHEET1", UriKind.Relative),
            new
            {
                nameL10n = new Dictionary<string, string> { ["en"] = $"{prefix} sheet" },
                ordinal = 1,
                sheetGroup = (string?)null,
                isMandatory = true,
                isVisible = true,
            });
        Assert.True(addSheet.StatusCode == HttpStatusCode.OK, $"{addSheet.StatusCode}: {app.ErrorsText}");
        var sheetDefId = (await addSheet.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        var addTable = await client.PutAsJsonAsync(
            new Uri($"/api/v1/template-versions/{versionId}/sheets/SHEET1/tables/TABLE1", UriKind.Relative),
            new
            {
                nameL10n = new Dictionary<string, string> { ["en"] = $"{prefix} table" },
                ordinal = 1,
                layoutKind = "PerPeriodInstance",
                rowMode,
                maxDynamicRows = (int?)null,
            });
        Assert.True(addTable.StatusCode == HttpStatusCode.OK, $"{addTable.StatusCode}: {app.ErrorsText}");
        var tableDefId = (await addTable.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        var addColumn = await client.PutAsJsonAsync(
            new Uri($"/api/v1/template-versions/{versionId}/tables/{tableDefId}/columns/A", UriKind.Relative),
            new
            {
                headerL10n = new Dictionary<string, string> { ["en"] = "A" },
                ordinal = 1,
                dataType = "Decimal",
                isRequired = false,
                isReadOnly = false,
                isHidden = false,
                precision = (byte?)null,
                scale = (byte?)null,
                defaultValue = (string?)null,
                displayFormat = (string?)null,
                styleId = (int?)null,
                lookupRegistryDefId = (int?)null,
                lookupFilter = (string?)null,
                unitId = (int?)null,
            });
        Assert.True(addColumn.StatusCode == HttpStatusCode.OK, $"{addColumn.StatusCode}: {app.ErrorsText}");

        // Додаткові числові колонки — рівно того самого виду, що й `A`.
        var ordinal = 1;
        foreach (var code in extraNumericColumns ?? [])
        {
            ordinal++;
            var addExtra = await client.PutAsJsonAsync(
                new Uri($"/api/v1/template-versions/{versionId}/tables/{tableDefId}/columns/{code}", UriKind.Relative),
                new
                {
                    headerL10n = new Dictionary<string, string> { ["en"] = code },
                    ordinal,
                    dataType = "Decimal",
                    isRequired = false,
                    isReadOnly = false,
                    isHidden = false,
                    precision = (byte?)null,
                    scale = (byte?)null,
                    defaultValue = (string?)null,
                    displayFormat = (string?)null,
                    styleId = (int?)null,
                    lookupRegistryDefId = (int?)null,
                    lookupFilter = (string?)null,
                    unitId = (int?)null,
                });
            Assert.True(addExtra.StatusCode == HttpStatusCode.OK, $"колонка {code}: {addExtra.StatusCode}: {app.ErrorsText}");
        }

        // ⛔ Колонки-ПРИЙМАЧІ виходу методології — тип `Calculated`, з тієї ж
        // причини, з якої колонка-формула нижче має тип `Formula`: саме тип
        // робить колонку обчислюваною (`ColumnDef.IsComputed`) і забороняє
        // ручний ввід. На `Decimal` оператор правив би в гріді число, якого у
        // звіті вже не буде — туди йде `calc.CalculationResult`. Прив'язку до
        // такої колонки сервер більше не приймає (`ECR-TMPL-4227`).
        foreach (var code in calculatedColumns ?? [])
        {
            ordinal++;
            var addCalculated = await client.PutAsJsonAsync(
                new Uri($"/api/v1/template-versions/{versionId}/tables/{tableDefId}/columns/{code}", UriKind.Relative),
                new
                {
                    headerL10n = new Dictionary<string, string> { ["en"] = code },
                    ordinal,
                    dataType = "Calculated",
                    isRequired = false,
                    isReadOnly = false,
                    isHidden = false,
                    precision = (byte?)null,
                    scale = (byte?)null,
                    defaultValue = (string?)null,
                    displayFormat = (string?)null,
                    styleId = (int?)null,
                    lookupRegistryDefId = (int?)null,
                    lookupFilter = (string?)null,
                    unitId = (int?)null,
                });
            Assert.True(
                addCalculated.StatusCode == HttpStatusCode.OK,
                $"колонка {code}: {addCalculated.StatusCode}: {app.ErrorsText}");
        }

        // ✎ V-19: поле шапки заводиться ДО формули — збереження формули тепер
        // резолвить посилання, і `HDR.Area` на ще не заведене поле відхилялося б.
        // ⛔ Поле шапки — ДО публікації, тим самим шляхом чернетка→публікація,
        // що колонка/аркуш/таблиця вище: PUT .../header-fields/{code} відмовляє
        // ECR-TMPL-0409 на опублікованій версії (EnsureStructurallyMutable).
        if (headerField is { } field)
        {
            var addHeaderField = await client.PutAsJsonAsync(
                new Uri($"/api/v1/template-versions/{versionId}/header-fields/{field.Code}", UriKind.Relative),
                new
                {
                    labelL10n = new Dictionary<string, string> { ["en"] = field.Code },
                    ordinal = 0,
                    dataType = field.DataType,
                    isRequired = false,
                    lookupRegistryDefId = (int?)null,
                });
            Assert.True(
                addHeaderField.StatusCode == HttpStatusCode.OK,
                $"поле шапки {field.Code}: {addHeaderField.StatusCode}: {app.ErrorsText}");
        }

        // ⛔ Колонка-формула і сама формула — ДО публікації, і це не порядок
        // зручності. Розкриті залежності (`cfg.FormulaDependency`) складає
        // саме публікація (`PublishChecks.Dependencies`), а без них
        // `RecalculationPlanBuilder` будує порожній план: формула існує,
        // граф про неї не знає, число не рахується ніколи.
        var formulaColumnDefId = 0;
        if (formulaColumn is { } target)
        {
            ordinal++;
            var addFormulaColumn = await client.PutAsJsonAsync(
                new Uri($"/api/v1/template-versions/{versionId}/tables/{tableDefId}/columns/{target.Code}", UriKind.Relative),
                new
                {
                    headerL10n = new Dictionary<string, string> { ["en"] = target.Code },
                    ordinal,

                    // ⛔ `Formula` (`CellDataType = 6`), а не `Decimal`: саме
                    // тип робить колонку обчислюваною (`ColumnDef.IsComputed`),
                    // і саме він забороняє писати в неї руками
                    // (`ECR-CELL-4221`). На `Decimal` число в колонці нічим не
                    // відрізнялося б від уведеного оператором.
                    dataType = "Formula",
                    isRequired = false,
                    isReadOnly = false,
                    isHidden = false,
                    precision = (byte?)null,
                    scale = (byte?)null,
                    defaultValue = (string?)null,
                    displayFormat = (string?)null,
                    styleId = (int?)null,
                    lookupRegistryDefId = (int?)null,
                    lookupFilter = (string?)null,
                    unitId = (int?)null,
                });
            Assert.True(
                addFormulaColumn.StatusCode == HttpStatusCode.OK,
                $"колонка-формула {target.Code}: {addFormulaColumn.StatusCode}: {app.ErrorsText}");
            formulaColumnDefId = (await addFormulaColumn.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("id").GetInt32();

            // Маршрут `W5.3` (`D2-301`): адреса формули — це САМА колонка,
            // власного коду `FormulaDef` не має.
            var saveFormula = await client.PutAsJsonAsync(
                new Uri(
                    $"/api/v1/template-versions/{versionId}/tables/{tableDefId}/formulas/column/{formulaColumnDefId}",
                    UriKind.Relative),
                new { dialect = "Template", expression = target.Expression });
            Assert.True(
                saveFormula.StatusCode == HttpStatusCode.OK,
                $"формула колонки {target.Code}: {saveFormula.StatusCode}: {app.ErrorsText}");
        }

        // ⛔ Рядки з `RowDef` — лише для `Fixed`: динамічна таблиця їх не
        // приймає за побудовою (`TableDef.AddRow` відмовляє `ECR-TMPL-0422`).
        string[] rowKeys = rowMode == "Fixed" ? ["R1", "R2"] : [];
        for (var i = 0; i < rowKeys.Length; i++)
        {
            var addRow = await client.PutAsJsonAsync(
                new Uri($"/api/v1/template-versions/{versionId}/tables/{tableDefId}/rows/{rowKeys[i]}", UriKind.Relative),
                new
                {
                    labelL10n = new Dictionary<string, string> { ["en"] = $"Row {i + 1}" },
                    ordinal = i + 1,
                    rowKind = "Item",
                    parentRowKey = (string?)null,
                    isReadOnly = false,
                });
            Assert.True(addRow.StatusCode == HttpStatusCode.OK, $"{addRow.StatusCode}: {app.ErrorsText}");
        }

        if (validationExpression is not null)
        {
            var addRule = await client.PutAsJsonAsync(
                new Uri($"/api/v1/template-versions/{versionId}/tables/{tableDefId}/validation-rules/{prefix}RULE", UriKind.Relative),
                new
                {
                    severity = "Error",

                    // ⚠ Рівень РЯДКА (1): саме він має назвати адресу — рядок,
                    // у якому порушення. Комірковий (0) блокує запис і сюди не
                    // дійшов би, а табличний (2) адреси рядка не має.
                    scope = (byte)1,
                    expression = validationExpression,
                    messageL10n = new Dictionary<string, string> { ["en"] = "A must stay under the cap" },
                    columnDefId = (int?)null,
                    isActive = true,
                });
            Assert.True(addRule.StatusCode == HttpStatusCode.OK, $"{addRule.StatusCode}: {app.ErrorsText}");
        }

        var publish = await client.PostAsJsonAsync(
            new Uri($"/api/v1/template-versions/{versionId}/publish", UriKind.Relative),
            new { reason = "Побудова структури для сценарію" });
        Assert.True(publish.StatusCode == HttpStatusCode.NoContent, $"{publish.StatusCode}: {app.ErrorsText}");

        return new TemplateStructure(versionId, sheetDefId, tableDefId, rowKeys, formulaColumnDefId);
    }

    /// <summary>
    /// Будує документ із РЕАЛЬНОЮ структурою: шаблон → версія → аркуш →
    /// таблиця → колонка → (рядки) → (правило) → публікація → проєкт →
    /// активація → документ.
    /// </summary>
    /// <param name="app">Піднятий застосунок.</param>
    /// <param name="admin">Адміністратор; повертається НОВИЙ, з чинною сесією.</param>
    /// <param name="prefix">Префікс кодів — свій у кожного сценарію.</param>
    /// <param name="validationExpression">
    /// Вираз правила валідації рівня РЯДКА (<c>Scope = 1</c>); <c>null</c> —
    /// правил не заводити.
    /// </param>
    /// <param name="rowMode">
    /// <c>"Fixed"</c> (типово) — таблиця з двома рядками з `RowDef`;
    /// <c>"Dynamic"</c> — рядки заводить оператор через `POST …/rows`.
    /// </param>
    /// <param name="extraNumericColumns">
    /// Додаткові числові колонки понад <c>A</c>; <c>null</c> — жодної.
    /// </param>
    /// <param name="calculatedColumns">
    /// Колонки типу <c>Calculated</c> — приймачі виходів методологій
    /// (<c>ECR-TMPL-4227</c> не дає прив'язати вихід до колонки ручного вводу).
    /// </param>
    /// <param name="formulaColumn">
    /// Колонка типу <c>Formula</c> разом із виразом, збереженим на ній через
    /// <c>PUT …/formulas/column/{columnDefId}</c> (`W5.3`); <c>null</c> —
    /// формул не заводити.
    /// </param>
    /// <param name="headerField">
    /// Поле шапки документа (версія, не таблиця); <c>null</c> — шапки не
    /// заводити. Значення полю ЦЕЙ метод не задає — шапка документа
    /// порожня одразу після створення, як і таблиці без записаних комірок.
    /// </param>
    /// <remarks>
    /// ⚠ Версія ПУБЛІКУЄТЬСЯ: проєкт у проді працює на опублікованій, і саме
    /// на ній перевіряються кеш метаданих, план перерахунку і зріз.
    /// </remarks>
    internal static async Task<RealDocument> ArrangeRealDocumentAsync(
        EcrApiFactory app, Provisioning.Administrator admin, string prefix,
        string? validationExpression = null, string rowMode = "Fixed",
        IReadOnlyList<string>? extraNumericColumns = null,
        (string Code, string Expression)? formulaColumn = null,
        IReadOnlyList<string>? calculatedColumns = null,
        (string Code, string DataType)? headerField = null)
    {
        var structure = await BuildTemplateStructureAsync(
            admin.Client, prefix, rowMode, validationExpression, app,
            extraNumericColumns, formulaColumn, calculatedColumns, headerField);

        var policiesResponse = await admin.Client.GetAsync(
            new Uri("/api/v1/projects/period-policies", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, policiesResponse.StatusCode);
        var policyId = (await policiesResponse.Content.ReadFromJsonAsync<JsonElement>())[0]
            .GetProperty("id").GetInt32();

        var code = $"{prefix}_{Guid.NewGuid():N}"[..20];
        var createProject = await admin.Client.PostAsJsonAsync(
            new Uri("/api/v1/projects", UriKind.Relative),
            new
            {
                code,
                nameL10n = new Dictionary<string, string> { ["en"] = $"{prefix} project" },
                timeZoneId = "Asia/Atyrau",
                periodKind = "Monthly",
                year = DateTime.UtcNow.Year,
                templateVersionId = structure.VersionId,
                periodPolicyId = policyId,
            });
        Assert.True(createProject.StatusCode == HttpStatusCode.Created, $"{createProject.StatusCode}: {app.ErrorsText}");
        var projectId = (await createProject.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("projectId").GetInt32();
        await Provisioning.UseLegacyAccessAsync(app, projectId);

        // ⚠ Грант Manage вже видано самим створенням проєкту: Activate
        // вимагає його на конкретний projectId, а не лише глобальне
        // Project.Manage.
        admin = await ProjectAndPeriodScenarios.ActivateProjectAsync(admin, projectId);

        // ⛔ Період береться ВІДКРИТИЙ, а не «перший у календарі». Записувати
        // можна лише у відкритий (`ФВ-1.12`), і саме `W8` зробив його
        // відкритим одразу після активації (`S-11`) — доти цього періоду тут
        // просто не існувало б.
        var periodsResponse = await admin.Client.GetAsync(
            new Uri($"/api/v1/projects/{projectId}/periods", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, periodsResponse.StatusCode);
        var periods = (await periodsResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("periods").EnumerateArray().ToList();

        var open = periods.Find(p => string.Equals(p.GetProperty("state").GetString(), "Open", StringComparison.Ordinal));
        Assert.True(
            open.ValueKind != JsonValueKind.Undefined,
            $"у проєкті {projectId} немає жодного відкритого періоду — писати нема куди.");
        var periodKey = open.GetProperty("periodKey").GetInt32();

        var createDoc = await admin.Client.PostAsJsonAsync(
            new Uri("/api/v1/documents", UriKind.Relative),
            new { projectId, templateVersionId = structure.VersionId, sheetDefIds = new[] { structure.SheetDefId } });
        Assert.True(createDoc.StatusCode == HttpStatusCode.Created, $"{createDoc.StatusCode}: {app.ErrorsText}");
        var documentId = (await createDoc.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documentId").GetInt64();

        return new RealDocument(
            admin, projectId, documentId, periodKey, structure.SheetDefId, structure.TableDefId, "A", structure.RowKeys,
            structure.VersionId, structure.FormulaColumnDefId);
    }

    /// <summary>Проєкт зі звітним роком 2019 — усі періоди давно поза HardClose.</summary>
    /// <param name="client">HTTP-клієнт адміністратора.</param>
    /// <param name="prefix">Префікс кодів.</param>
    /// <param name="versionId">
    /// Наперед заведена версія шаблону; <c>null</c> — завести порожню (як
    /// раніше, для сценаріїв, яким реальна структура не потрібна).
    /// </param>
    private static async Task<int> CreateOldProjectAsync(HttpClient client, string prefix, int? versionId = null)
    {
        var policiesResponse = await client.GetAsync(new Uri("/api/v1/projects/period-policies", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, policiesResponse.StatusCode);
        var policies = await policiesResponse.Content.ReadFromJsonAsync<JsonElement>();
        var policyId = policies[0].GetProperty("id").GetInt32();

        // ⚠ Без версії шаблону обробник відмовляє з ECR-TMPL-0404 попри
        // номінально опційний тип поля (докладніше — ProjectAndPeriodScenarios.CreateProjectAsync).
        var effectiveVersionId = versionId ?? await StructureScenarios.CreateEmptyDraftVersionAsync(client, prefix);

        var code = $"{prefix}_{Guid.NewGuid():N}"[..20];
        var create = await client.PostAsJsonAsync(
            new Uri("/api/v1/projects", UriKind.Relative),
            new
            {
                code,
                nameL10n = new Dictionary<string, string> { ["en"] = $"{prefix} project" },
                timeZoneId = "Asia/Atyrau",
                periodKind = "Monthly",
                year = 2019,
                templateVersionId = effectiveVersionId,
                periodPolicyId = policyId,
            });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        return (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("projectId").GetInt32();
    }

    /// <summary>Опитує календар періодів, поки якийсь не набуде <paramref name="state"/>.</summary>
    private static async Task<int?> AwaitPeriodStateAsync(
        HttpClient client, int projectId, string state, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var response = await client.GetAsync(new Uri($"/api/v1/projects/{projectId}/periods", UriKind.Relative));
            if (response.IsSuccessStatusCode)
            {
                var calendar = await response.Content.ReadFromJsonAsync<JsonElement>();
                foreach (var period in calendar.GetProperty("periods").EnumerateArray())
                {
                    if (string.Equals(period.GetProperty("state").GetString(), state, StringComparison.Ordinal))
                    {
                        return period.GetProperty("periodKey").GetInt32();
                    }
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        return null;
    }
}
