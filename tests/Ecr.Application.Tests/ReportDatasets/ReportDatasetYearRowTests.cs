using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// rpt-shared-value-once: in the wide form a year sheet gives one row a year. Bounds or a preview by month are answered with what to do
/// instead, not with an empty report.
/// </summary>
[Trait("Requirement", "rpt-shared-value-once")]
public sealed class ReportDatasetYearRowTests
{
    private const int UserId = 7;

    [Theory]
    [InlineData(null, 202606, true, true)]
    [InlineData(202607, null, true, true)]
    [InlineData(202601, 202612, true, false)]
    [InlineData(null, null, true, false)]
    [InlineData(null, 202606, false, false)] // a monthly table
    public void Bounds_inside_a_year_are_refused_for_a_table_with_a_row_a_year(int? from, int? to, bool oneRowAYear, bool refused)
    {
        var found = ReportDatasetValidator.Validate(
            Spec(from, to), null, new Dictionary<int, DatasetSourceSchema> { [1] = Schema(oneRowAYear) }, new ReportDatasetLimits());

        Assert.Equal(refused, found.Any(d => d.MessageKey == "rds.check.yearRowBounds" && d.Level == DatasetDiagnosticLevel.Error));
    }

    /// <summary>A table whose months "Rows by month" does not split: the advice is not given.</summary>
    [Fact]
    public void Rows_by_month_are_not_advised_where_they_do_not_help()
    {
        var schemas = new Dictionary<int, DatasetSourceSchema> { [1] = Schema(oneRowAYear: true) with { MonthRowsSplit = false } };

        var found = ReportDatasetValidator.Validate(Spec(202607, null), null, schemas, new ReportDatasetLimits());

        var refusal = Assert.Single(found, d => d.MessageKey.StartsWith("rds.check.yearRow", StringComparison.Ordinal));
        Assert.Equal("rds.check.yearRowBoundsWhole", refusal.MessageKey);
        Assert.DoesNotContain("Rows by month", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>"Rows by month" names the columns it does not split, and the second names of a value; the other forms say nothing of it.</summary>
    [Theory]
    [InlineData(ReportDatasetSourceShape.MonthRows, true)]
    [InlineData(ReportDatasetSourceShape.Wide, false)]
    public void Rows_by_month_name_what_they_do_not_split(ReportDatasetSourceShape shape, bool said)
    {
        var schemas = new Dictionary<int, DatasetSourceSchema>
        {
            [1] = Schema(oneRowAYear: false) with { MonthColumnsLeft = "A1, A2", MonthNamesOther = "Alpha = Zeta" },
        };
        var spec = Spec(null, null);
        spec = spec with { Sources = [spec.Sources![0] with { Shape = shape }] };

        var found = ReportDatasetValidator.Validate(spec, null, schemas, new ReportDatasetLimits());

        Assert.Equal(said, found.Any(d => d.MessageKey == "rds.check.monthColumnsLeft" && d.Level == DatasetDiagnosticLevel.Warning && d.MessageParams!["columns"] == "A1, A2"));
        Assert.Equal(said, found.Any(d => d.MessageKey == "rds.check.monthNamesOther" && d.Level == DatasetDiagnosticLevel.Info && d.MessageParams!["names"] == "Alpha = Zeta"));
    }

    [Theory]
    [InlineData(202609, 202609, true, true)]
    [InlineData(202601, 202612, true, false)]
    [InlineData(202609, 202609, false, false)]
    public async Task An_empty_preview_of_some_months_says_that_the_table_has_a_row_a_year(int from, int to, bool oneRowAYear, bool said)
    {
        var store = Substitute.For<IReportDatasetStore>();
        store.GetDraftAsync(5, Arg.Any<CancellationToken>())
            .Returns(new ReportDatasetRevisionSpec(5, 50, 1, ReportDatasetRevisionStatus.Draft, Spec(null, null), []));
        var views = Substitute.For<IReportDatasetViewGenerator>();
        views.PreviewAsync(50, Arg.Any<byte[]?>(), 1, from, to, null, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new DatasetPreview([], []));
        views.DescribeSourceAsync("LAND", "S", "T", ReportDatasetSourceShape.Wide, Arg.Any<CancellationToken>()).Returns(Schema(oneRowAYear));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission(PreviewReportDatasetHandler.Permission).Build());
        var handler = new PreviewReportDatasetHandler(
            store, views, Substitute.For<IAuditWriter>(), access, user, Substitute.For<IClock>());

        var preview = () => handler.HandleAsync(5, new PreviewReportDatasetRequest(1, from, to, null, null), CancellationToken.None);

        if (said)
        {
            var refusal = await Assert.ThrowsAsync<BusinessRuleException>(preview);
            Assert.Equal("err.ECR-RDS-0422.yearRowMonths", refusal.Details!["messageKey"]);
        }
        else
        {
            Assert.Empty((await preview()).Rows);
        }
    }

    /// <summary>F336: the preview says that the views its rows come from are behind; a template it does not read says nothing.</summary>
    [Theory]
    [InlineData("land", true)]
    [InlineData("OTHER", false)]
    public async Task A_preview_says_that_its_report_views_are_being_rebuilt(string template, bool said)
    {
        var since = new DateTime(2026, 12, 28, 9, 30, 0, DateTimeKind.Utc);
        var store = Substitute.For<IReportDatasetStore>();
        store.GetDraftAsync(5, Arg.Any<CancellationToken>())
            .Returns(new ReportDatasetRevisionSpec(5, 50, 1, ReportDatasetRevisionStatus.Draft, Spec(null, null), []));
        store.ViewRebuildsAsync(Arg.Any<CancellationToken>()).Returns(
            [new ReportViewRebuild(template, since.AddMinutes(5), null), new ReportViewRebuild(template, since, null), new ReportViewRebuild(template, null, since)]);
        var views = Substitute.For<IReportDatasetViewGenerator>();
        views.PreviewAsync(50, Arg.Any<byte[]?>(), 1, null, null, null, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new DatasetPreview([], []));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission(PreviewReportDatasetHandler.Permission).Build());

        var preview = await new PreviewReportDatasetHandler(store, views, Substitute.For<IAuditWriter>(), access, user, Substitute.For<IClock>())
            .HandleAsync(5, new PreviewReportDatasetRequest(1, null, null, null, null), CancellationToken.None);

        Assert.Equal(said ? since : null, preview.ViewsRebuildingSince);
        Assert.Null(preview.ViewsRebuildFailedAt);
    }

    private static DatasetSourceSchema Schema(bool oneRowAYear) => new(
        "v_LAND_S_T", Exists: true, [new DatasetSourceColumn("Vol", "decimal", ReportDatasetColumnKind.Number, false, false)])
    {
        OneRowAYear = oneRowAYear,
        MonthRowsSplit = true,
    };

    private static ReportDatasetSpec Spec(int? from, int? to) => new(
        ReportDatasetSpec.CurrentSchema, "Year", new Dictionary<string, string> { ["en"] = "Year" }, null, null,
        [new DatasetColumnSpec("Volume", ReportDatasetColumnKind.Number)],
        [
            new DatasetSourceSpec(
                null, "LAND", "S", "T", ReportDatasetSourceShape.Wide, from, to, null, null, null,
                new Dictionary<string, DatasetMapSpec> { ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Vol") }),
        ]);
}
