// tests/Ecr.Infrastructure.Tests/Jobs/UnlockedMonthQueryTests.RegistryMarkPrice.cs
using System.Globalization;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-registry-change-month-without-run, perf-registry-month-marks-scope: the job that stores the marks after a change of a registry -
/// what it reads and what it marks.
/// </summary>
public sealed partial class UnlockedMonthQueryTests
{
    /// <summary>Documents of a project whose template does not read the registry.</summary>
    private const int ForeignDocuments = 4500;

    /// <summary>
    /// The job reads the tables of the documents whose template reads the registry, whatever stands beside them: 4,500 documents of
    /// another template, which reads another registry, in the same four months add nothing. A second run writes nothing.
    /// </summary>
    /// <param name="documents">Documents that hold a calculated value of the formula that reads the registry.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(1000)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-registry-month-marks-scope")]
    public async Task The_job_of_a_registry_change_reads_only_documents_whose_template_reads_the_registry(int documents)
    {
        var chain = await BuildAsync();
        var foreign = await BuildAsync();
        RegistryDef registry;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await AddMonthsAsync(db, chain);
            await AddMonthsAsync(db, foreign);
            registry = await AddChangedRegistryAsync(db, chain);
            _ = await AddChangedRegistryAsync(db, foreign);
            await AddCalculatedAsync(db, chain, chain.TableDefId, await AddDocumentsAsync(db, chain, documents), Months[1]);
        }

