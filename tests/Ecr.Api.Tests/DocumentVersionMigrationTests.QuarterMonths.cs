// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.QuarterMonths.cs
using System.Net;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F250: the documents of a project of quarters do not move to a version that brings the first columns for single months. A project of that kind that has
/// them already is not made by the move, so it can still take the next version of its template.
/// </summary>
/// <remarks>Mutations: no question in <c>MigrateDocumentVersionHandler.ResolveAsync</c> - the first red; no look at the present version - the second red.</remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    public async Task A_project_of_quarters_does_not_move_to_a_version_with_month_columns()
    {
        var s = await ArrangeAsync(Target.OnlyLabels, publishTarget: false);
        await SetPeriodKindAsync(s, PeriodKind.Quarterly);
        await MakeMonthColumnAsync(s.TargetVersionId, publish: true);
        var before = await SnapshotAsync(s);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName);

        var refused = await PostAsync(client, s, "Safe", dryRun: false);

        await AssertProblemAsync(refused, HttpStatusCode.UnprocessableEntity, "ECR-TMPL-0422", "err.ECR-TMPL-0422.moveBringsMonthColumns");
        Assert.Equal(before, await SnapshotAsync(s));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F250")]
    public async Task A_project_of_quarters_that_has_month_columns_still_takes_the_next_version()
    {
        var s = await ArrangeAsync(Target.OnlyLabels, publishTarget: false);
        await SetPeriodKindAsync(s, PeriodKind.Quarterly);
        await MakeMonthColumnAsync(s.Doc.TemplateVersionId);
        await MakeMonthColumnAsync(s.TargetVersionId, publish: true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName);

        var moved = await PostAsync(client, s, "Safe", dryRun: false);

        Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {await moved.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
    }

    private async Task SetPeriodKindAsync(Scenario s, PeriodKind kind)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Projects.Where(p => p.Id == s.Doc.ProjectId).ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, kind));
    }

    /// <summary>The first column of numbers of a draft version becomes the one of a month; a published version takes no such change any more.</summary>
    private async Task MakeMonthColumnAsync(int versionId, bool publish = false, byte month = 1)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var column = await (
                from c in db.ColumnDefs
                join t in db.TableDefs on c.TableDefId equals t.Id
                join sheet in db.SheetDefs on t.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == versionId && c.DataType == CellDataType.Decimal
                orderby c.Ordinal
                select c)
            .FirstAsync();
        column.SetMonth(true, month);
        await db.SaveChangesAsync();
        if (publish)
        {
            (await db.TemplateVersions.SingleAsync(v => v.Id == versionId)).Publish(1, new DateTime(2026, 1, 16, 9, 0, 0, DateTimeKind.Utc));
            await db.SaveChangesAsync();
        }
    }
}
