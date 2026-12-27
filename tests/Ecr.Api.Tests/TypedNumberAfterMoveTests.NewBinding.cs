// tests/Ecr.Api.Tests/TypedNumberAfterMoveTests.NewBinding.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;

namespace Ecr.Api.Tests;

/// <summary>
/// A person typed a number into a cell that no source fills; the new version of the template binds the same cell to PI. A number that was there before a
/// binding stays (<c>CreateCellBindingHandler</c> marks it as manual), and a move to a version with the binding must not lose it either.
/// </summary>
/// <remarks>The real move over HTTP and the real materialization. Only the mark of a manual value holds a bound cell: the move sets it.</remarks>
public sealed partial class TypedNumberAfterMoveTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task A_typed_number_stays_when_the_new_version_binds_its_cell_to_the_source()
    {
        const int September = 209909;
        var y = await _move.ArrangeYearAsync(targetMonths: 12).ConfigureAwait(true);
        int? entityId = null;
        try
        {
            var row = y.Row1ByPeriod[September];
            var typedInto = y.Doc.MonthColumnDefIds[8];
            var mapId = await _move.AddMappingAsync(y.TargetM9).ConfigureAwait(true);
            await using (var db = y.Builder.CreateContext())
            {
                entityId = await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapId).Select(m => m.SourceEntityId).SingleAsync().ConfigureAwait(true);
                db.CellSourceBindings.Add(CellSourceBinding.Create(
                    mapId, y.TargetTableDefId, y.TargetM9, y.Row1Key, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth,
                    allowManualOverride: true, y.UserId, DateTime.UtcNow));
                await db.SaveChangesAsync().ConfigureAwait(true);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                                ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                    VALUES ({DateTime.UtcNow.AddHours(-2)}, {September}, {y.Doc.DocumentId}, {row}, {y.Row1Key}, {typedInto}, NULL, N'9', {y.UserId},
                            {Person}, 0, 0)
                    """).ConfigureAwait(true);
            }

            using var app = _move.CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(true);
            using var moved = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(true);
            var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");
            await using (var db = y.Builder.CreateContext())
            {
                Assert.Equal(9m, await SingleNumberAsync(db, September, row, y.TargetM9).ConfigureAwait(true));

                // The person sees whose number it is, and clearing the cell brings the one of PI back.
                var mark = await db.CellFormulaOverrides.AsNoTracking()
                    .SingleAsync(o => o.PeriodKeyValue == September && o.TableRowId == row && o.ColumnDefId == y.TargetM9).ConfigureAwait(true);
                Assert.Equal(CellOverrideSourceKind.Pi, mark.SourceKind);
                Assert.Equal(await db.CellSourceBindings.Where(b => b.ColumnDefId == y.TargetM9).Select(b => (int?)b.Id).SingleAsync().ConfigureAwait(true), mark.BindingId);
            }

            var task = await CollectedInAsync(y, entityId.Value, September).ConfigureAwait(true);
            await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(true);   // the cache of migration markers
            using (var scope = app.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>()
                    .ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(true);
            }

            await using var after = y.Builder.CreateContext();
            Assert.Equal(9m, await SingleNumberAsync(after, September, row, y.TargetM9).ConfigureAwait(true));
        }
        finally
        {
            if (entityId is { } collected)
            {
                await using var db = y.Builder.CreateContext();
                await db.RawDataPoints.Where(p => p.SourceEntityId == collected).ExecuteDeleteAsync().ConfigureAwait(true);
            }

            await CleanupYearAsync(y).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A submitted or approved sheet the move doesn't touch is carried over as it is: no mark is set there, and the preview names the number. One the move
    /// would touch, as with every move to a year layout that puts months into columns, is refused before (<c>ECR-DOC-0409</c>).
    /// </summary>
    /// <remarks>Mutation: take the look at <c>wf.ApprovalState</c> out of <c>KeepHumanCellsOfProjectSql</c>.</remarks>
    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task The_move_marks_no_number_in_a_submitted_or_approved_month(bool submitted, bool approved, int marks)
    {
        var s = await _move.ArrangeAsync(Target.AddsC4Only, submitted: submitted, approved: approved).ConfigureAwait(true);
        var (rowKey, _) = await _move.AuditBeforeTransferAsync(s, DateTime.UtcNow.AddHours(-2)).ConfigureAwait(true);   // a person typed 42 into C2
        var column = s.TargetColumns["C2"];
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        db.CellSourceBindings.Add(CellSourceBinding.Create(
            await _move.AddMappingAsync(column).ConfigureAwait(true), s.TargetTableDefId, column, rowKey, AggregationKind.Sum, isStep: false,
            CellWindowSpec.CalendarMonth, allowManualOverride: true, s.UserId, DateTime.UtcNow));
        await db.SaveChangesAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var moved = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");

        Assert.Equal(42m, await SingleNumberAsync(db, s.Doc.PeriodKey.Value, s.Doc.RowIds[0], column).ConfigureAwait(true));
        Assert.Equal(marks, await db.CellFormulaOverrides.CountAsync(o => o.ColumnDefId == column).ConfigureAwait(true));
    }
}
