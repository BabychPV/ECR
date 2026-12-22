using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-stale-on-row-delete: inserting, deleting or restoring a row (<c>aud.RowChange</c>) makes the current results of that
/// document x period stale until the next successful recalculation - in every staleness query (flat period form, set form,
/// author maps, year layout, cached list map).
/// </summary>
/// <remarks>
/// Mutation proofs (local, not committed): drop the <c>aud.RowChange</c> journal from <c>StaleInputChanges</c> - every test
/// here is red; drop the dirty mark in <c>RowChangeAudit.WriteRowChangesAsync</c> - the cached list test is red.
/// </remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    /// <summary>AC-1/AC-U: a monthly and a yearly template; insert, delete and restore of a row.</summary>
    /// <param name="layout">Template layout: monthly copies or one year document with month columns.</param>
    /// <param name="action">What happened to the row.</param>
    [Theory]
    [InlineData(TemplateLayout.PerMonthCopies, RowChangeAction.Deleted)]
    [InlineData(TemplateLayout.PerMonthCopies, RowChangeAction.Added)]
    [InlineData(TemplateLayout.PerMonthCopies, RowChangeAction.Restored)]
    [InlineData(TemplateLayout.YearWithMonthColumns, RowChangeAction.Deleted)]
    [InlineData(TemplateLayout.YearWithMonthColumns, RowChangeAction.Added)]
    [InlineData(TemplateLayout.YearWithMonthColumns, RowChangeAction.Restored)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Row_change_makes_results_stale_until_the_next_recalculation(TemplateLayout layout, RowChangeAction action)
    {
        var (db, chain) = await YearChainAsync(layout);
        await using var _ = db;
        try
        {
            // The card of a year document is viewed at the anchor; a monthly copy - at its own month.
            var view = layout == TemplateLayout.YearWithMonthColumns ? YearAnchor : YearMonth;
            var version = await VersionAsync(db);
            await MonthRunAsync(db, chain, version, YearMonth, Now);
            Assert.False((await CardAsync(db, chain, view)).ResultsStale);

            // A row written by the recalculation itself is not an input change (same rule as cells).
            await RowChangeAsync(db, chain, YearMonth, action, Now.AddMinutes(30), origin: CellChangeOrigins.Recalculation);
            Assert.False((await CardAsync(db, chain, view)).ResultsStale);

            var changedAt = Now.AddHours(1);
            await RowChangeAsync(db, chain, YearMonth, action, changedAt);

            var card = await CardAsync(db, chain, view);
            Assert.True(card.ResultsStale);
            Assert.True(Math.Abs((card.ResultsStaleSince!.Value - changedAt).TotalSeconds) < 1, $"{card.ResultsStaleSince:O}");

            // Every form of the predicate agrees: flat period form (list filter, counters), set form (card, map healing),
            // period form (full map) and both author maps.
            long[] ids = [chain.DocumentId];
            Assert.Contains(chain.DocumentId, await StaleResultsQuery.Documents(db, YearMonth).Select(r => r.DocumentId).ToListAsync());
            Assert.Contains(chain.DocumentId, await StaleResultsQuery.Documents(db, YearMonth, Me).Select(r => r.DocumentId).ToListAsync());
            Assert.Contains(chain.DocumentId, await StaleResultsByIdsQuery.PeriodDocuments(db, YearMonth).Select(r => r.DocumentId).ToListAsync());
            Assert.Contains(
                (Me, chain.DocumentId),
                (await StaleResultsQuery.AuthorDocuments(db, YearMonth).ToListAsync()).Select(r => (r.UserId, r.DocumentId)));
            Assert.Contains(
                (Me, chain.DocumentId),
                (await StaleResultsByIdsQuery.AuthorDocuments(db, YearMonth, ids).ToListAsync()).Select(r => (r.UserId, r.DocumentId)));

            // The submit/approval gate and the results panel read the same rule (whole document and the sheet's tables).
            var methodologies = new MethodologyStore(db);
            Assert.True((await methodologies.GetCalculationFreshnessAsync(chain.DocumentId, YearMonth, null, CancellationToken.None)).IsStale);
            Assert.True((await methodologies.GetCalculationFreshnessAsync(
                chain.DocumentId, YearMonth, [chain.TableDefId], CancellationToken.None)).IsStale);
            Assert.True((await methodologies.GetCalculationFreshnessManyAsync(
                chain.DocumentId, [YearMonth], [chain.TableDefId], CancellationToken.None))[YearMonth].IsStale);

            // The next successful recalculation (started after the change) makes the results current again.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {chain.ProjectId} AND PeriodKey = {YearMonth} AND Status = N'Current';");
            await MonthRunAsync(db, chain, version, YearMonth, Now.AddHours(2));

            var fresh = await CardAsync(db, chain, view);
            Assert.False(fresh.ResultsStale);
            Assert.Null(fresh.ResultsStaleSince);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>
    /// AC-1 on the cached list: a committed row change is visible to the next list request at once (dirty mark), not only
    /// after the map TTL - the same promise as a cell PATCH.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Row_change_is_visible_to_the_cached_list_right_after_commit()
    {
        var r = await RigAsync();
        using var _ = r.Cache;
        await using var db = EpochContext(r.Epoch);
        var store = CachedStore(r, db);

        Assert.False(await FlagAsync(store, r, r.Fresh));

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await new RowChangeAudit(db).WriteRowChangesAsync(
                [Record(r.Chain, r.Fresh, r.Period, RowChangeAction.Deleted, Now.AddHours(1), Me, CellChangeOrigins.UserEdit)],
                CancellationToken.None);
            await transaction.CommitAsync();
        }

        Assert.True(await FlagAsync(store, r, r.Fresh));
        Assert.Contains(r.Fresh, await StaleOnPageAsync(store, r));
    }

    /// <summary>Row journal entry through the product writer (<see cref="RowChangeAudit"/>).</summary>
    private static Task RowChangeAsync(
        EcrDbContext db, TestDocument chain, int periodKey, RowChangeAction action, DateTime changedAt,
        string origin = CellChangeOrigins.UserEdit)
        => new RowChangeAudit(db).WriteRowChangesAsync(
            [Record(chain, chain.DocumentId, periodKey, action, changedAt, Me, origin)], CancellationToken.None);

    private static RowChangeRecord Record(
        TestDocument chain, long documentId, int periodKey, RowChangeAction action, DateTime changedAt, int user, string origin)
        => new(
            changedAt, documentId, periodKey, chain.TableInstanceId, chain.TableDefId, chain.RowIds[0], "R1", action, user, origin,
            CorrelationId: null);
}
