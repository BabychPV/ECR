// tests/Ecr.Api.Tests/ApproverEditHttpFlowTests.cs
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// P-1201-SUBMIT-LOCK (рішення людини 01.12; скасовує D-442/D-445) наскрізно через HTTP: після <c>Submit</c> аркуш замкнений
/// для ВСІХ — автора, стороннього, менеджера і погоджувача поточного кроку, у сітці й у книзі Excel. Правка — лише після
/// Reject/Recall/Reopen. Підказка <c>GET …/approver-edit</c> і далі відповідає «чи може вирішувати».
/// </summary>
/// <remarks>
/// Мутаційні докази (у локальному worktree, не комітяться): <c>EditRules.CanEdit</c> без <c>case Submitted</c> — червоніє
/// матриця й перегляд імпорту; <c>ApproverEditRule</c> завжди <c>false</c> — червоніє підказка;
/// <c>ApproveSheetHandler</c> без <c>ApprovalSnapshotRefresh.RefreshAsync</c> — червоніє «зріз затвердження».
/// </remarks>
[Collection("SqlServer")]
public sealed class ApproverEditHttpFlowTests(SqlServerFixture sql)
{
    private const string Password = "Approver-Edit-D442!";

    private static readonly TimeZoneInfo SiteZone = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();
    private static readonly JsonSerializerOptions MapJson = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "P-1201-SUBMIT-LOCK")]
    [Trait("Requirement", "ФВ-5.17")]
    public async Task Поданий_аркуш_не_править_ніхто_а_відхилення_відкриває(bool withRoute)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var submitter = await NewUserAsync(s, GrantLevel.Submit).ConfigureAwait(true);
        var first = await NewUserAsync(s, GrantLevel.Approve).ConfigureAwait(true);
        var second = await NewUserAsync(s, GrantLevel.Approve).ConfigureAwait(true);
        var manager = await NewUserAsync(s, GrantLevel.Manage).ConfigureAwait(true);
        var outsider = await NewUserAsync(s, GrantLevel.Write).ConfigureAwait(true);
        if (withRoute)
        {
            await RouteAsync(s, first.RoleId, second.RoleId).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var author = await SignInAsync(app, submitter.Name).ConfigureAwait(true);
        using var firstClient = await SignInAsync(app, first.Name).ConfigureAwait(true);
        using var secondClient = await SignInAsync(app, second.Name).ConfigureAwait(true);
        using var managerClient = await SignInAsync(app, manager.Name).ConfigureAwait(true);
        using var outsiderClient = await SignInAsync(app, outsider.Name).ConfigureAwait(true);

        var column = await NumberColumnCodeAsync(author, s).ConfigureAwait(true);
        var rowKey = $"AE{Guid.NewGuid():N}"[..12];

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(author, s, rowKey, column, 10m, null)).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.NoContent, WorkflowAsync(app, author, s, "submit")).ConfigureAwait(true);

        foreach (var (client, who) in new[]
                 {
                     (author, "автор"), (firstClient, "погоджувач"), (secondClient, "другий погоджувач"),
                     (managerClient, "менеджер"), (outsiderClient, "сторонній"),
                 })
        {
            // Значення наявного рядка, а не лише рішення: PATCH = сітка.
            var denied = await ExpectAsync(
                    app, HttpStatusCode.Forbidden,
                    PatchAsync(client, s, rowKey, column, 99m, await RowVersionAsync(client, s, rowKey).ConfigureAwait(true)))
                .ConfigureAwait(true);
            Assert.True(ReasonOf(denied) == nameof(EditDenyReason.DocumentSubmitted), $"{who}: {denied}");
        }

        Assert.Equal(10m, await StoredValueAsync(s, rowKey).ConfigureAwait(true));
        Assert.Equal(DocumentStatus.Submitted, await StatusAsync(s).ConfigureAwait(true));

        // Кнопки Approve/Reject погоджувача живі: підказка «може вирішувати» не змінилася, Reject відкриває аркуш.
        Assert.True(await CanApproverEditAsync(app, firstClient, s).ConfigureAwait(true));
        await ExpectAsync(app, HttpStatusCode.NoContent, DecideAsync(app, firstClient, s, approved: false)).ConfigureAwait(true);
        Assert.Equal(DocumentStatus.Rejected, await StatusAsync(s).ConfigureAwait(true));

        await ExpectAsync(
                app, HttpStatusCode.OK,
                PatchAsync(author, s, rowKey, column, 11m, await RowVersionAsync(author, s, rowKey).ConfigureAwait(true)))
            .ConfigureAwait(true);
        Assert.Equal(11m, await StoredValueAsync(s, rowKey).ConfigureAwait(true));
        Assert.Equal(
            (CellChangeOrigins.UserEdit, await UserIdAsync(s, submitter.Name).ConfigureAwait(true)),
            await LastChangeAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// Зріз при затвердженні знімається заново, коли значення поданого аркуша змінилося після подання (перерахунок), —
    /// це правило D-442 лишилося: правити подане не можна, а рахувати сервер може.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-442")]
    public async Task Затвердження_знімає_новий_зріз_коли_значення_змінилося_після_подання()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var submitter = await NewUserAsync(s, GrantLevel.Submit).ConfigureAwait(true);
        var approver = await NewUserAsync(s, GrantLevel.Approve).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var author = await SignInAsync(app, submitter.Name).ConfigureAwait(true);
        using var approverClient = await SignInAsync(app, approver.Name).ConfigureAwait(true);

        var column = await NumberColumnCodeAsync(author, s).ConfigureAwait(true);
        var rowKey = $"AS{Guid.NewGuid():N}"[..12];
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(author, s, rowKey, column, 7m, null)).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.NoContent, WorkflowAsync(app, author, s, "submit")).ConfigureAwait(true);

        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE c SET ValueNumeric = 12
                 FROM doc.CellValue c JOIN doc.TableRow r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                 WHERE c.PeriodKey = {s.PeriodKey} AND r.TableInstanceId = {s.Document.TableInstanceId}
                   AND r.RowKey = {rowKey} AND c.ColumnDefId = {s.Document.ColumnDefIds[1]}
                 """).ConfigureAwait(true);
        }

        await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(app, approverClient, s)).ConfigureAwait(true);

        var snapshots = await SnapshotsAsync(s).ConfigureAwait(true);
        Assert.Equal(2, snapshots.Count);
        Assert.Equal(12m, CellValue(snapshots[^1], s));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-442")]
    public async Task Затвердження_без_правок_погоджувача_нового_зрізу_не_дає()
    {
        // Без маршруту погоджувач — той, кому `CanApprove` дозволяє (грант Approve): затвердження одноетапне.
        var s = await ArrangeAsync().ConfigureAwait(true);
        var submitter = await NewUserAsync(s, GrantLevel.Submit).ConfigureAwait(true);
        var approver = await NewUserAsync(s, GrantLevel.Approve).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var author = await SignInAsync(app, submitter.Name).ConfigureAwait(true);
        using var approverClient = await SignInAsync(app, approver.Name).ConfigureAwait(true);

        var column = await NumberColumnCodeAsync(author, s).ConfigureAwait(true);
        var rowKey = $"AN{Guid.NewGuid():N}"[..12];

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(author, s, rowKey, column, 7m, null)).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.NoContent, WorkflowAsync(app, author, s, "submit")).ConfigureAwait(true);
        var submitted = await SnapshotsAsync(s).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(app, approverClient, s)).ConfigureAwait(true);

        Assert.Equal(DocumentStatus.Approved, await StatusAsync(s).ConfigureAwait(true));
        Assert.Equal(submitted, await SnapshotsAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// P-1201-SUBMIT-LOCK: Excel-імпорт поданого аркуша не пише ніхто (D-445 скасовано). Перегляд після подання — відмова
    /// <c>DocumentSubmitted</c> кожному; план, побудований на чернетці, застосування відхиляє; перерахунку не поставлено.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "P-1201-SUBMIT-LOCK")]
    [Trait("Requirement", "ФВ-4.3")]
    public async Task Імпорт_поданого_аркуша_відмовляє_всім_у_перегляді_і_застосуванні()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var submitter = await NewUserAsync(s, GrantLevel.Submit, "Document.Import").ConfigureAwait(true);
        var first = await NewUserAsync(s, GrantLevel.Approve, "Document.Import").ConfigureAwait(true);
        var outsider = await NewUserAsync(s, GrantLevel.Write, "Document.Import").ConfigureAwait(true);
        await RouteAsync(s, first.RoleId).ConfigureAwait(true);

        var recalculations = new ConcurrentQueue<string>();
        using var app = App(recalculations);
        using var author = await SignInAsync(app, submitter.Name).ConfigureAwait(true);
        using var firstClient = await SignInAsync(app, first.Name).ConfigureAwait(true);
        using var outsiderClient = await SignInAsync(app, outsider.Name).ConfigureAwait(true);
        var everyone = new[] { (author, "автор"), (firstClient, "погоджувач"), (outsiderClient, "сторонній") };

        var column = await NumberColumnCodeAsync(author, s).ConfigureAwait(true);
        var rowKey = $"AI{Guid.NewGuid():N}"[..12];
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(author, s, rowKey, column, 10m, null)).ConfigureAwait(true);

        var draftPlans = new List<(HttpClient Client, JsonElement Plan, string Who)>();
        foreach (var (client, who) in everyone)
        {
            var plan = await PreviewAsync(app, client, s, Book(s, column, rowKey, 55m)).ConfigureAwait(true);
            Assert.Equal(1, plan.GetProperty("changes").GetArrayLength());
            draftPlans.Add((client, plan, who));
        }

        await ExpectAsync(app, HttpStatusCode.NoContent, WorkflowAsync(app, author, s, "submit")).ConfigureAwait(true);
        recalculations.Clear();

        foreach (var (client, who) in everyone)
        {
            var preview = await PreviewAsync(app, client, s, Book(s, column, rowKey, 77m)).ConfigureAwait(true);
            AssertRejected(preview, rowKey, EditDenyReason.DocumentSubmitted, who);
        }

        foreach (var (client, plan, who) in draftPlans)
        {
            var denied = await ExpectAsync(app, HttpStatusCode.Forbidden, ApplyAsync(client, s, plan)).ConfigureAwait(true);
            Assert.True(denied.Contains(nameof(EditDenyReason.DocumentSubmitted), StringComparison.Ordinal), $"{who}: {denied}");
        }

        Assert.Equal(10m, await StoredValueAsync(s, rowKey).ConfigureAwait(true));
        Assert.Equal(DocumentStatus.Submitted, await StatusAsync(s).ConfigureAwait(true));
        Assert.Empty(recalculations);
    }

    /// <summary>
    /// PM-PASS-A-P3 п.4: застосування плану погоджувача НЕ поточного кроку (перегляд має відхилену комірку
    /// <c>DocumentSubmitted</c>) - відмова, а не 200 з <c>appliedCells: 0</c>; значення не змінилося.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-445")]
    public async Task Застосування_плану_погоджувача_не_поточного_кроку_відмовляє()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var submitter = await NewUserAsync(s, GrantLevel.Submit).ConfigureAwait(true);
        var first = await NewUserAsync(s, GrantLevel.Approve, "Document.Import").ConfigureAwait(true);
        var second = await NewUserAsync(s, GrantLevel.Approve, "Document.Import").ConfigureAwait(true);
        await RouteAsync(s, first.RoleId, second.RoleId).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var author = await SignInAsync(app, submitter.Name).ConfigureAwait(true);
        using var secondClient = await SignInAsync(app, second.Name).ConfigureAwait(true);

        var column = await NumberColumnCodeAsync(author, s).ConfigureAwait(true);
        var rowKey = $"AN{Guid.NewGuid():N}"[..12];

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(author, s, rowKey, column, 10m, null)).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.NoContent, WorkflowAsync(app, author, s, "submit")).ConfigureAwait(true);

        var plan = await PreviewAsync(app, secondClient, s, Book(s, column, rowKey, 77m)).ConfigureAwait(true);
        AssertRejected(plan, rowKey, EditDenyReason.DocumentSubmitted, "погоджувач іншого кроку");

        using var response = await ApplyAsync(secondClient, s, plan).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Forbidden, $"{(int)response.StatusCode}\n{body}");
        Assert.Equal(10m, await StoredValueAsync(s, rowKey).ConfigureAwait(true));
    }

    private static void AssertRejected(JsonElement preview, string rowKey, EditDenyReason reason, string who)
    {
        Assert.True(preview.GetProperty("changes").GetArrayLength() == 0, $"{who}: {preview}");
        var rejected = Assert.Single(preview.GetProperty("rejected").EnumerateArray());
        Assert.Equal(rowKey, rejected.GetProperty("rowKey").GetString());
        Assert.Equal("ECR-ACCS-0403", rejected.GetProperty("reasonCode").GetString());
        Assert.True(rejected.GetProperty("messageKey").GetString() == $"deny.{reason}", $"{who}: {rejected}");
    }

    private static Task<HttpResponseMessage> ApplyAsync(HttpClient client, Scenario s, JsonElement preview)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/import/apply", UriKind.Relative),
            new { previewToken = preview.GetProperty("previewToken").GetString() });

    /// <summary>Застосунок із записом постановок перерахунку формул (<paramref name="recalculations"/>).</summary>
    private EcrApiFactory App(ConcurrentQueue<string> recalculations)
        => new(sql)
        {
            ExtraServices = services => Decorate<IBackgroundJobScheduler>(services, target =>
            {
                var proxy = DispatchProxy.Create<IBackgroundJobScheduler, RecordingSchedulerProxy>();
                var recorder = (RecordingSchedulerProxy)(object)proxy;
                recorder.Target = target;
                recorder.Recalculations = recalculations;
                return proxy;
            }),
        };

    private static void Decorate<T>(IServiceCollection services, Func<T, T> wrap)
        where T : class
    {
        var original = services.Last(d => d.ServiceType == typeof(T));
        services.Remove(original);
        services.Add(ServiceDescriptor.Describe(
            typeof(T),
            sp => wrap(original.ImplementationFactory is { } factory
                ? (T)factory(sp)
                : (T)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!)),
            original.Lifetime));
    }

    private static object? Forward(MethodInfo method, object target, object?[]? args)
    {
        try
        {
            return method.Invoke(target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    /// <summary>Пересилає все справжньому планувальнику; payload постановок перерахунку формул — у чергу тесту.</summary>
    public class RecordingSchedulerProxy : DispatchProxy
    {
        public IBackgroundJobScheduler Target { get; set; } = null!;

        public ConcurrentQueue<string> Recalculations { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);

            if (targetMethod is { Name: nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync), IsGenericMethod: true }
                && targetMethod.GetGenericArguments()[0] == typeof(IFormulaRecalculationJob)
                && args is [_, { } payload, ..])
            {
                Recalculations.Enqueue(JsonSerializer.Serialize(payload));
            }

            return Forward(targetMethod, Target, args);
        }
    }

    private static async Task<JsonElement> PreviewAsync(EcrApiFactory app, HttpClient client, Scenario s, byte[] book)
    {
        using var content = new MultipartFormDataContent();
        using var file = new ByteArrayContent(book);
        file.Headers.ContentType = new MediaTypeHeaderValue(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", "book.xlsx");

        var body = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PostAsync(
                    new Uri($"/api/v1/documents/{s.Document.DocumentId}/import/preview", UriKind.Relative), content))
            .ConfigureAwait(false);

        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>Книга з одним рядком (<paramref name="rowKey"/>) і одним значенням числової колонки.</summary>
    private static byte[] Book(Scenario s, string columnCode, string rowKey, decimal value)
    {
        using var workbook = new XLWorkbook();
        workbook.Worksheets.Add("MAIN").Cell(2, 1).Value = value;

        var block = new ExcelTableBlock(
            s.Document.TableInstanceId, s.Document.TableDefId, "MAIN_FILE", "MAIN", HeaderRow: 1,
            Columns: [new ExcelColumnRef(s.Document.ColumnDefIds[1], columnCode, 1, false, null)],
            Rows: [new ExcelRowRef(rowKey, 2)]);

        var map = new ExcelWorkbookMap(s.Document.DocumentId, s.PeriodKey, s.Document.TemplateVersionId, [block]);
        workbook.Worksheets.Add(ExcelWorkbookMap.SheetName).Cell(1, 1).Value = JsonSerializer.Serialize(map, MapJson);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// ✎ борг D-445 → P-1201-SUBMIT-LOCK: підказка <c>GET …/approver-edit</c> = «може вирішувати» (Approve/Reject): на
    /// поданому аркуші <c>true</c> лише погоджувачу ПОТОЧНОГО кроку; автор і погоджувач іншого кроку — <c>false</c>.
    /// Після погодження кроку 1 черга (і підказка) переходить до другого; чернетка — <c>false</c> усім.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація: у <c>ApproverEditRule.IsCurrentStepApproverAsync</c> повертати <c>true</c> за грантом
    /// <c>Approve</c> без ролі кроку — червоніє «погоджувач іншого кроку»; повертати <c>CanApprove</c> без
    /// стану аркуша — червоніє «чернетка».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-445")]
    public async Task D445_підказка_правки_поданого_лише_погоджувачу_поточного_кроку()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var submitter = await NewUserAsync(s, GrantLevel.Submit).ConfigureAwait(true);
        var first = await NewUserAsync(s, GrantLevel.Approve).ConfigureAwait(true);
        var second = await NewUserAsync(s, GrantLevel.Approve).ConfigureAwait(true);
        await RouteAsync(s, first.RoleId, second.RoleId).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var author = await SignInAsync(app, submitter.Name).ConfigureAwait(true);
        using var firstClient = await SignInAsync(app, first.Name).ConfigureAwait(true);
        using var secondClient = await SignInAsync(app, second.Name).ConfigureAwait(true);

        var column = await NumberColumnCodeAsync(author, s).ConfigureAwait(true);
        var rowKey = $"AH{Guid.NewGuid():N}"[..12];
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(author, s, rowKey, column, 10m, null)).ConfigureAwait(true);

        // Чернетка: правку значень вирішує не роль кроку — підказка «ні» навіть погоджувачу.
        Assert.False(await CanApproverEditAsync(app, firstClient, s).ConfigureAwait(true));

        await ExpectAsync(app, HttpStatusCode.NoContent, WorkflowAsync(app, author, s, "submit")).ConfigureAwait(true);

        Assert.False(await CanApproverEditAsync(app, author, s).ConfigureAwait(true), "автор");
        Assert.True(await CanApproverEditAsync(app, firstClient, s).ConfigureAwait(true), "погоджувач поточного кроку");
        Assert.False(await CanApproverEditAsync(app, secondClient, s).ConfigureAwait(true), "погоджувач іншого кроку");

        await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(app, firstClient, s)).ConfigureAwait(true);

        Assert.False(await CanApproverEditAsync(app, firstClient, s).ConfigureAwait(true), "крок 1 уже погоджено");
        Assert.True(await CanApproverEditAsync(app, secondClient, s).ConfigureAwait(true), "черга перейшла до другого");
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    /// <summary>борг D-445: відповідь <c>GET …/approver-edit</c> для аркуша сценарію.</summary>
    private static async Task<bool> CanApproverEditAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        var body = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Document.DocumentId}/approver-edit?sheetDefId={s.Document.SheetDefId}&periodKey={s.PeriodKey}",
                    UriKind.Relative)))
            .ConfigureAwait(false);

        return JsonDocument.Parse(body).RootElement.GetProperty("canApproverEdit").GetBoolean();
    }

    private sealed record Scenario(TestDocumentBuilder Builder, TestDocument Document, int PeriodKey);

    private static async Task<string> ExpectAsync(EcrApiFactory app, HttpStatusCode expected, Task<HttpResponseMessage> call)
    {
        using var response = await call.ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        Assert.True(
            response.StatusCode == expected,
            $"{(int)response.StatusCode} замість {(int)expected}\n{body}\n{app.ErrorsText}");

        return body;
    }

    private static string ReasonOf(string body)
    {
        var root = JsonDocument.Parse(body).RootElement;
        if (root.TryGetProperty("reason", out var reason))
        {
            return reason.GetString() ?? string.Empty;
        }

        return root.TryGetProperty("details", out var details) && details.TryGetProperty("reason", out var inner)
            ? inner.GetString() ?? string.Empty
            : $"немає reason у відповіді: {body}";
    }

    /// <remarks>
    /// ✎ Подання/затвердження — лише коли власний перерахунок документа після попереднього запису завершився
    /// (<see cref="DocumentRecalculationWait"/>): інакше гонитва з воротами <c>ownRecalculationPending</c> (422).
    /// </remarks>
    private static async Task<HttpResponseMessage> WorkflowAsync(EcrApiFactory app, HttpClient client, Scenario s, string action)
    {
        await DocumentRecalculationWait.UntilSettledAsync(app, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(false);
        return await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/{action}", UriKind.Relative),
            new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey }).ConfigureAwait(false);
    }

    private static Task<HttpResponseMessage> ApproveAsync(EcrApiFactory app, HttpClient client, Scenario s)
        => DecideAsync(app, client, s, approved: true);

    private static async Task<HttpResponseMessage> DecideAsync(EcrApiFactory app, HttpClient client, Scenario s, bool approved)
    {
        await DocumentRecalculationWait.UntilSettledAsync(app, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(false);
        return await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/approve", UriKind.Relative),
            new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, approved, reason = approved ? null : "повернуто" })
            .ConfigureAwait(false);
    }

    private static Task<HttpResponseMessage> PatchAsync(
        HttpClient client, Scenario s, string rowKey, string columnCode, decimal value, string? baseVersion)
        => client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Document.TableInstanceId,
                periodKey = s.PeriodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey,
                        baseVersion,
                        cells = new object[] { new { columnCode, value = (object)value.ToString(System.Globalization.CultureInfo.InvariantCulture) } },
                    },
                },
            });

    private static async Task<string> RowVersionAsync(HttpClient client, Scenario s, string rowKey)
    {
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Document.DocumentId}/tables/{s.Document.TableInstanceId}", UriKind.Relative))
            .ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"GET зрізу: {response.StatusCode}\n{text}");

        foreach (var row in JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray())
        {
            if (string.Equals(row.GetProperty("rowKey").GetString(), rowKey, StringComparison.Ordinal))
            {
                return row.GetProperty("rowVersion").GetString()!;
            }
        }

        Assert.Fail($"Рядка «{rowKey}» немає у зрізі.\n{text}");
        return string.Empty;
    }

    private static async Task<string> NumberColumnCodeAsync(HttpClient client, Scenario s)
    {
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Document.DocumentId}/tables/{s.Document.TableInstanceId}", UriKind.Relative))
            .ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"GET зрізу: {response.StatusCode}\n{text}");

        return JsonDocument.Parse(text).RootElement.GetProperty("columns").EnumerateArray()
            .Select(c => c.GetProperty("code").GetString()!)
            .ElementAt(1);
    }

    private static decimal CellValue(string payload, Scenario s)
    {
        var cell = Assert.Single(
            SubmissionPayload.Read(payload),
            c => c.Column == s.Document.ColumnDefIds[1] && c.Value is not null);

        return decimal.Parse(cell.Value!, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<DocumentStatus?> StatusAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();

        return await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Document.DocumentId
                        && a.SheetDefId == s.Document.SheetDefId
                        && a.PeriodKey == s.PeriodKey)
            .Select(a => (DocumentStatus?)a.Status)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);
    }

    private async Task<decimal?> StoredValueAsync(Scenario s, string rowKey)
    {
        await using var db = s.Builder.CreateContext();

        return await (
                from c in db.CellValues.AsNoTracking()
                join r in db.TableRows.AsNoTracking()
                    on new { c.PeriodKeyValue, Id = c.TableRowId } equals new { r.PeriodKeyValue, r.Id }
                where c.PeriodKeyValue == s.PeriodKey
                      && c.ColumnDefId == s.Document.ColumnDefIds[1]
                      && r.TableInstanceId == s.Document.TableInstanceId
                      && r.RowKeyValue == rowKey
                select c.ValueNumeric)
            .SingleAsync()
            .ConfigureAwait(false);
    }

    /// <summary>Походження й автор ОСТАННЬОГО запису журналу числової колонки документа.</summary>
    private async Task<(string Origin, int UserId)> LastChangeAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();

        var row = await db.Database
            .SqlQuery<ChangeRow>(
                $"""
                SELECT TOP (1) Origin, ChangedByUserId FROM aud.CellChange
                WHERE DocumentId = {s.Document.DocumentId} AND ColumnDefId = {s.Document.ColumnDefIds[1]}
                  AND PeriodKey = {s.PeriodKey}
                ORDER BY Id DESC
                """)
            .SingleAsync()
            .ConfigureAwait(false);

        return (row.Origin, row.ChangedByUserId);
    }

    private sealed record ChangeRow(string Origin, int ChangedByUserId);

    private async Task<int> UserIdAsync(Scenario s, string name)
    {
        await using var db = s.Builder.CreateContext();

        return await db.Users.AsNoTracking().Where(u => u.UserName == name).Select(u => u.Id).SingleAsync()
            .ConfigureAwait(false);
    }

    /// <summary>Зрізи подання аркуша (<c>calc.SubmissionSnapshot</c>) за порядком створення.</summary>
    private async Task<List<string>> SnapshotsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();

        return await db.Database
            .SqlQuery<string>(
                $"""
                SELECT PayloadJson AS Value FROM calc.SubmissionSnapshot
                WHERE DocumentId = {s.Document.DocumentId} AND SheetDefId = {s.Document.SheetDefId}
                  AND PeriodKey = {s.PeriodKey}
                ORDER BY Id
                """)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    private async Task RouteAsync(Scenario s, params int[] roleIds)
    {
        await using var db = s.Builder.CreateContext();
        var route = new ApprovalRoute(
            EcrCode.Create($"D442_{Guid.NewGuid():N}"[..20]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "D-442 route" }),
            s.Document.ProjectId);
        foreach (var roleId in roleIds)
        {
            route.AddStep(roleId);
        }

        db.ApprovalRoutes.Add(route);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Користувач із власною роллю: грант <paramref name="level"/> на проєкт документа.</summary>
    private async Task<(string Name, int RoleId)> NewUserAsync(Scenario s, GrantLevel level, params string[] extraPermissions)
    {
        var name = $"d442_{Guid.NewGuid():N}"[..20];

        await using var db = s.Builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);

        var role = new Role(
            EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "D-442" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        foreach (var permission in extraPermissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Document.ProjectId, level));
        await db.SaveChangesAsync().ConfigureAwait(false);

        return (name, role.Id);
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");

        return client;
    }

    /// <summary>
    /// Документ у ВІДКРИТОМУ поточному періоді активного проєкту (як у <c>RejectedSheetHttpFlowTests</c>:
    /// інакше <c>PeriodStateJob</c> на старті застосунку закрив би минулий місяць).
    /// </summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);

        var siteToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SiteZone));
        var periodKey = (siteToday.Year * 100) + siteToday.Month;

        var document = await builder
            .BuildAsync(periodKey, columnCount: 3, rowCount: 2, rowMode: TableRowMode.Mixed)
            .ConfigureAwait(false);

        var now = DateTime.UtcNow;

        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));

        var project = await db.Projects.FirstAsync(p => p.Id == document.ProjectId).ConfigureAwait(false);
        project.Activate(now);

        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods
            .FirstAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey)
            .ConfigureAwait(false);
        period.RecomputeBoundaries(policy, SiteZone);
        period.AdvanceTo(PeriodState.Open, now);

        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Scenario(builder, document, periodKey);
    }
}
