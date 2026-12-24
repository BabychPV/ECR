using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// fx-binding-change-marks-months: saving a binding of a published methodology names the change so that the months are marked, queues the
/// open months with one job per document, and refuses a change that would alter approved numbers.
/// </summary>
public sealed class SaveCalculationBindingMarksTests
{
    private const int MethodologyId = 7;
    private const int TableDefId = 3;
    private const int ColumnDefId = 42;
    private const int TemplateVersionId = 501;
    private const int SheetDefId = 11;
    private const int Closed = 202603;

    private readonly ICalculationBindingStore _bindings = Substitute.For<ICalculationBindingStore>();
    private readonly IMethodologyDraftStore _drafts = Substitute.For<IMethodologyDraftStore>();
    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IRepository<TableDef, int> _tables = Substitute.For<IRepository<TableDef, int>>();
    private readonly IRepository<SheetDef, int> _sheets = Substitute.For<IRepository<SheetDef, int>>();
    private readonly IBindingMonthStore _months = Substitute.For<IBindingMonthStore>();
    private readonly ISheetEditGate _gate = Substitute.For<ISheetEditGate>();
    private readonly ICalculationTrigger _trigger = Substitute.For<ICalculationTrigger>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly List<(long DocumentId, int Year, int[] Periods)> _jobs = [];
    private readonly List<string> _operations = [];
    private readonly List<StructureChangeRecord> _records = [];
    private readonly LogLines _log = new();

