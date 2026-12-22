using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ sync-months-outside-project (AC-D): what every reader says about one calculated month of a subject — the screen list, the
/// report view, the export and the approval. All of them must name the same reason, or none.
/// </summary>
internal static class CalcSubjectMonthProbe
{
    public const int UserId = 7;

    public static CalcSubjectService Service(EcrDbContext db, DateTime now, ICalcSubjectSyncStore? links = null, IBackgroundJobScheduler? jobs = null)
        => new(Store(db, now), Access(), User(), jobs ?? Substitute.For<IBackgroundJobScheduler>(), new TestClock(now), links ?? NoLinks());

    /// <summary>One month of the screen list as the API returns it.</summary>
    public static async Task<JsonElement> MonthAsync(EcrDbContext db, int subjectId, int periodKey, DateTime now)
    {
        var list = await Service(db, now).ListPeriodsAsync(subjectId, default);
        return JsonSerializer.SerializeToElement(Assert.Single(list, p => p.PeriodKey == periodKey));
    }

    /// <summary>The reason («OutsideProjects», «LastRunFailed») on the screen, in the view and in the export; approval agrees.</summary>
    public static async Task AssertReasonAsync(
        string connectionString, Func<EcrDbContext> context, int subjectId, int periodKey, string? reason, DateTime now)
    {
        await using var db = context();
        if (reason is not null)
        {
            var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => Service(db, now).ApproveAsync(subjectId, periodKey, default));
            Assert.Equal("err.ECR-CALC-0409.calcSubjectApprove" + reason, refused.Details!["messageKey"]);
        }

        var month = await MonthAsync(db, subjectId, periodKey, now);
        Assert.True(month.TryGetProperty("OutdatedReason", out var onScreen), "screen: no OutdatedReason");
        Assert.Equal(reason, onScreen.GetString());

        var inView = await ColumnAsync(
            connectionString, $"SELECT DISTINCT OutdatedReason FROM rpt.v_FlaringResults WHERE CalcSubjectId = {subjectId} AND PeriodKey = {periodKey}");
        Assert.Equal([reason], inView); // the old numbers are still there, with the mark

        // The generated view of the stream (rows of the source, so a month without rows gives nothing); dropped again: other tests
        // of the collection count the generated views.
        var generated = await ColumnAsync(
            connectionString, $"SELECT rpt.fn_SafeViewName(N'cs_' + Code) FROM calc.CalcSubject WHERE Id = {subjectId} AND SourceEntityId IS NOT NULL");
        if (generated is [{ } stream])
        {
            _ = await ColumnAsync(connectionString, $"EXEC rpt.usp_GenerateCalcSubjectViews @CalcSubjectId = {subjectId}");
            try
            {
                Assert.All(
                    await ColumnAsync(connectionString, $"SELECT DISTINCT _OutdatedReason FROM rpt.[{stream}] WHERE _PeriodKey = {periodKey}"),
                    value => Assert.Equal(reason, value));
            }
            finally
            {
                _ = await ColumnAsync(connectionString, $"DROP VIEW rpt.[{stream}]; SELECT 1");
            }
        }

        RegistryWorkbook? book = null;
        var writer = Substitute.For<IRegistryWorkbookWriter>();
        writer.WriteAsync(Arg.Do<IReadOnlyList<RegistryWorkbook>>(b => book = b[0]), Arg.Any<CancellationToken>()).Returns(_ => new MemoryStream());
        await new ExportCalcSubjectResultsHandler(Store(db, now), writer, Access(), User()).HandleAsync(periodKey, subjectId, default);
        Assert.Equal("OutdatedReason", ExportCalcSubjectResultsHandler.Headers[^1]);
        Assert.NotEmpty(book!.Rows);
        Assert.All(book.Rows, r => Assert.Equal(reason, r[^1]));

        if (reason is null)
        {
            Assert.Equal("Approved", (await Service(db, now).ApproveAsync(subjectId, periodKey, default)).Status);
        }
    }

    public static async Task<List<string?>> ColumnAsync(string connectionString, string query)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(query, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string?>();
        while (await reader.ReadAsync())
        {
            values.Add(await reader.IsDBNullAsync(0) ? null : Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
        }

        return values;
    }

    /// <summary>With the source documents, like in the product: without them the composition stamp of a DOCVALUE script differs.</summary>
    private static CalcSubjectStore Store(EcrDbContext db, DateTime now)
    {
        var results = new CalculationResultStore(db, new TestClock(now));
        return new CalcSubjectStore(db, results, new Hse400DocumentReader(db, results));
    }

    private static IAccessDecisionService Access()
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = UserId }
            .Permission(CalcSubjectService.ViewPermission)
            .Permission(CalcSubjectService.RunPermission)
            .Permission(CalcSubjectService.ApprovePermission)
            .Build());
        return access;
    }

    private static ICurrentUser User()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return user;
    }

    private static ICalcSubjectSyncStore NoLinks()
    {
        var links = Substitute.For<ICalcSubjectSyncStore>();
        links.ProjectsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        return links;
    }
}
