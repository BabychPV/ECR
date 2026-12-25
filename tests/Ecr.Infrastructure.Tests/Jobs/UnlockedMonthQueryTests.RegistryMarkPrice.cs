// tests/Ecr.Infrastructure.Tests/Jobs/UnlockedMonthQueryTests.RegistryMarkPrice.cs
using System.Globalization;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-registry-change-month-without-run: the price of the job that stores the marks after a change of a registry.</summary>
public sealed partial class UnlockedMonthQueryTests
{
    // More than two windows of document ids: without the seek each window reads the whole month again.
    private const int ForeignInstances = (2 * RegistryMonthMarks.DocumentIdWindow) + 500;

    /// <summary>
    /// The job writes one entry per marked document and month, and its statements for a month read the instances of that month once: the
    /// price does not grow with the number of marked documents (beside 4,500 documents whose tables read no registry, three windows of ids), and the number of
    /// statements depends on the months and the range of document ids, not on the marks. A second run writes nothing.
    /// </summary>
    /// <param name="documents">Documents that hold a calculated value of the formula that reads the registry.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task The_job_of_a_registry_change_reads_the_month_once_whatever_the_number_of_marked_documents(int documents)
    {
        var chain = await BuildAsync();
        var foreign = await BuildAsync();
        int registryId;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await AddMonthsAsync(db, chain);
            await AddMonthsAsync(db, foreign);
            var others = await AddDocumentsAsync(db, foreign, ForeignInstances);
            await AddInstancesAsync(db, others.Select(id => (id, foreign.TableDefId, false)));

            var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var registry = new RegistryDef(
                EcrCode.Create($"RMP{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "price" }), isTemporal: false);
            registry.MarkDataChanged(Newer);
            db.RegistryDefs.Add(registry);
            var formula = new FormulaDef(chain.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(chain.ColumnDefIds[0]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, fieldPath: null));
            await db.SaveChangesAsync();
            registryId = registry.Id;

            var own = await AddDocumentsAsync(db, chain, documents);
            var loader = new BulkCellLoader(sql.ConnectionString, 1000);
            var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", own.Count, CancellationToken.None);
            var row = await loader.ReserveIdsAsync("doc.TableRowSeq", own.Count, CancellationToken.None);
            var period = new PeriodKey(Months[1]);
            foreach (var id in own)
            {
                db.TableInstances.Add(new TableInstance(period, instance, id, chain.TableDefId, Created));
                db.TableRows.Add(new TableRow(period, row, instance, RowKey.Create($"R{row.ToString(CultureInfo.InvariantCulture)}"), 1, Created));
                db.CellValues.Add(new CellValue(
                    new CellAddress(period, row, chain.ColumnDefIds[0]), chain.TableDefId,
                    new CellValueData { ValueNumeric = 1, IsCalculated = true }));
                instance++;
                row++;
            }

            await db.SaveChangesAsync();
        }

        var capture = new Capture();
        var clock = Substitute.For<IClock>();
        _ = clock.UtcNow.Returns(Newer.AddHours(1));
        int marked;
        int again;
        long monthInstances;
        long windows;
        await using (var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options))
        {
            marked = await RegistryMonthMarks.WriteAsync(db, clock, registryId, CancellationToken.None);
            var first = await db.Documents.MinAsync(d => d.Id);
            var last = await db.Documents.MaxAsync(d => d.Id);
            windows = ((last - first) / RegistryMonthMarks.DocumentIdWindow) + 1;
            monthInstances = await db.TableInstances.LongCountAsync(i => i.PeriodKeyValue == Months[1]);
        }

        var ofMonth = capture.Commands
            .Where(c => c.Text.Contains("INSERT aud.RowChange", StringComparison.Ordinal))
            .Where(c => c.Parameters.Any(p => p.Value is int value && value == Months[1]))
            .ToList();
        var cost = await CostAsync(ofMonth, hint: null);

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            again = await RegistryMonthMarks.WriteAsync(db, clock, registryId, CancellationToken.None);
        }

        Console.WriteLine(
            $"REGISTRY MARKS {documents} documents: {ofMonth.Count} statements for the month, {monthInstances} instances of the month, {cost}");
        Assert.Equal(documents, marked);
        Assert.Equal(0, again);
        Assert.True(windows >= 3, $"windows of document ids: {windows}");
        Assert.Equal(windows, ofMonth.Count);
        Assert.True(cost.InstanceRows <= (2 * monthInstances) + (10 * documents), cost.ToString());
        Assert.True(cost.Most <= (3 * monthInstances) + (10 * documents), cost.ToString());
    }
}
