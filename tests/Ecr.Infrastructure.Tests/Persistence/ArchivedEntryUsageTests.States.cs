// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedEntryUsageTests.States.cs
using Ecr.Application.Common;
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
