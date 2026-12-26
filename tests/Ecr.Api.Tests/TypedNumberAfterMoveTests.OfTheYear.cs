// tests/Ecr.Api.Tests/TypedNumberAfterMoveTests.OfTheYear.cs
using System.Net;
using Ecr.Application.Ports;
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
/// A column that all months share had a copy in each month before the move. The move keeps the number of the first month. What was written into the copy
/// of a later month, and when, says nothing about it.
/// </summary>
public sealed partial class TypedNumberAfterMoveTests
{
    /// <param name="bound">The new version binds the cell (then only the mark holds it), or a mapping fills it.</param>
    /// <remarks>Mutation: take the last entry of all months of the year, in the rule of the load or in that of the mark - 12 instead of 7.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task A_number_typed_in_January_stays_when_the_source_wrote_into_a_later_month_after_it(bool bound)
    {
        const int January = 209901;
        const int May = 209905;
        var y = await _move.ArrangeYearAsync(targetMonths: 12).ConfigureAwait(true);
        int? entityId = null;
        try
        {
            var row = y.Row1ByPeriod[January];
            var shared = y.Doc.ColumnDefIds[1];
            var mapId = await _move.AddMappingAsync(y.TargetC2, rowKey: bound ? null : y.Row1Key).ConfigureAwait(true);
            await using (var db = y.Builder.CreateContext())
            {
                entityId = await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapId).Select(m => m.SourceEntityId).SingleAsync().ConfigureAwait(true);
                if (bound)
                {
                    db.CellSourceBindings.Add(CellSourceBinding.Create(
                        mapId, y.TargetTableDefId, y.TargetC2, y.Row1Key, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth,
                        allowManualOverride: true, y.UserId, DateTime.UtcNow));
                    await db.SaveChangesAsync().ConfigureAwait(true);
                }

                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                                ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                    VALUES ({DateTime.UtcNow.AddHours(-2)}, {January}, {y.Doc.DocumentId}, {row}, {y.Row1Key}, {shared}, NULL, N'7', {y.UserId}, {Person}, 0, 0);
                    INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                                ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                    VALUES ({DateTime.UtcNow.AddHours(-1)}, {May}, {y.Doc.DocumentId}, {y.Row1ByPeriod[May]}, {y.Row1Key}, {shared}, NULL, N'55', {y.UserId},
                            N'Integration', 0, 0);
                    """).ConfigureAwait(true);
            }

            using var app = _move.CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(true);
            using var moved = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(true);
            var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");
            await using (var db = y.Builder.CreateContext())
            {
                Assert.Equal(7m, await SingleNumberAsync(db, January, row, y.TargetC2).ConfigureAwait(true));
            }

            var task = await CollectedInAsync(y, entityId.Value, January).ConfigureAwait(true);
            await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(true);   // the cache of migration markers
            using (var scope = app.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>()
                    .ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(true);
            }

            await using var after = y.Builder.CreateContext();
            Assert.Equal(7m, await SingleNumberAsync(after, January, row, y.TargetC2).ConfigureAwait(true));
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
}
