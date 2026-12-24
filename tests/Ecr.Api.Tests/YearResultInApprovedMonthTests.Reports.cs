using System.Globalization;
using Ecr.Infrastructure.Reporting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A report gives the number of the screen while an approved month holds the result of the year.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    [Theory]
    [InlineData(BindingChange.OtherMethodology)]
    [InlineData(BindingChange.SwitchedOff)]
    [InlineData(BindingChange.Removed)]
    public async Task A_report_gives_the_approved_number_when_the_binding_changes(BindingChange change)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var views = await PublishViewsAsync(w);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await SameAsOnScreenAsync(20m);

        await ChangeBindingAsync(w, change);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        await SameAsOnScreenAsync(20m);

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);
        await SameAsOnScreenAsync(change == BindingChange.OtherMethodology ? 150m : null);

        async Task SameAsOnScreenAsync(decimal? expected)
        {
            var screen = (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 5));
            Assert.Equal((expected, expected), screen);
            foreach (var view in views)
            {
                Assert.Equal((view, screen), (view, await InReportAsync(w, view)));
            }
        }
    }

    /// <summary>A cell approved blank is blank in the report too, before the next calculation and after it.</summary>
    [Fact]
    public async Task A_report_keeps_a_cell_blank_that_was_approved_blank()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var views = await PublishViewsAsync(w);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await ChangeBindingAsync(w, BindingChange.SwitchedOff);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);

        await BindToOutputOfAsync(w, from: "X_M05", to: "ZRES");
        await RecalculateAsync(app, writer, w);

        Assert.Null(await ShownAsync(writer, w, 3));
        foreach (var view in views)
        {
            Assert.Equal<(string, (decimal?, decimal?))>((view, (null, null)), (view, await InReportAsync(w, view)));
        }
    }

    /// <summary>Publishes the version and gives the views of its table that have the shared column: of the version and the stable one.</summary>
    private static async Task<List<string>> PublishViewsAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == w.Doc.TemplateVersionId);
        version.Publish(publishedByUserId: 1, Now);
        await db.SaveChangesAsync();
        await new ReportViewGenerator(db).GenerateAsync(w.Doc.TemplateVersionId, CancellationToken.None);
        var table = await db.TableDefs.Where(t => t.Id == w.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        var views = await db.Database
            .SqlQuery<string>($"""
                SELECT v.name AS [Value]
                FROM   sys.views v
                WHERE  v.schema_id = SCHEMA_ID(N'rpt') AND CHARINDEX({table}, v.name) > 0
                  AND  3 = (SELECT COUNT(*) FROM sys.columns c
                            WHERE c.object_id = v.object_id AND c.name IN (N'ZRES', N'_DocumentId', N'_PeriodKey'))
                """)
            .ToListAsync();
        Assert.True(views.Count >= 2, string.Join(", ", views));
        return views;
    }

    /// <summary>The shared column in March and in May.</summary>
    private async Task<(decimal? March, decimal? May)> InReportAsync(World w, string view)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        return (await OfAsync(3), await OfAsync(5));

        async Task<decimal?> OfAsync(int month)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT MAX([ZRES]) FROM rpt.[{view}] WHERE _DocumentId = @doc AND _PeriodKey = @period";
            command.Parameters.AddWithValue("@doc", w.Doc.DocumentId);
            command.Parameters.AddWithValue("@period", Period(month));
            var value = await command.ExecuteScalarAsync();
            return value is null or DBNull ? null : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
    }
}
