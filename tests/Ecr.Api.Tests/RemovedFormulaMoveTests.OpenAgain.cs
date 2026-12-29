// tests/Ecr.Api.Tests/RemovedFormulaMoveTests.OpenAgain.cs
using Ecr.Application.Recalculation;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Point 61: a number that a submitted, approved or closed month has kept. Nobody can type there once the month is open again, so its calculation takes the
/// number, as a formula without a result would.
/// </summary>
public sealed partial class RemovedFormulaMoveTests
{
    private const string KeptKind = "NumberKeptWithoutFormula";

    /// <summary>
    /// The preview names the month where the number stays. No calculation touches it while the month, or for a number of the year another month of the year, is
    /// held; the first one after that takes it, with one entry that says why.
    /// </summary>
    [Theory]
    [InlineData(Month.Approved, false)]
    [InlineData(Month.Closed, false)]
    [InlineData(Month.OtherApproved, true)]
    [InlineData(Month.OtherClosed, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_number_that_stayed_goes_when_the_month_is_open_again_and_calculated(Month month, bool yearLayout)
    {
        var approved = month is Month.Approved or Month.OtherApproved;
        var s = await _moves.ArrangeAsync(
            DocumentVersionMigrationTests.Target.OnlyLabels, submitted: approved, publishTarget: false, approved: approved).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        try
        {
            await HoldAsync(db, s, month).ConfigureAwait(true);
            await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout).ConfigureAwait(true);
            Assert.Equal(("1 01.2026", 42m, 0), await MoveAsync(s, kind: KeptKind).ConfigureAwait(true));

            await CalculateAsync(s).ConfigureAwait(true);
            Assert.Equal((42m, ""), await NumberAsync(db, s).ConfigureAwait(true));

            await db.Database.ExecuteSqlAsync(
                $"""
                 DELETE FROM wf.ApprovalState WHERE DocumentId = {s.Doc.DocumentId};
                 UPDATE doc.Period SET State = {(byte)PeriodState.Open} WHERE ProjectId = {s.Doc.ProjectId};
                 """).ConfigureAwait(true);
            await CalculateAsync(s).ConfigureAwait(true);
            Assert.Equal((null, "No formula"), await NumberAsync(db, s).ConfigureAwait(true));

            await CalculateAsync(s).ConfigureAwait(true);
            Assert.Equal((null, "No formula"), await NumberAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId, s.TargetVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>A typed number stays through every calculation, with its mark.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_typed_number_stays_when_the_month_is_calculated()
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);
        await TypeOverFormulaAsync(db, s).ConfigureAwait(true);
        await MoveAsync(s).ConfigureAwait(true);

        await CalculateAsync(s).ConfigureAwait(true);

        Assert.Equal((20m, ""), await NumberAsync(db, s).ConfigureAwait(true));
    }

    /// <summary>The column is for typing in the new version: such a move is refused while the column holds numbers, so nothing becomes of them.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_move_that_makes_the_column_one_for_typing_is_refused_and_takes_nothing()
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false, toInput: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await DocumentVersionMigrationTests.SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var refused = await DocumentVersionMigrationTests.PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        var body = await refused.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(
            refused.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity && body.Contains("guardedWithData", StringComparison.Ordinal), body);
        var (row, column) = (s.Doc.RowIds[0], s.Doc.ColumnDefIds[1]);
        Assert.Equal(42m, await db.CellValues.AsNoTracking().Where(c => c.TableRowId == row && c.ColumnDefId == column)
            .Select(c => c.ValueNumeric).SingleAsync().ConfigureAwait(true));
    }

    private async Task CalculateAsync(DocumentVersionMigrationTests.Scenario s, params int[] months)
    {
        using var app = new EcrApiFactory(sql);
        await using var scope = app.Services.CreateAsyncScope();
        foreach (var month in months.DefaultIfEmpty(s.Doc.PeriodKey.Value))
        {
            await scope.ServiceProvider.GetRequiredService<RecalculationService>()
                .RecalculateAllAsync(s.Doc.DocumentId, new PeriodKey(month), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>The number of the first row, and the reasons of the entries that say it is gone: a move writes no new value, a calculation an empty one.</summary>
    private static async Task<(decimal? Number, string Gone)> NumberAsync(EcrDbContext db, DocumentVersionMigrationTests.Scenario s)
    {
        var (row, column) = (s.Doc.RowIds[0], s.TargetColumns["C2"]);
        var number = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == s.Doc.PeriodKey.Value && c.TableRowId == row && c.ColumnDefId == column)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(false);
        var gone = await db.Database.SqlQuery<string>(
            $"""
             SELECT ISNULL(Reason, N'-') AS Value FROM aud.CellChange
              WHERE DocumentId = {s.Doc.DocumentId} AND ColumnDefId = {column} AND NULLIF(NewValue, N'') IS NULL
             """).ToListAsync().ConfigureAwait(false);
        return (number, string.Join("; ", gone));
    }
}
