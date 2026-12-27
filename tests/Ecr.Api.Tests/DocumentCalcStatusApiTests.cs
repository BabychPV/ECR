// tests/Ecr.Api.Tests/DocumentCalcStatusApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ D-577 (UX-огляд екрана документа, L3): <c>GET /documents/{id}/calc-status</c> і Q3 у картці — наскрізно через HTTP.
/// </summary>
/// <remarks>
/// Мутації (локально, не комітити):
/// <list type="bullet">
///   <item><c>DocumentStaleMonths.LockedReason</c>: прибрати гілку <c>Closed</c> (повертати <c>null</c>) —
///   <c>L3_1_закритий_застарілий_місяць_річного_документа_довідка_а_не_застарілість</c> червоніє (закритий січень «перерахується»,
///   <c>resultsStale = true</c>);</item>
///   <item><c>GetDocumentHandler</c>: прибрати блок D-577 (Q3) — той самий тест червоніє на картці (<c>resultsStale = true</c>);</item>
///   <item><c>DocumentCalcStatusStore.ActiveAsync</c>: фільтр <c>p.State == Queued || p.State == Running</c> замінити на
///   <c>p.State == Running</c> — <c>L3_3_задача_в_черзі_й_провал_видно_з_сервера</c> червоніє.</item>
/// </list>
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentCalcStatusApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Calc-Status-2026!";
    private const int Anchor = 202601;
    private const int Month = 202609;
    private const int ClosedMonth = 202602;
    private static readonly DateTime RunAt = new(2026, 9, 20, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-577")]
    public async Task L3_1_закритий_застарілий_місяць_річного_документа_довідка_а_не_застарілість()
    {
        var s = await ArrangeAsync(yearLayout: true).ConfigureAwait(true);
        try
        {
            // ✎ P-1204-ISSUES-ONE-SOURCE (AC-3, live b39 B): закритий ЯКІР відкритого року тепер перераховується (правку якоря
            // дозволено, B24) — тож «закритий, не перераховується» показує закритий місяць, що НЕ якір (лютий).
            await s.Builder.AddPeriodAsync(s.Document, new PeriodKey(ClosedMonth)).ConfigureAwait(true);
            await using (var db = s.Builder.CreateContext())
            {
                var version = await VersionAsync(db).ConfigureAwait(true);
                await SetStateAsync(db, s.Document, ClosedMonth, PeriodState.Closed).ConfigureAwait(true);
                await SetStateAsync(db, s.Document, Month, PeriodState.Open).ConfigureAwait(true);
                await MonthRunAsync(db, s.Document, version, ClosedMonth, RunAt).ConfigureAwait(true);
                await MonthRunAsync(db, s.Document, version, Month, RunAt).ConfigureAwait(true);
                await EditAsync(db, s.Document, ClosedMonth, RunAt.AddHours(1)).ConfigureAwait(true);
                await EditAsync(db, s.Document, Month, RunAt.AddHours(2)).ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            // Обидва місяці застарілі: вересень відкритий — «застаріло», січень закритий — довідка.
            var both = await StatusAsync(client, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.Equal(2026, both.GetProperty("year").GetInt32());
            Assert.True(both.GetProperty("resultsStale").GetBoolean(), both.ToString());
            var months = both.GetProperty("staleMonths").EnumerateArray().ToList();
            Assert.Equal(2, months.Count);
            Assert.Equal(ClosedMonth, months[0].GetProperty("periodKey").GetInt32());
            Assert.False(months[0].GetProperty("recalculable").GetBoolean());
            Assert.Equal("closed", months[0].GetProperty("lockedReason").GetString());
            Assert.Equal(Month, months[1].GetProperty("periodKey").GetInt32());
            Assert.True(months[1].GetProperty("recalculable").GetBoolean());
            Assert.Equal(JsonValueKind.Null, months[1].GetProperty("lockedReason").ValueKind);

            // Вересень перераховано (новіший прогін) — лишився лише закритий січень: не застаріло, але довідка є.
            await using (var db = s.Builder.CreateContext())
            {
                var version = await VersionAsync(db).ConfigureAwait(true);
                await MonthRunAsync(db, s.Document, version, Month, RunAt.AddHours(3)).ConfigureAwait(true);
            }

            var closedOnly = await StatusAsync(client, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.False(closedOnly.GetProperty("resultsStale").GetBoolean(), closedOnly.ToString());
            Assert.Equal(JsonValueKind.Null, closedOnly.GetProperty("resultsStaleSince").ValueKind);
            var note = Assert.Single(closedOnly.GetProperty("staleMonths").EnumerateArray());
            Assert.Equal("closed", note.GetProperty("lockedReason").GetString());
            Assert.Equal(JsonValueKind.String, closedOnly.GetProperty("calculatedAt").ValueKind);

            // BUG-2: банер картки (resultsStale) після перерахунку відкритих місяців зникає.
            var card = await client.GetFromJsonAsync<JsonElement>(
                new Uri($"/api/v1/documents/{Num(s.Document.DocumentId)}?periodKey={Num(Anchor)}", UriKind.Relative)).ConfigureAwait(true);
            Assert.False(card.GetProperty("resultsStale").GetBoolean(), card.ToString());
        }
        finally
        {
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 9): застарілий місяць, ЗАКРИТИЙ ДЛЯ ВВОДУ, у
    /// вікні активного проєкту — «перерахується», без причини, банер є. Замінює
    /// <c>AC3_закритий_якір_відкритого_року_перераховується</c>: виняток якоря року (B24, <c>ClosedYearAnchorRule</c>)
    /// прибрано, те саме твердження тепер тримає вікно проєкту (проєкт-чернетка вікна не має — тест L3_1 вище).
    /// </summary>
    /// <remarks>Мутація (локально): у <c>DocumentStaleMonths</c> не читати вікно (вважати <c>Ended</c>) — червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Вікно_застарілий_місяць_закритий_для_вводу_у_вікні_проєкту_перераховується()
    {
        var s = await ArrangeAsync(yearLayout: true).ConfigureAwait(true);
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                // Зміщення вікна — найбільше дозволене: сервер тесту живе за справжнім годинником, а проєкт будівника —
                // 2026 рік; з типовим зміщенням (45 днів) тест почервонів би сам собою після 14.02.2027.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Active}, WindowOffsetDays = {Ecr.Domain.Entities.Documents.Project.MaxWindowOffsetDays} WHERE Id = {s.Document.ProjectId};")
                    .ConfigureAwait(true);
                var version = await VersionAsync(db).ConfigureAwait(true);
                await SetStateAsync(db, s.Document, Anchor, PeriodState.Closed).ConfigureAwait(true);
                await SetStateAsync(db, s.Document, Month, PeriodState.Open).ConfigureAwait(true);
                await MonthRunAsync(db, s.Document, version, Anchor, RunAt).ConfigureAwait(true);
                await EditAsync(db, s.Document, Anchor, RunAt.AddHours(1)).ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var status = await StatusAsync(client, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            var anchor = Assert.Single(status.GetProperty("staleMonths").EnumerateArray());
            Assert.Equal(Anchor, anchor.GetProperty("periodKey").GetInt32());
            Assert.True(anchor.GetProperty("recalculable").GetBoolean(), status.ToString());
            Assert.Equal(JsonValueKind.Null, anchor.GetProperty("lockedReason").ValueKind);
            Assert.True(status.GetProperty("resultsStale").GetBoolean(), status.ToString());
        }
        finally
        {
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-577")]
    public async Task L3_3_задача_в_черзі_й_провал_видно_з_сервера()
    {
        var s = await ArrangeAsync(yearLayout: false).ConfigureAwait(true);
        var period = s.Document.PeriodKey.Value;
        var queuedId = $"IRecalculationJob~doc{Num(s.Document.DocumentId)}-p{Num(period)}~{Guid.NewGuid():N}";
        var failedId = $"IRecalculationJob~doc{Num(s.Document.DocumentId)}-p{Num(period)}-auto~{Guid.NewGuid():N}";
        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var idle = await StatusAsync(client, s.Document.DocumentId, period).ConfigureAwait(true);
            Assert.Empty(idle.GetProperty("activeJobs").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, idle.GetProperty("lastFailure").ValueKind);
            Assert.Equal(JsonValueKind.Null, idle.GetProperty("year").ValueKind);

            await using (var db = s.Builder.CreateContext())
            {
                var now = DateTime.UtcNow;
                var failed = new JobProgress(failedId, JobListKinds.RecalculationJobCode, now.AddMinutes(-5), createdByUserId: null);
                failed.Queue(now.AddMinutes(-5), "corr-failed", s.Document.DocumentId);
                failed.Begin(now.AddMinutes(-4));
                failed.Finish("Failed", "boom", now.AddMinutes(-3), "ECR-SYS-0500");
                db.JobProgresses.Add(failed);

                var queued = new JobProgress(queuedId, JobListKinds.RecalculationJobCode, now, s.UserId);
                queued.Queue(now, "corr-queued", s.Document.DocumentId);
                db.JobProgresses.Add(queued);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            var busy = await StatusAsync(client, s.Document.DocumentId, period).ConfigureAwait(true);
            var job = Assert.Single(busy.GetProperty("activeJobs").EnumerateArray());
            Assert.Equal(queuedId, job.GetProperty("jobId").GetString());
            Assert.Equal("Queued", job.GetProperty("state").GetString());
            Assert.Equal("manual", job.GetProperty("kind").GetString());
            Assert.True(job.GetProperty("own").GetBoolean());
            Assert.Equal(s.UserName, job.GetProperty("startedByDisplayName").GetString());

            var failure = busy.GetProperty("lastFailure");
            Assert.Equal(failedId, failure.GetProperty("jobId").GetString());
            Assert.Equal("ECR-SYS-0500", failure.GetProperty("errorCode").GetString());
            Assert.Equal("corr-failed", failure.GetProperty("correlationId").GetString());
            Assert.Equal("auto", failure.GetProperty("kind").GetString());
            Assert.False(failure.GetProperty("own").GetBoolean());

            // Невидимий документ — 404 (як картка).
            var missing = await client.GetAsync(new Uri(
                $"/api/v1/documents/{Num(s.Document.DocumentId + 100_000)}/calc-status?periodKey={Num(period)}", UriKind.Relative)).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.JobProgresses.Where(p => p.JobId == queuedId || p.JobId == failedId).ExecuteDeleteAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// ✎ D-577 (огляд «тестові прогалини»): читач, якому в проєкті документа сховано колонку, застарілості не отримує
    /// (<c>resultsStale = null</c>, причина <c>PartiallyHidden</c>), а ім'я автора задачі — теж; стан задачі лишається.
    /// </summary>
    /// <remarks>Мутація (локально): у <c>GetDocumentCalcStatusHandler</c> <c>hidden</c> → <c>false</c> — червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-577")]
    public async Task L3_звужений_читач_без_застарілості_й_без_імені_автора()
    {
        var s = await ArrangeAsync(yearLayout: false).ConfigureAwait(true);
        var period = s.Document.PeriodKey.Value;
        var queuedId = $"IRecalculationJob~doc{Num(s.Document.DocumentId)}-p{Num(period)}~{Guid.NewGuid():N}";
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                var version = await VersionAsync(db).ConfigureAwait(true);
                await MonthRunAsync(db, s.Document, version, period, RunAt).ConfigureAwait(true);
                await EditAsync(db, s.Document, period, RunAt.AddHours(1)).ConfigureAwait(true);

                var role = await db.RoleAssignments.Where(a => a.UserId == s.UserId).Select(a => a.RoleId).FirstAsync().ConfigureAwait(true);
                db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Column, s.Document.ColumnDefIds[0], GrantLevel.Read, isDeny: true));
                var queued = new JobProgress(queuedId, JobListKinds.RecalculationJobCode, DateTime.UtcNow, s.UserId);
                queued.Queue(DateTime.UtcNow, "corr-hidden", s.Document.DocumentId);
                db.JobProgresses.Add(queued);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var status = await StatusAsync(client, s.Document.DocumentId, period).ConfigureAwait(true);
            Assert.Equal(JsonValueKind.Null, status.GetProperty("resultsStale").ValueKind);
            Assert.Equal("PartiallyHidden", status.GetProperty("resultsStaleUndetermined").GetString());
            Assert.Empty(status.GetProperty("staleMonths").EnumerateArray());
            var job = Assert.Single(status.GetProperty("activeJobs").EnumerateArray());
            Assert.Equal("Queued", job.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, job.GetProperty("startedByDisplayName").ValueKind);
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.JobProgresses.Where(p => p.JobId == queuedId).ExecuteDeleteAsync().ConfigureAwait(true);
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// ✎ b30 (role-scope-lows AC-2/AC-3, R3): річний документ, заступник власника звужений аркушем і СІЧНЕМ. Застарілі місяці й
    /// час прогону рахуються по всьому року — тож заступник на січні не отримує ні застарілого вересня, ні часу прогону вересня
    /// (лише час прогону січня); вересень — 404. Власник бачить обидва місяці, як і до зміни.
    /// </summary>
    /// <remarks>
    /// Мутація (локально, «build OK»): у <c>GetDocumentCalcStatusHandler</c> прибрати річну умову <c>hidden</c> (лише місяць
    /// запиту) — червоний (застарілий вересень у відповіді заступника).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task B30_заступник_на_місяць_не_бачить_застарілості_й_прогону_інших_місяців_року()
    {
        var s = await ArrangeAsync(yearLayout: true).ConfigureAwait(true);
        var deputyName = $"calcdp_{Guid.NewGuid():N}"[..20];
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                var version = await VersionAsync(db).ConfigureAwait(true);
                await SetStateAsync(db, s.Document, Month, PeriodState.Open).ConfigureAwait(true);
                await MonthRunAsync(db, s.Document, version, Anchor, RunAt.AddDays(-1)).ConfigureAwait(true);
                await MonthRunAsync(db, s.Document, version, Month, RunAt).ConfigureAwait(true);
                await EditAsync(db, s.Document, Anchor, RunAt.AddHours(1)).ConfigureAwait(true);
                await EditAsync(db, s.Document, Month, RunAt.AddHours(2)).ConfigureAwait(true);

                // Режим власника: документ — користувача сценарію; заступник — на аркуш і січень.
                db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(s.Document.DocumentId, s.Document.SheetDefId));
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {s.Document.ProjectId};").ConfigureAwait(true);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Document SET CreatedByUserId = {s.UserId} WHERE Id = {s.Document.DocumentId};").ConfigureAwait(true);
                var deputyUser = new User(deputyName, deputyName, AuthProvider.Local);
                deputyUser.SetPassword(new PasswordHasher().Hash(Password));
                db.Users.Add(deputyUser);
                await db.SaveChangesAsync().ConfigureAwait(true);
                var deputyRole = await db.Roles.Where(r => r.Code == EcrCode.Create("DocumentDeputy")).Select(r => r.Id).SingleAsync().ConfigureAwait(true);
                var assignment = new RoleAssignment(deputyRole, deputyUser.Id, null);
                assignment.SetScope(RoleAssignmentScope.Create(
                    [s.Document.ProjectId], [s.Document.SheetCode], new PeriodKey(Anchor), new PeriodKey(Anchor)));
                db.RoleAssignments.Add(assignment);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var deputy = await SignedInAsync(app, deputyName).ConfigureAwait(true);
            using var owner = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var narrowed = await StatusAsync(deputy, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.DoesNotContain(
                Month, narrowed.GetProperty("staleMonths").EnumerateArray().Select(m => m.GetProperty("periodKey").GetInt32()));
            Assert.Equal(JsonValueKind.Null, narrowed.GetProperty("resultsStale").ValueKind);
            Assert.Equal(RunAt.AddDays(-1).AddMinutes(1), narrowed.GetProperty("calculatedAt").GetDateTime().ToUniversalTime());

            var september = await deputy.GetAsync(new Uri(
                $"/api/v1/documents/{Num(s.Document.DocumentId)}/calc-status?periodKey={Num(Month)}", UriKind.Relative)).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.NotFound, september.StatusCode);

            // fx-year-card: the card says the same as the chip - not worked out, and why - and not that something in the year is stale.
            var card = await CardAsync(deputy, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.Equal(JsonValueKind.Null, card.GetProperty("resultsStale").ValueKind);
            Assert.Equal(JsonValueKind.Null, card.GetProperty("resultsStaleSince").ValueKind);
            Assert.Equal("PartiallyHidden", card.GetProperty("resultsStaleUndetermined").GetString());
            Assert.Equal("PartiallyHidden", narrowed.GetProperty("resultsStaleUndetermined").GetString());
            var ownerCard = await CardAsync(owner, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.True(ownerCard.GetProperty("resultsStale").GetBoolean());

            // AC-3: власник — обидва застарілі місяці й час найновішого прогону року.
            var full = await StatusAsync(owner, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.Equal(
                new[] { Anchor, Month }, full.GetProperty("staleMonths").EnumerateArray().Select(m => m.GetProperty("periodKey").GetInt32()).ToArray());
            Assert.Equal(RunAt.AddMinutes(1), full.GetProperty("calculatedAt").GetDateTime().ToUniversalTime());
        }
        finally
        {
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// ✎ b30 (огляд R3 MED): заступник на СІЧЕНЬ бачить у стані січня лише задачу січня — не задачу вересня (місяць, відсоток,
    /// крок) і не провал вересня (код, кореляція); власник — обидві задачі й провал, як і до зміни.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЯ («build OK», червоно): у <c>GetDocumentCalcStatusHandler</c> прибрати відсів задач і провалу за місяцями
    /// (блок <c>ProjectsSeenWithinScope</c>) — задача й провал вересня у відповіді заступника.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task B30_заступник_на_місяць_не_бачить_задач_і_провалу_інших_місяців()
    {
        var s = await ArrangeAsync(yearLayout: false).ConfigureAwait(true);
        var deputyName = $"calcdj_{Guid.NewGuid():N}"[..20];
        var januaryJob = $"IRecalculationJob~doc{Num(s.Document.DocumentId)}-p{Num(Anchor)}~{Guid.NewGuid():N}";
        var septemberJob = $"IRecalculationJob~doc{Num(s.Document.DocumentId)}-p{Num(Month)}~{Guid.NewGuid():N}";
        var septemberFailed = $"IRecalculationJob~doc{Num(s.Document.DocumentId)}-p{Num(Month)}-auto~{Guid.NewGuid():N}";
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                var now = DateTime.UtcNow;
                var jan = new JobProgress(januaryJob, JobListKinds.RecalculationJobCode, now, s.UserId);
                jan.Queue(now, "corr-jan", s.Document.DocumentId);
                var sep = new JobProgress(septemberJob, JobListKinds.RecalculationJobCode, now.AddMinutes(-1), s.UserId);
                sep.Queue(now.AddMinutes(-1), "corr-sep", s.Document.DocumentId);
                sep.Begin(now);
                var failed = new JobProgress(septemberFailed, JobListKinds.RecalculationJobCode, now.AddMinutes(-5), createdByUserId: null);
                failed.Queue(now.AddMinutes(-5), "corr-sep-failed", s.Document.DocumentId);
                failed.Begin(now.AddMinutes(-4));
                failed.Finish("Failed", "boom", now.AddMinutes(-3), "ECR-SYS-0500");
                db.JobProgresses.AddRange(jan, sep, failed);

                // Режим власника: документ — користувача сценарію; заступник — на аркуш і січень.
                db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(s.Document.DocumentId, s.Document.SheetDefId));
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.OwnerScoped} WHERE Id = {s.Document.ProjectId};").ConfigureAwait(true);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Document SET CreatedByUserId = {s.UserId} WHERE Id = {s.Document.DocumentId};").ConfigureAwait(true);
                var deputyUser = new User(deputyName, deputyName, AuthProvider.Local);
                deputyUser.SetPassword(new PasswordHasher().Hash(Password));
                db.Users.Add(deputyUser);
                await db.SaveChangesAsync().ConfigureAwait(true);
                var deputyRole = await db.Roles.Where(r => r.Code == EcrCode.Create("DocumentDeputy")).Select(r => r.Id).SingleAsync().ConfigureAwait(true);
                var assignment = new RoleAssignment(deputyRole, deputyUser.Id, null);
                assignment.SetScope(RoleAssignmentScope.Create(
                    [s.Document.ProjectId], [s.Document.SheetCode], new PeriodKey(Anchor), new PeriodKey(Anchor)));
                db.RoleAssignments.Add(assignment);
                await db.SaveChangesAsync().ConfigureAwait(true);

                // Місяць задачі — payload черги (periodKey), як пише її планувальник.
                foreach (var (jobId, period) in new[] { (januaryJob, Anchor), (septemberJob, Month), (septemberFailed, Month) })
                {
                    var payload = string.Create(CultureInfo.InvariantCulture, $"{{\"periodKey\":{period}}}");
                    await db.JobProgresses.Where(p => p.JobId == jobId)
                        .ExecuteUpdateAsync(u => u.SetProperty(p => p.Payload, payload)).ConfigureAwait(true);
                }
            }

            using var app = new EcrApiFactory(sql);
            using var deputy = await SignedInAsync(app, deputyName).ConfigureAwait(true);
            using var owner = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var narrowed = await StatusAsync(deputy, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            var only = Assert.Single(narrowed.GetProperty("activeJobs").EnumerateArray());
            Assert.Equal(januaryJob, only.GetProperty("jobId").GetString());
            Assert.Equal(JsonValueKind.Null, narrowed.GetProperty("lastFailure").ValueKind);
            Assert.DoesNotContain("corr-sep-failed", narrowed.GetRawText(), StringComparison.Ordinal);

            // AC-3: власник — обидві задачі й провал вересня.
            var full = await StatusAsync(owner, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.Equal(
                new[] { januaryJob, septemberJob }.Order(StringComparer.Ordinal),
                full.GetProperty("activeJobs").EnumerateArray().Select(j => j.GetProperty("jobId").GetString()!).Order(StringComparer.Ordinal));
            Assert.Equal(septemberFailed, full.GetProperty("lastFailure").GetProperty("jobId").GetString());
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.JobProgresses.Where(p => p.JobId == januaryJob || p.JobId == septemberJob || p.JobId == septemberFailed)
                .ExecuteDeleteAsync().ConfigureAwait(true);
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// An ordinary role limited to January: jobs and the failure of September are not named; a reader of the whole year sees them. A failure of
    /// January stays named for the role, though the one of September is newer.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-card-month-limited-role")]
    public async Task An_ordinary_role_limited_to_a_month_is_told_about_the_work_of_that_month_only(bool yearLayout)
    {
        var s = await ArrangeAsync(yearLayout).ConfigureAwait(true);
        var readerName = $"calcrd_{Guid.NewGuid():N}"[..20];
        string JobId(int period, string kind) => $"IRecalculationJob~doc{Num(s.Document.DocumentId)}-p{Num(period)}{kind}~{Guid.NewGuid():N}";
        var january = JobId(Anchor, string.Empty);
        var september = JobId(Month, string.Empty);
        var failedId = JobId(Month, "-auto");
        var olderId = JobId(Anchor, "-auto");
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                var now = DateTime.UtcNow;
                foreach (var id in new[] { january, september })
                {
                    var job = new JobProgress(id, JobListKinds.RecalculationJobCode, now, s.UserId);
                    job.Queue(now, "corr", s.Document.DocumentId);
                    db.JobProgresses.Add(job);
                }

                foreach (var (id, at) in new[] { (failedId, now.AddMinutes(-5)), (olderId, now.AddMinutes(-15)) })
                {
                    var failed = new JobProgress(id, JobListKinds.RecalculationJobCode, at, createdByUserId: null);
                    failed.Queue(at, "corr-failed", s.Document.DocumentId);
                    failed.Begin(at.AddMinutes(1));
                    failed.Finish("Failed", "boom", at.AddMinutes(2), "ECR-SYS-0500");
                    db.JobProgresses.Add(failed);
                }

                var reader = new User(readerName, readerName, AuthProvider.Local);
                reader.SetPassword(new PasswordHasher().Hash(Password));
                db.Users.Add(reader);
                var role = new Role(
                    EcrCode.Create($"CALCRD_{Guid.NewGuid():N}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader of January" }));
                db.Roles.Add(role);
                await db.SaveChangesAsync().ConfigureAwait(true);
                db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Document.ProjectId, GrantLevel.Read));
                var assignment = new RoleAssignment(role.Id, reader.Id, null);
                assignment.SetScope(RoleAssignmentScope.Create(
                    [s.Document.ProjectId], sheetCodes: null, new PeriodKey(Anchor), new PeriodKey(Anchor)));
                db.RoleAssignments.Add(assignment);
                await db.SaveChangesAsync().ConfigureAwait(true);

                foreach (var (jobId, period) in new[] { (january, Anchor), (september, Month), (failedId, Month), (olderId, Anchor) })
                {
                    var payload = string.Create(CultureInfo.InvariantCulture, $"{{\"periodKey\":{period}}}");
                    await db.JobProgresses.Where(p => p.JobId == jobId)
                        .ExecuteUpdateAsync(u => u.SetProperty(p => p.Payload, payload)).ConfigureAwait(true);
                }
            }

            using var app = new EcrApiFactory(sql);
            using var limited = await SignedInAsync(app, readerName).ConfigureAwait(true);
            using var whole = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var own = await StatusAsync(limited, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.Equal(january, Assert.Single(own.GetProperty("activeJobs").EnumerateArray()).GetProperty("jobId").GetString());
            Assert.Equal(olderId, own.GetProperty("lastFailure").GetProperty("jobId").GetString());

            var all = await StatusAsync(whole, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.Equal(2, all.GetProperty("activeJobs").GetArrayLength());
            Assert.Equal(failedId, all.GetProperty("lastFailure").GetProperty("jobId").GetString());

            // F199: only the job of September is left. The server refuses to submit January because of it, so the role is told that a calculation
            // is owed, but not which one, whose it is and of what month.
            await using (var db = s.Builder.CreateContext())
            {
                await db.JobProgresses.Where(p => p.JobId == january).ExecuteDeleteAsync().ConfigureAwait(true);
            }

            var left = await StatusAsync(limited, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            var owed = Assert.Single(left.GetProperty("activeJobs").EnumerateArray());
            Assert.Equal(("owed", "owed"), (owed.GetProperty("jobId").GetString(), owed.GetProperty("kind").GetString()));
            Assert.Equal(JsonValueKind.Null, owed.GetProperty("currentPeriodKey").ValueKind);
            Assert.Equal(JsonValueKind.Null, owed.GetProperty("startedByDisplayName").ValueKind);
            Assert.DoesNotContain(september, left.GetRawText(), StringComparison.Ordinal);
            var seen = await StatusAsync(whole, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.Equal(september, Assert.Single(seen.GetProperty("activeJobs").EnumerateArray()).GetProperty("jobId").GetString());
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.JobProgresses.Where(p => p.JobId == january || p.JobId == september || p.JobId == failedId || p.JobId == olderId)
                .ExecuteDeleteAsync().ConfigureAwait(true);
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// F199: a job of formulas is told only in the year of its cells, as the gate of submission holds it. The state disables Submit and Approve
    /// by the jobs it names, so a job of the last year would stop this year although the server lets it through.
    /// </summary>
    [Theory]
    [InlineData(202512, false)]
    [InlineData(202503, false)]
    [InlineData(Month, true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task Formulas_of_an_edit_are_told_in_their_year_only(int edited, bool told)
    {
        var s = await ArrangeAsync(yearLayout: false).ConfigureAwait(true);
        var id = $"IFormulaRecalculationJob~doc{Num(s.Document.DocumentId)}-formula-u{Num(s.UserId)}~{Guid.NewGuid():N}";
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                var job = new JobProgress(id, JobListKinds.FormulaRecalculationJobCode, DateTime.UtcNow, s.UserId);
                job.Queue(DateTime.UtcNow, "corr", s.Document.DocumentId);
                db.JobProgresses.Add(job);
                await db.SaveChangesAsync().ConfigureAwait(true);
                var payload = string.Create(CultureInfo.InvariantCulture, $"{{\"periodKey\":{edited},\"cells\":[{{\"periodKey\":{edited}}}]}}");
                await db.JobProgresses.Where(p => p.JobId == id)
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.Payload, payload)).ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var status = await StatusAsync(client, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            string[] expected = told ? [id] : [];
            Assert.Equal(expected, status.GetProperty("activeJobs").EnumerateArray().Select(j => j.GetProperty("jobId").GetString()));
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.JobProgresses.Where(p => p.JobId == id).ExecuteDeleteAsync().ConfigureAwait(true);
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>F199: the ceiling of the list counts the jobs of the year on the screen, so jobs of another year push none of them out.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task Jobs_of_another_year_do_not_push_a_job_of_this_year_out_of_the_list()
    {
        const int others = 45; // more than two whole reads of the list
        var s = await ArrangeAsync(yearLayout: false).ConfigureAwait(true);
        var document = Num(s.Document.DocumentId);
        var mine = $"IRecalculationJob~doc{document}-p{Num(Anchor)}~{Guid.NewGuid():N}";
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                var asked = DateTime.UtcNow.AddMinutes(-5);
                for (var i = 0; i < others; i++)
                {
                    var job = new JobProgress(
                        $"IFormulaRecalculationJob~doc{document}-formula-u{Num(s.UserId)}~{Guid.NewGuid():N}", JobListKinds.FormulaRecalculationJobCode, asked, s.UserId);
                    job.Queue(asked, "corr", s.Document.DocumentId);
                    db.JobProgresses.Add(job);
                }

                await db.SaveChangesAsync().ConfigureAwait(true);
                await db.JobProgresses.Where(p => p.DocumentId == s.Document.DocumentId)
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.Payload, "{\"periodKey\":202503,\"cells\":[{\"periodKey\":202503}]}")).ConfigureAwait(true);

                var last = new JobProgress(mine, JobListKinds.RecalculationJobCode, DateTime.UtcNow, s.UserId);
                last.Queue(DateTime.UtcNow, "corr", s.Document.DocumentId);
                db.JobProgresses.Add(last);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var status = await StatusAsync(client, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            Assert.Equal([mine], status.GetProperty("activeJobs").EnumerateArray().Select(j => j.GetProperty("jobId").GetString()));
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.JobProgresses.Where(p => p.DocumentId == s.Document.DocumentId).ExecuteDeleteAsync().ConfigureAwait(true);
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// F199: a recalculation of another year is not told either. The gate lets this year through, and the page would keep Submit disabled for nothing.
    /// </summary>
    /// <remarks>The rule is the one of the gate: without a known year the job is told.</remarks>
    [Theory]
    [InlineData("-p202503", null, false)]
    [InlineData("-y2025", null, false)]
    [InlineData("-auto", "{\"periodKey\":202503}", false)]
    [InlineData("-p202609", null, true)]
    [InlineData("-auto", null, true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task Recalculations_are_told_in_their_year_only(string target, string? payload, bool told)
    {
        var s = await ArrangeAsync(yearLayout: false).ConfigureAwait(true);
        var id = $"IRecalculationJob~doc{Num(s.Document.DocumentId)}{target}~{Guid.NewGuid():N}";
        try
        {
            await QueuedAsync(s, id, JobListKinds.RecalculationJobCode, payload).ConfigureAwait(true);
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var status = await StatusAsync(client, s.Document.DocumentId, Anchor).ConfigureAwait(true);
            string[] expected = told ? [id] : [];
            Assert.Equal(expected, status.GetProperty("activeJobs").EnumerateArray().Select(j => j.GetProperty("jobId").GetString()));
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.JobProgresses.Where(p => p.JobId == id).ExecuteDeleteAsync().ConfigureAwait(true);
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// F199: an edit of thousands of cells has a payload of up to half a million characters, and the state is asked every few seconds: the cells
    /// are read once, and again only when the job has got more of them.
    /// </summary>
    /// <remarks>Mutation: read the payload of the formulas with every question - about a megabyte each time.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task Cells_of_an_edit_do_not_travel_with_every_question()
    {
        var s = await ArrangeAsync(yearLayout: false).ConfigureAwait(true);
        var id = $"IFormulaRecalculationJob~doc{Num(s.Document.DocumentId)}-formula-u{Num(s.UserId)}~{Guid.NewGuid():N}";
        try
        {
            var cells = string.Join(',', Enumerable.Range(1, 9_000)
                .Select(i => $"{{\"rowId\":{Num(1_000_000 + i)},\"columnDefId\":{Num(i % 40)},\"periodKey\":202503}}"));
            var payload = $"{{\"tableInstanceId\":1,\"periodKey\":202503,\"cells\":[{cells}],\"documentId\":1}}";
            Assert.InRange(payload.Length, 400_000, JobQueueLimits.MaxPayloadLength);
            await QueuedAsync(s, id, JobListKinds.FormulaRecalculationJobCode, payload).ConfigureAwait(true);

            await using var db = s.Builder.CreateContext();
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var store = new DocumentCalcStatusStore(db, cache: cache);
            var connection = (SqlConnection)db.Database.GetDbConnection();
            await connection.OpenAsync().ConfigureAwait(true);
            connection.StatisticsEnabled = true;
            Assert.Single((await store.ActiveAsync(s.Document.DocumentId, 2025, default).ConfigureAwait(true)).Jobs);
            Assert.Empty((await store.ActiveAsync(s.Document.DocumentId, Anchor / 100, default).ConfigureAwait(true)).Jobs);

            connection.ResetStatistics();
            var again = Assert.Single((await store.ActiveAsync(s.Document.DocumentId, 2025, default).ConfigureAwait(true)).Jobs);
            Assert.Equal(202503, again.CurrentPeriodKey);
            Assert.InRange((long)connection.RetrieveStatistics()["BytesReceived"]!, 1, 20_000);

            var more = payload.Replace("],", $",{{\"rowId\":1,\"columnDefId\":1,\"periodKey\":{Num(Anchor)}}}],", StringComparison.Ordinal);
            await db.JobProgresses.Where(p => p.JobId == id).ExecuteUpdateAsync(u => u.SetProperty(p => p.Payload, more)).ConfigureAwait(true);
            Assert.Single((await store.ActiveAsync(s.Document.DocumentId, Anchor / 100, default).ConfigureAwait(true)).Jobs);
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.JobProgresses.Where(p => p.JobId == id).ExecuteDeleteAsync().ConfigureAwait(true);
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// F80: the page keeps the answer that was read later, and the answers may come from two web servers. The moment is of the clock they share,
    /// so a server whose clock is ahead does not hold the answers of the others back. The clock of a server is ours here, as it is while the
    /// difference to the database is not known. Each server is asked once: a second answer of one may come from its memory, and is as old as that.
    /// </summary>
    /// <remarks>Mutation: take the moment from the clock of the program - the second answer is ten minutes older than the first.</remarks>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F80")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Answers_of_two_servers_with_different_clocks_keep_the_order_they_were_read_in(bool busy)
    {
        var s = await ArrangeAsync(yearLayout: false).ConfigureAwait(true);
        var id = $"IRecalculationJob~doc{Num(s.Document.DocumentId)}-p{Num(s.Document.PeriodKey.Value)}~{Guid.NewGuid():N}";
        try
        {
            using var ahead = Server(TimeSpan.FromMinutes(5));
            using var behind = Server(TimeSpan.FromMinutes(-5));
            using var aheadToo = Server(TimeSpan.FromMinutes(5));
            using var first = await SignedInAsync(ahead, s.UserName).ConfigureAwait(true);
            using var second = await SignedInAsync(behind, s.UserName).ConfigureAwait(true);
            using var third = await SignedInAsync(aheadToo, s.UserName).ConfigureAwait(true);

            // After the start of the servers: one whose clock is ahead takes a job from before it for one that was left behind.
            if (busy)
            {
                await QueuedAsync(s, id, JobListKinds.RecalculationJobCode, payload: null).ConfigureAwait(true);
            }

            var from = await DatabaseNowAsync().ConfigureAwait(true);
            var read = new List<DateTime>();
            foreach (var client in new[] { first, second, third })
            {
                var answer = await StatusAsync(client, s.Document.DocumentId, s.Document.PeriodKey.Value).ConfigureAwait(true);
                Assert.Equal(busy ? 1 : 0, answer.GetProperty("activeJobs").GetArrayLength());
                Assert.EndsWith("Z", answer.GetProperty("readAt").GetString(), StringComparison.Ordinal);
                read.Add(answer.GetProperty("readAt").GetDateTime());
            }

            var to = await DatabaseNowAsync().ConfigureAwait(true);
            Assert.Equal(read.Order(), read);
            Assert.All(read, at => Assert.InRange(at, from, to));
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.JobProgresses.Where(p => p.JobId == id).ExecuteDeleteAsync().ConfigureAwait(true);
            await ReleaseAsync(s).ConfigureAwait(true);
        }

        EcrApiFactory Server(TimeSpan difference)
            => new(sql) { ExtraServices = services => services.AddSingleton<IClock>(new TestClock(DateTime.UtcNow + difference)) };

        async Task<DateTime> DatabaseNowAsync()
        {
            await using var db = s.Builder.CreateContext();
            var now = await db.Database.SqlQueryRaw<DateTime>("SELECT SYSUTCDATETIME() AS Value").SingleAsync().ConfigureAwait(true);
            return DateTime.SpecifyKind(now, DateTimeKind.Utc);
        }
    }

    private static async Task QueuedAsync(Scenario s, string id, string code, string? payload)
    {
        await using var db = s.Builder.CreateContext();
        var job = new JobProgress(id, code, DateTime.UtcNow, s.UserId);
        job.Queue(DateTime.UtcNow, "corr", s.Document.DocumentId);
        db.JobProgresses.Add(job);
        await db.SaveChangesAsync().ConfigureAwait(true);
        await db.JobProgresses.Where(p => p.JobId == id).ExecuteUpdateAsync(u => u.SetProperty(p => p.Payload, payload)).ConfigureAwait(true);
    }

    private static async Task<JsonElement> StatusAsync(HttpClient client, long documentId, int periodKey)
    {
        var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{Num(documentId)}/calc-status?periodKey={Num(periodKey)}", UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> CardAsync(HttpClient client, long documentId, int periodKey)
    {
        var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{Num(documentId)}?periodKey={Num(periodKey)}", UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<Scenario> ArrangeAsync(bool yearLayout)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: Anchor).ConfigureAwait(true);
        await builder.AddPeriodAsync(document, new PeriodKey(Month)).ConfigureAwait(true);

        await using var db = builder.CreateContext();
        if (yearLayout)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {document.TemplateVersionId};")
                .ConfigureAwait(true);
        }

        await SetStateAsync(db, document, Anchor, PeriodState.Open).ConfigureAwait(true);

        var userName = $"calcst_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"CALCST_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Calc status" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(true);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Write));
        await db.SaveChangesAsync().ConfigureAwait(true);

        return new Scenario(builder, document, userName, user.Id);
    }

    private static async Task SetStateAsync(EcrDbContext db, TestDocument document, int periodKey, PeriodState state)
    {
        var period = await db.Periods
            .SingleAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey).ConfigureAwait(true);
        period.AdvanceTo(state, DateTime.UtcNow);
        await db.SaveChangesAsync().ConfigureAwait(true);
    }

    private static async Task<int> VersionAsync(EcrDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var methodology = new Methodology(
            EcrCode.Create($"CS_{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(true);

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, RunAt);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(true);
        return version.Id;
    }

    /// <summary>Актуальний прогін документа за місяць з одним числом (попередній актуальний того самого місяця — знято).</summary>
    private static async Task MonthRunAsync(EcrDbContext db, TestDocument document, int versionId, int periodKey, DateTime startedAt)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {document.ProjectId} AND PeriodKey = {periodKey} AND Status = N'Current';")
            .ConfigureAwait(true);

        var run = new CalculationRun(document.ProjectId, periodKey, triggeredByUserId: null, startedAt, document.DocumentId);
        run.Complete("Succeeded", startedAt.AddMinutes(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync().ConfigureAwait(true);

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(true);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {versionId},
                    {periodKey}, {document.DocumentId}, N'row-1', N'E_CO2', CAST(1 AS decimal(34,16)), {unitId})
            """).ConfigureAwait(true);
    }

    private static Task<int> EditAsync(EcrDbContext db, TestDocument document, int periodKey, DateTime changedAt)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId,
                 OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            VALUES ({changedAt}, {periodKey}, {document.DocumentId}, 1, N'R1', {document.ColumnDefIds[0]}, N'1', N'2', 1, N'UserEdit', 0);
            """);

    /// <summary>
    /// Ізоляція колекції «SqlServer»: актуальні прогони тесту знімаються з актуальних (прогрів карти застарілості бере
    /// два найновіші періоди з актуальним прогоном по всій базі — див. <c>DocumentStaleResultsStoreTests.ReleaseMonthRunsAsync</c>).
    /// </summary>
    private static async Task ReleaseAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {s.Document.ProjectId} AND Status = N'Current';")
            .ConfigureAwait(true);

        // ✎ b30: і режим власника назад — проєкт режиму власника ховає лічильники аркушів огляду кампанії всім читачам без
        // Document.ViewAll (OwnerScopedProjectIds — по всій базі) і ламав би контроль HiddenSheetRouteMatrixTests у шарді.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.Legacy} WHERE Id = {s.Document.ProjectId};")
            .ConfigureAwait(true);

        // ✎ recalc-window: тест вікна активує проєкт — у спільній базі активним він не лишається.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Draft}, WindowOffsetDays = NULL WHERE Id = {s.Document.ProjectId} AND Status = {(int)ProjectStatus.Active};")
            .ConfigureAwait(true);
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(true);
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed record Scenario(TestDocumentBuilder Builder, TestDocument Document, string UserName, int UserId);
}
