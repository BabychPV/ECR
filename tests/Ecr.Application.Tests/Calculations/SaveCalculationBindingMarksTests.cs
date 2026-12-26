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
/// months that are not approved with one job per document, and refuses a change that would alter approved numbers.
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
    private readonly ICalculationTrigger _trigger = Substitute.For<ICalculationTrigger>();
    private readonly List<(long DocumentId, int Year, int[] Periods)> _jobs = [];
    private readonly List<string> _operations = [];
    private readonly List<StructureChangeRecord> _records = [];
    private readonly List<long[]> _marked = [];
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
        _trigger.RequestSourceCascadeAsync(
                Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CascadeOrigins>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int[] periods = [.. call.ArgAt<IReadOnlyCollection<int>>(2).Order()];
                _jobs.Add((call.ArgAt<long>(0), call.ArgAt<int>(1), periods));
                return new SourceCascadeEnqueued("job", periods);
            });
        _months.MarkAsync(
            Arg.Is<IReadOnlyCollection<int>>(t => t.Single() == TableDefId),
            Arg.Do<IReadOnlyList<CalculatedTableMonth>>(m =>
            {
                if (m.Count > 0)
                {
                    _marked.Add([.. m.Select(x => x.DocumentId)]);
                }
            }),
            Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyList<CalculatedTableMonth>>().Count);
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

        Assert.Equal(["Create"], _operations);
        Assert.NotEmpty(Assert.Single(_marked));
        Assert.Equal(2, _jobs.Count);
        Assert.Equal(Enumerable.Range(202701, 12), _jobs.Single(j => j.DocumentId == 100).Periods);
        Assert.Equal([202605], _jobs.Single(j => j.DocumentId == 200).Periods);
    }

    /// <summary>
    /// fx-closed-months-queued: a month closed for input is asked for like an open one; whether it may be recalculated is decided by the
    /// trigger. An approved one is not asked for.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Closed_month_is_marked_and_queued_with_the_open_ones()
    {
        Months(Month(100, Closed), Month(100, 202609), Month(200, Closed), Month(200, 202601, approved: true));

        await SaveAsync();

        Assert.Equal(["Create"], _operations);
        Assert.NotEmpty(Assert.Single(_marked));
        Assert.Equal(2, _jobs.Count);
        Assert.Equal([Closed, 202609], _jobs.Single(j => j.DocumentId == 100).Periods);
        Assert.Equal([Closed], _jobs.Single(j => j.DocumentId == 200).Periods);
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

        Assert.Equal(["Update"], _operations);
        Assert.NotEmpty(Assert.Single(_marked));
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
            new ApprovedSheetNumbers(100, 202601, SheetDefId, null),
            new ApprovedSheetNumbers(100, 202602, SheetDefId, null),
            new ApprovedSheetNumbers(100, 202602, SheetDefId, 5),
            new ApprovedSheetNumbers(200, 202601, SheetDefId, null));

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
        Assert.Empty(_marked);
    }

    /// <summary>
    /// A calculation that ran while the change was being saved may have read the old binding. Its month gets a mark of its own, later than
    /// the run, and the months are listed again: at the first look there was none.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Calculation_during_the_save_is_marked_again(bool reachedBefore)
    {
        var now = new DateTime(2026, 9, 29, 9, 0, 0, DateTimeKind.Utc);
        _clock.UtcNow.Returns(_ => now = now.AddSeconds(1));
        Months(reachedBefore ? [Month(100, 202609)] : []);
        _months.RunOverlapsAsync(Arg.Is<IReadOnlyCollection<int>>(t => t.Single() == TableDefId), Arg.Any<DateTime>(), !reachedBefore, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Months(Month(100, 202609), Month(200, 202609));
            return true;
        });

        await SaveAsync();

        Assert.Equal(["Create"], _operations);
        Assert.Equal(reachedBefore ? 2 : 1, _marked.Count);
        Assert.Equal([100L, 200L], _marked[^1]);
        Assert.Equal([100L, 200L], _jobs.Select(j => j.DocumentId).Order());
        await _months.Received(1).RunOverlapsAsync(Arg.Is<IReadOnlyCollection<int>>(t => t.Single() == TableDefId), _records[0].ChangedAt, !reachedBefore, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// F233: the first calculation of a month goes on while the binding changes. The month is not among the calculated ones, and what the run ends with was made with
    /// the old binding: it is marked in the transaction of the change and queued after it, but not in a month before the methodology is in force.
    /// </summary>
    /// <remarks>Mutation: list only the calculated months - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "F233")]
    public async Task First_calculation_that_goes_on_is_marked_with_the_change_and_queued()
    {
        _months.ListCalculatedDuringAsync(
                Arg.Is<IReadOnlyCollection<int>>(t => t.Single() == TableDefId), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([Month(100, 202609), Month(200, 202512)]);
        var inside = -1;
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None);
                inside = _marked.Count;
            });

        await SaveAsync();

        Assert.Equal(1, inside);
        Assert.Equal([100L], Assert.Single(_marked));
        Assert.Equal([202609], Assert.Single(_jobs).Periods);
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
        Assert.Equal(["Create"], _operations);
        Assert.NotEmpty(Assert.Single(_marked));
    }

    private Task<Ecr.Application.Calculations.Dto.CalculationBindingDto> SaveAsync(string match = "{}", bool active = true)
        => Handler().HandleAsync(MethodologyId, ColumnDefId, "OUT1", match, active, CancellationToken.None);

    /// <summary>By type, so that the tests also compile against a handler that does not take the new services yet (red run).</summary>
    private SaveCalculationBindingHandler Handler()
    {
        object[] services =
        [
            _bindings, _drafts, _methodologies, _uow, _access, _user, _audit, _clock, Substitute.For<ITemplateVersionStore>(), _tables,
            _sheets, _months, _trigger, _log,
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
        => _months.ListCalculatedAsync(Arg.Is<IReadOnlyCollection<int>>(t => t.Single() == TableDefId), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<CalculatedTableMonth>)months);

    private void Signed(params ApprovedSheetNumbers[] sheets)
        => _months.ListApprovedWithNumbersAsync(Arg.Any<BindingNumbersQuestion>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<ApprovedSheetNumbers>)sheets);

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
