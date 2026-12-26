// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthSheetName.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A sheet is renamed in a year that stands on two versions of the template, after a move "from month".</summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// The name is one for the whole document, and a formula of the sheet shows it in every month. So every calculated month is marked, each with the table of
    /// its own version: the months before the move too.
    /// </summary>
    /// <remarks>Mutation: <c>DocumentSheetCopyHandler.SheetNameMonthsAsync</c> takes the version of the document for every month - 209901 and 209902 stay unmarked.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B23-23")]
    public async Task A_sheet_renamed_after_a_move_from_a_month_is_marked_in_the_months_of_both_versions()
    {
        int[] months = [209901, 209902, 209903, 209904];
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            ExtraPermission = "Document.Create",
            OpenPeriods = months,
            BeforeMigrateAsync = async x =>
            {
                await using var before = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                foreach (var (sheetId, tableId, columnId) in new[]
                         {
                             (x.S.Doc.SheetDefId, x.S.Doc.TableDefId, x.S.Doc.ColumnDefIds[0]),
                             (x.S.TargetSheetDefId, x.S.TargetTableDefId, x.S.TargetColumns["C1"]),
                         })
                {
                    (await before.SheetDefs.SingleAsync(s => s.Id == sheetId).ConfigureAwait(false)).SetCopyable(true);
                    var formula = new FormulaDef(tableId, FormulaScope.Column, "SHEETNAME()", ExpressionDialect.Template);
                    formula.AssignColumn(columnId);
                    formula.SetEvaluationOrder(1);
                    before.FormulaDefs.Add(formula);
                }

                await before.SaveChangesAsync().ConfigureAwait(false);
            },
        }).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await SupersedeRunsAsync(db, w.S).ConfigureAwait(true);
        foreach (var month in months)
        {
            var startedAt = DateTime.UtcNow.AddMinutes(-1);
            var run = new CalculationRun(w.ProjectId, month, triggeredByUserId: null, startedAt, w.DocumentId);
            run.Complete("Succeeded", startedAt.AddSeconds(1), """{"inputsScope":"doc"}""", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
        }

        await db.SaveChangesAsync().ConfigureAwait(true);

        using var renamed = await w.Client.PutAsJsonAsync(
            new Uri($"/api/v1/documents/{w.DocumentId}/sheets/{w.S.TargetSheetDefId}/name", UriKind.Relative),
            new { nameL10n = new Dictionary<string, string> { ["en"] = "Renamed" } }).ConfigureAwait(true);
        var body = await renamed.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(renamed.StatusCode == HttpStatusCode.NoContent, $"{renamed.StatusCode}: {body} {w.App.ErrorsText}");

        // Written in the transaction of the renaming: nothing to wait for.
        var marks = await db.Database.SqlQuery<string>(
                $"""
                SELECT CONCAT(PeriodKey, N' ', TableDefId) AS Value FROM aud.RowChange
                 WHERE DocumentId = {w.DocumentId} AND Origin = {CellChangeOrigins.SheetNameChanged}
                """)
            .ToListAsync().ConfigureAwait(true);
        Assert.Equal(months.Select(m => $"{m} {w.TableOf(m)}"), marks.Order(StringComparer.Ordinal));
    }
}
