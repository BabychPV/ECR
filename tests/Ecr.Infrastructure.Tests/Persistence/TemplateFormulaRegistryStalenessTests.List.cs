using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The document list and its counter over a full month map: they compose the query of the whole month.</summary>
/// <remarks>
/// Mutation proof: make the document the key of the hash join in <c>StaleFormulaRegistries.Branch</c> - the case of one document is red
/// (Msg 8622): the narrowed query makes the only key of the join a constant.
/// </remarks>
public sealed partial class TemplateFormulaRegistryStalenessTests
{
    /// <summary>A participant sees only the documents shared with him: the list is narrowed to their ids.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task List_narrowed_to_shared_documents_shows_the_mark(int shared)
    {
        var registry = await RegistryAsync();
        var ids = new List<long>();
        for (var i = 0; i < shared; i++)
        {
            var document = await MonthAsync(registry, MonthKind.Open);
            await ShareAsync(document);
            ids.Add(document.DocumentId);
        }

        Assert.Empty(await ListAsync(ids));
        await EditAsync(registry);

        Assert.Equal(ids, await ListAsync(ids));
    }

    /// <summary>A registry read in two tables of the document: one line in the list, one document in the counter, one name in the panel.</summary>
    [Fact]
    public async Task Registry_read_in_two_tables_counts_the_document_once()
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await ShareAsync(document);
        await AddTableAsync(document, registry);
        await EditAsync(registry);

        await using var db = _builder.CreateContext();
        var period = document.PeriodKey.Value;
        Assert.Single(await StaleResultsQuery.Documents(db, period).Where(r => r.DocumentId == document.DocumentId).ToListAsync());
        Assert.Single(await StaleResultsByIdsQuery.Documents(db, period, [document.DocumentId]).ToListAsync());
        Assert.Equal([document.DocumentId], await ListAsync([document.DocumentId]));
        var summary = await new DocumentListSummaryStore(db) { StaleMapMaxDocuments = 0 }.SummarizeAsync(
            document.ProjectId, period, [document.ProjectId], restrictions: null, currentUserId: null, CancellationToken.None);
        Assert.Equal(1, summary.StaleResultsCount);
        var panel = await new MethodologyStore(db).GetCalculationFreshnessAsync(document.DocumentId, period, null, CancellationToken.None);
        Assert.Equal([registry.Code], panel.ChangedRegistryCodes);
    }

    /// <summary>Documents out of date in the list of a participant without a grant for any project; the month map is over its limit.</summary>
    private async Task<IReadOnlyList<long>> ListAsync(IReadOnlyCollection<long> shared)
    {
        await using var db = _builder.CreateContext();
        var filter = new DocumentListFilter(
            null, null, ResultsStale: true, Participation: new DocumentParticipationFilter(1, DateTime.UtcNow, [], DocumentIds: shared));
        var page = await new DocumentStore(db) { StaleMapMaxDocuments = 0 }.ListAsync(
            null, new PeriodKeyFilter(202601), filter, new CursorRequest(Limit: 200), visibleProjectIds: [], CancellationToken.None);
        return [.. page.Items.Select(d => d.Id).Order()];
    }

    private async Task ShareAsync(TestDocument document)
    {
        await using var db = _builder.CreateContext();
        var assignment = new EditAssignment(
            document.DocumentId, EditAssignmentSlice.Create(document.SheetCode, tableCode: null, monthNumber: null, periodKey: null),
            isExclusive: false, delegatedByUserId: 1, handoffId: Guid.NewGuid(), createdByUserId: 1, utcNow: DateTime.UtcNow);
        assignment.AddRecipient(1, 1, DateTime.UtcNow);
        db.EditAssignments.Add(assignment);
        await db.SaveChangesAsync();
    }

    /// <summary>A second table of the document with a formula that reads the registry.</summary>
    private async Task AddTableAsync(TestDocument document, RegistryDef registry)
    {
        await using var db = _builder.CreateContext();
        var table = new TableDef(
            document.SheetDefId, EcrCode.Create($"T2{Guid.NewGuid().ToString("N")[..8]}"), Text("Second"), 2,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(table.Id, EcrCode.Create("Total"), Text("Total"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, $"REGCOUNT('{registry.Code}', TRUE)", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(document.PeriodKey, instance, document.DocumentId, table.Id, DateTime.UtcNow));
        await db.SaveChangesAsync();
    }
}
