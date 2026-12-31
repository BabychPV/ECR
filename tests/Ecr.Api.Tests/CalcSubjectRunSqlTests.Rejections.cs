using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ fx-flert-sync-months-outside-project (AC-2, AC-D): every row rejected by the methodology is explained per row — a row that
/// did not get a value of a source document of its month names that source (its name from the template catalog), any other row
/// names its rule; a month whose runs all failed is listed «no result» with the reasons, and a month whose last run failed says
/// that its numbers come from an earlier run. Synthetic data only.
/// </summary>
public sealed partial class CalcSubjectRunSqlTests
{
    /// <remarks>
    /// Mutations (local): drop <c>MissingSourceTemplate</c> in <c>CalcSubjectEvaluator</c> — the source of EF1 is <c>null</c>;
    /// drop the never-calculated months in <c>CalcSubjectService.ListPeriodsAsync</c> — 209803 is missing from the list.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-flert-sync-months-outside-project")]
    public async Task Кожен_відхилений_рядок_має_причину_і_місяць_без_результату_видно()
    {
        // A source project of year 2098 and a source template that has no document in it.
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
        var sourceProject = await builder.BuildAsync(periodKey: 209803, columnCount: 1, rowCount: 1);
        var other = await builder.BuildAsync(periodKey: 209803, columnCount: 1, rowCount: 1);
        string sourceCode;
        await using (var db = builder.CreateContext())
        {
            sourceCode = await db.Templates.Where(t => t.Id == other.TemplateId).Select(t => t.Code).SingleAsync();
        }

        // Large rows read the source; small rows do not; negative rows are rejected by their own data.
        var f = await ArrangeAsync(
            "rows from FLERT;\n"
            + $"var density = row.Volume > 100 ? DOCVALUE(\"{sourceCode}\", \"T1\", \"R1\") : 1;\n"
            + "var no_composition = density == null;\n"
            + "reject when no_composition;\n"
            + "reject when row.Volume < 0;\n"
            + "output Y: kg = row.Volume * density;");
        await using (var db = f.Builder.CreateContext())
        {
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(f.SubjectId, 2098, sourceProject.ProjectId));
            await db.SaveChangesAsync();
        }

        // 209803: every row rejected (one by the missing source, one by its data) — no result at all.
        f.Source.Rows = [Row("EF1", 500m), Row("EF2", -1m)];
        await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209803));

        // 209804: a full result, then a run that rejects every row — the numbers stay, marked as from the earlier run.
        f.Source.Rows = [Row("EF1", 10m)];
        var good = await RunAsync(f, 209804);
        f.Source.Rows = [Row("EF1", -1m), Row("EF2", 700m)];
        await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209804));

        // 209805: partial — the rows with a result plus the rejected rows are exactly the source rows.
        f.Source.Rows = [Row("EF1", 10m), Row("EF2", 900m), Row("EF3", 2m)];
        var partial = await RunAsync(f, 209805);

        await using var context = f.Builder.CreateContext();
        var service = Service(context);
        var periods = (await service.ListPeriodsAsync(f.SubjectId, default)).ToDictionary(p => p.PeriodKey);
        Assert.Equal([209805, 209804, 209803], periods.Keys);

        var none = periods[209803];
        Assert.Null(none.LastRunId);
        Assert.Equal(0, none.ResultRows);
        Assert.Equal((true, 2), (none.LastAttempt!.Failed, none.LastAttempt.RowsRejected));
        Assert.Empty(await CurrentShapeAsync(f, 209803));

        var older = periods[209804];
        Assert.Equal(good.RunId, older.LastRunId);
        Assert.Equal((true, 2), (older.LastAttempt!.Failed, older.LastAttempt.RowsRejected));
        Assert.NotEqual(good.RunId, older.LastAttempt.RunId);

        var part = periods[209805];
        Assert.Equal((partial.RunId, false, 1), (part.LastRunId!.Value, part.LastAttempt!.Failed, part.LastAttempt.RowsRejected));
        Assert.Equal(["EF1|10", "EF3|2"], await CurrentShapeAsync(f, 209805));

        var sourceName = await context.Templates.Where(t => t.Code == sourceCode).Select(t => t.NameL10n).SingleAsync();
        var noneRows = await service.RejectionsAsync(f.SubjectId, 209803, default);
        Assert.Equal((true, 2), (noneRows.Failed, noneRows.Total));
        Assert.Equal(
            [("EF1", 1, sourceCode), ("EF2", 2, (string?)null)],
            noneRows.Items.Select(i => (i.RowKey, i.RowNumber, i.MissingSourceCode)));
        Assert.Equal(sourceName.Values, noneRows.Items[0].MissingSourceName!.Values);
        Assert.Contains("no_composition", noneRows.Items[0].Rule, StringComparison.Ordinal);
        Assert.Contains("Volume", noneRows.Items[1].Rule, StringComparison.Ordinal);

        var olderRows = await service.RejectionsAsync(f.SubjectId, 209804, default);
        Assert.Equal([("EF1", (string?)null), ("EF2", sourceCode)], olderRows.Items.Select(i => (i.RowKey, i.MissingSourceCode)));

        var partRows = await service.RejectionsAsync(f.SubjectId, 209805, default);
        Assert.Equal((partial.RunId, false), (partRows.RunId!.Value, partRows.Failed));
        Assert.Equal([("EF2", 2, sourceCode)], partRows.Items.Select(i => (i.RowKey, i.RowNumber, i.MissingSourceCode)));

        var empty = await service.RejectionsAsync(f.SubjectId, 209809, default);
        Assert.Equal(((long?)null, 0), (empty.RunId, empty.Items.Count));
    }

    private static CalcSubjectService Service(EcrDbContext db)
    {
        const int userId = 7;
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(userId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = userId }.Permission(CalcSubjectService.ViewPermission).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
        var links = Substitute.For<ICalcSubjectSyncStore>();
        links.ProjectsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        return new CalcSubjectService(Store(db), access, user, Substitute.For<IBackgroundJobScheduler>(), new TestClock(Now), links);
    }
}
