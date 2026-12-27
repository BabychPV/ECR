// tests/Ecr.Api.Tests/DependentMonthsApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What several classes of tests need: the documents, the requests, and what is read back afterwards. It has no tests.</summary>
public abstract partial class DependentMonthsTestsBase(SqlServerFixture sql)
{
    private protected readonly SqlServerFixture sql = sql;

    private protected const string Password = "Dependent-Months-B79!";
    private protected const string FlagVariable = "ECR_Collection__MonthColumnRouting";
    private protected const int Year = 2099;
    private protected const int View = 209910;
    private protected const int Anchor = 209901;

    /// <summary>Загальний стовпець, який читає формула (є залежні розрахунки).</summary>
    private protected const string Fuel = "FUEL";

    /// <summary>Загальний числовий стовпець без жодного читача.</summary>
    private protected const string Free = "FREE";

    private protected static readonly JsonSerializerOptions MapJson = new(JsonSerializerDefaults.Web);

    private protected static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);
}

/// <summary>
/// ✎ B79 (рішення людини 13.11), наскрізно через HTTP на справжній базі: <c>PATCH /documents/{id}/cells</c> у загальний
/// (не місячний) стовпець річної таблиці, який читає формула, відхиляється <c>DependentMonthsLocked</c>, поки хоч один
/// місяць року ЗАТВЕРДЖЕНО; поданий, чернетка й відхилений місяць не блокують.
/// </summary>
/// <remarks>
/// <para>
/// Диференційні тести на справжньому шляху: кожна відмова має поруч контроль, що відрізняється рівно одним входом
/// (стан місяця, стовпець без залежних, режим версії, користувач). Рік 2099 (періоди 209901…209912), власний документ
/// на тест; маршрутизація вмикається змінною оточення лише на час старту СВОГО хоста (правило 394: розкладка
/// <c>YearWithMonthColumns</c> у спільній базі не лишається).
/// </para>
/// <para>
/// ⛔ МУТАЦІЇ (локально, не комітити): (1) у <c>AccessDecisionService.Decide</c> прибрати виклик
/// <c>DependentMonthsRule.Apply</c> — червоніють «Затверджений_місяць…», «Усі_місяці_затверджено…»; (2) там само
/// прибрати зведення стану до <c>Draft</c> для стовпця з залежними — червоніє «Усі_місяці_подано…»; (3)
/// <c>DependentMonthsRule.Blocks</c> додати <c>Submitted</c> — червоніє «Поданий_місяць…».
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class DependentMonthsApiTests(SqlServerFixture sql) : DependentMonthsTestsBase(sql)
{
    /// <summary>Затверджені місяці першого сценарію — у відмові за зростанням.</summary>
    private static readonly int[] ApprovedMonths = [209901, 209903];

    /// <summary>✎ Квіз 16.11: затверджений березень аркуша-читача B.</summary>
    private static readonly int[] ReaderMarch = [209903];

    // ── 1. Затверджений місяць блокує; перелік місяців у відмові; нічого не записано ──

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Затверджений_місяць_блокує_загальний_стовпець_із_залежними_і_названий_у_відмові()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        await SetStatusAsync(s, 2, DocumentStatus.Submitted).ConfigureAwait(true);
        await SetStatusAsync(s, 3, DocumentStatus.Approved).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        var body = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Fuel, 7m))).ConfigureAwait(true);
        var root = JsonDocument.Parse(body).RootElement;

        Assert.Equal("ECR-ACCS-0403", root.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-ACCS-0403.deniedCells", root.GetProperty("messageKey").GetString());
        Assert.Equal("DependentMonthsLocked", root.GetProperty("reason").GetString());
        Assert.Equal(ApprovedMonths, root.GetProperty("months").EnumerateArray().Select(m => m.GetInt32()));
        Assert.Equal("209901, 209903", root.GetProperty("monthsText").GetString());
        Assert.Empty(await StoredAsync(s, Fuel).ConfigureAwait(true));

        // Зріз для клієнта: комірка сіра з тією самою причиною (підказка `deny.DependentMonthsLocked`).
        Assert.Equal("DependentMonthsLocked", await SliceReasonAsync(client, s, Fuel).ConfigureAwait(true));

        // fx-shared-value-edit-in-approved-month (owner's decision, replaces B79 here): a shared column that nothing
        // reads is refused as well.
        Assert.Equal("DependentMonthsLocked", await SliceReasonAsync(client, s, Free).ConfigureAwait(true));
    }

    // ── 2–4. Поданий, чернетка, відхилений — не блокують (той самий запит, інший стан місяця) ──

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    [InlineData(DocumentStatus.Submitted)]
    [InlineData(DocumentStatus.Draft)]
    [InlineData(DocumentStatus.Rejected)]
    public async Task Поданий_чернетка_й_відхилений_місяць_не_блокують(DocumentStatus status)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await SetStatusAsync(s, 1, status).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 8m))).ConfigureAwait(true);

        Assert.Equal([(Anchor, 8m)], await StoredAsync(s, Fuel).ConfigureAwait(true));
    }

    // ── 5. Контроль: стовпець без залежних і місячний стовпець чернетки — затверджений місяць їх не чіпає ──

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Стовпець_без_залежних_і_місячний_стовпець_при_затвердженому_місяці_пишуться()
    {
        // fx-shared-value-edit-in-approved-month - a CHANGED DECISION of the owner, not a repaired test: the shared
        // column without dependents used to be written here (200); now the approved month refuses it. The month column
        // of a draft month is written as before.
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Free, 9m))).ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);

        var refused = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Free, 8m))).ConfigureAwait(true);
        Assert.Equal("DependentMonthsLocked", ReasonOf(refused));
        Assert.Equal("209901", JsonDocument.Parse(refused).RootElement.GetProperty("monthsText").GetString());
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", 10m))).ConfigureAwait(true);

        Assert.Equal([(Anchor, 9m)], await StoredAsync(s, Free).ConfigureAwait(true));
        Assert.Equal([(View, 10m)], await StoredAsync(s, "M10").ConfigureAwait(true));

        // Батч «без залежних + із залежними» відхиляється цілком: усе або нічого.
        var body = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Free, 11m), (Fuel, 12m)))
            .ConfigureAwait(true);
        Assert.Equal("DependentMonthsLocked", ReasonOf(body));
        Assert.Equal([(Anchor, 9m)], await StoredAsync(s, Free).ConfigureAwait(true));
    }

    // ── Q1 і R8: рік цілком поданий / цілком затверджений — стовпець із залежними проти стовпця без них ──

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Усі_місяці_подано_стовпець_із_залежними_пишеться_а_без_залежних_лишається_DocumentSubmitted()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        for (var month = 1; month <= 12; month++)
        {
            await SetStatusAsync(s, month, DocumentStatus.Submitted).ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 13m))).ConfigureAwait(true);
        var plain = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Free, 14m))).ConfigureAwait(true);

        Assert.Equal("DocumentSubmitted", ReasonOf(plain));
        Assert.Equal([(Anchor, 13m)], await StoredAsync(s, Fuel).ConfigureAwait(true));
        Assert.Empty(await StoredAsync(s, Free).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Усі_місяці_затверджено_із_залежними_DependentMonthsLocked_з_усіма_місяцями_без_залежних_DocumentApproved()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        for (var month = 1; month <= 12; month++)
        {
            await SetStatusAsync(s, month, DocumentStatus.Approved).ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        var dependent = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Fuel, 15m))).ConfigureAwait(true);
        var plain = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Free, 16m))).ConfigureAwait(true);

        Assert.Equal("DependentMonthsLocked", ReasonOf(dependent));
        Assert.Equal(
            Enumerable.Range(1, 12).Select(m => (Year * 100) + m),
            JsonDocument.Parse(dependent).RootElement.GetProperty("months").EnumerateArray().Select(m => m.GetInt32()));
        Assert.Equal("DocumentApproved", ReasonOf(plain));
        Assert.Empty(await StoredAsync(s, Fuel).ConfigureAwait(true));
    }

    // ── 6. WorkflowMode = None: старий Approved не блокує ──

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Версія_без_погодження_старий_затверджений_місяць_не_блокує()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)WorkflowMode.None} WHERE Id = {s.Doc.TemplateVersionId}")
                .ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 17m))).ConfigureAwait(true);

        Assert.Equal([(Anchor, 17m)], await StoredAsync(s, Fuel).ConfigureAwait(true));
    }

    // ── 7. Порядок причин: чужий замок рядка перемагає; незаблокований рядок — DependentMonthsLocked ──

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Рядок_заблокований_іншою_людиною_відповідає_RowLocked_а_сусідній_DependentMonthsLocked()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var now = DateTime.UtcNow;
            db.RowLocks.Add(RowLock.Create(
                s.Doc.DocumentId, View, null, s.Doc.SheetCode, s.TableCode, s.RowKeys[0],
                now.AddMinutes(-5), now.AddDays(1), s.LockerId, "B79", now));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        var locked = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, row: 0, (Fuel, 18m))).ConfigureAwait(true);
        var free = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, row: 1, (Fuel, 19m))).ConfigureAwait(true);

        Assert.Equal("RowLocked", ReasonOf(locked));
        Assert.False(JsonDocument.Parse(locked).RootElement.TryGetProperty("months", out _));
        Assert.Equal("DependentMonthsLocked", ReasonOf(free));
    }

    // ── 8. Порядок причин: людина без гранта на стовпець бачить NoGrant і не дізнається про місяці ──

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Користувач_без_гранта_на_стовпець_отримує_NoGrant_без_переліку_місяців()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        using var app = Boot();
        using var denied = await SignInAsync(app, s.ColumnDenied).ConfigureAwait(true);

        var body = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(denied, s, (Fuel, 20m))).ConfigureAwait(true);

        Assert.Equal("NoGrant", ReasonOf(body));
        Assert.False(JsonDocument.Parse(body).RootElement.TryGetProperty("months", out _));
        Assert.Empty(await StoredAsync(s, Fuel).ConfigureAwait(true));
    }

    // ── 9. Невидимий документ лишається 404 (стан місяців не розкривається) ──

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Невидимий_документ_лишається_404()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        using var app = Boot();
        using var stranger = await SignInAsync(app, s.Stranger).ConfigureAwait(true);

        var body = await ExpectAsync(app, HttpStatusCode.NotFound, PatchAsync(stranger, s, (Fuel, 21m))).ConfigureAwait(true);

        Assert.DoesNotContain("DependentMonthsLocked", body, StringComparison.Ordinal);
        Assert.DoesNotContain("209901", body, StringComparison.Ordinal);
        Assert.Empty(await StoredAsync(s, Fuel).ConfigureAwait(true));
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    // ── fx-missed-month-looks-current: an approved month whose formula reads a value of the month before it (an opening stock) ──

    /// <summary>
    /// November takes over the value of October, as the opening stock of a balance does, and November is approved. A person changes October
    /// in the product: either that is refused, or November is out of date. Its own number must not change.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    public async Task An_approved_month_that_takes_over_a_value_never_looks_current_after_it_changed()
    {
        const int Next = View + 1;
        var s = await ArrangeAsync().ConfigureAwait(true);
        await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(Next)).ConfigureAwait(true);
        await TakeOverAsync(s).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", 5m))).ConfigureAwait(true);
        await RecalculateAsync(app, s).ConfigureAwait(true);
        Assert.Equal(5m, await NumberOfAsync(s, Next).ConfigureAwait(true));
        Assert.False(await OutOfDateAsync(s, Next).ConfigureAwait(true));
        await SetStatusAsync(s, 11, DocumentStatus.Approved).ConfigureAwait(true);

        using var edit = await PatchAsync(client, s, ("M10", 7m)).ConfigureAwait(true);
        if (edit.StatusCode == HttpStatusCode.Forbidden)
        {
            Assert.Equal([(View, 5m)], await StoredAsync(s, "M10").ConfigureAwait(true));
            return;
        }

        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        await RecalculateAsync(app, s).ConfigureAwait(true);
        Assert.Equal([(View, 7m)], await StoredAsync(s, "M10").ConfigureAwait(true));
        Assert.Equal(5m, await NumberOfAsync(s, Next).ConfigureAwait(true));
        Assert.True(
            await OutOfDateAsync(s, Next).ConfigureAwait(true),
            "October was changed to 7 without a refusal, approved November still takes over 5 and looks current");
    }

    /// <summary>November = October, as an opening stock; a year sheet.</summary>
    private static async Task TakeOverAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, $"[{s.ColumnCodes["M10"]}]", ExpressionDialect.Template);
        formula.AssignColumn(s.ColumnIds["M11"]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds["M10"],
            filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync().ConfigureAwait(false);

        // A year sheet: every month keeps its own column, computed ones too.
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {s.Doc.TemplateVersionId}")
            .ConfigureAwait(false);
    }

    /// <summary>The number of November in the instance of a month.</summary>
    private static async Task<decimal?> NumberOfAsync(Scenario s, int period)
        => (await StoredAsync(s, "M11").ConfigureAwait(false)).Where(v => v.Period == period).Select(v => (decimal?)v.Value).SingleOrDefault();

    /// <summary>Waits until the worker of the host has done what the edit queued, in every month.</summary>
    private static async Task RecalculateAsync(EcrApiFactory app, Scenario s)
    {
        foreach (var month in Enumerable.Range(1, 12))
        {
            await DocumentRecalculationWait.UntilSettledAsync(app, s.Doc.DocumentId, (Year * 100) + month).ConfigureAwait(false);
        }
    }

    private static async Task<bool> OutOfDateAsync(Scenario s, int period)
    {
        await using var db = s.Builder.CreateContext();
        var store = new Ecr.Infrastructure.Persistence.DocumentCalcStatusStore(db);
        return (await store.StaleMonthsAsync(s.Doc.DocumentId, s.Doc.ProjectId, period, year: null, CancellationToken.None)
                   .ConfigureAwait(false)).Count > 0
               || (await store.ApprovedReadsChangedAsync(s.Doc.DocumentId, CancellationToken.None).ConfigureAwait(false))
                   .Any(m => m.PeriodKey == period)
               || await db.FormulaErrors.AsNoTracking()
                   .AnyAsync(e => e.DocumentId == s.Doc.DocumentId && e.PeriodKey == period
                                  && e.ErrorCode == Ecr.Domain.Entities.Calculations.FormulaError.ApprovedCode)
                   .ConfigureAwait(false);
    }

    // ── fx-shared-value-edit-in-approved-month: one approved month of the sheet blocks ANY shared value ──

    /// <summary>
    /// Owner's rule: with at least one approved month of the sheet a shared value (a column that is not per month, stored in
    /// the first month of the year) can be neither changed nor cleared, from any month - also when no formula reads it.
    /// The grid sends edit, paste and undo through this same request (origin <c>UserEdit</c>).
    /// </summary>
    /// <param name="approvedMonth">1 - the month that stores the value; 2 - another month.</param>
    /// <param name="clear">Clear the value instead of changing it.</param>
    /// <param name="view">The month the edit is sent from: 10, or 1 (the month that stores the value).</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    [InlineData(1, false, View)]
    [InlineData(1, true, View)]
    [InlineData(2, false, View)]
    [InlineData(2, true, View)]
    [InlineData(2, false, Anchor)]
    [InlineData(1, true, Anchor)]
    public async Task Approved_month_blocks_a_shared_value_that_nothing_reads(int approvedMonth, bool clear, int view)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Free, 5m))).ConfigureAwait(true);
        await SetStatusAsync(s, approvedMonth, DocumentStatus.Approved).ConfigureAwait(true);

        using var response = await PatchValueAsync(client, s, Free, clear ? null : "6", view).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal([(Anchor, 5m)], await StoredAsync(s, Free).ConfigureAwait(true));
    }

    /// <summary>Control: a month that is only submitted does not block a shared value.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    public async Task Submitted_month_does_not_block_a_shared_value_that_nothing_reads()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Submitted).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Free, 6m))).ConfigureAwait(true);

        Assert.Equal([(Anchor, 6m)], await StoredAsync(s, Free).ConfigureAwait(true));
    }

    /// <summary>
    /// No month approved: a shared value may be changed, and an optional one may be cleared. For a column the template marks
    /// as required the facts of today are pinned: an explicit empty value is refused by the cell validation, while a plain
    /// clear (<c>value: null</c>, what the Delete key sends) is ACCEPTED. The second is a gap against the owner's rule; it is
    /// the same for every table and layout and is not changed by this PR.
    /// </summary>
    /// <param name="required">The template marks the column as required.</param>
    /// <param name="explicitEmpty">The request says «empty on purpose» instead of a plain clear.</param>
    /// <param name="accepted">What the server answers today.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task Without_an_approved_month_emptying_a_shared_value_answers_as_today(
        bool required, bool explicitEmpty, bool accepted)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var columnId = s.ColumnIds[Free];
            await db.ColumnDefs.Where(c => c.Id == columnId)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.IsRequired, required)).ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Free, 5m))).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Free, 6m))).ConfigureAwait(true);

        using var response = await PatchValueAsync(client, s, Free, null, explicitEmpty: explicitEmpty).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        var stored = await StoredAsync(s, Free).ConfigureAwait(true);

        if (accepted)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
            Assert.Empty(stored);
        }
        else
        {
            Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}");
            Assert.Contains("ECR-CELL-0422", body, StringComparison.Ordinal);
            Assert.Equal([(Anchor, 6m)], stored);
        }
    }

    /// <summary>
    /// What happens today, pinned so that the owner can decide on facts: the cells of a NEW row keep the rule of the whole
    /// year (one month still in draft leaves the year open), so a row with a shared value is created while January is
    /// approved. This PR does not change it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    public async Task New_row_with_a_shared_value_is_still_created_while_a_month_is_approved()
    {
        const string NewKey = "NEWROW1";
        var s = await ArrangeAsync().ConfigureAwait(true);
        await SetStatusAsync(s, month: 1, DocumentStatus.Approved).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        using var response = await CreateRowAsync(client, s, NewKey, Free).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        await using var db = s.Builder.CreateContext();
        var columnId = s.ColumnIds[Free];
        var stored = await (
                from cell in db.CellValues.AsNoTracking()
                where cell.ColumnDefId == columnId
                join kept in db.TableRows.AsNoTracking()
                    on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = kept.PeriodKeyValue, R = kept.Id }
                where kept.RowKeyValue == NewKey && !kept.IsDeleted
                select new { cell.PeriodKeyValue, cell.ValueNumeric })
            .ToListAsync().ConfigureAwait(true);
        var only = Assert.Single(stored);
        Assert.Equal(7m, only.ValueNumeric);
    }

    /// <summary>
    /// The same rule through Excel import: a workbook of an open month cannot change a shared value once a month of the year
    /// is approved; without an approved month the same workbook is stored (control).
    /// </summary>
    /// <param name="approved">January is approved before the import.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_does_not_change_a_shared_value_once_a_month_is_approved(bool approved)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Free, 5m))).ConfigureAwait(true);
        if (approved)
        {
            await SetStatusAsync(s, month: 1, DocumentStatus.Approved).ConfigureAwait(true);
        }

        var answer = await ImportFreeAsync(app, client, s, 30m).ConfigureAwait(true);

        Assert.True(
            (await StoredAsync(s, Free).ConfigureAwait(true)).SequenceEqual([(Anchor, approved ? 5m : 30m)]), answer);
        if (approved)
        {
            Assert.Contains("DependentMonthsLocked", answer, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The rule is for people's edits: the recalculation still writes a computed cell of an open month (M12 = FUEL * 2) while
    /// January is approved and the shared value itself can no longer be edited.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    public async Task Recalculation_still_writes_a_computed_cell_while_a_month_is_approved()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 5m))).ConfigureAwait(true);

        // The edit queues jobs of its own in the worker of this host. They hold the lock of the document while they run, and a second
        // recalculation is put off (JobDeferredException), so the test's own run waits for their end; what they wrote is taken away.
        foreach (var month in Enumerable.Range(1, 12))
        {
            await DocumentRecalculationWait.UntilSettledAsync(app, s.Doc.DocumentId, (View / 100 * 100) + month).ConfigureAwait(true);
        }

        await using (var db = s.Builder.CreateContext())
        {
            var computed = s.ColumnIds["M12"];
            await db.CellValues.Where(c => c.ColumnDefId == computed).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        await SetStatusAsync(s, month: 1, DocumentStatus.Approved).ConfigureAwait(true);
        Assert.Empty(await StoredAsync(s, "M12").ConfigureAwait(true));

        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IFormulaRecalculationJob>().ExecuteAsync(
                new FormulaRecalculationRequest(
                    s.Doc.TableInstanceId, View,
                    [new DirtyCell(s.Doc.RowIds[0], s.ColumnIds[Fuel], PeriodKey: View, TableInstanceId: s.Doc.TableInstanceId)],
                    s.Doc.DocumentId),
                new NoProgress(), CancellationToken.None).ConfigureAwait(true);
        }

        Assert.Contains((View, 10m), await StoredAsync(s, "M12").ConfigureAwait(true));
        await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Fuel, 6m))).ConfigureAwait(true);
    }

    private sealed class NoProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Preview and apply of a workbook with one value of the shared column FREE; returns both answers as text.</summary>
    private static async Task<string> ImportFreeAsync(EcrApiFactory app, HttpClient client, Scenario s, decimal value)
    {
        int templateVersionId;
        await using (var db = s.Builder.CreateContext())
        {
            templateVersionId = await db.SheetDefs.AsNoTracking().Where(d => d.Id == s.Doc.SheetDefId)
                .Select(d => d.TemplateVersionId).SingleAsync().ConfigureAwait(false);
        }

        using var workbook = new XLWorkbook();
        workbook.Worksheets.Add("MAIN").Cell(2, 1).Value = value;
        var map = new ExcelWorkbookMap(
            s.Doc.DocumentId, View, templateVersionId,
            [
                new ExcelTableBlock(
                    s.Doc.TableInstanceId, s.Doc.TableDefId, s.TableCode, "MAIN", HeaderRow: 1,
                    Columns: [new ExcelColumnRef(s.ColumnIds[Free], s.ColumnCodes[Free], 1, false, null)],
                    Rows: [new ExcelRowRef(s.RowKeys[0], 2)]),
            ]);
        workbook.Worksheets.Add(ExcelWorkbookMap.SheetName).Cell(1, 1).Value =
            JsonSerializer.Serialize(map, MapJson);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        var import = $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/import";
        using var content = new MultipartFormDataContent();
        using var file = new ByteArrayContent(stream.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", "book.xlsx");
        using var preview = await client.PostAsync(new Uri($"{import}/preview", UriKind.Relative), content).ConfigureAwait(false);
        var previewBody = await preview.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(preview.StatusCode == HttpStatusCode.OK, $"preview: {preview.StatusCode}\n{previewBody}\n{app.ErrorsText}");

        var token = JsonDocument.Parse(previewBody).RootElement.GetProperty("previewToken").GetString();
        using var applied = await client.PostAsJsonAsync(
            new Uri($"{import}/apply", UriKind.Relative), new { previewToken = token }).ConfigureAwait(false);
        return $"preview: {previewBody}\napply {applied.StatusCode}: {await applied.Content.ReadAsStringAsync().ConfigureAwait(false)}";
    }

    /// <summary>
    /// Deleting a row erases its shared values, so an approved month refuses it as it refuses the edit. Controls: no month
    /// approved, and a row that holds no shared value.
    /// </summary>
    /// <param name="approved">January is approved before the row is deleted.</param>
    /// <param name="alias">The column the row holds a value in: shared, or of an open month.</param>
    /// <param name="deleted">The row is deleted.</param>
    /// <param name="kind">Kind of the periods of the project: the refusal names the first quarter as a quarter (J17).</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    [InlineData(true, Free, false)]
    [InlineData(false, Free, true)]
    [InlineData(true, "M10", true)]
    [InlineData(true, Free, false, PeriodKind.Quarterly)]
    public async Task Row_with_a_shared_value_is_not_deleted_once_a_month_is_approved(
        bool approved, string alias, bool deleted, PeriodKind kind = PeriodKind.Monthly)
    {
        const string NewKey = "NEWROW2";
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, CreateRowAsync(client, s, NewKey, alias)).ConfigureAwait(true);
        if (approved)
        {
            // Later than the row: the row is a part of what was approved.
            await SetStatusAsync(s, month: 1, DocumentStatus.Approved, at: DateTime.UtcNow.AddSeconds(1)).ConfigureAwait(true);
        }

        if (kind != PeriodKind.Monthly)
        {
            await using var project = s.Builder.CreateContext();
            await project.Projects.Where(p => p.Id == s.Doc.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, kind)).ConfigureAwait(true);
        }

        using var response = await client.DeleteAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/rows/{NewKey}", UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        await using var db = s.Builder.CreateContext();
        var alive = await db.TableRows.AsNoTracking().AnyAsync(r => r.RowKeyValue == NewKey && !r.IsDeleted
            && db.TableInstances.Any(i => i.Id == r.TableInstanceId && i.DocumentId == s.Doc.DocumentId)).ConfigureAwait(true);
        Assert.True(alive != deleted, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        if (!deleted)
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            // The value is of the whole year, not of a month: the reason, the months and the next step are its own.
            Assert.Contains("err.ECR-ROW-0409.sharedValueOfApprovedMonths", body, StringComparison.Ordinal);
            Assert.Contains(kind == PeriodKind.Quarterly ? $": Q1 {Year}" : $"01.{Year}", body, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The button «Add row»: POST of an empty row, then the shared value by PATCH. A row added after the approval may be
    /// filled in, corrected and deleted; a month approved AFTER the row was added protects it.
    /// </summary>
    /// <param name="alias">The shared column: nothing reads it, or a formula of the sheet does (B79).</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    [InlineData(Free)]
    [InlineData(Fuel)]
    public async Task Row_added_after_an_approval_is_filled_in_until_the_next_approval(string alias)
    {
        const string NewKey = "NEWROW3";
        var s = await ArrangeAsync().ConfigureAwait(true);
        await SetStatusAsync(s, month: 1, DocumentStatus.Approved).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.Created, client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId = s.Doc.TableInstanceId, rowKey = NewKey })).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchRowAsync(client, s, NewKey, alias, 7m, null)).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchRowAsync(client, s, NewKey, alias, 8m, 7m)).ConfigureAwait(true);

        await SetStatusAsync(s, month: 2, DocumentStatus.Approved, at: DateTime.UtcNow.AddSeconds(1)).ConfigureAwait(true);
        using (var refused = await PatchRowAsync(client, s, NewKey, alias, 9m, 8m).ConfigureAwait(true))
        {
            var body = await refused.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{refused.StatusCode}: {body}");
            Assert.Contains("\"reason\":\"DependentMonthsLocked\"", body, StringComparison.Ordinal);
            Assert.Contains($"\"monthsText\":\"{(Year * 100) + 2}\"", body, StringComparison.Ordinal);
        }

        await using (var db = s.Builder.CreateContext())
        {
            await db.ApprovalStates.Where(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == (Year * 100) + 2)
                .ExecuteDeleteAsync().ConfigureAwait(true);
        }

        using var deleted = await client.DeleteAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/rows/{NewKey}", UriKind.Relative)).ConfigureAwait(true);
        Assert.True(deleted.IsSuccessStatusCode, $"{deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync().ConfigureAwait(true)}");
    }

    /// <summary>
    /// January is approved after the save was decided and before it took the locks: the shared value that nothing reads is
    /// refused there. MUTATION: without <c>DependentInputWritten |= SharedYearInput</c> in PATCH it is written.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    public async Task Month_approved_between_the_decision_and_the_write_refuses_the_shared_value()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = Boot();
        var approvals = 0;
        using var racing = app.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            var registered = services.Last(d => d.ServiceType == typeof(IAccessDecisionService));
            services.Remove(registered);
            services.AddScoped(sp => AfterCellDecision.Wrap(
                (IAccessDecisionService)(registered.ImplementationFactory?.Invoke(sp)
                    ?? ActivatorUtilities.CreateInstance(sp, registered.ImplementationType!)),
                () => Interlocked.Increment(ref approvals) == 1
                    ? SetStatusAsync(s, month: 1, DocumentStatus.Approved)
                    : Task.CompletedTask));
        }));
        Environment.SetEnvironmentVariable(FlagVariable, "true");
        HttpClient client;
        try
        {
            client = racing.CreateClient();
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }

        using var _ = client;
        using (var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = s.Writer, password = Password }).ConfigureAwait(true))
        {
            Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        }

        var body = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Free, 9m))).ConfigureAwait(true);

        Assert.True(approvals > 0, "The save asked for no decision");
        Assert.Contains("\"reason\":\"DependentMonthsLocked\"", body, StringComparison.Ordinal);
        Assert.Contains($"\"monthsText\":\"{(Year * 100) + 1}\"", body, StringComparison.Ordinal);
    }

    /// <summary>PATCH of a shared cell of the row <paramref name="rowKey"/> with its real version, as the grid sends it.</summary>
    private static async Task<HttpResponseMessage> PatchRowAsync(
        HttpClient client, Scenario s, string rowKey, string alias, decimal value, decimal? seen)
    {
        await using var db = s.Builder.CreateContext();
        var version = await db.TableRows.AsNoTracking()
            .Where(r => r.TableInstanceId == s.Doc.TableInstanceId && r.RowKeyValue == rowKey && !r.IsDeleted)
            .Select(r => r.RowVersion).SingleAsync().ConfigureAwait(false);
        return await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Doc.TableInstanceId,
                periodKey = View,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey,
                        baseVersion = Convert.ToBase64String(version),
                        cells = new[] { new { columnCode = s.ColumnCodes[alias], value, expected = new { value = seen } } },
                    },
                },
            }).ConfigureAwait(false);
    }

    /// <summary>PATCH that creates a row (no base version) with the value 7 in one column.</summary>
    private static Task<HttpResponseMessage> CreateRowAsync(HttpClient client, Scenario s, string rowKey, string alias)
        => client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Doc.TableInstanceId,
                periodKey = View,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey,
                        baseVersion = (string?)null,
                        cells = new[] { new { columnCode = s.ColumnCodes[alias], value = (object)"7" } },
                    },
                },
            });

    /// <summary>PATCH of one cell of the first row sent from month <paramref name="view"/>; <c>null</c> clears the cell.</summary>
    private static async Task<HttpResponseMessage> PatchValueAsync(
        HttpClient client, Scenario s, string alias, string? value, int view = View, bool explicitEmpty = false)
    {
        string version;
        long instanceId;
        decimal? seen;
        await using (var db = s.Builder.CreateContext())
        {
            // The value the slice would show: from the row of the month the cell is kept in.
            var columnId = s.ColumnIds[alias];
            var key = s.RowKeys[0];
            seen = await (
                    from cell in db.CellValues.AsNoTracking()
                    where cell.ColumnDefId == columnId
                    join kept in db.TableRows.AsNoTracking()
                        on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = kept.PeriodKeyValue, R = kept.Id }
                    where kept.RowKeyValue == key && !kept.IsDeleted
                    orderby cell.PeriodKeyValue
                    select cell.ValueNumeric)
                .FirstOrDefaultAsync().ConfigureAwait(false);
            instanceId = await db.TableInstances.AsNoTracking()
                .Where(i => i.DocumentId == s.Doc.DocumentId && i.PeriodKeyValue == view && i.TableDefId == s.Doc.TableDefId)
                .Select(i => i.Id).SingleAsync().ConfigureAwait(false);
            var rowKey = s.RowKeys[0];
            version = Convert.ToBase64String(await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == view && r.TableInstanceId == instanceId && r.RowKeyValue == rowKey)
                .Select(r => r.RowVersion).SingleAsync().ConfigureAwait(false));
        }

        return await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = instanceId,
                periodKey = view,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKeys[0],
                        baseVersion = version,
                        cells = new[]
                        {
                            new
                            {
                                columnCode = s.ColumnCodes[alias], value = (object?)value, isEmpty = explicitEmpty,
                                expected = new { value = seen },
                            },
                        },
                    },
                },
            }).ConfigureAwait(false);
    }
}

