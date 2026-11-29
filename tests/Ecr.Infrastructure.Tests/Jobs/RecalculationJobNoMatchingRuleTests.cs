// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobNoMatchingRuleTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// L-4 (Land Demo): рядки без жодного правила видно в повідомленні задачі перерахунку —
/// ключ <c>jobs.recalcNoMatchingRule</c>, кількість і номери рядків (без значень комірок).
/// Задача при цьому завершується успішно: решта рядків порахована.
/// </summary>
/// <remarks>
/// Мутація: прибрати блок звіту про рядки без правила в <c>RecalculationJob.ExecuteAsync</c> —
/// червоний перший тест; прибрати умову «є рядки» — червоний другий.
/// </remarks>
[Collection("SqlServer")]
public sealed class RecalculationJobNoMatchingRuleTests(SqlServerFixture sql)
{
    private const int MethodologyId = 813;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task Рядки_без_правила_потрапляють_у_повідомлення_задачі_з_номерами()
    {
        var (builder, document) = await ArrangeAsync();
        var progress = new RecordingProgress();

        await RunAsync(builder, document, progress, [new UnmatchedRow(500, 2, "R001"), new UnmatchedRow(500, 3, "R002")]);

        var (_, message) = progress.Reports.Last(r => r.Message?.Contains("jobs.recalcNoMatchingRule", StringComparison.Ordinal) == true);
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope));
        Assert.Equal("jobs.recalcNoMatchingRule", envelope.Key);
        Assert.Equal("2", envelope.Params!["count"]);
        Assert.Equal("2, 3", envelope.Params["rows"]);
        // ✎ AC-5: такий підсумок — «Succeeded with issues» у «Моїх задачах», а не голе «Succeeded».
        Assert.Equal(JobCompletionWarning.SucceededWithIssues, JobCompletionWarning.EffectiveStateOf("Succeeded", message));

        // Діагностика не містить значень комірок і ключів рядків.
        Assert.DoesNotContain("R001", message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task Без_рядків_без_правила_повідомлення_немає()
    {
        var (builder, document) = await ArrangeAsync();
        var progress = new RecordingProgress();

        await RunAsync(builder, document, progress, []);

        Assert.DoesNotContain(
            progress.Reports,
            r => r.Message?.Contains("jobs.recalcNoMatchingRule", StringComparison.Ordinal) == true);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task L2_6_Рядки_відхилені_правилом_категорії_потрапляють_у_повідомлення_без_ключів()
    {
        var (builder, document) = await ArrangeAsync();
        var progress = new RecordingProgress();

        await RunAsync(
            builder, document, progress, [], [new RejectedRow(500, 2, "R001"), new RejectedRow(500, 3, "R002")]);

        var (_, message) = progress.Reports.Last(
            r => r.Message?.Contains("jobs.recalcCategoryRuleRejected", StringComparison.Ordinal) == true);
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope));
        Assert.Equal("2", envelope.Params!["count"]);
        Assert.Equal("2, 3", envelope.Params["rows"]);
        // ✎ AC-5: такий підсумок — «Succeeded with issues» у «Моїх задачах», а не голе «Succeeded».
        Assert.Equal(JobCompletionWarning.SucceededWithIssues, JobCompletionWarning.EffectiveStateOf("Succeeded", message));
        Assert.DoesNotContain("R001", message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            progress.Reports,
            r => r.Message?.Contains("jobs.recalcNoMatchingRule", StringComparison.Ordinal) == true);
    }

    /// <remarks>
    /// AN-180: рядок, закритий правилом, але без входів формул (проблема <c>MissingInputs</c>, AN-164), — і в повідомленні
    /// задачі: ключ <c>jobs.recalcMissingInputs</c>, кількість і номери, без ключів рядків. Мутація: прибрати блок звіту
    /// <c>missingInputRows</c> у <c>RecalculationJob.ExecuteAsync</c> — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task AN180_Рядки_без_входів_формул_потрапляють_у_повідомлення_без_ключів()
    {
        var (builder, document) = await ArrangeAsync();
        var progress = new RecordingProgress();

        await RunAsync(
            builder, document, progress, [], missingInputs: [new RejectedRow(500, 4, "R003"), new RejectedRow(500, 7, "R006")]);

        var (_, message) = progress.Reports.Last(
            r => r.Message?.Contains("jobs.recalcMissingInputs", StringComparison.Ordinal) == true);
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope));
        Assert.Equal("jobs.recalcMissingInputs", envelope.Key);
        Assert.Equal("2", envelope.Params!["count"]);
        Assert.Equal("4, 7", envelope.Params["rows"]);
        // ✎ AC-5: такий підсумок — «Succeeded with issues» у «Моїх задачах», а не голе «Succeeded».
        Assert.Equal(JobCompletionWarning.SucceededWithIssues, JobCompletionWarning.EffectiveStateOf("Succeeded", message));
        Assert.DoesNotContain("R003", message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            progress.Reports,
            r => r.Message?.Contains("jobs.recalcCategoryRuleRejected", StringComparison.Ordinal) == true);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task AN180_Без_рядків_без_входів_повідомлення_немає()
    {
        var (builder, document) = await ArrangeAsync();
        var progress = new RecordingProgress();

        await RunAsync(builder, document, progress, []);

        Assert.DoesNotContain(
            progress.Reports,
            r => r.Message?.Contains("jobs.recalcMissingInputs", StringComparison.Ordinal) == true);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task G14_Пропущені_неопубліковані_методології_потрапляють_у_повідомлення_а_задача_не_падає()
    {
        var (builder, document) = await ArrangeAsync();
        var progress = new RecordingProgress();

        await RunAsync(builder, document, progress, [], [], skippedUnpublished: [99, 7]);

        var (_, message) = progress.Reports.Last(
            r => r.Message?.Contains("jobs.recalcMethodologyUnpublished", StringComparison.Ordinal) == true);
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope));
        Assert.Equal("2", envelope.Params!["count"]);
        Assert.Equal("7, 99", envelope.Params["methodologies"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task G14_Без_пропущених_повідомлення_немає()
    {
        var (builder, document) = await ArrangeAsync();
        var progress = new RecordingProgress();

        await RunAsync(builder, document, progress, []);

        Assert.DoesNotContain(
            progress.Reports,
            r => r.Message?.Contains("jobs.recalcMethodologyUnpublished", StringComparison.Ordinal) == true);
    }

    private static async Task RunAsync(
        TestDocumentBuilder builder, TestDocument document, RecordingProgress progress, IReadOnlyList<UnmatchedRow> unmatched,
        IReadOnlyList<RejectedRow>? rejected = null, IReadOnlyList<int>? skippedUnpublished = null,
        IReadOnlyList<RejectedRow>? missingInputs = null)
    {
        var clock = new TestClock(new DateTime(2026, 9, 30, 8, 0, 0, DateTimeKind.Utc));
        await using var db = builder.CreateContext();
        var job = new RecalculationJob(
            db, new UnmatchedRunner(unmatched, rejected ?? [], skippedUnpublished ?? [], missingInputs ?? []),
            RunHandler(), FormulaService(), clock, jobs: null, budget: null);

        await job.ExecuteAsync(
            new RecalculationRequest(document.ProjectId, document.DocumentId, document.PeriodKey.Value, TriggeredByUserId: null),
            progress,
            CancellationToken.None);
    }

    private async Task<(TestDocumentBuilder Builder, TestDocument Document)> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await using var db = builder.CreateContext();
        db.CalculationBindings.Add(new CalculationBinding(
            document.TableDefId, document.ColumnDefIds[1], MethodologyId, "tons", "{}"));
        await db.SaveChangesAsync();

        return (builder, document);
    }

    private static RecalculationService FormulaService()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new(
            Substitute.For<ICellStore>(),
            rows,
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

    /// <summary>Оркестратор, що повертає профіль із заданими рядками без правила.</summary>
    private sealed class UnmatchedRunner(
        IReadOnlyList<UnmatchedRow> unmatched, IReadOnlyList<RejectedRow> rejected, IReadOnlyList<int> skippedUnpublished,
        IReadOnlyList<RejectedRow> missingInputs)
        : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            var profile = new ModuleProfile();
            profile.RecordUnmatched(unmatched);
            profile.RecordRejected(rejected);
            profile.RecordSkippedUnpublished(skippedUnpublished);
            profile.RecordMissingInputs(missingInputs);

            return Task.FromResult(profile);
        }
    }

    private sealed class RecordingProgress : IJobProgress
    {
        public List<(int Percent, string? Message)> Reports { get; } = [];

        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            Reports.Add((percent, message));
            return Task.CompletedTask;
        }
    }
}
