// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedEntryUsageTests.States.cs
using Ecr.Application.Common;
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class ArchivedEntryUsageTests
{
    /// <summary>
    /// The checks before a deletion while the month is on its way: a move that failed left its copy, or a return was cut off in the middle.
    /// None may say "not used" while the use lies in either place, and none may name a document twice.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-8.14")]
    public async Task No_deletion_check_says_not_used_while_the_year_is_moved_or_given_back()
    {
        var used = await ArrangeAsync();
        await using (var db = sql.CreateContext())
        {
            // The check before a purge asks the archive only for a registry that a column of a template names.
            await db.ColumnDefs.Where(c => c.Id == used.Document.ColumnDefIds[1])
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.DataType, CellDataType.Lookup).SetProperty(c => c.LookupRegistryDefId, used.RegistryId));
        }

        var states = await new ArchivedYearStates(sql.ConnectionString, used.Document).AskInEachAsync(async () =>
        {
            var wrong = (await ChecksAsync(used)).Where(c => c.Found == 0 || (c.Exact && c.Found != 1)).Select(c => $"{c.Name} = {c.Found}");
            return string.Join(", ", wrong);
        });

        Assert.True(
            states.All(s => s.Answer.Length == 0),
            string.Join("\n", states.Where(s => s.Answer.Length > 0).Select(s => $"{s.State}: {s.Answer}")));
    }

    /// <summary>
    /// F308: "Where used" names a cell and a part once in every state, also where a return has written the live part under a new Id and the archive is not emptied.
    /// Where the two copies name different permits, each permit keeps its place.
    /// </summary>
    /// <remarks>Mutation: compare the parts by Id only, or leave out the permit - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task Where_used_names_a_place_once_while_the_year_is_moved_or_given_back()
    {
        var used = await ArrangeAsync();
        var differed = 0;

        var states = await new ArchivedYearStates(sql.ConnectionString, used.Document).AskInEachAsync(async () =>
        {
            var answer = $"cell {await PlacesAsync(used, used.InCell)}, part {await PlacesAsync(used, used.InPart)}";
            if (await NameLiveAsync(used, used.InHistory, used.InHistory) == 0)
            {
                return answer;
            }

            differed++;
            try
            {
                return $"{answer}; other permits: cell {await PlacesAsync(used, used.InCell)}, part {await PlacesAsync(used, used.InPart)}, "
                    + $"live {await PlacesAsync(used, used.InHistory)}";
            }
            finally
            {
                await NameLiveAsync(used, used.InCell, used.InPart);
            }
        });

        // Cells, then the history: the live permit has the segment of its row beside the part.
        const string Once = "cell (1, 0, 1, 0), part (0, 1, 0, 1)";
        const string Differ = Once + "; other permits: cell (1, 0, 1, 0), part (0, 1, 0, 1), live (1, 2, 1, 2)";
        Assert.True(
            states.All(s => s.Answer == Once || s.Answer == Differ), string.Join("\n", states.Select(s => $"{s.State}: {s.Answer}")));
        Assert.Equal(2, differed);
    }

    /// <summary>The numbers of cells and of entries of the history, then how many of each are listed.</summary>
    private async Task<(int Cells, int History, int ListedCells, int ListedHistory)> PlacesAsync(Used used, long permit)
    {
        await using var db = sql.CreateContext();
        var usage = (await new PermitStore(db).FindUsagesAsync(permit, [used.Document.ProjectId], null, 10, CancellationToken.None)).Usage;
        return (usage.LinkCount, usage.HistoryLinkCount, usage.Items.Count(i => i.Kind == PermitUsageKinds.Cell),
            usage.Items.Count(i => i.Kind == PermitUsageKinds.History));
    }

    /// <summary>The permits of the live cell and part, only where the archive has the part as well; the answer is the number of changed rows.</summary>
    private async Task<int> NameLiveAsync(Used used, long cell, long part)
    {
        await using var db = sql.CreateContext();
        return Math.Max(0, await db.Database.ExecuteSqlAsync($"""
            IF EXISTS (SELECT 1 FROM arc.CellPermitPart AS a JOIN doc.CellPermitPart AS p ON p.PeriodKey = a.PeriodKey AND p.DocumentId = a.DocumentId
                        WHERE a.PeriodKey = {Period} AND a.DocumentId = {used.Document.DocumentId})
            BEGIN
                UPDATE doc.CellValue SET ValueRegistryEntryId = {cell}
                 WHERE PeriodKey = {Period} AND TableRowId = {used.Document.RowIds[0]} AND ColumnDefId = {used.Document.ColumnDefIds[1]};
                UPDATE doc.CellPermitPart SET RegistryEntryId = {part} WHERE PeriodKey = {Period} AND DocumentId = {used.Document.DocumentId};
            END;
            """));
    }

    /// <summary>What each check finds; <c>Exact</c> are the numbers of documents, which a copy must not double.</summary>
    private async Task<List<(string Name, int Found, bool Exact)>> ChecksAsync(Used used)
    {
        await using var db = sql.CreateContext();
        var registries = new RegistryStore(db);
        var permits = new PermitStore(db);
        int[] projects = [used.Document.ProjectId];
        var none = CancellationToken.None;
        var checks = new List<(string, int, bool)>();
        foreach (var (name, id) in new[] { ("cell", used.InCell), ("history", used.InHistory), ("part", used.InPart), ("header", used.InHeader) })
        {
            var entry = await db.RegistryEntries.SingleAsync(e => e.Id == id);
            checks.Add(($"entry in the {name}", (await registries.CountReferencesAsync(id, none)).Total, false));
            checks.Add(($"permit in the {name}", (await registries.CountReferencesFromOutsideAsync([id], none)).Total, false));
            checks.Add(($"purge of the entry in the {name}", (await registries.FindHardReferencesAsync(entry, none)).Values.Sum(), false));
            checks.Add(($"documents of the entry in the {name}", (await registries.FindEntryDocumentsAsync(id, projects, 10, none)).Total, true));
            checks.Add(($"documents of the permit in the {name}", (await permits.CountUsedInDocumentsAsync([id], projects, none)).GetValueOrDefault(id), true));
        }

        var column = await new WhereUsedStore(db).FindColumnUsageAsync(used.Document.ColumnDefIds[1], 10, none);
        checks.Add(("column", column.Items.Count(i => i.Kind == UsageKinds.Data), true));
        var registry = await registries.FindDefinitionUsageAsync(used.RegistryId, 10, none);
        checks.Add(("registry", registry.Items.Count(i => i.Kind == UsageKinds.Data), true));
        return checks;
    }
}
