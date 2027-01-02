using System.Net;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// An old number of the year that no job may write. A submission that asks for it again and again holds the next one until a job without
/// work is over.
/// </summary>
public sealed partial class MonthMirrorYearNumberTests
{
    /// <summary>The number is kept in January. January is closed and the project has no window: the job of formulas leaves it as it is.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F22-4a")]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public Task The_submission_asks_for_no_number_of_a_closed_first_month(bool closed, int jobs)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await ExpectAsync(app, HttpStatusCode.NoContent, SubmitMonthAsync(client, s, Oct)).ConfigureAwait(true);
                Assert.Equal(jobs, await FormulaJobsAsync(s).ConfigureAwait(true));
            },
            databaseQueue: true,
            beforeStart: async s =>
            {
                await OldNumberOfOctoberAsync(s, monthFormula: false, readsRegistry: false).ConfigureAwait(false);
                if (closed)
                {
                    await using var db = s.Builder.CreateContext();
                    var project = s.Doc.ProjectId;
                    Assert.Equal(1, await db.Periods.Where(p => p.ProjectId == project && p.PeriodKeyValue == Jan)
                        .ExecuteUpdateAsync(u => u.SetProperty(p => p.State, PeriodState.Closed)).ConfigureAwait(false));
                }
            });

    /// <summary>The number belongs to another sheet, and that one is approved in every month: an approved number does not change.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F22-4a")]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public Task The_submission_asks_for_no_number_of_a_sheet_approved_in_every_month(bool approved, int jobs)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await ExpectAsync(app, HttpStatusCode.NoContent, SubmitMonthAsync(client, s, Oct)).ConfigureAwait(true);
                Assert.Equal(jobs, await FormulaJobsAsync(s).ConfigureAwait(true));
            },
            databaseQueue: true,
            beforeStart: async s =>
            {
                await PutAsync(s, Oct, s.RowKey, "M10", 5m).ConfigureAwait(false);
                var reader = await SheetWithNumberOfTheYearAsync(s).ConfigureAwait(false);
                await using var db = s.Builder.CreateContext();
                for (var month = 1; approved && month <= 12; month++)
                {
                    var state = new ApprovalState(s.Doc.DocumentId, reader, 202600 + month);
                    state.Submit(userId: 1, Now);
                    state.Approve(1, Now);
                    db.ApprovalStates.Add(state);
                }

                await db.SaveChangesAsync().ConfigureAwait(false);
            });

    /// <summary>Another sheet with October of this one x 2; its number of the year is still 8.</summary>
    private static async Task<int> SheetWithNumberOfTheYearAsync(Scenario s)
    {
        static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

        await using var db = s.Builder.CreateContext();
        var source = s.Doc.TableDefId;

        // A formula may name a row only in a table where nobody adds rows.
        Assert.Equal(1, await db.TableDefs.Where(t => t.Id == source)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.RowMode, TableRowMode.Fixed)).ConfigureAwait(false));
        var sourceCode = (await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == source).ConfigureAwait(false)).Code;
        var sheet = new SheetDef(
            s.Doc.TemplateVersionId, EcrCode.Create($"YR{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Reader"), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.DocumentSheets.Add(new DocumentSheet(s.Doc.DocumentId, sheet.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);

        var table = await s.Builder.AddTableAsync(
            s.Doc with { SheetDefId = sheet.Id, PeriodKey = new PeriodKey(Jan) }, TableLayoutKind.MonthsInColumns,
            monthColumns: 12, rowCount: 1).ConfigureAwait(false);
        var column = new ColumnDef(table.TableDefId, EcrCode.Create("YR"), Name("YR"), 90, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var formula = new FormulaDef(
            table.TableDefId, FormulaScope.Column, $"[{s.Doc.SheetCode}].[{sourceCode}].[{s.RowKey}].[{s.ColumnCodes["M10"]}] * 2",
            ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, source, s.RowKey, s.ColumnIds["M10"], filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync().ConfigureAwait(false);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            VALUES ({Jan}, {table.RowIds[0]}, {column.Id}, {table.TableDefId}, 8, 1)
            """).ConfigureAwait(false));

        // The sheet was opened in October before: a month opened for the first time is calculated, and the submission waits for that (F441).
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({Oct}, NEXT VALUE FOR doc.TableInstanceSeq, {s.Doc.DocumentId}, {table.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME())
            """).ConfigureAwait(false));
        return sheet.Id;
    }
}