public abstract partial class DependentMonthsTestsBase
{
    private protected sealed record Scenario(
        TestDocumentBuilder Builder, TestDocument Doc, string Writer, int WriterId, string ColumnDenied, string Stranger,
        int LockerId, IReadOnlyList<string> RowKeys, string TableCode,
        Dictionary<string, int> ColumnIds, Dictionary<string, string> ColumnCodes)
    {
        /// <summary>✎ Квіз 16.11: аркуш B, формула якого читає FUEL аркуша A (лише в сценарії «читач на іншому аркуші»).</summary>
        public (int Id, string Code, long CopyId)? ReaderSheet { get; init; }
    }
}

public sealed partial class DependentMonthsApiTests
{
    // ── 10. Квіз 16.11: формула ІНШОГО аркуша читає стовпець — його затверджений місяць блокує і названий ──

    /// <summary>
    /// ✎ Квіз 16.11 (людина: «будь-який затверджений місяць, що залежить від стовпця, блокує — і користувач має побачити
    /// чому»): FUEL аркуша A читає лише формула аркуша B. Затверджений березень B відхиляє правку FUEL з
    /// <c>sheets = [{ sheetCode: B, months: [209903] }]</c>, і зріз несе те саме для підказки сірої комірки. Затверджений
    /// січень САМОГО A не блокує (жодна формула A стовпець не читає). Контроль: березень B лише поданий — правка проходить.
    /// </summary>
    /// <remarks>⛔ МУТАЦІЇ (локально): у <c>AccessDecisionService.SliceContext.BlockingSheets</c> не брати
    /// <c>OtherSheetsApproved</c> — рядок <c>Approved</c> червоніє (200 замість 403); не кликати
    /// <c>OtherSheetsApprovedAsync</c> — те саме; у <c>DependentMonthsRule.Denied</c> не писати <c>sheets</c> — червоніє;
    /// у <c>GetTableSliceHandler.DependentMonthsOf</c> повернути <c>null</c> — червоніє твердження зрізу.</remarks>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    [InlineData(DocumentStatus.Approved, false)]
    [InlineData(DocumentStatus.Submitted, false)]
    [InlineData(DocumentStatus.Approved, true)]
    public async Task Формула_іншого_аркуша_читає_стовпець_його_затверджений_місяць_блокує_і_названий(
        DocumentStatus readerMarch, bool onCopy)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        var (readerId, readerCode, readerCopy) = s.ReaderSheet!.Value;