        var (marked, alone) = await MarkAsync(registry.Id);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var others = await AddDocumentsAsync(db, foreign, ForeignDocuments);
            await AddInstancesAsync(db, others.Select(id => (id, foreign.TableDefId, false)));
        }

        var (again, beside) = await MarkAsync(registry.Id);

        Console.WriteLine($"REGISTRY MARKS {documents} documents: alone {alone}; beside {ForeignDocuments} others {beside}");
        Assert.Equal(documents, marked);
        Assert.Equal(0, again);
        Assert.True(beside.InstanceRows <= 4 * (documents + 1), $"alone {alone}; beside {beside}");

        // Another level of an index is one page more for each seek.
        Assert.True(beside.Pages - alone.Pages <= 10 * (documents + 10), $"alone {alone}; beside {beside}");
        Assert.True(beside.Statements <= Months.Length, $"alone {alone}; beside {beside}");
    }

    /// <summary>
    /// The marks are those of the rule asked for every month of every project: documents of the main template and of a named one, months
    /// with a run of the document or of the project, stored values that are typed, deleted or absent, tables and approvals before and after
    /// the change, and a second template that reads the registry too.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-registry-month-marks-scope")]
    public async Task The_job_of_a_registry_change_marks_what_the_plain_rule_names()
    {
        var first = await BuildAsync();
        var second = await BuildAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await AddMonthsAsync(db, first);
        await AddMonthsAsync(db, second);
        var registry = await AddChangedRegistryAsync(db, first);
        await AddFormulaAsync(db, second, registry.Id);

        // The project of the first template has one document of the second one.
        var named = new Document(first.ProjectId, $"UMN{Guid.NewGuid():N}"[..20], 1, Created, second.TemplateId);
        var main = new Document(first.ProjectId, $"UMM{Guid.NewGuid():N}"[..20], 1, Created, first.TemplateId);
        db.Documents.AddRange(named, main);
        await db.SaveChangesAsync();
        await AddCalculatedAsync(db, second, second.TableDefId, [named.Id], Months[1]);
        await AddCalculatedAsync(db, first, first.TableDefId, [main.Id], Months[1]);

        foreach (var chain in new[] { first, second })
        {
            var ids = await AddDocumentsAsync(db, chain, 9);
            await AddCalculatedAsync(db, chain, chain.TableDefId, [.. ids.Take(7)], Months[1]);
            await AddCalculatedAsync(db, chain, chain.TableDefId, [ids[0], ids[1]], Months[2]);
            await AddCalculatedAsync(db, chain, chain.TableDefId, [ids[7]], Months[1], calculated: false);
            await AddCalculatedAsync(db, chain, chain.TableDefId, [ids[8]], Months[1], created: Newer.AddMinutes(1));
            AddRun(db, chain.ProjectId, Months[1], ids[1], Older, "doc", current: true);
            AddRun(db, chain.ProjectId, Months[1], ids[2], Older, "doc", current: false);
            AddApproval(db, chain, ids[3], Newer.AddMinutes(-5));
            AddApproval(db, chain, ids[4], Newer.AddMinutes(5));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE tr SET IsDeleted = 1
                  FROM doc.TableRow AS tr
                  JOIN doc.TableInstance AS ti ON ti.PeriodKey = tr.PeriodKey AND ti.Id = tr.TableInstanceId
                 WHERE ti.DocumentId = {ids[5]}
                """);
        }

        AddRun(db, second.ProjectId, Months[2], null, Older, "doc", current: true);
        await db.SaveChangesAsync();

        var expected = await PlainMarksAsync(db, registry.Id);
        var (marked, _) = await MarkAsync(registry.Id);
        var stored = await db.Database
            .SqlQuery<Mark>(
                $"SELECT DocumentId, PeriodKey, TableInstanceId FROM aud.RowChange WHERE Origin = N'RegistryChanged' AND CorrelationId = {registry.Code}")
            .ToListAsync();

        Assert.Equal(expected.Count, marked);
        Assert.Equal(expected.OrderBy(m => m.TableInstanceId), stored.OrderBy(m => m.TableInstanceId));

        // In each project: the plain document, the one with a superseded run, the one approved before the change and one with nothing else,
        // and March where no run of the project stands; and the two documents that name their template.
        Assert.Equal((2 * 4) + 2 + 2, expected.Count);
        Assert.Contains(expected, m => m.DocumentId == named.Id);
        Assert.Contains(expected, m => m.DocumentId == main.Id);
    }

    private sealed record Mark(long DocumentId, int PeriodKey, long TableInstanceId);

    /// <summary>The rule as one statement over all documents and months: kept only here.</summary>
    private static async Task<List<Mark>> PlainMarksAsync(EcrDbContext db, int registryId)
        => await db.Database
            .SqlQuery<Mark>(
                $"""
                SELECT ti.DocumentId AS DocumentId, ti.PeriodKey AS PeriodKey, MIN(ti.Id) AS TableInstanceId
                  FROM cfg.RegistryDef AS rd
                  JOIN cfg.RegistryUse AS u ON u.RegistryDefId = rd.Id AND u.SourceKind = 0
                  JOIN cfg.FormulaDef AS f ON f.Id = u.SourceId AND f.IsDeleted = 0
                  JOIN doc.TableInstance AS ti ON ti.TableDefId = f.TableDefId
                  JOIN doc.Document AS d ON d.Id = ti.DocumentId
                  JOIN cfg.TableDef AS td ON td.Id = ti.TableDefId
                 WHERE rd.Id = {registryId}
                   AND ti.CreatedAt < rd.DataChangedAt
                   AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS r
                                    WHERE r.ProjectId = d.ProjectId AND r.PeriodKey = ti.PeriodKey AND r.Status = N'Current'
                                      AND (r.DocumentId IS NULL OR r.DocumentId = d.Id))
                   AND EXISTS (SELECT 1 FROM doc.TableRow AS tr
                                 JOIN doc.CellValue AS cv ON cv.PeriodKey = tr.PeriodKey AND cv.TableRowId = tr.Id
                                WHERE tr.PeriodKey = ti.PeriodKey AND tr.TableInstanceId = ti.Id AND tr.IsDeleted = 0
                                  AND cv.IsCalculated = 1 AND (f.ColumnDefId IS NULL OR cv.ColumnDefId = f.ColumnDefId))
                   AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS st
                                    WHERE st.DocumentId = d.Id AND st.SheetDefId = td.SheetDefId AND st.PeriodKey = ti.PeriodKey
                                      AND (st.SheetCopyId = ti.SheetCopyId OR (st.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                                      AND st.Status = 2 AND st.ApprovedAt >= rd.DataChangedAt)
                 GROUP BY ti.DocumentId, ti.PeriodKey
                """)
            .ToListAsync();

    /// <summary>What the whole job read of documents, and how many statements wrote.</summary>
    private sealed record JobCost(long InstanceRows, long Pages, int Statements);

    private async Task<(int Marked, JobCost Cost)> MarkAsync(int registryId)
    {
        var capture = new Capture();
        var clock = Substitute.For<IClock>();
        _ = clock.UtcNow.Returns(Newer.AddHours(1));
        int marked;
        await using (var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options))
        {
            marked = await RegistryMonthMarks.WriteAsync(db, clock, registryId, CancellationToken.None);
        }

        var steps = await StepsAsync(capture.Commands, hint: null);
        var ofDocuments = steps.Where(s => TableOf(s) is "[TableInstance]" or "[Document]" or "[Period]" or "[Project]").ToList();
        return (marked, new JobCost(
            Sum(ofDocuments.Where(s => TableOf(s) == "[TableInstance]"), "ActualRowsRead", "ActualRows"),
            Sum(ofDocuments, "ActualLogicalReads"),
            capture.Commands.Count(c => c.Text.Contains("INSERT aud.RowChange", StringComparison.Ordinal))));
    }

    /// <summary>A registry that changed at <see cref="Newer"/>, read by a formula of the first column of the template.</summary>
    private static async Task<RegistryDef> AddChangedRegistryAsync(EcrDbContext db, TestDocument chain)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(
            EcrCode.Create($"RMP{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "price" }), isTemporal: false);
        registry.MarkDataChanged(Newer);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        await AddFormulaAsync(db, chain, registry.Id);
        return registry;
    }

    private static async Task AddFormulaAsync(EcrDbContext db, TestDocument chain, int registryId)
    {
        var formula = new FormulaDef(chain.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(chain.ColumnDefIds[0]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registryId, fieldPath: null));
        await db.SaveChangesAsync();
    }

    /// <summary>A table with one row and one value in the month for each document.</summary>
    private async Task AddCalculatedAsync(
        EcrDbContext db, TestDocument chain, int table, IReadOnlyList<long> documents, int month, bool calculated = true, DateTime? created = null)
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", documents.Count, CancellationToken.None);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", documents.Count, CancellationToken.None);
        var period = new PeriodKey(month);
        foreach (var id in documents)
        {
            db.TableInstances.Add(new TableInstance(period, instance, id, table, created ?? Created));
            db.TableRows.Add(new TableRow(period, row, instance, RowKey.Create($"R{row.ToString(CultureInfo.InvariantCulture)}"), 1, Created));
            db.CellValues.Add(new CellValue(
                new CellAddress(period, row, chain.ColumnDefIds[0]), table, new CellValueData { ValueNumeric = 1, IsCalculated = calculated }));
            instance++;
            row++;
        }

        await db.SaveChangesAsync();
    }

    private static void AddApproval(EcrDbContext db, TestDocument chain, long document, DateTime at)
    {
        var state = new ApprovalState(document, chain.SheetDefId, Months[1]);
        state.Submit(1, Created);
        state.Approve(1, at);
        db.ApprovalStates.Add(state);
    }
}
