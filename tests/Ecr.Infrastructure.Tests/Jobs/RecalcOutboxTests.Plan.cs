using System.Xml.Linq;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The access path of the statement every node sends every few seconds.</summary>
public sealed partial class RecalcOutboxTests
{
    /// <summary>
    /// The due intents come from the index of the pending rows alone: a column missing there makes SQL Server read the table, so an
    /// idle cycle costs as much as the kept history.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Due_intents_are_read_from_the_index_of_pending_rows_only()
    {
        await ClearAsync();
        await using var db = Context();
        _ = await Outbox(db, new TestClock(Start), enlist: false, new CountingHandler()).DispatchOnceAsync(CancellationToken.None);

        var raw = await PlanCache.LatestPlanAsync(sql.ConnectionString, "/* ecr:recalcoutbox-due */");
        Assert.False(raw is null, "The plan of the statement is not in the cache.");

        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var access = XDocument.Parse(raw).Descendants(ns + "RelOp")
            .SelectMany(op => op.Elements(ns + "IndexScan").Elements(ns + "Object")
                .Where(o => (string?)o.Attribute("Table") == "[RecalcOutbox]")
                .Select(o => $"{(string?)op.Attribute("PhysicalOp")} {(string?)o.Attribute("Index")}"))
            .ToList();

        Assert.Equal(["Index Seek [IX_RecalcOutbox_Pending]"], access);
    }
}
