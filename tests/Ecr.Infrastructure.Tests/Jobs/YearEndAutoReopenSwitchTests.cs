// tests/Ecr.Infrastructure.Tests/Jobs/YearEndAutoReopenSwitchTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ project-window (етап 2, §5.2 п. 5): перемикач <c>Projects.YearEndAutoReopen</c>. Вимкнено — задача станів не
/// відкриває системно закритих місяців після кінця року; уже системно відкритий закриває наступним проходом із записом
/// журналу (<c>Period</c> / <c>CloseYearReopen</c>); ручне відкриття не чіпає. Увімкнено — як було
/// (<see cref="YearGraceSystemReopenWiringTests"/> без змін).
/// </summary>
/// <remarks>
/// Та сама форма, що й <see cref="YearGraceSystemReopenWiringTests"/>: проєкт будівника 2026, коротка політика — листопад
/// закривається 30.12.2026; вікно +45 — 01.01…14.02.2027. Мутації (локально): прибрати гілку
/// <c>if (!window.YearEndAutoReopen)</c> у <c>PeriodStateJob</c> — червоний другий тест (лишається Grace); передавати
/// <c>window.Grace</c> замість <c>PeriodGrace</c> у головному проході — червоний перший (01.01 відкривається).
/// </remarks>
[Collection("SqlServer")]
public sealed class YearEndAutoReopenSwitchTests(SqlServerFixture sql)
{
    private const int November = 202611;

    private static readonly TimeZoneInfo Site = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();

    private static readonly IProjectWindowDefaults On = new FixedProjectWindowDefaults(45, yearEndAutoReopen: true);

    private static readonly IProjectWindowDefaults Off = new FixedProjectWindowDefaults(45, yearEndAutoReopen: false);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Вимкнено_закритий_листопад_01_01_не_відкривається_системою()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(November, rowCount: 1);
        try
        {
            var periodId = await ArmClosedNovemberAsync(builder, doc);

            var error = await RunStateJobAsync(builder, SiteTime(2027, 1, 1, 10), Off);

            Assert.True((await PeriodAsync(builder, periodId)).State == PeriodState.Closed, $"Збій прогону: {error}");
            Assert.Equal(0, await AuditCountAsync(periodId, "Reopen"));
        }
        finally
        {
            await RetireAsync(doc.ProjectId);
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Вимкнено_уже_системно_відкритий_місяць_закривається_з_журналом()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(November, rowCount: 1);
        try
        {
            var periodId = await ArmClosedNovemberAsync(builder, doc);

            // Увімкнено (як сьогодні): 01.01 — системне відкриття.
            await RunStateJobAsync(builder, SiteTime(2027, 1, 1, 10), On);
            Assert.Equal(PeriodState.Grace, (await PeriodAsync(builder, periodId)).State);

            // Вимкнули — наступний прохід закриває, один запис журналу від системи.
            var error = await RunStateJobAsync(builder, SiteTime(2027, 1, 2, 10), Off);
            var closed = await PeriodAsync(builder, periodId);
            Assert.True(closed.State == PeriodState.Closed, $"Збій прогону: {error}");
            Assert.Equal(1, await AuditCountAsync(periodId, PeriodStateJob.YearReopenClosedOperation));
            Assert.Equal(1, await ScalarAsync(
                $"""
                SELECT COUNT(*) FROM aud.StructureChange
                 WHERE EntityType = N'Period' AND EntityId = {periodId} AND Operation = N'{PeriodStateJob.YearReopenClosedOperation}'
                   AND ChangedByUserId = {PeriodStateJob.SystemUserId}
                """));

            // Повторний прохід — без другого запису.
            await RunStateJobAsync(builder, SiteTime(2027, 1, 3, 10), Off);
            Assert.Equal(1, await AuditCountAsync(periodId, PeriodStateJob.YearReopenClosedOperation));
        }
        finally
        {
            await RetireAsync(doc.ProjectId);
        }
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Вимкнено_ручне_відкриття_лишається_до_свого_строку()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(November, rowCount: 1);
        try
        {
            var periodId = await ArmClosedNovemberAsync(builder, doc);
            var until = SiteTime(2027, 1, 20, 0);

            await using (var db = builder.CreateContext())
            {
                var period = await db.Periods.SingleAsync(p => p.Id == periodId);
                period.Reopen(until, "Лист №17", SiteTime(2027, 1, 1, 9));
                await db.SaveChangesAsync();
            }

            await RunStateJobAsync(builder, SiteTime(2027, 1, 2, 10), Off);
            var reopened = await PeriodAsync(builder, periodId);
            Assert.Equal(PeriodState.Grace, reopened.State);
            Assert.Equal(until, reopened.ReopenedUntil);
            Assert.Equal(0, await AuditCountAsync(periodId, PeriodStateJob.YearReopenClosedOperation));
        }
        finally
        {
            await RetireAsync(doc.ProjectId);
        }
    }

    private static DateTime SiteTime(int year, int month, int day, int hour)
        => TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Unspecified), Site);

    private async Task<int> ArmClosedNovemberAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        var policy = new PeriodPolicy(
            EcrCode.Create($"YO{Guid.NewGuid():N}"[..14].ToUpperInvariant()), openOffsetDays: 0, graceOffsetDays: 15,
            hardCloseOffsetDays: 30, yearGraceOffsetDays: 45);

        await using var db = builder.CreateContext();
        db.PeriodPolicies.Add(policy);

        var project = await db.Projects.SingleAsync(p => p.Id == doc.ProjectId);
        project.Activate(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));

        var period = await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == November);
        period.RecomputeBoundaries(policy, Site);
        period.AdvanceTo(PeriodState.Closed, period.ComputedCloseAt);
        await db.SaveChangesAsync();

        await ExecuteAsync($"UPDATE doc.Project SET PeriodPolicyId = {policy.Id} WHERE Id = {doc.ProjectId}");
        return period.Id;
    }

    private static async Task<string?> RunStateJobAsync(TestDocumentBuilder builder, DateTime at, IProjectWindowDefaults defaults)
    {
        await using var db = builder.CreateContext();
        try
        {
            await new PeriodStateJob(
                    db, new PeriodStateCalculator(), new UnitOfWork(db), new TestClock(at),
                    Substitute.For<IMaterializationScheduler>(), logger: null, audit: new AuditWriter(db),
                    windowDefaults: defaults)
                .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.ToString();
        }
    }

    private static async Task<Period> PeriodAsync(TestDocumentBuilder builder, int periodId)
    {
        await using var db = builder.CreateContext();
        return await db.Periods.AsNoTracking().SingleAsync(p => p.Id == periodId);
    }

    private Task<long> AuditCountAsync(int periodId, string operation)
        => ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Period' AND EntityId = {periodId} AND Operation = N'{operation}'");

    private Task RetireAsync(int projectId)
        => ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {projectId}");

    private async Task<long> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string sqlText)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sqlText;
        await command.ExecuteNonQueryAsync();
    }
}
