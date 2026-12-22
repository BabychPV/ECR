using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ sync-months-outside-project (AC-D, coordinator review of #1462): after a failed run the earlier numbers are out of date for
/// every reader and can not be approved; a refused run changes nothing; a good run clears the mark.
/// </summary>
public sealed partial class CalcSubjectRunSqlTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Після_невдалого_прогону_старі_числа_застарілі_всюди_а_успішний_знімає_позначку()
    {
        var f = await ArrangeAsync(ReadsSourceForLarge);
        f.Source.Rows = [Row("EF1", 10m)];
        await ArchiveSourceProjectAsync(f, archived: false);
        var good = await RunAsync(f, 209803);

        await ArchiveSourceProjectAsync(f, archived: true);
        await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209803)); // ECR-CALC-4091: no rejected rows at all

        await CalcSubjectMonthProbe.AssertReasonAsync(sql.ConnectionString, f.Builder.CreateContext, f.SubjectId, 209803, "LastRunFailed", Now);

        // The failure leaves a trace in the issues view although nothing was rejected.
        Assert.Equal(
            ["RunFailed|sourceProjectArchived|LastRunFailed|Failed"],
            await CalcSubjectMonthProbe.ColumnAsync(
                sql.ConnectionString,
                $"SELECT CONCAT(Kind, '|', ErrorCode, '|', OutdatedReason, '|', RunStatus) FROM rpt.v_CalcSubjectIssue WHERE CalcSubjectId = {f.SubjectId}"));

        // A run refused later does not hide the failure behind it.
        await using (var db = f.Builder.CreateContext())
        {
            var refused = await Store(db).StartRunAsync(f.SubjectId, 209803, 7, Now, default);
            await Store(db).FailRunAsync(refused, "refused", [], "{\"calcSubject\":{\"failure\":\"periodApproved\"}}", Now, default);
            Assert.Equal(good.RunId, (await Store(db).FindPeriodAsync(f.SubjectId, 209803, default))!.LastRunId);
        }

        await CalcSubjectMonthProbe.AssertReasonAsync(sql.ConnectionString, f.Builder.CreateContext, f.SubjectId, 209803, "LastRunFailed", Now);

        await ArchiveSourceProjectAsync(f, archived: false);
        await RunAsync(f, 209803);
        await using (var db = f.Builder.CreateContext())
        {
            var month = await CalcSubjectMonthProbe.MonthAsync(db, f.SubjectId, 209803, Now);
            Assert.False(month.GetProperty("LastAttempt").GetProperty("Failed").GetBoolean());
        }

        await CalcSubjectMonthProbe.AssertReasonAsync(sql.ConnectionString, f.Builder.CreateContext, f.SubjectId, 209803, null, Now);
        Assert.Empty(await CalcSubjectMonthProbe.ColumnAsync(sql.ConnectionString, $"SELECT Kind FROM rpt.v_CalcSubjectIssue WHERE CalcSubjectId = {f.SubjectId}"));
    }

    /// <summary>A run refused because the month was approved, or because a newer run is current, marks nothing.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    [InlineData("periodApproved")]
    [InlineData("newerRunCurrent")]
    public async Task Відмовлений_прогін_не_робить_числа_застарілими(string refusal)
    {
        var f = await ArrangeAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209804);
        await using (var db = f.Builder.CreateContext())
        {
            var run = await Store(db).StartRunAsync(f.SubjectId, 209804, 7, Now, default);
            await Store(db).FailRunAsync(run, "refused", [], $"{{\"calcSubject\":{{\"failure\":\"{refusal}\"}}}}", Now, default);
        }

        await CalcSubjectMonthProbe.AssertReasonAsync(sql.ConnectionString, f.Builder.CreateContext, f.SubjectId, 209804, null, Now);
    }

    /// <summary>A stream row no methodology rule matched has a code of its own, so the screen can translate the reason.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Рядок_без_правила_методології_має_свій_код(bool storedBeforeTheCode)
    {
        var f = await ArrangeAsync();
        await using var db = f.Builder.CreateContext();
        var run = await Store(db).StartRunAsync(f.SubjectId, 209805, 7, Now, default);
        await Store(db).CompleteRunAsync(
            run, f.SubjectId, 209805, [Output(f, 2m)], 3,
            [new CalcSubjectRejection("EF2", RunCalcSubjectHandler.NoMethodologyReason, 2), new CalcSubjectRejection("EF3", "row.Volume < 0", 3)],
            null, null, Now, default);
        if (storedBeforeTheCode)
        {
            await db.CalculationIssues.Where(i => i.CalculationRunId == run).ExecuteUpdateAsync(s => s.SetProperty(i => i.ErrorCode, (string?)null));
        }

        var rows = JsonSerializer.SerializeToElement(await Service(db).RejectionsAsync(f.SubjectId, 209805, default)).GetProperty("Items");
        Assert.Equal("noMethodologyRule", rows[0].TryGetProperty("RuleCode", out var code) ? code.GetString() : "no RuleCode");
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("RuleCode").ValueKind);
    }

    /// <summary>AC-P: the number of SQL commands of both reads does not depend on the number of months and rejected rows.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Кількість_команд_SQL_не_залежить_від_місяців_і_рядків()
    {
        var f = await ArrangeAsync(Rejecting);
        f.Source.Rows = [Row("EF1", 10m), Row("EF2", -1m)];
        await RunAsync(f, 209801);
        var one = await CommandsAsync(f);

        f.Source.Rows = [Row("EF1", 10m), .. Enumerable.Range(2, 40).Select(i => Row($"EF{i:D3}", -1m))];
        foreach (var period in new[] { 209802, 209803, 209804, 209805, 209806 })
        {
            await RunAsync(f, period);
        }

        await RunAsync(f, 209801);
        var six = await CommandsAsync(f);

        Assert.Equal(one, six);
        Assert.InRange(six.Attempts, 1, 1);
        Assert.InRange(six.Rejections, 1, 4);
    }

    private async Task<(int Periods, int Attempts, int Rejections)> CommandsAsync(Fixture f)
    {
        var counter = new CommandCounter();
        await using var db = sql.CreateContext(counter);
        await Service(db).ListPeriodsAsync(f.SubjectId, default);
        var periods = counter.Take();
        await Store(db).LastAttemptsAsync(f.SubjectId, default);
        var attempts = counter.Take();
        await Service(db).RejectionsAsync(f.SubjectId, 209801, default);
        return (periods, attempts, counter.Take());
    }

    private const string ReadsSourceForLarge =
        "rows from FLERT;\nvar density = row.Volume > 100 ? DOCVALUE(\"NO_SUCH_TEMPLATE\", \"T1\", \"R1\") : 1;\n"
        + "reject when density == null;\noutput Y: kg = row.Volume * density;";

    private static async Task ArchiveSourceProjectAsync(Fixture f, bool archived)
    {
        await using var db = f.Builder.CreateContext();
        var project = await db.CalcSubjectSourceProjects.Where(p => p.CalcSubjectId == f.SubjectId).Select(p => (int?)p.ProjectId).FirstOrDefaultAsync();
        if (project is null)
        {
            project = (await f.Builder.BuildAsync(periodKey: 209803, columnCount: 1, rowCount: 1)).ProjectId;
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(f.SubjectId, 2098, project.Value));
            await db.SaveChangesAsync();
        }

        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET [Status] = {(archived ? (byte)4 : (byte)1)} WHERE Id = {project}");
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int count;

        public int Take() => Interlocked.Exchange(ref count, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return ValueTask.FromResult(result);
        }
    }
}