        // fx-shared-value-edit-in-approved-month (changed decision): an approved month of the OWN sheet now refuses the
        // shared column too, so the control (the reader's month only submitted) keeps the own January submitted.
        await SetStatusAsync(s, 1, readerMarch == DocumentStatus.Approved ? DocumentStatus.Approved : DocumentStatus.Submitted)
            .ConfigureAwait(true);

        // ✎ Квіз 16.11 (координатор): затверджений місяць КОПІЇ аркуша-читача — теж залежний затверджений місяць.
        await SetStatusAsync(s, 3, readerMarch, readerId, onCopy ? readerCopy : null).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        if (readerMarch != DocumentStatus.Approved)
        {
            await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 22m))).ConfigureAwait(true);
            Assert.Equal([(Anchor, 22m)], await StoredAsync(s, Fuel).ConfigureAwait(true));
            return;
        }

        var body = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Fuel, 23m))).ConfigureAwait(true);
        var root = JsonDocument.Parse(body).RootElement;

        Assert.Equal("DependentMonthsLocked", root.GetProperty("reason").GetString());
        Assert.Equal(ReaderMarch, root.GetProperty("months").EnumerateArray().Select(m => m.GetInt32()));
        var sheet = Assert.Single(root.GetProperty("sheets").EnumerateArray());
        Assert.Equal(readerCode, sheet.GetProperty("sheetCode").GetString());
        Assert.Equal(ReaderMarch, sheet.GetProperty("months").EnumerateArray().Select(m => m.GetInt32()));
        Assert.Empty(await StoredAsync(s, Fuel).ConfigureAwait(true));

        // Зріз: та сама причина й аркуш для підказки сірої комірки.
        var slice = await SliceAsync(client, s).ConfigureAwait(true);
        Assert.Equal(
            "DependentMonthsLocked",
            slice.GetProperty("cellPermissions").GetProperty($"{s.RowKeys[0]}:{s.ColumnCodes[Fuel]}").GetString());
        var hint = Assert.Single(slice.GetProperty("dependentMonths").GetProperty(s.ColumnCodes[Fuel]).EnumerateArray());
        Assert.Equal(readerCode, hint.GetProperty("sheetCode").GetString());
        Assert.Equal(ReaderMarch, hint.GetProperty("months").EnumerateArray().Select(m => m.GetInt32()));
    }

    // ── 11. F13 (AU): стовпець читає лише ІНШИЙ аркуш, а ВЕСЬ рік власного аркуша затверджено ──

    /// <summary>
    /// fx-row-delete-read-by-approved-month: deleting a row erases a shared value that a formula of another sheet reads, so the
    /// approved March of THAT sheet refuses it, as it refuses the edit. Controls: March only submitted, and a value nobody reads.
    /// </summary>
    /// <param name="readerMarch">State of March of the sheet that reads FUEL.</param>
    /// <param name="alias">The shared column the row holds a value in.</param>
    /// <param name="onCopy">The state is of a copy of that sheet.</param>
    /// <param name="deleted">The row is deleted.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-delete-read-by-approved-month")]
    [InlineData(DocumentStatus.Approved, Fuel, false, false)]
    [InlineData(DocumentStatus.Approved, Fuel, true, false)]
    [InlineData(DocumentStatus.Submitted, Fuel, false, true)]
    [InlineData(DocumentStatus.Approved, Free, false, true)]
    public async Task Row_whose_shared_value_another_sheet_reads_is_not_deleted_once_its_month_is_approved(
        DocumentStatus readerMarch, string alias, bool onCopy, bool deleted)
    {
        const string NewKey = "NEWROW3";
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        var (readerId, readerCode, readerCopy) = s.ReaderSheet!.Value;
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, CreateRowAsync(client, s, NewKey, alias)).ConfigureAwait(true);
        await SetStatusAsync(s, 3, readerMarch, readerId, onCopy ? readerCopy : null, at: DateTime.UtcNow.AddSeconds(1)).ConfigureAwait(true);

        using var response = await client.DeleteAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/rows/{NewKey}", UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        await using var db = s.Builder.CreateContext();
        var alive = await db.TableRows.AsNoTracking().AnyAsync(r => r.RowKeyValue == NewKey && !r.IsDeleted
            && db.TableInstances.Any(i => i.Id == r.TableInstanceId && i.DocumentId == s.Doc.DocumentId)).ConfigureAwait(true);
        Assert.True(alive != deleted, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        if (!deleted)
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            // The same refusal as for a month of the row's own sheet. March is open here, so the sheet to return it on is named.
            Assert.Contains("err.ECR-ROW-0409.sharedValueOfApprovedMonths", body, StringComparison.Ordinal);
            // fx-names-in-refusals: by its name, as the person knows it.
            Assert.Contains($"\"months\":\"{readerCode}: 03.{Year}\"", body, StringComparison.Ordinal);
            Assert.Contains($"\"sheetMonths\":\"Reader sheet: 03.{Year}\"", body, StringComparison.Ordinal);
            var detail = JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString();
            Assert.Contains("Reader sheet", detail, StringComparison.Ordinal);
            Assert.DoesNotContain(readerCode, detail, StringComparison.Ordinal);
        }
    }

    /// <summary>The sheet that shows the value is hidden from the person: the refusal gives neither its name nor its code.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-names-in-refusals")]
    public async Task Row_shown_by_a_hidden_sheet_is_refused_without_naming_the_sheet()
    {
        const string NewKey = "NEWROW4";
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        var (readerId, readerCode, _) = s.ReaderSheet!.Value;
        await using (var db = s.Builder.CreateContext())
        {
            var role = await db.RoleAssignments.Where(a => a.UserId == s.WriterId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Sheet, readerId, GrantLevel.Write, isDeny: true));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, CreateRowAsync(client, s, NewKey, Fuel)).ConfigureAwait(true);
        await SetStatusAsync(s, 3, DocumentStatus.Approved, readerId, null, at: DateTime.UtcNow.AddSeconds(1)).ConfigureAwait(true);

        using var response = await client.DeleteAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/rows/{NewKey}", UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.Conflict, body);
        Assert.Contains("err.ECR-ROW-0409.sharedValueOfApprovedMonthsHidden", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Reader sheet", body, StringComparison.Ordinal);
        Assert.DoesNotContain(readerCode, body, StringComparison.Ordinal);
    }

    /// <summary>
    /// fx-delete-row-hidden-and-visible: months the person sees and months they do not see show the value. The first refusal says
    /// both, or returning the visible ones earns a second refusal.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Row_shown_by_visible_and_hidden_months_is_refused_saying_both_at_once()
    {
        const string NewKey = "NEWROW5";
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        var (readerId, readerCode, _) = s.ReaderSheet!.Value;
        await using (var db = s.Builder.CreateContext())
        {
            var role = await db.RoleAssignments.Where(a => a.UserId == s.WriterId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Sheet, readerId, GrantLevel.Write, isDeny: true));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, CreateRowAsync(client, s, NewKey, Fuel)).ConfigureAwait(true);
        await SetStatusAsync(s, 3, DocumentStatus.Approved, readerId, null, at: DateTime.UtcNow.AddSeconds(1)).ConfigureAwait(true);
        await SetStatusAsync(s, 4, DocumentStatus.Approved, at: DateTime.UtcNow.AddSeconds(1)).ConfigureAwait(true);

        using var response = await client.DeleteAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/rows/{NewKey}", UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.Conflict, body);
        Assert.Contains("err.ECR-ROW-0409.sharedValueOfApprovedMonthsAndHidden", body, StringComparison.Ordinal);
        Assert.Contains($"04.{Year}", body, StringComparison.Ordinal);
        Assert.DoesNotContain($"03.{Year}", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Reader sheet", body, StringComparison.Ordinal);
        Assert.DoesNotContain(readerCode, body, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ F13 AU (B79): затверджені значення не змінюються. Власний аркуш A затверджено за всі 12 місяців, FUEL читає лише
    /// формула аркуша B (у B нічого не затверджено). Поблажка «стовпець із залежними не замикається річним агрегатом»
    /// діє лише для ПОДАНОГО року або коли стовпець читає формула самого A; тут зріз, PATCH і запис згоджуються на
    /// <c>DocumentApproved</c> — як FREE, і нічого не записано. Контроль тим самим входом: рік A лише ПОДАНИЙ — FUEL
    /// пишеться (поблажка для поданих лишається), FREE — <c>DocumentSubmitted</c>.
    /// </summary>
    /// <remarks>⛔ МУТАЦІЯ (AU): в <c>AccessDecisionService.Decide</c> зводити до <c>Draft</c> і <c>Approved</c> без умови
    /// <c>OwnSheetReads</c> — рядок <c>Approved</c> червоніє (зріз без причини, PATCH 403 лише під замком).</remarks>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    [InlineData(DocumentStatus.Approved)]
    [InlineData(DocumentStatus.Submitted)]
    public async Task Читач_лише_на_іншому_аркуші_а_власний_рік_затверджено_стовпець_замкнений_DocumentApproved(
        DocumentStatus ownYear)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        for (var month = 1; month <= 12; month++)
        {
            await SetStatusAsync(s, month, ownYear).ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        if (ownYear == DocumentStatus.Submitted)
        {
            Assert.Null(await SliceReasonAsync(client, s, Fuel).ConfigureAwait(true));
            await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 24m))).ConfigureAwait(true);
            Assert.Equal([(Anchor, 24m)], await StoredAsync(s, Fuel).ConfigureAwait(true));
            Assert.Equal("DocumentSubmitted", await SliceReasonAsync(client, s, Free).ConfigureAwait(true));
            return;
        }

        // Зріз: FUEL сірий з тією ж причиною, що й FREE, без підказки місяців (жоден місяць-читач не затверджений).
        Assert.Equal("DocumentApproved", await SliceReasonAsync(client, s, Fuel).ConfigureAwait(true));
        Assert.Equal("DocumentApproved", await SliceReasonAsync(client, s, Free).ConfigureAwait(true));

        var body = await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, (Fuel, 25m))).ConfigureAwait(true);
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal("DocumentApproved", root.GetProperty("reason").GetString());
        Assert.False(root.TryGetProperty("months", out _));
        Assert.Empty(await StoredAsync(s, Fuel).ConfigureAwait(true));
    }

    /// <summary>Тіло зрізу таблиці документа (перший екземпляр — перегляд 209910).</summary>
    private static async Task<JsonElement> SliceAsync(HttpClient client, Scenario s)
    {
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/tables/{s.Doc.TableInstanceId.ToString(CultureInfo.InvariantCulture)}",
            UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"GET зрізу: {response.StatusCode}\n{text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}

public abstract partial class DependentMonthsTestsBase
{
    /// <summary>Хост із маршрутизацією місячних стовпців: змінна оточення діє лише на час його старту.</summary>
    private protected EcrApiFactory Boot(
        Action<IServiceCollection>? services = null, bool databaseQueue = false, int? shutdownSeconds = null)
    {
        var settings = new Dictionary<string, string>();
        if (databaseQueue)
        {
            settings["Jobs:Queue:Mode"] = "Database";
        }

        if (shutdownSeconds is { } limit)
        {
            settings["Jobs:ShutdownTimeoutSeconds"] = limit.ToString(CultureInfo.InvariantCulture);
        }

        Environment.SetEnvironmentVariable(FlagVariable, "true");
        try
        {
            var app = new EcrApiFactory(sql)
            {
                ExtraServices = services,
                Settings = settings,
            };
            using var warm = app.CreateClient();
            return app;
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }
    }

    private protected static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private protected static async Task<string> ExpectAsync(EcrApiFactory app, HttpStatusCode expected, Task<HttpResponseMessage> call)
    {
        using var response = await call.ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        Assert.True(
            response.StatusCode == expected,
            $"{(int)response.StatusCode} замість {(int)expected}\n{body}\n{app.ErrorsText}");

        return body;
    }

    private protected static string ReasonOf(string body)
    {
        var root = JsonDocument.Parse(body).RootElement;
        return root.TryGetProperty("reason", out var reason)
            ? reason.GetString() ?? string.Empty
            : $"немає reason у відповіді: {body}";
    }

    private protected static Task<HttpResponseMessage> PatchAsync(HttpClient client, Scenario s, params (string Alias, decimal Value)[] cells)
        => PatchAsync(client, s, row: 0, cells);

    /// <summary>PATCH з перегляду 209910; версія рядка — з бази (користувач без доступу зрізу не прочитає).</summary>
    private protected static async Task<HttpResponseMessage> PatchAsync(
        HttpClient client, Scenario s, int row, params (string Alias, decimal Value)[] cells)
    {
        string version;
        var seen = new Dictionary<string, decimal?>();
        await using (var db = s.Builder.CreateContext())
        {
            var rowId = s.Doc.RowIds[row];
            version = Convert.ToBase64String(await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == View && r.Id == rowId)
                .Select(r => r.RowVersion).SingleAsync().ConfigureAwait(false));

            // The value the slice would show: from the row of the month the cell is kept in.
            var rowKey = s.RowKeys[row];
            foreach (var (alias, _) in cells)
            {
                var columnId = s.ColumnIds[alias];
                seen[alias] = await (
                        from cell in db.CellValues.AsNoTracking()
                        where cell.ColumnDefId == columnId
                        join kept in db.TableRows.AsNoTracking()
                            on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = kept.PeriodKeyValue, R = kept.Id }
                        where kept.RowKeyValue == rowKey && !kept.IsDeleted
                        orderby cell.PeriodKeyValue
                        select cell.ValueNumeric)
                    .FirstOrDefaultAsync().ConfigureAwait(false);
            }
        }

        return await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Doc.TableInstanceId,
                periodKey = View,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKeys[row],
                        baseVersion = version,
                        cells = cells.Select(c => new
                        {
                            columnCode = s.ColumnCodes[c.Alias],
                            value = (object)c.Value.ToString(CultureInfo.InvariantCulture),
                            expected = new { value = seen[c.Alias] },
                        }).ToArray(),
                    },
                },
            }).ConfigureAwait(false);
    }

    /// <summary>Причина заборони комірки першого рядка в зрізі (<c>null</c> — редагується).</summary>
    private protected static async Task<string?> SliceReasonAsync(HttpClient client, Scenario s, string alias)
    {
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/tables/{s.Doc.TableInstanceId.ToString(CultureInfo.InvariantCulture)}",
            UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"GET зрізу: {response.StatusCode}\n{text}");

        var permissions = JsonDocument.Parse(text).RootElement.GetProperty("cellPermissions");
        return permissions.TryGetProperty($"{s.RowKeys[0]}:{s.ColumnCodes[alias]}", out var reason)
            ? reason.GetString()
            : null;
    }

    /// <summary>Фізичні комірки колонки в усіх екземплярах таблиці документа: (період, значення).</summary>
    private protected static async Task<List<(int Period, decimal Value)>> StoredAsync(Scenario s, string alias)
    {
        await using var db = s.Builder.CreateContext();
        var columnId = s.ColumnIds[alias];
        var rows = await (
                from cell in db.CellValues.AsNoTracking()
                where cell.ColumnDefId == columnId && cell.TableDefId == s.Doc.TableDefId && cell.ValueNumeric != null
                join row in db.TableRows.AsNoTracking()
                    on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = row.PeriodKeyValue, R = row.Id }
                join instance in db.TableInstances.AsNoTracking()
                    on new { P = row.PeriodKeyValue, I = row.TableInstanceId } equals new { P = instance.PeriodKeyValue, I = instance.Id }
                where instance.DocumentId == s.Doc.DocumentId
                orderby cell.PeriodKeyValue
                select new { cell.PeriodKeyValue, Value = cell.ValueNumeric!.Value })
            .ToListAsync().ConfigureAwait(false);

        return [.. rows.Select(r => (r.PeriodKeyValue, r.Value))];
    }

    /// <summary>Стан аркуша місяця <paramref name="month"/> року 2099 (оригінал аркуша, без копії).</summary>
    /// <param name="s">Сценарій.</param>
    /// <param name="month">Місяць 2099.</param>
    /// <param name="status">Стан.</param>
    /// <param name="sheetDefId">Аркуш; <c>null</c> — аркуш таблиці сценарію (A).</param>
    /// <param name="copyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="at">When the sheet was approved; by default before every row the test adds.</param>
    private protected static async Task SetStatusAsync(
        Scenario s, int month, DocumentStatus status, int? sheetDefId = null, long? copyId = null, DateTime? at = null)
    {
        if (status == DocumentStatus.Draft)
        {
            return;
        }

        Assert.InRange(month, 1, 12);
        await using var db = s.Builder.CreateContext();
        var state = new ApprovalState(s.Doc.DocumentId, sheetDefId ?? s.Doc.SheetDefId, (Year * 100) + month, copyId);
        state.Submit(s.WriterId, Now);
        if (status == DocumentStatus.Approved)
        {
            state.Approve(s.WriterId, at ?? Now);
        }
        else if (status == DocumentStatus.Rejected)
        {
            state.Reject(s.WriterId, "B79", Now);
        }

        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Документ року 2099 з таблицею «місяці в колонках» (екземпляри 01, 02, 10; перегляд — 10, якір — 01), усі місяці
    /// календаря відкриті; формула місячного стовпця M12 читає загальний стовпець FUEL; FREE ніхто не читає.
    /// </summary>
    /// <param name="readerOnOtherSheet">
    /// ✎ Квіз 16.11: FUEL читає НЕ формула аркуша A, а формула аркуша B тієї ж версії (окрема таблиця B).
    /// </param>
    /// <param name="rows">Rows of the table.</param>
    private protected async Task<Scenario> ArrangeAsync(bool readerOnOtherSheet = false, int rows = 2)
    {
        (int Id, string Code, long CopyId)? readerSheet = null;
        long readerCopyId = 0;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            View, columnCount: 3, rowCount: rows, rowMode: TableRowMode.Mixed,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);

        var columnIds = new Dictionary<string, int> { [Fuel] = doc.ColumnDefIds[1], [Free] = doc.ColumnDefIds[2] };
        var columnCodes = new Dictionary<string, string>();
        string tableCode;
        List<string> rowKeys;

        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));

            for (var m = 1; m <= 12; m++)
            {
                var key = (Year * 100) + m;
                var period = key == View
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == View).ConfigureAwait(false)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(Year, m, 1), new DateOnly(Year, m, DateTime.DaysInMonth(Year, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId)
                .ToDictionaryAsync(c => c.Id).ConfigureAwait(false);
            columnCodes[Fuel] = columns[columnIds[Fuel]].Code;
            columnCodes[Free] = columns[columnIds[Free]].Code;
            for (var m = 1; m <= 12; m++)
            {
                columnIds[$"M{m}"] = doc.MonthColumnDefIds[m - 1];
                columnCodes[$"M{m}"] = columns[doc.MonthColumnDefIds[m - 1]].Code;
            }

            tableCode = (await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId).ConfigureAwait(false)).Code;
            rowKeys = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == View && r.TableInstanceId == doc.TableInstanceId)
                .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(false);

            if (readerOnOtherSheet)
            {
                // ✎ Квіз 16.11: аркуш B з таблицею й формулою стовпця, ребро якої читає FUEL таблиці аркуша A.
                var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
                var sheetB = new SheetDef(
                    doc.TemplateVersionId, EcrCode.Create($"SHB{tag}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader sheet" }), 2);
                db.SheetDefs.Add(sheetB);
                await db.SaveChangesAsync().ConfigureAwait(false);

                var tableB = new TableDef(
                    sheetB.Id, EcrCode.Create($"TBB{tag}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader table" }), 1,
                    TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
                db.TableDefs.Add(tableB);
                await db.SaveChangesAsync().ConfigureAwait(false);

                var readerColumn = new ColumnDef(
                    tableB.Id, EcrCode.Create($"RB{tag}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader" }), 1, CellDataType.Formula);
                db.ColumnDefs.Add(readerColumn);
                var originalB = new DocumentSheet(doc.DocumentId, sheetB.Id);
                db.DocumentSheets.Add(originalB);
                await db.SaveChangesAsync().ConfigureAwait(false);
                var copyB = originalB.CreateCopy(2);
                db.DocumentSheets.Add(copyB);
                await db.SaveChangesAsync().ConfigureAwait(false);
                readerCopyId = copyB.Id;

                var readerFormula = new FormulaDef(tableB.Id, FormulaScope.Column, "0", ExpressionDialect.Template);
                readerFormula.AssignColumn(readerColumn.Id);
                db.FormulaDefs.Add(readerFormula);
                await db.SaveChangesAsync().ConfigureAwait(false);

                db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                    readerFormula.Id, dependsOnKind: 0, doc.TableDefId, rowKey: null, columnIds[Fuel],
                    filterJson: null, periodOffset: null, sortOrder: 0));
                await db.SaveChangesAsync().ConfigureAwait(false);
                readerSheet = (sheetB.Id, sheetB.Code, readerCopyId);
            }
            else
            {
                // Формула M12 = FUEL * 2 і її ребро в графі версії: саме воно робить FUEL стовпцем із залежними.
                var formula = new FormulaDef(
                    doc.TableDefId, FormulaScope.Column, $"[{columnCodes[Fuel]}] * 2", ExpressionDialect.Template);
                formula.AssignColumn(doc.MonthColumnDefIds[11]);
                db.FormulaDefs.Add(formula);
                await db.SaveChangesAsync().ConfigureAwait(false);

                db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                    formula.Id, dependsOnKind: 0, doc.TableDefId, rowKey: null, columnIds[Fuel],
                    filterJson: null, periodOffset: null, sortOrder: 0));
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }

        int writerId;
        int lockerId;
        string writer;
        string columnDenied;
        string stranger;
        await using (var db = builder.CreateContext())
        {
            async Task<(int Id, string Name)> UserAsync(string prefix, GrantLevel? level, int? denyColumn)
            {
                var name = $"{prefix}_{Guid.NewGuid():N}"[..20];
                var user = new User(name, name, AuthProvider.Local);
                user.SetPassword(new PasswordHasher().Hash(Password));
                db.Users.Add(user);

                var role = new Role(
                    EcrCode.Create($"B79{Guid.NewGuid():N}"[..14]),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "B79 dependent months" }));
                db.Roles.Add(role);
                await db.SaveChangesAsync().ConfigureAwait(false);

                db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
                db.RolePermissions.Add(new RolePermission(role.Id, "Document.Import"));
                db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
                if (level is { } granted)
                {
                    db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, granted));
                }

                if (denyColumn is { } column)
                {
                    db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Column, column, GrantLevel.None, isDeny: true));
                }

                await db.SaveChangesAsync().ConfigureAwait(false);
                return (user.Id, name);
            }

            (writerId, writer) = await UserAsync("b79w", GrantLevel.Submit, denyColumn: null).ConfigureAwait(false);
            (_, columnDenied) = await UserAsync("b79d", GrantLevel.Write, columnIds[Fuel]).ConfigureAwait(false);
            (_, stranger) = await UserAsync("b79s", level: null, denyColumn: null).ConfigureAwait(false);
            (lockerId, _) = await UserAsync("b79l", GrantLevel.Read, denyColumn: null).ConfigureAwait(false);
        }

        foreach (var month in new[] { 1, 2 })
        {
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey((Year * 100) + month)).ConfigureAwait(false);
        }

        return new Scenario(
            builder, doc, writer, writerId, columnDenied, stranger, lockerId, rowKeys, tableCode, columnIds, columnCodes)
        {
            ReaderSheet = readerSheet,
        };
    }
}

public sealed partial class DependentMonthsApiTests
{
}

/// <summary>The real access service; runs an action after each answer about cells to edit.</summary>
public class AfterCellDecision : System.Reflection.DispatchProxy
{
    private IAccessDecisionService _inner = null!;
    private Func<Task> _hook = null!;

    /// <summary>Wraps the service.</summary>
    public static IAccessDecisionService Wrap(IAccessDecisionService inner, Func<Task> hook)
    {
        var proxy = Create<IAccessDecisionService, AfterCellDecision>();
        var self = (AfterCellDecision)(object)proxy;
        self._inner = inner;
        self._hook = hook;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var result = targetMethod.Invoke(_inner, args);
        return targetMethod.Name.StartsWith("CanEditCells", StringComparison.Ordinal)
            ? result switch
            {
                Task<IReadOnlyDictionary<CellAddress, EditDecision>> one => ThenAsync(one),
                Task<IReadOnlyDictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>> many => ThenAsync(many),
                _ => result,
            }
            : result;
    }

    private async Task<T> ThenAsync<T>(Task<T> decisions)
    {
        var found = await decisions.ConfigureAwait(false);
        await _hook().ConfigureAwait(false);
        return found;
    }
}
