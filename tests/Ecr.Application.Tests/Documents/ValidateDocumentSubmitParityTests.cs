// tests/Ecr.Application.Tests/Documents/ValidateDocumentSubmitParityTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Validation;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ validate-submit-parity (P-1201-VALIDATE-ISSUES, AC-3; картка <c>integ-validate-submit-parity</c>): «Перевірити» повідомляє те,
/// на чому зупинить «Подати» — місяць джерела не затверджено, каскад іде, осиротілі рядки, застарілі результати методологій, —
/// ТІЄЮ САМОЮ перевіркою, що й <c>SubmitSheetHandler</c> (<c>SubmitBlockChecks</c>, <c>*.FindAsync</c>), а не другою копією умов.
/// </summary>
public sealed class ValidateDocumentSubmitParityTests
{
    private const long DocumentId = 700;
    private const int Period = 202601;
    private const int TemplateVersionId = 2;

    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly IValidationResultStore _results = Substitute.For<IValidationResultStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly ISourceMonthApprovalGate _sourceGate = Substitute.For<ISourceMonthApprovalGate>();
    private readonly ISourceCascadePendingGate _cascadeGate = Substitute.For<ISourceCascadePendingGate>();
    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly TemplateVersionSnapshot _snapshot;
    private readonly AccessProfile _profile;
    private ValidationSummary? _saved;

    public ValidateDocumentSubmitParityTests()
    {
        var sheet = new SheetDef(2, EcrCode.Create("Water"), Text("Water"), 1);
        var table = new TableDef(3, EcrCode.Create("T3"), Text("T3"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        SetId(table, 3);
        sheet.AddTable(table);
        _snapshot = new TemplateVersionSnapshot(TemplateVersionId, 0, [sheet],
            new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>());
        _metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(_snapshot);

        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new List<TableInstanceRef> { new(500, DocumentId, 3, TemplateVersionId, Period) });
        _rows.GetOrphanedRowIdsAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<long>>([]));
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>());

