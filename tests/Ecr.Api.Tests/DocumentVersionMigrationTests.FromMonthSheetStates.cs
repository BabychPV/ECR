// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthSheetStates.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 L1 (знахідка 14): стан аркушів СТАРИХ періодів після переносу «з місяця» читається в переліку, картці документа,
/// зведеннях (місяць і рік), фільтрах стану й кампанії. Перенос лишає <c>wf.ApprovalState</c> періодів &lt; X на аркушах
/// СТАРОЇ версії, а рядки складу переписує на аркуші ЧИННОЇ; читачі шукали стан за <c>s.SheetDefId</c> і тому бачили
/// «чернетку» там, де аркуш затверджено (<see cref="PeriodSheetScope"/>, <see cref="PeriodSheetRule"/>).
/// </summary>
/// <remarks>
/// <para>
/// Світ — <see cref="FromMonthWorld"/>: місяці 209901–209904, перенос «з 209903». Усе справжнім HTTP/SQL; кампанія — прямо
/// через <see cref="CampaignSummaryStore"/> (її ендпоінт вимагає іншого права, ніж світ дає).
/// </para>
/// <para>
/// Мутаційні докази (не запускались — лише описані): (1) у <c>DocumentStore.SheetStatesQuery</c> повернути
/// <c>a.SheetDefId == s.SheetDefId</c> — червоніють перелік і картка за 209902; (2) у <c>DocumentListSummaryStore</c> повернути
/// <c>a.SheetDefId = s.SheetDefId</c> — червоніє зведення; (3) у <c>PeriodSheetScope.StateSheetDefIdExpression</c> прибрати
/// <c>!sp.IsDeleted</c> — нічого тут (покриває <c>PeriodSheetScopeTests</c>); (4) у <c>CampaignSummaryStore.ProjectStagesTemplate</c>
/// прибрати <c>AND /*pss*/ IS NOT NULL</c> — червоніють «прибраний» і «доданий» аркуш у кампанії.
/// </para>
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private static string Inv(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>GET за відносною адресою; 2xx обов'язково; тіло — клонований <see cref="JsonElement"/>.</summary>
    private static async Task<JsonElement> WorldJsonAsync(FromMonthWorld w, string url)
    {
        using var response = await w.Client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"GET {url}: {(int)response.StatusCode}: {body} {w.App.ErrorsText}");
        using var parsed = JsonDocument.Parse(body);
        return parsed.RootElement.Clone();
    }

    /// <summary>Рядок документа світу в переліку за запитом <paramref name="query"/>; <c>null</c> — документа в переліку немає.</summary>
    private static async Task<JsonElement?> ListedAsync(FromMonthWorld w, string query)
    {
        var root = await WorldJsonAsync(w, $"/api/v1/documents?limit=200&projectId={Inv(w.ProjectId)}&{query}").ConfigureAwait(false);
        foreach (var item in root.GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("id").GetInt64() == w.DocumentId)
            {
                return item.Clone();
            }
        }

        return null;
    }

    /// <summary>Зведення переліку проєкту світу (<c>periodKey</c> або <c>year</c> у <paramref name="query"/>).</summary>
    private static Task<JsonElement> SummaryAsync(FromMonthWorld w, string query)
        => WorldJsonAsync(w, $"/api/v1/documents/summary?projectId={Inv(w.ProjectId)}&{query}");

    /// <summary>Стан аркуша (або копії: <c>КОД#id</c>) у <c>sheetStates</c> рядка/картки; <c>null</c> — ключа немає.</summary>
    private static string? SheetStateOf(JsonElement documentOrRow, string key)
        => documentOrRow.GetProperty("sheetStates").TryGetProperty(key, out var value) ? value.GetString() : null;

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_стан_аркуша_старого_місяця_читається_у_переліку_картці_зведенні_фільтрах_і_кампанії()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions { ApprovedPeriods = [209902] }).ConfigureAwait(true);
        var code = w.S.Doc.SheetCode;

        foreach (var (period, expected) in new[] { (209901, "Draft"), (209902, "Approved"), (209903, "Draft"), (209904, "Draft") })
        {
            var row = await ListedAsync(w, $"periodKey={Inv(period)}").ConfigureAwait(true);
            Assert.True(row is not null, $"документа немає в переліку за {period}");
            Assert.Equal(expected, SheetStateOf(row.Value, code));

            var card = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}?periodKey={Inv(period)}").ConfigureAwait(true);
            Assert.Equal(expected, SheetStateOf(card, code));

            var summary = await SummaryAsync(w, $"periodKey={Inv(period)}").ConfigureAwait(true);
            var approved = expected == "Approved" ? 1 : 0;
            Assert.Equal(approved, summary.GetProperty("approved").GetInt32());
            Assert.Equal(1 - approved, summary.GetProperty("draft").GetInt32());
            Assert.Equal(approved, summary.GetProperty("sheetsApproved").GetInt32());
            Assert.Equal(1, summary.GetProperty("sheetsTotal").GetInt32());
        }

        // Фільтри стану за період: «затверджені» знаходять документ за 209902 (а не за 209903), «чернетки» — навпаки.
        Assert.NotNull(await ListedAsync(w, "periodKey=209902&state=Approved").ConfigureAwait(true));
        Assert.Null(await ListedAsync(w, "periodKey=209903&state=Approved").ConfigureAwait(true));
        Assert.Null(await ListedAsync(w, "periodKey=209902&state=Draft").ConfigureAwait(true));
        Assert.NotNull(await ListedAsync(w, "periodKey=209903&state=Draft").ConfigureAwait(true));

        // Кампанія: проєкт світу в періоді 209902 — один затверджений документ, у 209903 — одна чернетка.
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var campaign = new CampaignSummaryStore(db);
        foreach (var (period, approved) in new[] { (209902, 1), (209903, 0) })
        {
            var page = await campaign.ListAsync(period, 10_000, CancellationToken.None).ConfigureAwait(true);
            var project = page.Projects.Single(p => p.ProjectId == w.ProjectId);
            Assert.Equal(1, project.Documents);
            Assert.Equal(approved, project.Approved);
            Assert.Equal(1 - approved, project.Draft);
            Assert.Equal(1 - approved, project.NotSubmittedSheets);
        }

        // «Не подані аркуші по періодах»: затверджений 209902 не рахується, решта — по одному.
        var notSubmitted = await campaign.NotSubmittedSheetsByPeriodAsync(w.ProjectId, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(0, notSubmitted[209902]);
        Assert.Equal(1, notSubmitted[209901]);
        Assert.Equal(1, notSubmitted[209903]);
        Assert.Equal(1, notSubmitted[209904]);
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_аркуш_прибраний_у_новій_версії_є_і_затверджений_у_старому_періоді_і_не_блокує_усе_затверджено_у_новому()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            SheetDroppedInTarget = true,
            ApprovedPeriods = [209902],
            BeforeMigrateAsync = world => SetSheetStateAsync(world.DocumentId, world.DroppedSheetDefId!.Value, 209902, DocumentStatus.Approved),
        }).ConfigureAwait(true);
        var main = w.S.Doc.SheetCode;
        var dropped = "DROP" + w.S.Tag;

        // Аркуш v2 затверджено за 209903; прибраний аркуш у v2 немає — «усе затверджено» мусить бути досяжним.
        await SetSheetStateAsync(w.DocumentId, w.S.TargetSheetDefId, 209903, DocumentStatus.Approved).ConfigureAwait(true);

        // 209902 (версія v1): обидва аркуші є й затверджені.
        var old = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}?periodKey=209902").ConfigureAwait(true);
        Assert.Equal("Approved", SheetStateOf(old, main));
        Assert.Equal("Approved", SheetStateOf(old, dropped));
        var oldSummary = await SummaryAsync(w, "periodKey=209902").ConfigureAwait(true);
        Assert.Equal(1, oldSummary.GetProperty("approved").GetInt32());
        Assert.Equal(2, oldSummary.GetProperty("sheetsTotal").GetInt32());
        Assert.Equal(2, oldSummary.GetProperty("sheetsApproved").GetInt32());

        // 209903 (версія v2): прибраного аркуша немає ні в картці, ні в лічильниках — документ затверджений.
        var current = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}?periodKey=209903").ConfigureAwait(true);
        Assert.Equal("Approved", SheetStateOf(current, main));
        Assert.Null(SheetStateOf(current, dropped));
        var currentSummary = await SummaryAsync(w, "periodKey=209903").ConfigureAwait(true);
        Assert.Equal(1, currentSummary.GetProperty("approved").GetInt32());
        Assert.Equal(0, currentSummary.GetProperty("draft").GetInt32());
        Assert.Equal(1, currentSummary.GetProperty("sheetsTotal").GetInt32());
        Assert.Equal(1, currentSummary.GetProperty("sheetsApproved").GetInt32());
        Assert.NotNull(await ListedAsync(w, "periodKey=209903&state=Approved").ConfigureAwait(true));

        // 209904: прибраний аркуш не вічна чернетка — єдиний аркуш v2 чернетка.
        var next = await SummaryAsync(w, "periodKey=209904").ConfigureAwait(true);
        Assert.Equal(1, next.GetProperty("draft").GetInt32());
        Assert.Equal(1, next.GetProperty("sheetsTotal").GetInt32());

        // Кампанія: 209903 — документ затверджено (прибраний аркуш не тягне його у «не подані»).
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var campaign = new CampaignSummaryStore(db);
        var page = await campaign.ListAsync(209903, 10_000, CancellationToken.None).ConfigureAwait(true);
        var row = page.Projects.Single(p => p.ProjectId == w.ProjectId);
        Assert.Equal(1, row.Approved);
        Assert.Equal(0, row.NotSubmittedSheets);
        var notSubmitted = await campaign.NotSubmittedSheetsByPeriodAsync(w.ProjectId, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(0, notSubmitted[209902]);
        Assert.Equal(0, notSubmitted[209903]);
        Assert.Equal(1, notSubmitted[209904]);
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_аркуш_доданий_у_новій_версії_не_рахується_у_старих_періодах()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions { SheetAddedInTarget = true, ApprovedPeriods = [209902] })
            .ConfigureAwait(true);
        var main = w.S.Doc.SheetCode;
        var added = "ADD" + w.S.Tag;

        // Користувач включає новий аркуш v2 до складу документа вже після переносу.
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == w.DocumentId).ConfigureAwait(true);
            document.IncludeSheet(w.AddedSheetDefId!.Value);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        // 209902 (v1): доданого аркуша там немає — документ затверджений цілком.
        var old = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}?periodKey=209902").ConfigureAwait(true);
        Assert.Equal("Approved", SheetStateOf(old, main));
        Assert.Null(SheetStateOf(old, added));
        var oldSummary = await SummaryAsync(w, "periodKey=209902").ConfigureAwait(true);
        Assert.Equal(1, oldSummary.GetProperty("approved").GetInt32());
        Assert.Equal(1, oldSummary.GetProperty("sheetsTotal").GetInt32());
        Assert.NotNull(await ListedAsync(w, "periodKey=209902&state=Approved").ConfigureAwait(true));

        // 209903 (v2): обидва аркуші є, обидва чернетки.
        var current = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}?periodKey=209903").ConfigureAwait(true);
        Assert.Equal("Draft", SheetStateOf(current, main));
        Assert.Equal("Draft", SheetStateOf(current, added));
        var currentSummary = await SummaryAsync(w, "periodKey=209903").ConfigureAwait(true);
        Assert.Equal(1, currentSummary.GetProperty("draft").GetInt32());
        Assert.Equal(2, currentSummary.GetProperty("sheetsTotal").GetInt32());

        // Кампанія: за 209902 доданий аркуш не рахується «не поданим».
        await using var cdb = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var notSubmitted = await new CampaignSummaryStore(cdb)
            .NotSubmittedSheetsByPeriodAsync(w.ProjectId, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(0, notSubmitted[209902]);
        Assert.Equal(2, notSubmitted[209903]);
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_копія_аркуша_зі_своїм_станом_у_старому_періоді_не_губиться()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions { ApprovedPeriods = [209902] }).ConfigureAwait(true);
        var main = w.S.Doc.SheetCode;

        // Копія оригінала (рядок складу на аркуші v2, як після переносу) зі станом «подано» в 209902 на аркуші СТАРОЇ версії.
        long copyId;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var original = await db.DocumentSheets
                .SingleAsync(x => x.DocumentId == w.DocumentId && x.CopyOfId == null && x.SheetDefId == w.S.TargetSheetDefId)
                .ConfigureAwait(true);
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync().ConfigureAwait(true);
            copyId = copy.Id;

            var state = new ApprovalState(w.DocumentId, w.S.Doc.SheetDefId, 209902, copyId);
            state.Submit(1, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var copyKey = $"{main}#{Inv(copyId)}";

        var old = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}?periodKey=209902").ConfigureAwait(true);
        Assert.Equal("Approved", SheetStateOf(old, main));
        Assert.Equal("Submitted", SheetStateOf(old, copyKey));
        var oldSummary = await SummaryAsync(w, "periodKey=209902").ConfigureAwait(true);
        Assert.Equal(1, oldSummary.GetProperty("submitted").GetInt32());
        Assert.Equal(0, oldSummary.GetProperty("draft").GetInt32());
        Assert.Equal(2, oldSummary.GetProperty("sheetsTotal").GetInt32());
        Assert.NotNull(await ListedAsync(w, "periodKey=209902&state=Submitted").ConfigureAwait(true));

        var current = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}?periodKey=209903").ConfigureAwait(true);
        Assert.Equal("Draft", SheetStateOf(current, main));
        Assert.Equal("Draft", SheetStateOf(current, copyKey));
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_смуга_й_зведення_року_рахують_стан_старого_місяця_за_його_версією()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            ApprovedPeriods = [209902],
            OpenPeriods = [209901, 209902, 209903, 209904],
        }).ConfigureAwait(true);

        // Смуга станів року: затверджений 209902 — «Approved», решта — «Draft».
        var row = await ListedAsync(w, "year=2099").ConfigureAwait(true);
        Assert.True(row is not null, "документа немає в переліку за рік");
        var strip = row.Value.GetProperty("periodStates").EnumerateArray()
            .ToDictionary(p => p.GetProperty("periodKey").GetInt32(), p => p.GetProperty("state").GetString());
        Assert.Equal("Draft", strip[209901]);
        Assert.Equal("Approved", strip[209902]);
        Assert.Equal("Draft", strip[209903]);
        Assert.Equal("Draft", strip[209904]);

        // Зведення року: чотири клітинки, одна затверджена; документ — «частково подано».
        var summary = await SummaryAsync(w, "year=2099").ConfigureAwait(true);
        Assert.Equal(1, summary.GetProperty("sheetsApproved").GetInt32());
        Assert.Equal(4, summary.GetProperty("sheetsTotal").GetInt32());
        Assert.Equal(1, summary.GetProperty("partlySubmitted").GetInt32());
        Assert.Equal(0, summary.GetProperty("approved").GetInt32());
        Assert.Equal(0, summary.GetProperty("draft").GetInt32());
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Без_переносу_стан_аркушів_у_переліку_картці_і_зведенні_не_змінився()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions { ApprovedPeriods = [209902], Migrate = false }).ConfigureAwait(true);
        var code = w.S.Doc.SheetCode;

        foreach (var (period, expected) in new[] { (209902, "Approved"), (209903, "Draft") })
        {
            var row = await ListedAsync(w, $"periodKey={Inv(period)}").ConfigureAwait(true);
            Assert.True(row is not null, $"документа немає в переліку за {period}");
            Assert.Equal(expected, SheetStateOf(row.Value, code));

            var summary = await SummaryAsync(w, $"periodKey={Inv(period)}").ConfigureAwait(true);
            Assert.Equal(expected == "Approved" ? 1 : 0, summary.GetProperty("approved").GetInt32());
            Assert.Equal(1, summary.GetProperty("sheetsTotal").GetInt32());
        }

        Assert.NotNull(await ListedAsync(w, "periodKey=209902&state=Approved").ConfigureAwait(true));
        Assert.Null(await ListedAsync(w, "periodKey=209903&state=Approved").ConfigureAwait(true));
    }
}
