// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationDeletedDocumentTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// C-02a (P-1206-FULL-UI-PASS): перерахунок документа, видаленого, поки задача стояла в черзі, завершується штатно
/// («документ видалено», без прогону), а не <c>ECR-SYS-0500</c> з <c>FK_CR_Project</c> на <c>INSERT calc.CalculationRun</c>
/// (live: docs 119/123/127).
/// </summary>
/// <remarks>
/// Мутація (в описі коміту): прибрати обидві перевірки <c>DocumentExistsAsync</c> у <c>RecalculationJob.ExecuteAsync</c> —
/// обидва тести червоні (DbUpdateException, FK).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class RecalculationDeletedDocumentTests(SqlServerFixture sql)
{
    private const long NoSuchDocument = 9_000_000_000_001;

    [Fact]
    public async Task Payload_без_проєкту_для_видаленого_документа_завершується_без_прогону()
    {
        // Так ставить задачу `RecalculateDocumentHandler`: `new { DocumentId, PeriodKey }` — без `ProjectId` (стає 0).
        var (reports, runsBefore, runsAfter) = await RunAsync(projectIdOf: _ => 0);

        Assert.Equal(runsBefore, runsAfter);
        Assert.Contains(reports, r => r.Percent == 100 && r.Message is not null && r.Message.Contains(RecalculationJob.DocumentDeletedKey));
    }

    [Fact]
    public async Task Payload_з_наявним_проєктом_для_видаленого_документа_завершується_без_прогону()
    {
        var (reports, runsBefore, runsAfter) = await RunAsync(projectIdOf: document => document.ProjectId);

        Assert.Equal(runsBefore, runsAfter);
        Assert.Contains(reports, r => r.Percent == 100 && r.Message is not null && r.Message.Contains(RecalculationJob.DocumentDeletedKey));
    }

    private async Task<(List<(int Percent, string? Message)> Reports, int RunsBefore, int RunsAfter)> RunAsync(
        Func<TestDocument, int> projectIdOf)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await using var db = builder.CreateContext();
        var runsBefore = await db.CalculationRuns.CountAsync(r => r.ProjectId == document.ProjectId);

        var job = new RecalculationJob(db, Substitute.For<ICalculationRunner>(), RunHandler(), Formulas(), new TestClock(DateTime.UtcNow));
        var reports = new List<(int Percent, string? Message)>();
        var progress = Substitute.For<IJobProgress>();
        progress.ReportAsync(Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                reports.Add((call.ArgAt<int>(0), call.ArgAt<string?>(1)));
                return Task.CompletedTask;
            });

        await job.ExecuteAsync(
            new RecalculationRequest(projectIdOf(document), NoSuchDocument, document.PeriodKey.Value, TriggeredByUserId: null),
            progress,
            CancellationToken.None);

        var runsAfter = await db.CalculationRuns.CountAsync(r => r.ProjectId == document.ProjectId);

        return (reports, runsBefore, runsAfter);
    }

    private static Ecr.Application.Recalculation.RecalculationService Formulas()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new(
            Substitute.For<ICellStore>(),
            Substitute.For<IRowStore>(),
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            new TestClock(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Substitute.For<IUnitOfWork>(), Substitute.For<ISheetEditGate>());
    }

    private static RunCalculationHandler RunHandler()
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            Substitute.For<ICalculationResultStore>(),
            Substitute.For<IBackgroundJobScheduler>(),
            Substitute.For<IUnitOfWork>(),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            new TestClock(DateTime.UtcNow));
}
