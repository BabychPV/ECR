using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Projects.Rollover;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Notifications;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Notifications;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P2): листи автопозначки архіву на справжньому SQL — справжні сховища, ядро позначки,
/// черга <c>itg.NotificationOutbox</c> і <c>sys_ecr.ArchiveNotice</c>; каталог рядків — підроблений (тексти сіду перевіряють
/// сторожі сіду).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Лист і позначка (чи відбиток причин) — в ОДНІЙ транзакції: збій після постановки листа відкочує лист, збій листа —
/// позначку. Кожен тест знімає відбиток <c>arc.*</c> до/після: листи архіву не чіпають.
/// </para>
/// <para>
/// Рядки черги тесту відрізняються адресою власника (унікальна на тест) і ПРИБИРАЮТЬСЯ після тесту
/// (<see cref="DisposeAsync"/>): <c>OutboxDispatcher.FlushAsync</c> у тестах черги шле всі <c>Pending</c> рядки спільної
/// бази, і залишені листи робили їх червоними.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class ArchiveReadinessMailTests(SqlServerFixture sql) : IAsyncLifetime
{
    private static readonly DateTime Now = new(2099, 1, 10, 3, 0, 0, DateTimeKind.Utc);

    private static readonly FakeUiStringCatalog Catalog = new FakeUiStringCatalog()
        .Add("en", ArchiveReadinessMailNotifier.NotReadySubjectKey, "Project {code} not ready")
        .Add("en", ArchiveReadinessMailNotifier.NotReadyBodyKey, "Reasons: {reasons}. Sheets ({count}):{sheets}Open {link}")
        .Add("en", ArchiveReadinessMailNotifier.SheetLineKey, "- {document} / {sheet} ({period}): {status} - {link}")
        .Add("en", ArchiveReadinessMailNotifier.StatusNotSubmittedKey, "returned for rework")
        .Add("en", ArchiveReadinessMailNotifier.StatusSubmittedKey, "submitted, not approved")
        .Add("en", ArchiveReadinessMailNotifier.ArchivedSubjectKey, "Project {code} archived")
        .Add("en", ArchiveReadinessMailNotifier.ArchivedBodyKey, "Archived {code}: {link}");

    /// <summary>Адреси власників тесту — їхні рядки черги прибираються після тесту.</summary>
    private readonly List<string> _emails = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var email in _emails)
        {
            await ExecuteAsync($"DELETE FROM itg.NotificationOutbox WHERE Recipients = N'{email}'");
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Лист_не_готовий_один_на_ті_самі_причини_повтор_після_зміни_і_через_7_днів_архів_не_змінено()
    {
        var s = await ArrangeAsync();
        var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
        var clock = new TestClock(Now);

        var first = await RunAsync(s, clock);
        Assert.Equal(s.ProjectId, Assert.Single(first.NotReady).ProjectId);
        Assert.Empty(first.Errors);
        Assert.Equal(1L, await MailsAsync(s.Email, ArchiveReadinessMailNotifier.NotReadyEventCode));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM itg.NotificationOutbox
             WHERE Recipients = N'{s.Email}' AND Body LIKE N'%{s.BusinessKey} / {s.SheetCode}%returned for rework - /documents/{s.DocumentId}?periodKey=%'
            """));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM sys_ecr.ArchiveNotice WHERE ProjectId = {s.ProjectId} AND Kind = 1 AND DATALENGTH(BlockersHash) = 32"));

        // Щогодинний прогін із тими самими причинами — без нового листа.
        clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(s, clock);
        clock.Advance(TimeSpan.FromDays(3));
        await RunAsync(s, clock);
        Assert.Equal(1L, await MailsAsync(s.Email, ArchiveReadinessMailNotifier.NotReadyEventCode));

        // Аркуш подано знову (причини змінились) — лист одразу.
        await ExecuteAsync($"""
            UPDATE wf.ApprovalState SET Status = {(byte)DocumentStatus.Submitted}, SubmittedAt = SYSUTCDATETIME()
             WHERE DocumentId = {s.DocumentId} AND SheetDefId = {s.SheetDefId} AND PeriodKey = {s.PeriodKey}
            """);
        await RunAsync(s, clock);
        Assert.Equal(2L, await MailsAsync(s.Email, ArchiveReadinessMailNotifier.NotReadyEventCode));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM itg.NotificationOutbox WHERE Recipients = N'{s.Email}' AND Body LIKE N'%submitted, not approved%'"));

        // Ті самі причини 7 днів поспіль — нагадування.
        clock.Advance(TimeSpan.FromDays(7));
        await RunAsync(s, clock);
        Assert.Equal(3L, await MailsAsync(s.Email, ArchiveReadinessMailNotifier.NotReadyEventCode));

        // Позначки немає, стани періодів не зсунуто листом, архів той самий.
        Assert.Equal((long)ProjectStatus.Active, await ScalarAsync($"SELECT Status FROM doc.Project WHERE Id = {s.ProjectId}"));
        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Лист_не_готовий_і_відбиток_причин_в_одній_транзакції()
    {
        var s = await ArrangeAsync();

        // Збій запису відбитка ПІСЛЯ постановки листа: ні листа, ні відбитка.
        var broken = await RunAsync(s, new TestClock(Now), failNoticeSave: true);
        Assert.Single(broken.Errors);
        Assert.Equal(0L, await MailsAsync(s.Email, ArchiveReadinessMailNotifier.NotReadyEventCode));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM sys_ecr.ArchiveNotice WHERE ProjectId = {s.ProjectId}"));

        // Наступний прогін без збою — лист і відбиток разом.
        var ok = await RunAsync(s, new TestClock(Now.AddHours(1)));
        Assert.Empty(ok.Errors);
        Assert.Equal(1L, await MailsAsync(s.Email, ArchiveReadinessMailNotifier.NotReadyEventCode));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM sys_ecr.ArchiveNotice WHERE ProjectId = {s.ProjectId}"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Лист_заархівовано_і_позначка_в_одній_транзакції_архів_не_змінено()
    {
        var s = await ArrangeAsync();
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            new ArchiveReadinessStore(db).Add(SheetPeriodWaiver.Create(s.DocumentId, null, null, "Unit idle", s.OwnerId, Now));
            await db.SaveChangesAsync();
        }

        await ExecuteAsync($"""
            INSERT sys_ecr.ArchiveNotice (ProjectId, Kind, BlockersHash, SentAt)
            VALUES ({s.ProjectId}, 1, HASHBYTES('SHA2_256', N'old'), '2098-12-01');
            """);
        var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);

        // Збій журналу ПІСЛЯ постановки листа: ні позначки, ні листа, відбиток лишився.
        var failing = Substitute.For<IAuditWriter>();
        failing.WriteStructureChangeAsync(Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("audit down")));
        var broken = await RunAsync(s, new TestClock(Now), audit: failing);
        Assert.Single(broken.Errors);
        Assert.Empty(broken.Archived);
        Assert.Equal((long)ProjectStatus.Active, await ScalarAsync($"SELECT Status FROM doc.Project WHERE Id = {s.ProjectId}"));
        Assert.Equal(0L, await MailsAsync(s.Email, ArchiveReadinessMailNotifier.ArchivedEventCode));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM sys_ecr.ArchiveNotice WHERE ProjectId = {s.ProjectId}"));

        // Без збою — позначка, рівно один лист і забутий відбиток.
        var ok = await RunAsync(s, new TestClock(Now));
        Assert.Equal(s.ProjectId, Assert.Single(ok.Archived).ProjectId);
        Assert.Equal((long)ProjectStatus.Archived, await ScalarAsync($"SELECT Status FROM doc.Project WHERE Id = {s.ProjectId}"));
        Assert.Equal(1L, await MailsAsync(s.Email, ArchiveReadinessMailNotifier.ArchivedEventCode));
        Assert.Equal(0L, await MailsAsync(s.Email, ArchiveReadinessMailNotifier.NotReadyEventCode));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM sys_ecr.ArchiveNotice WHERE ProjectId = {s.ProjectId}"));

        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
    }

    private async Task<ProjectAutoArchiveSummary> RunAsync(
        Scenario s, TestClock clock, bool failNoticeSave = false, IAuditWriter? audit = null)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var configuration = new ConfigurationBuilder().Build();
        var recipients = new ProjectRolloverRecipientStore(db, clock, configuration);
        IArchiveNoticeStore notices = new ArchiveNoticeStore(db);
        if (failNoticeSave)
        {
            notices = new FailingSave(notices);
        }

        var notifier = new ArchiveReadinessMailNotifier(
            new ProjectRolloverRecipientResolver(recipients), recipients, new SheetWorkflowMailStore(db, clock, configuration),
            Catalog, new NotificationOutboxStore(db, clock), notices, clock);
        var settings = Substitute.For<IProjectWindowStore>();
        settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, Arg.Any<CancellationToken>()).Returns("1");
        var runner = new ProjectAutoArchiveRunner(
            new PeriodStore(db),
            new OnlyProject(new ArchiveReadinessStore(db), s.ProjectId),
            settings,
            new UnitOfWork(db, clock),
            clock,
            new DocumentPeriodReopenStore(db),
            audit: audit ?? new AuditWriter(db),
            notifier: notifier);
        return await runner.RunAsync(CancellationToken.None);
    }

    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(ct: CancellationToken.None);
        var email = $"arc-{Guid.NewGuid():N}@example.test";
        _emails.Add(email);
        int ownerId;
        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            var name = $"an_{Guid.NewGuid():N}"[..20];
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash("Archive-Notify-2099!"));
            user.SetEmail(email);
            db.Users.Add(user);
            await db.SaveChangesAsync();
            ownerId = user.Id;
        }

        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = {(int)ProjectStatus.Active}, OwnerUserId = {ownerId} WHERE Id = {doc.ProjectId};
            UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {doc.ProjectId};
            """);

        // ✎ 16.12 (рішення власника): блокує лише поданий колись аркуш — тут повернутий у чернетку (подання є, стан Draft).
        await ExecuteAsync($"""
            INSERT wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, SubmittedAt, SubmittedByUserId)
            VALUES ({doc.DocumentId}, {doc.SheetDefId}, {doc.PeriodKey.Value}, {(byte)DocumentStatus.Draft}, SYSUTCDATETIME(), {ownerId})
            """);
        var businessKey = (string)(await RawScalarAsync($"SELECT BusinessKey FROM doc.Document WHERE Id = {doc.DocumentId}"))!;
        return new Scenario(doc.ProjectId, doc.DocumentId, doc.SheetDefId, doc.SheetCode, doc.PeriodKey.Value, businessKey, ownerId, email);
    }

    private Task<long> MailsAsync(string email, string eventCode)
        => ScalarAsync($"SELECT COUNT(*) FROM itg.NotificationOutbox WHERE Recipients = N'{email}' AND EventCode = N'{eventCode}'");

    private async Task<long> ScalarAsync(string query)
    {
        var result = await RawScalarAsync(query);
        return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private async Task<object?> RawScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return await command.ExecuteScalarAsync();
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Scenario(
        int ProjectId, long DocumentId, int SheetDefId, string SheetCode, int PeriodKey, string BusinessKey, int OwnerId, string Email);

    /// <summary>Запис відбитка виконується, а потім падає — збій ПІСЛЯ постановки листа в тій самій транзакції.</summary>
    private sealed class FailingSave(IArchiveNoticeStore inner) : IArchiveNoticeStore
    {
        public Task<ArchiveNotice?> FindAsync(int projectId, ArchiveNoticeKind kind, CancellationToken ct) => inner.FindAsync(projectId, kind, ct);

        public async Task SaveAsync(int projectId, ArchiveNoticeKind kind, ArchiveNotice notice, CancellationToken ct)
        {
            await inner.SaveAsync(projectId, kind, notice, ct);
            throw new InvalidOperationException("notice down");
        }

        public Task ClearAsync(int projectId, CancellationToken ct) => inner.ClearAsync(projectId, ct);
    }

    /// <summary>Справжнє сховище готовності, але кандидат автопозначки — лише свій проєкт.</summary>
    private sealed class OnlyProject(IArchiveReadinessStore inner, int projectId) : IArchiveReadinessStore
    {
        public Task<ArchiveReadinessData> ReadAsync(int id, DateTime utcNow, CancellationToken ct) => inner.ReadAsync(id, utcNow, ct);

        public Task<IReadOnlyList<SheetPeriodStatus>> DocumentSheetStatesAsync(int id, long documentId, CancellationToken ct)
            => inner.DocumentSheetStatesAsync(id, documentId, ct);

        public Task<SheetWaiverTarget?> FindTargetAsync(long documentId, long? documentSheetId, CancellationToken ct)
            => inner.FindTargetAsync(documentId, documentSheetId, ct);

        public Task<IReadOnlyList<SheetPeriodWaiverView>> ListActiveWaiversAsync(int id, CancellationToken ct)
            => inner.ListActiveWaiversAsync(id, ct);

        public Task<SheetPeriodWaiver?> FindWaiverAsync(int waiverId, CancellationToken ct) => inner.FindWaiverAsync(waiverId, ct);

        public Task<bool> ActiveWaiverExistsAsync(long documentId, long? documentSheetId, int? periodKey, CancellationToken ct)
            => inner.ActiveWaiverExistsAsync(documentId, documentSheetId, periodKey, ct);

        public void Add(SheetPeriodWaiver waiver) => inner.Add(waiver);

        public Task<IReadOnlyList<int>> ListAutoArchiveCandidatesAsync(DateOnly periodEndBefore, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<int>>([projectId]);

        public void DiscardChanges() => inner.DiscardChanges();
    }
}
