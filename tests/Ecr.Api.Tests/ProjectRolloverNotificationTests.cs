// tests/Ecr.Api.Tests/ProjectRolloverNotificationTests.cs
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Rollover;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window (етап 6, §9 п.3–4, п.8): листи переходу року — справжній SQL, справжні завдання, фабрика, черга;
/// транспорт пошти — підроблений (налаштований / не налаштований). Проєкт — у поясі Asia/Atyrau (UTC+5).
/// </summary>
/// <remarks>
/// ⚠ Завдання обходить УСІ активні проєкти спільної бази, тож сховище звужене до проєктів тесту (<see cref="OwnProjects"/>).
/// Рядки черги тесту відрізняються адресою отримувача (унікальна на тест).
/// Мутація (локально, 14.12): нагадування без обох захистів від повтору — і без відбору <c>RemindedAt: null</c> у
/// завданні, і без умови <c>MarkReminded</c> під замком — червоний тест нагадування. Лише одна з двох умов захист не
/// знімає (друга лишається), тож мутація одного рядка зелена — це очікувано.
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectRolloverNotificationTests(SqlServerFixture sql)
{
    /// <summary>16.11.2026 00:00 в Asia/Atyrau: рівно за 45 днів до 31.12.2026.</summary>
    private static readonly DateTime DueUtc = new(2026, 11, 15, 19, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Лист_про_чернетку_пишеться_в_транзакції_створення_а_без_пошти_чекає_в_черзі()
    {
        var s = await ArrangeAsync();

        // Відкат створення (збій журналу структурних змін ПІСЛЯ постановки листа) — ні наступника, ні листа.
        var failing = Substitute.For<IAuditWriter>();
        failing.WriteStructureChangeAsync(
                Arg.Is<StructureChangeRecord>(r => r.Operation == ProjectSuccessorFactory.AuditOperation), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("audit down")));
        await using (var broken = Provider(new TestClock(DueUtc), configure: services => services.AddScoped(_ => failing), s.ProjectId))
        {
            await Assert.ThrowsAsync<AggregateException>(() => RunAsync(broken));
        }

        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
        Assert.Equal(0L, await MailsAsync(s.OwnerEmail));

        // Те саме без збою: наступник і рівно один лист власнику (переліку отримувачів немає).
        var sender = Substitute.For<INotificationSender>();
        sender.IsConfigured.Returns(false);
        await using var provider = Provider(new TestClock(DueUtc), configure: services => services.AddSingleton(sender), s.ProjectId);
        await RunAsync(provider);
        var successorCode = await TextAsync($"SELECT Code FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}");
        Assert.Equal(1L, await MailsAsync(s.OwnerEmail, ProjectRolloverNotifier.CreatedEventCode));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM itg.NotificationOutbox WHERE Recipients = N'{s.OwnerEmail}' AND State = N'Pending' AND Subject LIKE N'%{successorCode}%' AND Body LIKE N'%/projects/%/lifecycle%'"));

        // Пошту не налаштовано: «відправити зараз» нічого не чіпає — лист чекає, спроба не витрачена.
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IOutboxFlushJob>()
                .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        await sender.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default);
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM itg.NotificationOutbox WHERE Recipients = N'{s.OwnerEmail}' AND State = N'Pending' AND Attempts = 0"));

        // Пошту налаштовано — лист іде адресату.
        sender.IsConfigured.Returns(true);
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>()
                .FlushAsync(ProjectRolloverNotifier.CreatedEventCode, CancellationToken.None);
        }

        await sender.Received(1).SendAsync(
            Arg.Is<IReadOnlyList<string>>(r => r.Count == 1 && r[0] == s.OwnerEmail), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM itg.NotificationOutbox WHERE Recipients = N'{s.OwnerEmail}' AND State = N'Sent'"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Нагадування_листом_одне_і_не_повторює_нагадування_позначене_до_етапу_6()
    {
        var fresh = await ArrangeAsync();
        var old = await ArrangeAsync();
        var clock = new TestClock(DueUtc);
        await using var provider = Provider(clock, configure: null, fresh.ProjectId, old.ProjectId);
        await RunAsync(provider);
        Assert.Equal(1L, await MailsAsync(fresh.OwnerEmail, ProjectRolloverNotifier.CreatedEventCode));
        Assert.Equal(1L, await MailsAsync(old.OwnerEmail, ProjectRolloverNotifier.CreatedEventCode));

        // Нагадування цього рядка вже було (журнал, до етапу 6): RemindedAt стоїть.
        await ExecuteAsync($"UPDATE doc.ProjectRollover SET RemindedAt = '2026-12-01' WHERE PredecessorProjectId = {old.ProjectId}");

        // K = 14 (типове): 18.12 у поясі майданчика; двічі.
        clock.Set(new DateTime(2026, 12, 17, 19, 0, 0, DateTimeKind.Utc));
        await RunAsync(provider);
        clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(provider);

        Assert.Equal(1L, await MailsAsync(fresh.OwnerEmail, ProjectRolloverNotifier.ReminderEventCode));
        Assert.Equal(0L, await MailsAsync(old.OwnerEmail, ProjectRolloverNotifier.ReminderEventCode));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Дані_PI_без_активного_проєкту_листом_отримувачам_переліку_лише_коли_рядків_побільшало()
    {
        var s = await ArrangeAsync();
        var subjectId = await BindStreamAsync(s.ProjectId);

        // Перелік проєкту: роль, носій якої має пошту; власник у переліку не значиться — листа не отримує.
        var holder = await AddRoleRecipientAsync(s.ProjectId);
        var clock = new TestClock(DueUtc);
        await using var provider = Provider(clock, configure: null, s.ProjectId);
        await RunAsync(provider);
        Assert.Equal(1L, await MailsAsync(holder, ProjectRolloverNotifier.CreatedEventCode));
        Assert.Equal(0L, await MailsAsync(s.OwnerEmail));

        // Перелік попередника перейшов на чернетку.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM sys_ecr.ProjectRolloverRecipient r JOIN doc.Project n ON n.Id = r.ProjectId
             WHERE n.PredecessorProjectId = {s.ProjectId} AND r.RoleId IS NOT NULL
            """));

        await AddRowsAsync(subjectId, 202701, 2);
        clock.Set(new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc));
        await RunAsync(provider);
        clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(provider);
        Assert.Equal(1L, await MailsAsync(holder, ProjectRolloverNotifier.UnownedEventCode));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM itg.NotificationOutbox WHERE Recipients = N'{holder}' AND EventCode = N'{ProjectRolloverNotifier.UnownedEventCode}' AND Body LIKE N'2 %'"));

        await AddRowsAsync(subjectId, 202702, 1);
        clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(provider);
        Assert.Equal(2L, await MailsAsync(holder, ProjectRolloverNotifier.UnownedEventCode));
    }

    private static async Task RunAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ProjectRolloverJob>()
            .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    private Task<long> MailsAsync(string email, string? eventCode = null)
        => ScalarAsync(
            $"SELECT COUNT(*) FROM itg.NotificationOutbox WHERE Recipients = N'{email}'"
            + (eventCode is null ? string.Empty : $" AND EventCode = N'{eventCode}'"));

    private ServiceProvider Provider(TestClock clock, Action<IServiceCollection>? configure, params int[] ownProjects)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton<ICurrentUser>(Substitute.For<ICurrentUser>());
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(clock);
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        services.AddScoped<IProjectRolloverStore>(sp => new OwnProjects(new ProjectRolloverStore(sp.GetRequiredService<EcrDbContext>()), ownProjects));
        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    /// <summary>Активний проєкт 2026 у поясі Asia/Atyrau, перехід увімкнено (N = 45), власник — новий користувач із поштою.</summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();
        var email = $"owner-{Guid.NewGuid():N}@example.test";
        var ownerId = await AddUserAsync(email);
        // ⛔ S-4 (аудит 17.12): листи — лише тим, хто проєкт бачить; власник тут бачить (грант Read).
        await GrantReadAsync(ownerId, doc.ProjectId);
        await ExecuteAsync($"""
            UPDATE doc.Project SET TimeZoneId = N'Asia/Atyrau', RolloverEnabled = 1, RolloverLeadDays = 45, OwnerUserId = {ownerId},
                   PeriodStart = '2026-01-01', PeriodEnd = '2026-12-31', Status = {(byte)ProjectStatus.Active}
             WHERE Id = {doc.ProjectId};
            """);
        return new Scenario(doc.ProjectId, email);
    }

    private async Task<int> AddUserAsync(string email)
    {
        await using var db = Context();
        var name = $"rn_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash("Rollover-Notify-2026!"));
        user.SetEmail(email);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>Роль у переліку отримувачів проєкту; її носій — новий користувач із поштою (повертається адреса).</summary>
    private async Task<string> AddRoleRecipientAsync(int projectId)
    {
        var email = $"holder-{Guid.NewGuid():N}@example.test";
        var userId = await AddUserAsync(email);
        await using var db = Context();
        var role = new Role(EcrCode.Create($"RN_{Guid.NewGuid():N}"[..20].ToUpperInvariant()), Name("Rollover recipients"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RoleAssignments.Add(new RoleAssignment(role.Id, userId, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Read)); // S-4: бачить проєкт
        await db.SaveChangesAsync();
        await ExecuteAsync(
            $"INSERT sys_ecr.ProjectRolloverRecipient (ProjectId, RoleId, Email, MyTasks) VALUES ({projectId}, {role.Id}, 1, 0)");
        return email;
    }

    /// <summary>Окрема роль із грантом <c>Read</c> на проєкт — користувач проєкт бачить.</summary>
    private async Task GrantReadAsync(int userId, int projectId)
    {
        await using var db = Context();
        var role = new Role(EcrCode.Create($"RNR_{Guid.NewGuid():N}"[..20].ToUpperInvariant()), Name("Rollover reader"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RoleAssignments.Add(new RoleAssignment(role.Id, userId, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Read));
        await db.SaveChangesAsync();
    }

    /// <summary>Розрахунковий потік (з методологією), прив'язаний до проєкту.</summary>
    private async Task<int> BindStreamAsync(int projectId)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = Context();
        var methodology = new Methodology(EcrCode.Create("RON_" + tag), Name("rollover notify"));
        db.Methodologies.Add(methodology);
        var source = new DataSource(EcrCode.Create("RONSRC_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var subject = new CalcSubject(
            "RON_STREAM_" + tag, "Rollover notify " + tag, source.Id,
            "SELECT EFID, StartTime FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
            "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();
        db.CalcSubjectProjects.Add(new CalcSubjectProject(subject.Id, projectId, 0, 0));
        await db.SaveChangesAsync();
        return subject.Id;
    }

    private async Task AddRowsAsync(int subjectId, int periodKey, int count)
    {
        await using var db = Context();
        var at = new DateTime(periodKey / 100, periodKey % 100, 2, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < count; i++)
        {
            var row = new CalcSubjectSourceRow(subjectId, $"N{periodKey}_{i}_{Guid.NewGuid():N}"[..24]);
            row.Set("E" + i, at, periodKey, null, null, "{}", "hash", at);
            db.CalcSubjectSourceRows.Add(row);
        }

        await db.SaveChangesAsync();
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private async Task<long> ScalarAsync(string query)
    {
        var result = await RawScalarAsync(query);
        return result is null or DBNull ? 0 : Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<string> TextAsync(string query) => (string)(await RawScalarAsync(query))!;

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

    private sealed record Scenario(int ProjectId, string OwnerEmail);

    /// <summary>Сховище, звужене до проєктів тесту: переліки кандидатів і неактивованих — лише свої.</summary>
    private sealed class OwnProjects(ProjectRolloverStore inner, int[] own) : IProjectRolloverStore
    {
        public async Task<IReadOnlyList<ProjectRolloverCandidate>> ListCandidatesAsync(CancellationToken ct)
            => [.. (await inner.ListCandidatesAsync(ct)).Where(c => own.Contains(c.Id))];

        public async Task<IReadOnlyList<ProjectRolloverPending>> ListPendingAsync(CancellationToken ct)
            => [.. (await inner.ListPendingAsync(ct)).Where(p => own.Contains(p.PredecessorProjectId))];

        public Task<bool> LockPredecessorAsync(int projectId, CancellationToken ct) => inner.LockPredecessorAsync(projectId, ct);

        public Task<ProjectRollover?> FindAsync(int predecessorProjectId, CancellationToken ct) => inner.FindAsync(predecessorProjectId, ct);

        public void Add(ProjectRollover rollover) => inner.Add(rollover);

        public Task<ProjectRolloverLink?> FindSuccessorAsync(int predecessorProjectId, CancellationToken ct) => inner.FindSuccessorAsync(predecessorProjectId, ct);

        public Task<ProjectRolloverLink?> FindLinkAsync(int projectId, CancellationToken ct) => inner.FindLinkAsync(projectId, ct);

        public Task<bool> CodeExistsAsync(string code, CancellationToken ct) => inner.CodeExistsAsync(code, ct);

        public Task<ProjectRolloverCopy> CopyBoundSettingsAsync(Project source, Project successor, CancellationToken ct) => inner.CopyBoundSettingsAsync(source, successor, ct);

        public Task<int> CountUnownedStreamRowsAsync(int predecessorProjectId, int year, CancellationToken ct) => inner.CountUnownedStreamRowsAsync(predecessorProjectId, year, ct);

        public Task<bool?> HasPartitionBoundaryAsync(int periodKey, CancellationToken ct) => inner.HasPartitionBoundaryAsync(periodKey, ct);

        public Task<ProjectActivationFacts> ActivationFactsAsync(Project project, CancellationToken ct) => inner.ActivationFactsAsync(project, ct);

        public Task<IReadOnlyList<int>> ListBoundStreamIdsAsync(int projectId, CancellationToken ct) => inner.ListBoundStreamIdsAsync(projectId, ct);

        public void DiscardChanges() => inner.DiscardChanges();
    }
}
