using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ sync-months-outside-project (AC-D, review of #1462): the last attempt of a month tells the truth. A run that failed before any row
/// was read has no rejections and names its known cause; a run that was refused (period approved, newer run current) is
/// not a failure of the shown numbers; the rejected-row count is the real one, not the number of stored rows.
/// </summary>
public sealed partial class CalcSubjectRunSqlTests
{
    private const string ReadsSource =
        "rows from FLERT;\nvar density = DOCVALUE(\"NO_SUCH_TEMPLATE\", \"T1\", \"R1\");\nreject when density == null;\noutput Y: kg = row.Volume * density;";

    /// <summary>ECR-CALC-4091 (no source project of the year; the project is archived): zero rejections and a cause code.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    [InlineData(false, "sourceProjectMissing")]
    [InlineData(true, "sourceProjectArchived")]
    public async Task Прогін_без_проєкту_джерела_називає_причину_а_не_відхилені_рядки(bool archived, string cause)
    {
        var f = await ArrangeAsync(ReadsSource);
        if (archived)
        {
            var project = (await f.Builder.BuildAsync(periodKey: 209803, columnCount: 1, rowCount: 1)).ProjectId;
            await using var db = f.Builder.CreateContext();
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(f.SubjectId, 2098, project));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET [Status] = {(byte)ProjectStatus.Archived} WHERE Id = {project}");
        }

        f.Source.Rows = [Row("EF1", 10m)];
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209803));
        Assert.Equal("ECR-CALC-4091", refused.ErrorCode);

        await using var context = f.Builder.CreateContext();
        var month = Assert.Single(await Service(context).ListPeriodsAsync(f.SubjectId, default));
        Assert.Null(month.LastRunId);
        Assert.Equal((true, 0), (month.LastAttempt!.Failed, month.LastAttempt.RowsRejected));
        Assert.Contains($"\"Cause\":\"{cause}\"", JsonSerializer.Serialize(month.LastAttempt), StringComparison.Ordinal);
        Assert.Empty((await Service(context).RejectionsAsync(f.SubjectId, 209803, default)).Items);
    }

    /// <summary>
    /// A run refused because the month was approved meanwhile: the approved numbers are the right ones, so the attempt shown is
    /// the run they come from. Runs stored before the refusal code are recognised by the approval time; after a return to work
    /// the code still tells a refusal from a failure.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Відмова_бо_місяць_погоджено_не_є_збоєм_показаних_чисел(bool storedBeforeTheCode, bool reopened)
    {
        var f = await ArrangeAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        var good = await RunAsync(f, 209804);
        long late;
        await using (var db = f.Builder.CreateContext())
        {
            late = await Store(db).StartRunAsync(f.SubjectId, 209804, 7, Now, default);
        }

        await ApproveAsync(f, 209804);
        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(CalcSubjectCompleteOutcome.PeriodApproved, await Store(db).CompleteRunAsync(
                late, f.SubjectId, 209804, [Output(f, 1m)], 2, [new CalcSubjectRejection("EF2", "row.Volume < 0", 2)],
                "{\"calcSubject\":{\"rowsRejected\":1}}", null, Now.AddMinutes(1), default));
            if (storedBeforeTheCode)
            {
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE calc.CalculationRun SET ModulesProfileJson = '{{\"calcSubject\":{{\"rowsRejected\":1}}}}' WHERE Id = {late}");
            }

            if (reopened)
            {
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE calc.CalcSubjectPeriod SET Status = 0, ApprovedAt = NULL, ApprovedByUserId = NULL WHERE CalcSubjectId = {f.SubjectId} AND PeriodKey = 209804");
            }
        }

        await using var context = f.Builder.CreateContext();
        var month = Assert.Single(await Service(context).ListPeriodsAsync(f.SubjectId, default));
        Assert.Equal((good.RunId, false, 0), (month.LastAttempt!.RunId, month.LastAttempt.Failed, month.LastAttempt.RowsRejected));
        var rows = await Service(context).RejectionsAsync(f.SubjectId, 209804, default);
        Assert.Equal((good.RunId, 0), (rows.RunId!.Value, rows.Items.Count));
    }

    /// <summary>A run refused because a newer run is already current is never the last attempt of the month.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Відмова_бо_є_новіший_прогін_не_є_збоєм_показаних_чисел()
    {
        var f = await ArrangeAsync();
        await using var db = f.Builder.CreateContext();
        var older = await Store(db).StartRunAsync(f.SubjectId, 209805, 7, Now, default);
        var newer = await Store(db).StartRunAsync(f.SubjectId, 209805, 7, Now, default);
        Assert.Equal(CalcSubjectCompleteOutcome.Written, await Store(db).CompleteRunAsync(newer, f.SubjectId, 209805, [Output(f, 2m)], 1, [], null, null, Now, default));
        Assert.Equal(CalcSubjectCompleteOutcome.NewerRunCurrent, await Store(db).CompleteRunAsync(older, f.SubjectId, 209805, [Output(f, 1m)], 1, [], null, null, Now.AddMinutes(1), default));

        await using var context = f.Builder.CreateContext();
        var month = Assert.Single(await Service(context).ListPeriodsAsync(f.SubjectId, default));
        Assert.Equal((newer, false), (month.LastAttempt!.RunId, month.LastAttempt.Failed));
    }

    /// <summary>More rejected rows than are stored: the count is the real one, the list holds the stored rows.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Кількість_відхилених_рядків_не_обрізано_стелею_збережених()
    {
        var f = await ArrangeAsync(Rejecting);
        const int rejected = ICalcSubjectStore.MaxIssues + 5;
        f.Source.Rows = [.. Enumerable.Range(1, rejected).Select(i => Row($"EF{i:D5}", -1m)), Row("GOOD", 10m)];
        await RunAsync(f, 209806);

        await using var context = f.Builder.CreateContext();
        var month = Assert.Single(await Service(context).ListPeriodsAsync(f.SubjectId, default));
        Assert.Equal((false, rejected), (month.LastAttempt!.Failed, month.LastAttempt.RowsRejected));
        var rows = await Service(context).RejectionsAsync(f.SubjectId, 209806, default);
        Assert.Equal((rejected, ICalcSubjectStore.MaxIssues), (rows.Total, rows.Items.Count));
    }
}
