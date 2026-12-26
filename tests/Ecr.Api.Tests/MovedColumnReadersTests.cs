// tests/Ecr.Api.Tests/MovedColumnReadersTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;

namespace Ecr.Api.Tests;

/// <summary>
/// A move to a new version "from a month on", where every month has a page of its own: what still has to find a column of the other version. F240: the
/// permit changes of a month before the move, when the permit column has another code since. F236: the approval of a sheet that only reads a column
/// the move adds.
/// </summary>
[Collection("SqlServer")]
public sealed class MovedColumnReadersTests(SqlServerFixture sql)
{
    private const int OpenMonth = 209903;
    private const int ApprovedMonth = 209904;

    /// <summary>The world of a move from a month on, with its application.</summary>
    private readonly DocumentVersionMigrationTests _move = new(sql);

    /// <summary>The permit of a month is the one of its last day, before the move and after it: the move only gives the column another code.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F240")]
    public async Task A_report_of_a_month_before_the_move_finds_its_permit_when_the_permit_column_was_renamed()
    {
        using var w = await PermitWorldAsync().ConfigureAwait(true);
        var before = await _move.PermitsOfMonthsAsync(w, 209901, ApprovedMonth).ConfigureAwait(true);
        var rest = "L5REST" + w.S.Tag;
        Assert.Equal([$"209901|L5JAN{w.S.Tag}", $"209902|{rest}", $"209903|{rest}", $"209904|{rest}"], before);

        await MoveWithRenamedPermitAsync(w).ConfigureAwait(true);

        Assert.Equal(before, await _move.PermitsOfMonthsAsync(w, 209901, ApprovedMonth).ConfigureAwait(true));
    }

    /// <summary>The same on the page: February, before the move, shows the change of its permit like March does.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F240")]
    public async Task The_page_of_a_month_before_the_move_shows_the_permit_history_when_the_permit_column_was_renamed()
    {
        using var w = await PermitWorldAsync().ConfigureAwait(true);
        var before = await HistoryAsync(w, 209902).ConfigureAwait(true);
        Assert.Equal(2, before.Count);

        await MoveWithRenamedPermitAsync(w).ConfigureAwait(true);

        Assert.Equal(before, await HistoryAsync(w, OpenMonth).ConfigureAwait(true));
        Assert.Equal(before, await HistoryAsync(w, 209902).ConfigureAwait(true));
    }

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

    /// <summary>Row 1 has a permit that changes in February; the permit column has another code in the new version. Not moved yet.</summary>
    private Task<FromMonthWorld> PermitWorldAsync()
        => _move.ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, OpenMonth],
            Migrate = false,
            BeforeMigrateAsync = async x =>
            {
                await _move.L5ArrangeRowPermitHistoryAsync(x, targetCode: "PRX" + x.S.Tag).ConfigureAwait(false);
                x.App.Services.GetRequiredService<IPermitRegistryIndex>().Invalidate();
            },
        });

    private async Task MoveWithRenamedPermitAsync(FromMonthWorld w)
    {
        await MigrateFromMonthAsync(
            w,
            new[]
            {
                new
                {
                    fromTableCode = w.S.SourceTableCode,
                    toTableCode = w.S.SourceTableCode,
                    sheetCode = (string?)null,
                    columns = new[] { new { fromColumnCode = "PRM" + w.S.Tag, toColumnCode = "PRX" + w.S.Tag } },
                },
            }).ConfigureAwait(false);

        // The world is the one meant: the change lies under the renamed column, for all months.
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var column = await db.PermitSegments.AsNoTracking().Where(s => s.DocumentId == w.DocumentId)
            .Join(db.ColumnDefs, s => s.ColumnDefId, c => (int?)c.Id, (_, c) => new { c.TableDefId, c.Code })
            .SingleAsync().ConfigureAwait(false);
        Assert.Equal((w.S.TargetTableDefId, "PRX" + w.S.Tag), (column.TableDefId, column.Code));
    }

    /// <summary>The permits of row 1 as the page of the month lists them.</summary>
    private static async Task<List<string>> HistoryAsync(FromMonthWorld w, int periodKey)
    {
        var history = await L2PermitHistoryAsync(w, periodKey).ConfigureAwait(false);
        return
        [
            .. history.GetProperty("rows").EnumerateArray()
                .Where(r => r.GetProperty("rowKey").GetString() == w.Instances[209902].RowKeys[0] && r.GetProperty("permitSource").GetString() == "row")
                .SelectMany(r => r.GetProperty("permits").EnumerateArray())
                .Select(p => p.GetProperty("registryEntryId").GetRawText()),
        ];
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
                db.FormulaDependencies.AddRange(new[] { "C2", "C4" }.Select((code, i) => FormulaDependency.ForFormula(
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
