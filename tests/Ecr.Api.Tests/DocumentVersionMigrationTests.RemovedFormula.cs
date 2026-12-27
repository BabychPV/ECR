// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.RemovedFormula.cs
using System.Net;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Point 61: the project moves to a version in which nothing fills a calculated column any more, because its formula was taken away. Nobody can type there,
/// so a number that stays could never be corrected.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_number_of_a_formula_that_is_taken_away_stays_only_in_an_approved_month(bool approved)
    {
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: approved, publishTarget: false, approved: approved).ConfigureAwait(true);
        string view;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var (from, to, table) = (s.Doc.ColumnDefIds[1], s.TargetColumns["C2"], s.Doc.TableDefId);
            await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE cfg.ColumnDef SET DataType = 8 WHERE Id IN ({from}, {to});
                 INSERT INTO cfg.FormulaDef (TableDefId, ColumnDefId, Scope, Dialect, Expression) VALUES ({table}, {from}, 0, 0, N'6 * 7');
                 UPDATE doc.CellValue SET IsCalculated = 1 WHERE PeriodKey = {s.Doc.PeriodKey.Value} AND ColumnDefId = {from};
                 UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1
                  WHERE Id IN ({s.Doc.TemplateVersionId}, {s.TargetVersionId});
                 """).ConfigureAwait(true);
            var template = await db.Templates.Where(t => t.Id == s.Doc.TemplateId).Select(t => t.Code).SingleAsync().ConfigureAwait(true);
            view = $"v_{template}_{s.Doc.SheetCode}_{s.SourceTableCode}";
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var moved = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync().ConfigureAwait(true));

        // What the job of the move leaves behind; without a job nothing would ever change the number.
        await using var read = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (period, column) = (s.Doc.PeriodKey.Value, s.TargetColumns["C2"]);
        decimal? stored;
        var deadline = DateTime.UtcNow.AddSeconds(approved ? 10 : 60);
        do
        {
            await Task.Delay(250).ConfigureAwait(true);
            stored = await read.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == period && c.ColumnDefId == column)
                .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(true);
        }
        while (stored is not null && DateTime.UtcNow < deadline);

        await GenerateViewsAsync(new ReportViewGenerator(read), s.TargetVersionId).ConfigureAwait(true);
        decimal? expected = approved ? 42m : null;
        Assert.Equal((expected, expected), (stored, await StableValueAsync(view, $"C2_{s.Tag}", s.Doc.ProjectId).ConfigureAwait(true)));
        Assert.Equal(
            approved ? 0 : 1,
            await read.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM aud.CellChange
                 WHERE DocumentId = {s.Doc.DocumentId} AND ColumnDefId = {column} AND OldValue LIKE N'42%' AND NewValue IS NULL
                """).SingleAsync().ConfigureAwait(true));
    }

    /// <summary>
    /// Another month of the year is approved, this one is open. A year sheet keeps the number of a column without a month once and shows it in the approved
    /// month too, so it stays; in a sheet of one month it goes.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_number_of_the_year_without_a_formula_stays_while_another_month_is_approved(bool yearLayout)
    {
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: true, publishTarget: false, approved: true).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (from, to, period) = (s.Doc.ColumnDefIds[1], s.TargetColumns["C2"], s.Doc.PeriodKey.Value);
        var other = period % 100 == 12 ? period - 1 : period + 1;
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE cfg.ColumnDef SET DataType = 8 WHERE Id IN ({from}, {to});
             INSERT INTO cfg.FormulaDef (TableDefId, ColumnDefId, Scope, Dialect, Expression) VALUES ({s.Doc.TableDefId}, {from}, 0, 0, N'6 * 7');
             UPDATE doc.CellValue SET IsCalculated = 1 WHERE PeriodKey = {period} AND ColumnDefId = {from};
             UPDATE wf.ApprovalState SET PeriodKey = {other} WHERE DocumentId = {s.Doc.DocumentId};
             UPDATE cfg.TemplateVersion SET Layout = {(byte)(yearLayout ? 1 : 0)}, Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1
              WHERE Id IN ({s.Doc.TemplateVersionId}, {s.TargetVersionId});
             """).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var moved = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync().ConfigureAwait(true));

        // The move itself takes the number away, in its own transaction.
        var stored = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == period && c.ColumnDefId == to)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(true);
        Assert.Equal(yearLayout ? 42m : null, stored);
    }
}