    public SaveCalculationBindingMarksTests()
    {
        _user.UserId.Returns(9);
        _user.Language.Returns("en");
        _clock.UtcNow.Returns(new DateTime(2026, 9, 29, 9, 0, 0, DateTimeKind.Utc));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(SaveCalculationBindingHandler.Permission).Build());
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));

        _bindings.FindColumnAsync(ColumnDefId, Arg.Any<CancellationToken>())
            .Returns(new BoundColumnRef(TableDefId, "MASS", CellDataType.Calculated, new LocalizedText(new Dictionary<string, string> { ["en"] = "Mass, t" })));
        _tables.FindAsync(TableDefId, Arg.Any<CancellationToken>())
            .Returns(new TableDef(
                SheetDefId, EcrCode.Create("T1"), Name("T1"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed));
        _sheets.FindAsync(SheetDefId, Arg.Any<CancellationToken>())
            .Returns(new SheetDef(TemplateVersionId, EcrCode.Create("S1"), Name("Sheet one"), 1));

        var methodology = new Methodology(EcrCode.Create("M1"), Name("M1"));
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, _clock.UtcNow);
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(version, 70);
        methodology.AddVersion(version);
        version.Publish(2, "first", new DateOnly(2026, 1, 1), testsPassed: true, _clock.UtcNow);
        _drafts.FindAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns(methodology);
        _drafts.GetAllVersionsAsync(MethodologyId, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<MethodologyVersion>)[version]);
        _methodologies.GetOutputsAsync(70, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<MethodologyOutput>)[new MethodologyOutput(70, EcrCode.Create("OUT1"), 5)]);

        Months();
        Signed();
        _periods.FindPeriodStatesOfDocumentsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(0).Distinct()
                .ToDictionary(id => id, id => (PeriodState?)(call.ArgAt<int>(1) == Closed ? PeriodState.Closed : PeriodState.Open)));
        _trigger.RequestSourceCascadeAsync(
                Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CascadeOrigins>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int[] periods = [.. call.ArgAt<IReadOnlyCollection<int>>(2).Order()];
                _jobs.Add((call.ArgAt<long>(0), call.ArgAt<int>(1), periods));
                return new SourceCascadeEnqueued("job", periods);
            });
        _audit.WriteStructureChangeAsync(Arg.Do<StructureChangeRecord>(r =>
        {
            _operations.Add(r.Operation);
            _records.Add(r);
        }), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task New_binding_marks_and_queues_one_job_for_all_months_of_a_document()
    {
        Months([.. Enumerable.Range(1, 12).Select(m => Month(100, 202700 + m)), Month(200, 202605)]);

        await SaveAsync();

        Assert.Equal(["CreatePublished"], _operations);
        Assert.Equal(2, _jobs.Count);
        Assert.Equal(Enumerable.Range(202701, 12), _jobs.Single(j => j.DocumentId == 100).Periods);
        Assert.Equal([202605], _jobs.Single(j => j.DocumentId == 200).Periods);
    }

    /// <summary>A closed month is marked by the record, never queued - also while the window of the project is open.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Closed_month_is_marked_but_not_queued()
    {
        Months(Month(100, Closed), Month(100, 202609), Month(200, Closed));

        await SaveAsync();

        Assert.Equal(["CreatePublished"], _operations);
        var job = Assert.Single(_jobs);
        Assert.Equal((100L, 202609), (job.DocumentId, Assert.Single(job.Periods)));
    }

    /// <summary>Condition, switching off and switching on are changes; a month before the methodology is in force is not queued.</summary>
    [Theory]
    [InlineData(true, """{"kind":"stack"}""", true)]
    [InlineData(true, "{}", false)]
    [InlineData(false, "{}", true)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Changed_binding_marks_and_queues(bool wasActive, string match, bool active)
    {
        Existing(wasActive);
        Months(Month(100, 202512), Month(100, 202609));

        await SaveAsync(match, active);

        Assert.Equal(["UpdatePublished"], _operations);
        Assert.Equal([202609], Assert.Single(_jobs).Periods);
    }

    /// <summary>The change is saved: a browser closed at that moment does not leave the months without their recalculation.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Recalculation_is_queued_also_when_the_request_is_cancelled_after_the_save()
    {
        Months(Month(100, 202609));
        using var request = new CancellationTokenSource();

        await Handler().HandleAsync(MethodologyId, ColumnDefId, "OUT1", "{}", true, request.Token);

        await _trigger.Received(1).RequestSourceCascadeAsync(
            100, 2026, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), CascadeOrigins.SettingsChanged,
            Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
    }

    /// <summary>Control: the same value again is no change at all; a binding that stays switched off alters nothing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Same_value_leaves_no_record_and_no_job_and_a_switched_off_binding_marks_nothing()
    {
        Existing(active: true);
        Months(Month(100, 202609));
        await SaveAsync();
        Assert.Empty(_operations);
        Assert.Empty(_jobs);

        Existing(active: false);
        await SaveAsync("""{"kind":"stack"}""", active: false);
        Assert.Equal(["Update"], _operations);
        Assert.Empty(_jobs);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Approved_month_without_numbers_of_the_output_is_not_queued_and_does_not_refuse()
    {
        Months(Month(100, 202608, approved: true), Month(100, 202609));

        await SaveAsync();

        Assert.Equal([202609], Assert.Single(_jobs).Periods);
    }

    /// <summary>Approved numbers would change: nothing is saved, and the text names output, column, sheet, months and their number.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Change_of_approved_numbers_is_refused_with_examples()
    {
        Existing(active: true);
        Months(Month(100, 202609));
        Signed(
            new SignedSheetMonth(100, 202601, SheetDefId, null, true, TemplateVersionId),
            new SignedSheetMonth(100, 202602, SheetDefId, null, true, TemplateVersionId),
            new SignedSheetMonth(100, 202602, SheetDefId, 5, true, TemplateVersionId),
            new SignedSheetMonth(200, 202601, SheetDefId, null, true, TemplateVersionId));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => SaveAsync(active: false));

        Assert.Equal("err.ECR-CALC-0422.bindingChangesApproved", error.Details!["messageKey"]);
        Assert.Equal("OUT1", error.Details["outputCode"]);
        Assert.Equal("MASS", error.Details["columnCode"]);
        Assert.Equal("Mass, t", Assert.IsType<LocalizedText>(error.Details["columnName"]).Get("en"));
        Assert.Equal("3", error.Details["count"]);
        Assert.Equal("Sheet one, 100, 2026-01; Sheet one, 100, 2026-02; Sheet one (+), 100, 2026-02", error.Details["examples"]);
        await _uow.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
        Assert.Empty(_operations);
        Assert.Empty(_jobs);
    }

    /// <summary>A submitted sheet is locked and read again: an approval that finished meanwhile refuses the change.</summary>
    [Theory]
    [InlineData(DocumentStatus.Approved, true)]
    [InlineData(DocumentStatus.Submitted, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Submitted_sheet_is_read_again_under_its_lock(DocumentStatus after, bool refused)
    {
        Signed(new SignedSheetMonth(100, 202609, SheetDefId, null, false, TemplateVersionId));
        _gate.EnterEditsAsync(Arg.Any<IReadOnlyList<SheetEditTarget>>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<SheetEditEntry>)[new SheetEditEntry(TemplateVersionId, null, null, after)]);

        if (refused)
        {
            await Assert.ThrowsAsync<BusinessRuleException>(() => SaveAsync());
        }
        else
        {
            await SaveAsync();
        }

        await _gate.Received(1).EnterEditsAsync(
            Arg.Is<IReadOnlyList<SheetEditTarget>>(t => t.Single() == new SheetEditTarget(100, 202609, SheetDefId, null, TemplateVersionId)),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Every submitted sheet is locked and read again, in portions: 1,200 months of submitted sheets, the approval of the last but one is seen.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Every_submitted_sheet_is_locked_not_only_the_first_portion(bool approvedMeanwhile)
    {
        var submitted = Enumerable.Range(1, 100)
            .SelectMany(d => Enumerable.Range(1, 12).Select(m => new SignedSheetMonth(d, 202600 + m, SheetDefId, null, false, TemplateVersionId)))
            .ToArray();
        Signed(submitted);
        var locked = new List<SheetEditTarget>();
        var calls = new List<int>();
        _gate.EnterEditsAsync(Arg.Any<IReadOnlyList<SheetEditTarget>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var targets = call.Arg<IReadOnlyList<SheetEditTarget>>();
            calls.Add(targets.Count);
            locked.AddRange(targets);
            return (IReadOnlyList<SheetEditEntry>)
                [.. targets.Select(t => new SheetEditEntry(
                    TemplateVersionId, null, null,
                    approvedMeanwhile && t is { DocumentId: 100, PeriodKey: 202611 } ? DocumentStatus.Approved : DocumentStatus.Submitted))];
        });

        if (approvedMeanwhile)
        {
            var error = await Assert.ThrowsAsync<BusinessRuleException>(() => SaveAsync());
            Assert.Equal("Sheet one, 100, 2026-11", error.Details!["examples"]);
        }
        else
        {
            await SaveAsync();
        }

        Assert.Equal(submitted.Select(s => (s.DocumentId, s.PeriodKey)), locked.Select(t => (t.DocumentId, t.PeriodKey)));
        Assert.All(calls, count => Assert.InRange(count, 1, 500));
    }

    /// <summary>
    /// The moment of the change is taken before the question about approved sheets: an approval that the question could not see is then
    /// later than the change, and the month stays marked. The approval itself is found after the commit and named in the log.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Approval_during_the_save_is_later_than_the_change_and_is_named_in_the_log()
    {
        var now = new DateTime(2026, 9, 29, 9, 0, 0, DateTimeKind.Utc);
        _clock.UtcNow.Returns(_ => now = now.AddSeconds(1));
        DateTime? asked = null;
        _months.ListSignedWithNumbersAsync(Arg.Any<BindingNumbersQuestion>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (asked is not null)
            {
                return (IReadOnlyList<SignedSheetMonth>)[new SignedSheetMonth(100, 202609, SheetDefId, null, true, TemplateVersionId)];
            }

            asked = _clock.UtcNow;
            return [];
        });
        Months(Month(100, 202609));

        await SaveAsync();

        Assert.True(Assert.Single(_records).ChangedAt < asked, $"{_records[0].ChangedAt:O} is not before {asked:O}");
        var line = Assert.Single(_log.Written, l => l.Level == LogLevel.Warning).Text;
        Assert.Contains("100, 2026-09", line, StringComparison.Ordinal);
        Assert.Contains("OUT1", line, StringComparison.Ordinal);
    }

    /// <summary>No calculated month is reached: the change is journalled as before and starts no work of the staleness queries.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Change_that_reaches_no_calculated_month_leaves_a_record_that_marks_nothing()
    {
        await SaveAsync();
        Assert.Equal(["Create"], _operations);

        // A month before the methodology is in force is not reached either.
        Existing(active: true);
        Months(Month(100, 202512));
        await SaveAsync(active: false);
        Assert.Equal(["Create", "Update"], _operations);
    }

    /// <summary>
    /// A calculation that ran while the change was being saved may have read the old binding. Its month gets a mark of its own, later than
    /// the run, and the months are listed again: at the first look there was none.
    /// </summary>
    [Theory]
    [InlineData(false, "Create")]
    [InlineData(true, "CreatePublished")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Calculation_during_the_save_is_marked_by_a_second_record(bool reachedBefore, string first)
    {
        var now = new DateTime(2026, 9, 29, 9, 0, 0, DateTimeKind.Utc);
        _clock.UtcNow.Returns(_ => now = now.AddSeconds(1));
        Months(reachedBefore ? [Month(100, 202609)] : []);
        _months.RunOverlapsAsync(TableDefId, Arg.Any<DateTime>(), !reachedBefore, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Months(Month(100, 202609), Month(200, 202609));
            return true;
        });

        await SaveAsync();

        Assert.Equal([first, "UpdatePublished"], _operations);
        Assert.Equal(_records[0].EntityId, _records[1].EntityId);
        Assert.True(_records[1].ChangedAt > _records[0].ChangedAt);
        Assert.Equal([100L, 200L], _jobs.Select(j => j.DocumentId).Order());
        await _months.Received(1).RunOverlapsAsync(TableDefId, _records[0].ChangedAt, !reachedBefore, Arg.Any<CancellationToken>());
    }

    /// <summary>A job that could not be queued does not undo the saved binding.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Failed_queueing_keeps_the_saved_binding()
    {
        Months(Month(100, 202609));
        _trigger.RequestSourceCascadeAsync(
                Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CascadeOrigins>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("queue down"));

        Assert.Equal("OUT1", (await SaveAsync()).OutputCode);
        Assert.Equal(["CreatePublished"], _operations);
    }

    private Task<Ecr.Application.Calculations.Dto.CalculationBindingDto> SaveAsync(string match = "{}", bool active = true)
        => Handler().HandleAsync(MethodologyId, ColumnDefId, "OUT1", match, active, CancellationToken.None);

    /// <summary>By type, so that the tests also compile against a handler that does not take the new services yet (red run).</summary>
    private SaveCalculationBindingHandler Handler()
    {
        object[] services =
        [
            _bindings, _drafts, _methodologies, _uow, _access, _user, _audit, _clock, Substitute.For<ITemplateVersionStore>(), _tables,
            _sheets, _months, _gate, _trigger, _periods, _log,
        ];
        var constructor = typeof(SaveCalculationBindingHandler).GetConstructors().Single();
        return (SaveCalculationBindingHandler)constructor.Invoke(
            [.. constructor.GetParameters().Select(p => services.FirstOrDefault(s => p.ParameterType.IsInstanceOfType(s)))]);
    }

    private void Existing(bool active)
    {
        var binding = new CalculationBinding(TableDefId, ColumnDefId, MethodologyId, "OUT1", "{}");
        if (!active)
        {
            typeof(CalculationBinding).GetProperty(nameof(CalculationBinding.IsActive))!.SetValue(binding, false);
        }

        _bindings.FindAsync(ColumnDefId, MethodologyId, "OUT1", Arg.Any<CancellationToken>()).Returns(binding);
    }

    private void Months(params CalculatedTableMonth[] months)
        => _months.ListCalculatedAsync(TableDefId, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<CalculatedTableMonth>)months);

    private void Signed(params SignedSheetMonth[] sheets)
        => _months.ListSignedWithNumbersAsync(Arg.Any<BindingNumbersQuestion>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<SignedSheetMonth>)sheets);

    private static CalculatedTableMonth Month(long documentId, int period, bool approved = false)
        => new(documentId, period, new DateOnly(period / 100, period % 100, DateTime.DaysInMonth(period / 100, period % 100)), approved);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class LogLines : ILogger<SaveCalculationBindingHandler>
    {
        public List<(LogLevel Level, string Text)> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Written.Add((logLevel, formatter(state, exception)));
    }
}
