// tests/Ecr.Infrastructure.Tests/Persistence/PermitUsageAfterMoveTests.Archive.cs
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The month before the move goes to the archive with the ids of the old version, the permit history stays with those of the new one:
/// the archived month is found by the same codes as a live one.
/// </summary>
public sealed partial class PermitUsageAfterMoveTests
{
    private const int ArchivedJune = 202706;
    private const int LiveJuly = 202707;

    /// <summary>One transfer for all questions, as in <see cref="ArchivedEntryUsageTests"/>.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_archived_month_on_the_old_version_answers_as_it_did_live(bool renamed)
    {
        var permits = await PermitsAsync(6);
        var world = await MoveAsync([], first: ArchivedJune, last: LiveJuly);
        if (renamed)
        {
            await RenameAsync(world, Renamed.Column);
        }

        var project = world.Old.ProjectId;
        int addedColumn;
        await using (var arrange = world.Builder.CreateContext())
        {
            var added = new ColumnDef(world.NewTableId, EcrCode.Create("ADDED"), Text("Added"), 90, CellDataType.Decimal);
            arrange.ColumnDefs.Add(added);
            arrange.CellPermitParts.AddRange(
                JunePart(world, world.Old.TableDefId, world.Old.ColumnDefIds[1], permits.Ids[2]),
                JunePart(world, world.NewTableId, world.NewColumns[1], permits.Ids[3]));
            await arrange.SaveChangesAsync();
            addedColumn = added.Id;
        }

        // The last pair is on a column that June does not have: it is no use there, archived or not.
        await AddSegmentsAsync(world, world.NewColumns[1], null, (new(2027, 6, 10), permits.Ids[0]), (new(2027, 7, 1), permits.Ids[1]));
        await AddSegmentsAsync(world, addedColumn, null, 1, (new(2027, 6, 10), permits.Ids[4]), (new(2027, 7, 1), permits.Ids[5]));

        string[] expected = ["202706: 1", "202707: 1", "202706: 1", "202706: 1", ": 0", "202707: 1"];
        Assert.Equal(expected, await MonthsAsync(world, permits.Ids));
        var before = await AnswersAsync(world, permits);

        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {ArchivedJune});
            EXEC arc.usp_ArchiveYear @ProjectId = {project}, @PartOfYear = 1, @FromPeriodKey = {ArchivedJune}, @ToPeriodKey = {ArchivedJune};
            """);
        try
        {
            Assert.Equal(
                [LiveJuly], await db.TableInstances.Where(i => i.DocumentId == world.Old.DocumentId).Select(i => i.PeriodKeyValue).ToListAsync());
            Assert.Equal(expected, await MonthsAsync(world, permits.Ids));
            Assert.Equal(before, await AnswersAsync(world, permits));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync(
                $"EXEC arc.usp_RestoreYear @ProjectId = {project}, @PartOfYear = 1, @FromPeriodKey = {ArchivedJune}, @ToPeriodKey = {ArchivedJune};");
        }
    }

    /// <summary>For each permit the months of the list and the number of the documents.</summary>
    private static async Task<List<string>> MonthsAsync(MovedDocument world, IReadOnlyList<long> permits)
    {
        await using var db = world.Builder.CreateContext();
        var found = new List<string>();
        var places = await new PermitStore(db).FindPlacesAsync(permits, [world.Old.ProjectId], CancellationToken.None);
        foreach (var permit in permits)
        {
            var page = await new PermitStore(db).FindUsagesAsync(permit, [world.Old.ProjectId], null, 10, CancellationToken.None);

            // The places of many permits have the months of the page of one, and the columns the page asks the limits for.
            var own = places.Places.Where(p => p.OwnerId == permit).ToList();
            Assert.Equal(page.ItemPeriods.SelectMany(p => p ?? []).Distinct().Order(), own.Select(p => p.PeriodKey).OfType<int>().Distinct().Order());
            Assert.Equal(page.ItemColumns.OfType<int>().Distinct().Order(), own.Select(p => p.ColumnDefId).OfType<int>().Distinct().Order());
            Assert.Equal(page.Usage.DocumentCount, own.Select(p => p.DocumentId).Distinct().Count());
            Assert.Subset(places.MonthColumns.ToHashSet(), page.MonthColumns.ToHashSet());
            found.Add($"{string.Join(",", page.ItemPeriods.SelectMany(p => p ?? []).Order())}: {page.Usage.DocumentCount}");
        }

        return found;
    }

    /// <summary>The other questions about the same permits: a month, the number of the documents of a permit, of its type, of an entry.</summary>
    private static async Task<List<string>> AnswersAsync(MovedDocument world, (int RegistryId, List<long> Ids) permits)
    {
        int[] projects = [world.Old.ProjectId];
        await using var db = world.Builder.CreateContext();
        var store = new PermitStore(db);
        var registries = new RegistryStore(db);
        var counts = await store.CountUsedInDocumentsAsync(permits.Ids, projects, CancellationToken.None);
        var types = await store.CountTypeUsedInDocumentsAsync([permits.RegistryId], projects, CancellationToken.None);
        var ofType = await store.FindTypePlacesAsync([permits.RegistryId], projects, CancellationToken.None);
        Assert.Equal(types.GetValueOrDefault(permits.RegistryId), ofType.Places.Select(p => p.DocumentId).Distinct().Count());
        var places = ofType.Places.OrderBy(p => p.PeriodKey).ThenBy(p => p.ColumnDefId).Select(p => $"{p.DocumentId} {p.PeriodKey} {p.ColumnDefId}");
        var answers = new List<string> { $"type {types.GetValueOrDefault(permits.RegistryId)}: {string.Join(", ", places)}" };
        foreach (var permit in permits.Ids)
        {
            foreach (var month in new[] { ArchivedJune, LiveJuly })
            {
                var page = await store.FindUsagesAsync(permit, projects, month, 10, CancellationToken.None);
                Assert.Null(page.AllPlaces);
                await AssertPlacesOfCutListAsync(store, permit, projects, month);
                answers.Add($"{permit} {month} {JsonSerializer.Serialize(page)}");
            }

            await AssertPlacesOfCutListAsync(store, permit, projects, null);
            var documents = await registries.FindEntryDocumentsAsync(permit, projects, 10, CancellationToken.None);
            answers.Add($"{permit} documents {counts.GetValueOrDefault(permit)}, of the entry {documents.Total}");
        }

        return answers;
    }

    /// <summary>The places that come with a cut list are as many, and in as many documents, as the list says, live and archived.</summary>
    private static async Task AssertPlacesOfCutListAsync(PermitStore store, long permit, int[] projects, int? month)
    {
        var cut = await store.FindUsagesAsync(permit, projects, month, 1, CancellationToken.None, withPlaces: true);
        Assert.Equal(cut.Usage.Truncated, cut.AllPlaces is not null);
        if (cut.AllPlaces is { } all)
        {
            Assert.All(all.Places, p => Assert.True(p.PeriodKey is null || month is null || p.PeriodKey == month));
            Assert.Equal(
                (cut.Usage.DocumentCount, cut.Usage.HistoryDocumentCount),
                (all.Places.Select(p => p.DocumentId).Distinct().Count(), all.Places.Where(p => p.IsHistory).Select(p => p.DocumentId).Distinct().Count()));
            Assert.Equal(
                (cut.Usage.LinkCount, cut.Usage.HistoryLinkCount),
                (all.Places.Where(p => !p.IsHistory).Sum(p => p.Uses),
                    all.Places.Where(p => p.IsHistory && p.SegmentId is null).Sum(p => p.Uses)
                    + all.Places.Select(p => p.SegmentId).OfType<int>().Distinct().Count()));
        }
    }

    private static CellPermitPart JunePart(MovedDocument world, int tableId, int columnId, long permitId)
        => new(ArchivedJune, world.Old.DocumentId, tableId, null, world.RowKeys[0], columnId, 1, permitId, new(2027, 6, 1), new(2027, 6, 12), 3m);
}
