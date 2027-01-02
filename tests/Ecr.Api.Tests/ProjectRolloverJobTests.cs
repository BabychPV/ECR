// tests/Ecr.Api.Tests/ProjectRolloverJobTests.cs
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Rollover;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window (план 12.12, етап 5b, §8.3, §8.6): завдання переходу року — справжній SQL, справжні фабрика й
/// сховище, керований годинник. Проєкт — у поясі Asia/Atyrau (UTC+5): межі дат рахуються в поясі майданчика.
/// </summary>
/// <remarks>
/// ⚠ База тестів спільна, а завдання обходить УСІ активні проєкти, тож сховище тут звужене до проєктів свого тесту
/// (<see cref="OwnProjects"/>): решта викликів іде в справжнє <see cref="ProjectRolloverStore"/>.
/// Мутації (локально): у <c>ProjectRolloverRunner.Today</c> взяти дату UTC — червоний тест межі N; прибрати
/// <c>today &lt;= periodEnd</c> — червоний тест пропусків; у <c>ProjectRollover.MarkReminded</c> не перевіряти
/// <c>RemindedAt</c> — червоний тест нагадування; у <c>ProjectRolloverJob</c> не звіряти з попереднім числом рядків —
/// червоний тест «дані PI без активного проєкту».
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectRolloverJobTests(SqlServerFixture sql)
{
    /// <summary>16.11.2026 00:00 в Asia/Atyrau: рівно за 45 днів до 31.12.2026.</summary>
    private static readonly DateTime DueUtc = new(2026, 11, 15, 19, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Чернетка_створюється_рівно_за_N_днів_у_поясі_майданчика_і_другий_прогін_нічого_не_додає()
    {
        var s = await ArrangeAsync(enabled: true, leadDays: 45);
        var clock = new TestClock(DueUtc.AddMinutes(-1));
        await using var provider = Provider(clock, s.ProjectId);

        // 15.11 23:59 у поясі майданчика (у UTC — ще й той самий день): рано.
        await RunAsync(provider);
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
        Assert.Equal(0L, await RunsAsync(s.ProjectId, "created"));

        // 16.11 00:00 у поясі майданчика (у UTC — ще 15.11): час.
        clock.Set(DueUtc);
        await RunAsync(provider);
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM doc.ProjectRollover r JOIN doc.Project n ON n.Id = r.SuccessorProjectId
             WHERE r.PredecessorProjectId = {s.ProjectId} AND r.Status = {(byte)ProjectRolloverStatus.Created} AND r.CreatedByUserId IS NULL
               AND r.TargetYear = 2027 AND n.PredecessorProjectId = {s.ProjectId} AND n.Status = {(byte)ProjectStatus.Draft}
               AND n.PeriodStart = '2027-01-01' AND n.PeriodEnd = '2027-12-31'
            """));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE Operation = N'Rollover' AND ChangedByUserId = 0 AND CorrelationId = N'{ProjectRolloverRunner.CorrelationId}' AND OldJson LIKE N'%\"predecessorProjectId\":{s.ProjectId},%'"));
        Assert.Equal(1L, await RunsAsync(s.ProjectId, "created"));

        // Подвійний запуск: рядок переходу вже є — ні другого наступника, ні другого рядка журналу.
        clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(provider);
        await RunAsync(provider);
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
        Assert.Equal(1L, await RunsAsync(s.ProjectId, "created"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Вимкнений_багаторічний_і_завершений_рік_пропускаються_зайнятий_код_дає_ManualExists_а_видалена_чернетка_не_відновлюється()
    {
        var s = await ArrangeAsync(enabled: false, leadDays: 45);
        var clock = new TestClock(DueUtc.AddDays(10));
        await using var provider = Provider(clock, s.ProjectId);

        // Вимкнено на проєкті (системне типове — увімкнено).
        await RunAsync(provider);
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId}"));

        // Увімкнено, але проєкт не на один календарний рік.
        await ExecuteAsync($"UPDATE doc.Project SET RolloverEnabled = 1, PeriodEnd = '2027-06-30' WHERE Id = {s.ProjectId}");
        clock.Set(new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        await RunAsync(provider);
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId}"));

        // Рік проєкту вже завершився (01.01.2027 у поясі майданчика): сама чернетка вже не створюється.
        await ExecuteAsync($"UPDATE doc.Project SET PeriodEnd = '2026-12-31' WHERE Id = {s.ProjectId}");
        clock.Set(new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc));
        await RunAsync(provider);
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId}"));

        // Останній день року, код наступника зайнятий іншим проєктом: «уже є вручну», без наступника — і лише раз.
        var other = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();
        await ExecuteAsync($"UPDATE doc.Project SET Code = N'{s.NextCode}' WHERE Id = {other.ProjectId}");
        clock.Set(new DateTime(2026, 12, 31, 18, 59, 0, DateTimeKind.Utc));
        await RunAsync(provider);
        await RunAsync(provider);
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId} AND Status = {(byte)ProjectRolloverStatus.ManualExists} AND SuccessorProjectId IS NULL AND Message LIKE N'%projects.rollover.message.codeTaken%' AND Message LIKE N'%{s.NextCode}%'"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
        Assert.Equal(1L, await RunsAsync(s.ProjectId, "manualExists"));

        // Чернетку видалив користувач (рядок DeletedByUser — його ставить обробник видалення): завдання не відновлює.
        await ExecuteAsync($"""
            UPDATE doc.ProjectRollover SET Status = {(byte)ProjectRolloverStatus.DeletedByUser}, Message = NULL WHERE PredecessorProjectId = {s.ProjectId};
            UPDATE doc.Project SET Code = N'FREE_{Guid.NewGuid():N}' WHERE Id = {other.ProjectId};
            """);
        await RunAsync(provider);
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId} AND Status = {(byte)ProjectRolloverStatus.DeletedByUser}"));
    }

    /// <summary>§8.6 «гонка двох екземплярів»: два прогони завдання одночасно — один наступник, жоден не падає.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Два_екземпляри_завдання_одночасно_створюють_одного_наступника()
    {
        var s = await ArrangeAsync(enabled: true, leadDays: 45);
        await using var first = Provider(new TestClock(DueUtc), s.ProjectId);
        await using var second = Provider(new TestClock(DueUtc), s.ProjectId);

        await Task.WhenAll(Task.Run(() => RunAsync(first)), Task.Run(() => RunAsync(second)));

        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId} AND Status = {(byte)ProjectRolloverStatus.Created}"));
        Assert.Equal(1L, await RunsAsync(s.ProjectId, "created"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Нагадування_одне_а_дані_PI_без_активного_проєкту_повідомляються_лише_коли_рядків_побільшало()
    {
        var s = await ArrangeAsync(enabled: true, leadDays: 45);
        var subjectId = await BindStreamAsync(s.ProjectId);
        var clock = new TestClock(DueUtc);
        await using var provider = Provider(clock, s.ProjectId);
        await RunAsync(provider);
        var successorId = (int)await ScalarAsync($"SELECT Id FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}");

        // K = 14 (типове): 18.12 у поясі майданчика. За хвилину до — рано.
        clock.Set(new DateTime(2026, 12, 17, 18, 59, 0, DateTimeKind.Utc));
        await RunAsync(provider);
        Assert.Equal(0L, await RunsAsync(s.ProjectId, "reminders"));

        clock.Set(new DateTime(2026, 12, 17, 19, 0, 0, DateTimeKind.Utc));
        await RunAsync(provider);
        clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(provider);
        Assert.Equal(1L, await RunsAsync(s.ProjectId, "reminders"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId} AND RemindedAt IS NOT NULL AND ActivatedAt IS NULL"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM itg.MaintenanceRun WHERE JobCode = N'{ProjectRolloverJob.Code}' AND Status = N'Degraded' AND DetailsJson LIKE N'%\"reminders\":[[]{{\"projectId\":{s.ProjectId},%'"));

        // До 1 січня (у поясі майданчика) рядки нового року — не подія: рік ще не почався.
        await AddRowsAsync(subjectId, 202701, 2);
        clock.Set(new DateTime(2026, 12, 31, 18, 59, 0, DateTimeKind.Utc));
        await RunAsync(provider);
        Assert.Equal(0L, await RunsAsync(s.ProjectId, "unowned"));

        // 01.01.2027: наступник досі чернетка, рядки є — подія з числом рядків; те саме число вдруге не повторюється.
        clock.Set(new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc));
        await RunAsync(provider);
        clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(provider);
        Assert.Equal(1L, await RunsAsync(s.ProjectId, "unowned"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM itg.MaintenanceRun WHERE JobCode = N'{ProjectRolloverJob.Code}' AND DetailsJson LIKE N'%\"unowned\":[[]{{\"projectId\":{s.ProjectId},%\"rows\":2}}%'"));

        // Рядків побільшало — подія знову.
        await AddRowsAsync(subjectId, 202702, 1);
        clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(provider);
        Assert.Equal(2L, await RunsAsync(s.ProjectId, "unowned"));

        // Наступника активовано: він власник — подій більше немає, хоч рядків і побільшало.
        await ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Active} WHERE Id = {successorId}");
        await AddRowsAsync(subjectId, 202703, 1);
        clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(provider);
        Assert.Equal(2L, await RunsAsync(s.ProjectId, "unowned"));
    }

    /// <summary>
    /// F-5 (нічний прогін L9, 16.12): брак меж партицій на рік після чернетки — попередження в подробицях
    /// (<c>partitionWarnings</c>), але прогін <c>Succeeded</c>, а не Degraded: чернетка рядків не має, запас стереже
    /// <c>partition-check</c>. Справжнє попередження (нагадування) прогін і далі опускає до Degraded — у тесті нагадувань.
    /// </summary>
    /// <remarks>Мутація: повернути <c>PartitionWarnings.Count</c> у <c>warnings</c> — червоний (Degraded).</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Брак_меж_партицій_після_чернетки_попередження_без_Degraded()
    {
        var s = await ArrangeAsync(enabled: true, leadDays: 45);
        await using var provider = Provider(new TestClock(DueUtc), partitionBoundary: false, s.ProjectId);

        await RunAsync(provider);

        Assert.Equal(1L, await RunsAsync(s.ProjectId, "created"));
        Assert.Equal(1L, await RunsAsync(s.ProjectId, "partitionWarnings"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM itg.MaintenanceRun WHERE JobCode = N'{ProjectRolloverJob.Code}' AND Status = N'Succeeded' AND DetailsJson LIKE N'%\"partitionWarnings\":[[]{{\"projectId\":{s.ProjectId},%'"));
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT COUNT(*) FROM itg.MaintenanceRun WHERE JobCode = N'{ProjectRolloverJob.Code}' AND Status = N'Degraded' AND DetailsJson LIKE N'%\"projectId\":{s.ProjectId},%'"));
    }

    private static async Task RunAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ProjectRolloverJob>()
            .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>
    /// F250: a project of quarters that has columns for single months already gets its draft of the next year like any other: the next year brings
    /// nothing the project did not have, and only it carries the access, the routes, the bindings and the owner over.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    public async Task The_next_year_of_a_project_of_quarters_that_has_month_columns_is_made_once_with_them()
    {
        var s = await ArrangeAsync(enabled: true, leadDays: 45);
        await ExecuteAsync($"""
            INSERT INTO doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId, RuleKind)
            SELECT p.Id, v.TemplateId, v.Id, 0 FROM doc.Project p JOIN cfg.TemplateVersion v ON v.Id = p.TemplateVersionId
             WHERE p.Id = {s.ProjectId} AND NOT EXISTS (SELECT 1 FROM doc.ProjectTemplate x WHERE x.ProjectId = p.Id);
            UPDATE doc.Project SET PeriodKind = {(byte)PeriodKind.Quarterly} WHERE Id = {s.ProjectId};
            UPDATE c SET IsMonthColumn = 1, MonthNumber = 1
              FROM cfg.ColumnDef c
             WHERE c.Id = (SELECT MAX(l.Id) FROM cfg.ColumnDef l JOIN cfg.TableDef t ON t.Id = l.TableDefId JOIN cfg.SheetDef sh ON sh.Id = t.SheetDefId
                             JOIN doc.Project p ON p.TemplateVersionId = sh.TemplateVersionId WHERE p.Id = {s.ProjectId});
            """);
        await using var provider = Provider(new TestClock(DueUtc), s.ProjectId);

        await RunAsync(provider);
        await RunAsync(provider);

        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM doc.ProjectRollover r JOIN doc.Project n ON n.Id = r.SuccessorProjectId
              JOIN doc.ProjectTemplate x ON x.ProjectId = n.Id
             WHERE r.PredecessorProjectId = {s.ProjectId} AND r.Status = {(byte)ProjectRolloverStatus.Created}
               AND n.Status = {(byte)ProjectStatus.Draft} AND n.PeriodKind = {(byte)PeriodKind.Quarterly}
               AND EXISTS (SELECT 1 FROM cfg.ColumnDef l JOIN cfg.TableDef t ON t.Id = l.TableDefId JOIN cfg.SheetDef sh ON sh.Id = t.SheetDefId
                            WHERE sh.TemplateVersionId = x.CurrentTemplateVersionId AND l.IsMonthColumn = 1)
            """));
        Assert.Equal(1L, await RunsAsync(s.ProjectId, "created"));
        Assert.Equal(0L, await RunsAsync(s.ProjectId, "refused"));
    }

    /// <summary>Рядків журналу завдання, де в розділі <paramref name="section"/> першим стоїть цей проєкт.</summary>
    private Task<long> RunsAsync(int projectId, string section)
        => ScalarAsync(
            $"SELECT COUNT(*) FROM itg.MaintenanceRun WHERE JobCode = N'{ProjectRolloverJob.Code}' AND DetailsJson LIKE N'%\"{section}\":[[]{{\"projectId\":{projectId},%'");

    private ServiceProvider Provider(TestClock clock, params int[] ownProjects) => Provider(clock, null, ownProjects);

    /// <param name="clock">Годинник.</param>
    /// <param name="partitionBoundary">Відповідь «чи є межа партицій»; <c>null</c> — справжня база.</param>
    /// <param name="ownProjects">Проєкти тесту.</param>
    private ServiceProvider Provider(TestClock clock, bool? partitionBoundary, params int[] ownProjects)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        // ✎ етап 6: листи переходу року беруть адресу посилання з конфігурації (Notifications:PublicBaseUrl).
        services.AddSingleton<IConfiguration>(configuration);
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton<ICurrentUser>(Substitute.For<ICurrentUser>());
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(clock);
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        services.AddScoped<IProjectRolloverStore>(sp => new OwnProjects(new ProjectRolloverStore(sp.GetRequiredService<EcrDbContext>()), ownProjects, partitionBoundary));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private async Task<Scenario> ArrangeAsync(bool enabled, int leadDays)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();
        await ExecuteAsync($"""
            UPDATE doc.Project SET TimeZoneId = N'Asia/Atyrau', RolloverEnabled = {(enabled ? 1 : 0)}, RolloverLeadDays = {leadDays},
                   PeriodStart = '2026-01-01', PeriodEnd = '2026-12-31', Status = {(byte)ProjectStatus.Active}
             WHERE Id = {doc.ProjectId};
            """);
        await using var db = Context();
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == doc.ProjectId);
        return new Scenario(doc.ProjectId, ProjectRolloverNaming.SuggestCode(project)!);
    }

    /// <summary>Розрахунковий потік (з методологією), прив'язаний до проєкту.</summary>
    private async Task<int> BindStreamAsync(int projectId)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = Context();
        var methodology = new Methodology(EcrCode.Create("ROJ_" + tag), Name("rollover job"));
        db.Methodologies.Add(methodology);
        var source = new DataSource(EcrCode.Create("ROJSRC_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var subject = new CalcSubject(
            "ROJ_STREAM_" + tag, "Rollover job " + tag, source.Id,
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
            var row = new CalcSubjectSourceRow(subjectId, $"R{periodKey}_{i}_{Guid.NewGuid():N}"[..24]);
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
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? 0 : Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Scenario(int ProjectId, string NextCode);

    /// <summary>Сховище, звужене до проєктів тесту: переліки кандидатів і неактивованих — лише свої.</summary>
    private sealed class OwnProjects(ProjectRolloverStore inner, int[] own, bool? partitionBoundary = null) : IProjectRolloverStore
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

        public Task<bool?> HasPartitionBoundaryAsync(int periodKey, CancellationToken ct)
            => partitionBoundary is { } fixedAnswer ? Task.FromResult<bool?>(fixedAnswer) : inner.HasPartitionBoundaryAsync(periodKey, ct);

        public Task<ProjectActivationFacts> ActivationFactsAsync(Project project, CancellationToken ct) => inner.ActivationFactsAsync(project, ct);

        public Task<IReadOnlyList<int>> ListBoundStreamIdsAsync(int projectId, CancellationToken ct) => inner.ListBoundStreamIdsAsync(projectId, ct);

        public void DiscardChanges() => inner.DiscardChanges();
    }
}
