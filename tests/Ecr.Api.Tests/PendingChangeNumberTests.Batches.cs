using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>One job writes many documents, in batches, and asks for their recalculation after each batch.</summary>
public sealed partial class PendingChangeNumberTests
{
    /// <summary>
    /// The queue refuses the recalculation of one of the batches. Its document is held although its formulas are calculated already, and it is
    /// recalculated by the dispatcher; the documents of the batches before and after it are not held and have the new number.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Batch_whose_recalculation_is_not_queued_is_held_and_no_other_one_is_lost(int refusedBatch)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 2, monthColumns: 12);
        await using var db = Context();
        var target = doc.MonthColumnDefIds[0];
        var (row, column) = await FirstCellAsync(db, doc, target);
        TestDocument[] documents = [doc, await SameTableAsync(db, doc, target), await SameTableAsync(db, doc, target)];
        var entity = await SourceEntityAsync(db);
        var map = EntityFieldMap.ToColumn(entity.Id, "Flow", target);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync();
        db.CellSourceBindings.Add(CellSourceBinding.Create(
            map.Id, doc.TableDefId, target, row, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth, allowManualOverride: true,
            await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(), Before));
        await db.SaveChangesAsync();
        await PointsAsync(db, entity.Id, "Flow", JanuaryFrom, Enumerable.Repeat(1m, 24 * 31));
        var w = await FinishAsync(doc, Middle.Methodology, t => $"{t}.[{row}].[{column}]", $"row.{column}", 5m);
        World[] worlds = [.. documents.Select(d => w with { Doc = d })];
        using (var before = WorkingHost(Middle.Methodology))
        using (before.CreateClient())
        {
            foreach (var other in worlds.Skip(1))
            {
                await RecalculateAsync(before, other);
            }

            await SettledAsync(db);
        }

        foreach (var world in worlds)
        {
            Assert.Equal(5m, await NumberAsync(db, world));
            await SubmitAsync(world);
        }

        RefusesOneBatch trigger;
        using (var changing = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
        {
            await using var scope = changing.Services.CreateAsyncScope();
            trigger = new RefusesOneBatch(scope.ServiceProvider.GetRequiredService<ICalculationTrigger>(), refusedBatch);
            var job = ActivatorUtilities.CreateInstance<MaterializeCollectedDataJob>(scope.ServiceProvider, trigger);
            job.WriteBatchSize = 1;
            var failure = await Record.ExceptionAsync(
                () => job.ExecuteAsync(January31(entity.Id, doc), Substitute.For<IJobProgress>(), CancellationToken.None));
            Assert.True(failure is InvalidOperationException { Message: RefusesOneBatch.Refusal }, failure?.ToString() ?? "the job says that all is well");
        }

        Assert.Equal(3, trigger.Batches.Count);
        Assert.All(trigger.Batches, b => Assert.Single(b));
        var held = Assert.Single(worlds, x => x.Doc.DocumentId == trigger.Batches[refusedBatch].Single().DocumentId);
        var others = worlds.Where(x => x != held).ToList();
        Assert.Equal(1, await db.RecalcOutbox.CountAsync(i => i.DispatchedAt == null));

        // Everything that was queued runs, the formulas of all three documents too; the dispatcher does not come yet.
        await db.RecalcOutbox.Where(i => i.DispatchedAt == null)
            .ExecuteUpdateAsync(i => i.SetProperty(x => x.AvailableAt, DateTime.UtcNow.AddHours(1)));
        // The documents are above the row limit under which the job of the formulas asks for the methodology by itself.
        using var app = WorkingHost(Middle.MethodologyOfHeavyDocument);
        using var approver = await SignInAsync(app, w.UserName);
        await SettledAsync(db);
        Assert.Equal(744m, await CellAsync(db, new Cell(doc.SheetDefId, target, held.Doc.RowIds[0])));
        Assert.Equal(5m, await NumberAsync(db, held));
        foreach (var other in others)
        {
            Assert.Equal(744m, await NumberAsync(db, other));
            using var response = await ApproveAsync(approver, other);
            Assert.True(response.StatusCode == HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        }

        using (var early = await ApproveAsync(approver, held))
        {
            var text = await early.Content.ReadAsStringAsync();
            output.WriteLine(text);
            Assert.True(early.StatusCode == HttpStatusCode.UnprocessableEntity, $"{early.StatusCode} {text}");
        }

        await DispatchAsync(app, db);
        await SettledAsync(db);
        Assert.Equal(744m, await NumberAsync(db, held));
        using var late = await ApproveAsync(approver, held);
        Assert.True(late.StatusCode == HttpStatusCode.NoContent, await late.Content.ReadAsStringAsync());
    }

    /// <summary>Another document of the project with the same table and rows; its first cell holds 5 too.</summary>
    private async Task<TestDocument> SameTableAsync(EcrDbContext db, TestDocument like, int columnId)
    {
        var document = new Document(like.ProjectId, $"B{Guid.NewGuid():N}"[..20], 1, Before);
        db.Documents.Add(document);
        var rows = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == PeriodKeyValue && r.TableInstanceId == like.TableInstanceId)
            .OrderBy(r => r.Ordinal).ToListAsync();
        await db.SaveChangesAsync();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var first = await loader.ReserveIdsAsync("doc.TableRowSeq", rows.Count, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(January, instance, document.Id, like.TableDefId, Before));
        db.DocumentSheets.Add(new DocumentSheet(document.Id, like.SheetDefId));
        db.TableRows.AddRange(rows.Select((r, i) => new TableRow(
            January, first + i, instance, RowKey.Create(r.RowKeyValue), r.Ordinal, Before, r.RowDefId)));
        await db.SaveChangesAsync();
        db.CellValues.Add(new CellValue(new CellAddress(January, first, columnId), like.TableDefId, new CellValueData { ValueNumeric = 5m }));
        await db.SaveChangesAsync();
        return like with
        {
            DocumentId = document.Id,
            TableInstanceId = instance,
            RowIds = [.. rows.Select((_, i) => first + i)],
        };
    }

    /// <summary>The product's trigger, whose call number <paramref name="refused"/> (from 0) for many documents does not reach the queue.</summary>
    private sealed class RefusesOneBatch(ICalculationTrigger product, int refused) : ICalculationTrigger
    {
        public const string Refusal = "injected: the queue does not answer";

        public List<IReadOnlyCollection<CalculationTarget>> Batches { get; } = [];

        public Task<string?> RequestAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
            => product.RequestAsync(documentId, periodKey, ct);

        public Task<IReadOnlyList<CalculationTarget>> FilterRecalculableAsync(IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct)
            => product.FilterRecalculableAsync(targets, ct);

        public Task<IReadOnlyDictionary<CalculationTarget, string>> RequestManyAsync(
            IReadOnlyCollection<CalculationTarget> targets, CascadeOrigins origins, CancellationToken ct)
        {
            Batches.Add(targets);
            return Batches.Count - 1 == refused
                ? throw new InvalidOperationException(Refusal)
                : product.RequestManyAsync(targets, origins, ct);
        }
    }
}
