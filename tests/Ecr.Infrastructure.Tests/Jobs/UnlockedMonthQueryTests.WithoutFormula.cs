// tests/Ecr.Infrastructure.Tests/Jobs/UnlockedMonthQueryTests.WithoutFormula.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <content>Point 61: a month of the whole project opened inside the project window.</content>
public sealed partial class UnlockedMonthQueryTests
{
    /// <summary>
    /// Every document that holds a number nothing gives is queued, and the number of commands is the same for one document and for forty. Where every computed
    /// column has something that fills it, no row and no cell is read.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task An_opened_month_asks_the_same_for_one_document_and_for_many()
    {
        var (one, commandsOfOne) = await OpenMonthAsync(documents: 1, computed: true);
        var (many, commandsOfMany) = await OpenMonthAsync(documents: 40, computed: true);
        var (none, ordinary) = await OpenMonthAsync(documents: 40, computed: false);

        Assert.Equal((1, 40, 0), (one, many, none));
        Assert.True(commandsOfOne.Count == commandsOfMany.Count, string.Join("\n--\n", commandsOfMany));
        Assert.DoesNotContain(ordinary, c => c.Contains("doc.CellValue", StringComparison.Ordinal) || c.Contains("doc.TableRow", StringComparison.Ordinal));
    }

    /// <summary>Documents with a calculated number in the first month, which is opened; how many months are queued and what was asked.</summary>
    /// <param name="documents">Number of documents.</param>
    /// <param name="computed">The column is a computed one without a formula; otherwise it is for typing.</param>
    private async Task<(int Queued, IReadOnlyList<string> Commands)> OpenMonthAsync(int documents, bool computed)
    {
        var chain = await BuildAsync();
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await AddMonthsAsync(db, chain);
            var ids = await AddDocumentsAsync(db, chain, documents);
            await AddInstancesAsync(db, ids.Select(id => (id, chain.TableDefId, false)));
            var first = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", documents, CancellationToken.None);
            await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE cfg.ColumnDef SET DataType = {(byte)(computed ? CellDataType.Calculated : CellDataType.Decimal)} WHERE Id = {chain.ColumnDefIds[1]};
                 UPDATE doc.Period SET [State] = {(byte)PeriodState.Open} WHERE ProjectId = {chain.ProjectId};
                 INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, ModifiedAt)
                 SELECT i.PeriodKey, {first} - 1 + ROW_NUMBER() OVER (ORDER BY i.Id), i.Id, N'R1', 1, 0, {Created}
                   FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
                  WHERE d.ProjectId = {chain.ProjectId} AND i.PeriodKey = {Months[0]} AND i.DocumentId <> {chain.DocumentId};
                 INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                 SELECT r.PeriodKey, r.Id, {chain.ColumnDefIds[1]}, {chain.TableDefId}, 42, 1, 0
                   FROM doc.TableRow AS r WHERE r.PeriodKey = {Months[0]} AND r.Id BETWEEN {first} AND {first + documents - 1};
                 """);
        }

        var capture = new Capture();
        await using var context = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options);
        var queued = new List<CalculationTarget>();
        var trigger = Substitute.For<ICalculationTrigger>();
        _ = trigger.FilterRecalculableAsync(Arg.Do<IReadOnlyCollection<CalculationTarget>>(queued.AddRange), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<CalculationTarget>>().ToList());
        var clock = Substitute.For<IClock>();
        _ = clock.UtcNow.Returns(Created);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var service = new UnlockedMonthRecalculation(
            context, trigger, Substitute.For<IBackgroundJobScheduler>(), Substitute.For<IRecalcOutbox>(), clock, logger: null,
            new MetadataCache(memory, context), new FormulaOverrideStore(context), new PeriodStore(context, clock));
        await using var transaction = await context.Database.BeginTransactionAsync();

        _ = await service.MarkAsync(new UnlockedMonths(chain.ProjectId, PeriodKeys: [Months[0]], InsideOpenWindow: true), CancellationToken.None);

        await transaction.RollbackAsync();
        Assert.All(queued, t => Assert.Equal(Months[0], t.PeriodKey.Value));
        return (queued.Count, [.. capture.Commands.Select(c => c.Text)]);
    }
}
