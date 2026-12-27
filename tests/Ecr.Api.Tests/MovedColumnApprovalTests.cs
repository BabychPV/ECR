// tests/Ecr.Api.Tests/MovedColumnApprovalTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;
using SharedCell = Ecr.Api.Tests.DocumentVersionMigrationTests.SharedCell;

namespace Ecr.Api.Tests;

/// <summary>
/// A move to a new version "from a month on", where every month has a page of its own: the approval of a sheet that only reads a column the move adds.
/// </summary>
[Collection("SqlServer")]
public sealed class MovedColumnApprovalTests(SqlServerFixture sql)
{
    private const int OpenMonth = 209903;
    private const int ApprovedMonth = 209904;
    private static readonly string[] ReadColumns = ["C2", "C4"];

    /// <summary>The world of a move from a month on, with its application.</summary>
    private readonly DocumentVersionMigrationTests _move = new(sql);

    /// <summary>
    /// The formula of a sheet approved in April reads the column of March that the move adds on another sheet. The approval is older than the column, so a
    /// value entered there in the open March is no change of what was approved. A value of a column that was there is one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F236")]
    public async Task An_approved_sheet_that_reads_a_column_the_move_added_is_not_out_of_date_when_the_column_is_filled()
    {
        using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions { BeforeMigrateAsync = AddApprovedReaderAsync }).ConfigureAwait(true);
        Assert.Empty(await MarkedAsync(w).ConfigureAwait(true));

        await EnteredAsync(w, w.S.TargetColumns["C4"]).ConfigureAwait(true);
        Assert.Empty(await MarkedAsync(w).ConfigureAwait(true));

        await EnteredAsync(w, w.S.TargetColumns["C2"]).ConfigureAwait(true);
        Assert.Equal([ApprovedMonth], await MarkedAsync(w).ConfigureAwait(true));
    }

    /// <summary>
    /// A second sheet, in both versions, approved in April before the move. In the new version its formula reads the month before of two columns of the
    /// first sheet: C2, which both versions have, and C4, which the move adds.
    /// </summary>
    private async Task AddApprovedReaderAsync(FromMonthWorld w)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var source = await WhileDraftAsync(db, w.SourceVersionId, () => AddReaderSheet(db, w.S.Doc.SheetDefId)).ConfigureAwait(false);
        await WhileDraftAsync(
            db,
            w.TargetVersionId,
            () =>
            {
                var reader = AddReaderSheet(db, w.S.TargetSheetDefId);
                var formula = db.FormulaDefs.Where(f => f.TableDefId == reader.Table).Select(f => f.Id).Single();
                db.FormulaDependencies.AddRange(ReadColumns.Select((code, i) => FormulaDependency.ForFormula(
                    formula, dependsOnKind: 3, w.S.TargetTableDefId, rowKey: null, w.S.TargetColumns[code], filterJson: null, periodOffset: -1, sortOrder: i + 1)));
                db.SaveChanges();
                return reader;
            }).ConfigureAwait(false);

        var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == w.DocumentId).ConfigureAwait(false);
        document.IncludeSheet(source.Sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await PutSharedAsync(db, w.DocumentId, source, ApprovedMonth, [new SharedCell(ApprovedMonth, ReaderRow, null, Calculated: 3m)]).ConfigureAwait(false);

        var at = DateTime.UtcNow.AddHours(-1);
        var state = new ApprovalState(w.DocumentId, source.Sheet, ApprovedMonth);
        state.Submit(w.S.UserId, at);
        state.Approve(w.S.UserId, at.AddMinutes(5));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The structure of a published version is closed, so it is a draft for the moment of the change.</summary>
    private static async Task<SharedStructure> WhileDraftAsync(EcrDbContext db, int versionId, Func<SharedStructure> change)
    {
        var status = (byte)await db.TemplateVersions.Where(v => v.Id == versionId).Select(v => v.Status).SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {versionId}").ConfigureAwait(false);
        var changed = change();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = {status} WHERE Id = {versionId}").ConfigureAwait(false);
        return changed;
    }

    /// <summary>The record of a value a person enters in row 1 of the open March.</summary>
    private async Task EnteredAsync(FromMonthWorld w, int columnDefId)
    {
        var march = w.Instances[OpenMonth];
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             VALUES (SYSUTCDATETIME(), {OpenMonth}, {w.DocumentId}, {march.RowIds[0]}, {march.RowKeys[0]}, {columnDefId}, NULL, N'5', {w.S.UserId}, N'UserEdit')
             """).ConfigureAwait(false));
    }

    /// <summary>The approved months that are out of date, as the application says it.</summary>
    private static async Task<List<int>> MarkedAsync(FromMonthWorld w)
    {
        await using var scope = w.App.Services.CreateAsyncScope();
        var marked = await scope.ServiceProvider.GetRequiredService<IDocumentCalcStatusStore>()
            .ApprovedReadsChangedAsync(w.DocumentId, CancellationToken.None).ConfigureAwait(false);
        return [.. marked.Select(m => m.PeriodKey)];
    }
}