        _user.UserId.Returns(9);
        _profile = new AccessBuilder { UserId = 9 }.Permission("Document.View").Build();
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(_profile);
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), 11, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());   // the source
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(
                new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
                AccessBuilder.ProjectId, _snapshot));
        _results.SaveAsync(Arg.Do<ValidationSummary>(s => _saved = s), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ExpressionValue>());
        _headers = headers;
    }

    private readonly IDocumentHeaderStore _headers;

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T e, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(e, id);

    private ValidateDocumentHandler Handler() => new(
        _cells, _rows, _metadata, _results, new ValidationEngine(Substitute.For<IFormulaEngine>()),
        _headers, Substitute.For<IClock>(), Substitute.For<IUnitOfWork>(), _access, _user,
        Substitute.For<IRegistryStore>(), Substitute.For<ITemplateVersionStore>(),
        methodologies: _methodologies, sourceMonthGate: _sourceGate, cascadeGate: _cascadeGate);

    private async Task<IReadOnlyList<ValidationMessage>> RunAsync()
        => await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

    /// <summary>Мутація: прибрати <c>AddSubmitBlocksAsync</c> у <c>ValidateDocumentHandler</c> — тест червоніє.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Місяць_джерела_не_затверджено_Перевірити_каже_те_саме_що_відмова_подання()
    {
        _sourceGate.FindUnapprovedSourceMonthAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new UnapprovedSourceMonth(11, 202601, "P-HSE", "HSE400"));

        var result = await RunAsync();

        var message = Assert.Single(result);
        Assert.Equal(SourceMonthApprovalCheck.MessageKey, message.MessageKey);
        Assert.Equal(ValidationSeverity.Error, message.Severity);
        Assert.Equal("11", message.Params!["sourceDocumentId"]);

        // This gate lasts until a person approves the source month (often weeks), so it is counted: the list must not show 0 while
        // Issues shows one error and submit refuses. Only the short-lived gates (a recalculation or a cascade is running) stay out.
        Assert.Equal(1, _saved!.ErrorCount);
        Assert.Contains(SourceMonthApprovalCheck.MessageKey, _saved.MessagesJson, StringComparison.Ordinal);

        // Та сама відмова, що кидає «Подати» (одна перевірка, не копія).
        var refusal = await SourceMonthApprovalCheck.FindAsync(
            _sourceGate, DocumentId, Period, "Подання", CancellationToken.None, (_, _) => Task.FromResult(true));
        Assert.Equal(refusal!.Message, message.Message);
        Assert.Equal(refusal.ErrorCode, message.RuleCode);
    }

    /// <summary>The second long-lived gate (the project has no source document) is counted too.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task У_проєкті_немає_документа_джерела_ворота_рахуються_у_збереженій_кількості()
    {
        _sourceGate.FindUnapprovedSourceMonthAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new UnapprovedSourceMonth(0, 202601, "P-HSE", "HSE400", SourceProjectMissing: true));

        Assert.Equal(SourceMonthApprovalCheck.ProjectMissingMessageKey, Assert.Single(await RunAsync()).MessageKey);
        Assert.Equal(1, _saved!.ErrorCount);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Каскад_іде_Перевірити_показує_відмову_подання()
    {
        _cascadeGate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(CascadePendingReason.OwnRecalculation);

        var message = Assert.Single(await RunAsync());

        Assert.Equal(SourceCascadePendingCheck.OwnRecalculationMessageKey, message.MessageKey);
        Assert.Equal(ValidationSeverity.Error, message.Severity);
        Assert.False(HiddenValidationIssues.IsPlaceholder(message));
        Assert.Equal(0, _saved!.ErrorCount);
    }

    /// <summary>
    /// The recalculation is stored but not queued: a refusal while it may hold the month, only a warning after the limit, and no
    /// warning where the refusal "the results are out of date" says the same. The warning may last for hours, so the saved check counts it.
    /// </summary>
    [Theory]
    [InlineData(4, false)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Stored_recalculation_is_a_refusal_up_to_the_limit_and_a_warning_after_it(int heldMinutes, bool stale)
    {
        _cascadeGate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(heldMinutes > 0 ? CascadePendingReason.NotQueued : CascadePendingReason.NotQueuedOverdue);
        _cascadeGate.GetWaitingAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(new WaitingRecalculation(7, heldMinutes));
        if (stale)
        {
            _methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<int>>([5]));
            _methodologies.GetCalculationFreshnessAsync(DocumentId, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
                .Returns(new CalculationFreshness(new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 5, 11, 0, 0, DateTimeKind.Utc)));
        }

        var message = Assert.Single(await RunAsync());

        var (key, severity, minutes) = (heldMinutes, stale) switch
        {
            (_, true) => (SubmitBlockChecks.StaleMethodologyMessageKey, ValidationSeverity.Error, null),
            (0, _) => (SourceCascadePendingCheck.OverdueMessageKey, ValidationSeverity.Warning, "7"),
            _ => (SourceCascadePendingCheck.NotQueuedMessageKey, ValidationSeverity.Error, "4"),
        };
        Assert.Equal((key, severity, minutes), (message.MessageKey, message.Severity, message.Params!.GetValueOrDefault("minutes")));
        Assert.Equal((stale ? 1 : 0, heldMinutes == 0 && !stale ? 1 : 0), (_saved!.ErrorCount, _saved.WarningCount));
    }

    /// <summary>Without a limit the refusal names the way out: Recalculate for the document itself, none for a source document.</summary>
    [Theory]
    [InlineData(false, SourceCascadePendingCheck.RecalculateMessageKey)]
    [InlineData(true, SourceCascadePendingCheck.SourceNotQueuedMessageKey)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Refusal_without_a_limit_says_what_to_do(bool ofSource, string expected)
    {
        _cascadeGate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(CascadePendingReason.NotQueued);
        _cascadeGate.GetWaitingAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(new WaitingRecalculation(900, null, ofSource));

        var message = Assert.Single(await RunAsync());

        Assert.Equal((expected, ValidationSeverity.Error), (message.MessageKey, message.Severity));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changed_source_data_is_shown_by_the_check_unless_a_recalculation_is_already_queued(bool queued)
    {
        _cascadeGate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(queued ? CascadePendingReason.SourceCascade : CascadePendingReason.None);
        _cascadeGate.SourceDataChangedAsync(DocumentId, Period, null, null, Arg.Any<CancellationToken>()).Returns(true);

        var message = Assert.Single(await RunAsync());

        Assert.Equal(queued ? SourceCascadePendingCheck.MessageKey : "err.ECR-SUB-4221.sourceDataChanged", message.MessageKey);
        Assert.Equal(ValidationSeverity.Error, message.Severity);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Осиротілі_рядки_Перевірити_називає_число_як_відмова_подання()
    {
        _rows.GetOrphanedRowIdsAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<long>>([71, 72]));

        var message = Assert.Single(await RunAsync());

        Assert.Equal(SubmitBlockChecks.OrphanedRowsMessageKey, message.MessageKey);
        Assert.Equal("2", message.Params!["rowCount"]);
        Assert.False(message.Params.ContainsKey("rowIds"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Застарілі_результати_методологій_Перевірити_каже_те_саме_що_відмова_подання()
    {
        _methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([5]));
        _methodologies.GetCalculationFreshnessAsync(DocumentId, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 5, 11, 0, 0, DateTimeKind.Utc)));

        var message = Assert.Single(await RunAsync());

        Assert.Equal(SubmitBlockChecks.StaleMethodologyMessageKey, message.MessageKey);
        Assert.Equal(3, message.TableDefId);
        Assert.Equal(ValidationSeverity.Error, message.Severity);
        Assert.Contains("2026-01-05T11:00:00", message.Params!["inputsChangedAt"], StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Нічого_не_блокує_Перевірити_чисте()
    {
        _methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([5]));
        _methodologies.GetCalculationFreshnessAsync(DocumentId, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc), null));

        Assert.Empty(await RunAsync());
        Assert.Equal(0, _saved!.ErrorCount);
    }

    /// <summary>
    /// S-19 (fx-scenarios-validation-count, folded into lane/fx-validation-stored-count-transient): "Check" runs while the
    /// PATCH's own formula job is live, so its answer carries the transient gate <c>ownRecalculationPending</c>; the job ends
    /// before Issues is read, and the reader recounts the gate live (gone). The stored counts (list row, summary) must equal
    /// the Issues count after the job — so they leave the gate out — while the gate stays in <c>MessagesJson</c> for the
    /// reader. Without the fix the stored <c>ErrorCount</c> is 2 against 1 error in Issues. The CI flake itself («Expected 3,
    /// Actual 2») compared the POST answer with Issues: same gate, but the answer stays a snapshot of its moment.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task S19_збережена_кількість_помилок_дорівнює_Issues_після_задачі_а_ворота_лишаються_в_повідомленнях()
    {
        // A persistent finding (orphaned rows) and the transient gate while the job is live.
        _rows.GetOrphanedRowIdsAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<long>>([71]));
        _methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([5]));
        _methodologies.GetCalculationFreshnessAsync(DocumentId, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(null, null));
        _cascadeGate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(CascadePendingReason.OwnRecalculation);

        var posted = await RunAsync();

        // The job finishes between the two calls.
        _cascadeGate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(CascadePendingReason.None);
        _results.GetLatestAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(_ => _saved);
        var documents = Substitute.For<IDocumentStore>();
        documents.GetTemplateVersionIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(TemplateVersionId);
        var reader = new GetValidationResultHandler(
            _results, documents, _metadata, _access, _user, Substitute.For<ITemplateVersionStore>(), Substitute.For<IUiStringCatalog>(),
            methodologies: _methodologies, rowStore: _rows, cascadeGate: _cascadeGate);

        var read = (await reader.ReadAsync(DocumentId, new PeriodKey(Period), CancellationToken.None))!.Messages;

        Assert.Contains(posted, m => m.MessageKey == SourceCascadePendingCheck.OwnRecalculationMessageKey);
        Assert.DoesNotContain(read, Ecr.Application.Documents.Issues.SheetMonthState.IsTransientGate);
        Assert.Contains(read, m => m.MessageKey == SubmitBlockChecks.OrphanedRowsMessageKey);
        Assert.Equal(read.Count(m => m.Severity == ValidationSeverity.Error), _saved!.ErrorCount);
        Assert.Equal(read.Count(m => m.Severity == ValidationSeverity.Warning), _saved.WarningCount);
        Assert.Contains(SourceCascadePendingCheck.OwnRecalculationMessageKey, _saved.MessagesJson, StringComparison.Ordinal);
        await _results.Received(1).SaveAsync(Arg.Any<ValidationSummary>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// fx-doc-list-year-issue-counts: the check is saved with its counts by sheet for the document list; a gate that passes by itself is
    /// not in them, and the findings themselves carry nothing extra.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Check_is_saved_with_the_counts_for_the_document_list()
    {
        _sourceGate.FindUnapprovedSourceMonthAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new UnapprovedSourceMonth(11, 202601, "P-SRC", "SRC"));
        _cascadeGate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(CascadePendingReason.OwnRecalculation);

        await RunAsync();

        var sheet = Assert.Single(_saved!.IssueCounts!.Sheets);
        Assert.Equal((0, 1, 0), (sheet.SheetDefId, sheet.Errors, sheet.Warnings));
        Assert.Empty(_saved.IssueCounts.EmptyRequired);
        Assert.DoesNotContain("IssueCounts", _saved.MessagesJson, StringComparison.Ordinal);
    }
}
