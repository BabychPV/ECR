using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Tests.Calculations.Scripting;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// fx-binding-change-marks-months: a publication asks the question of the save for every binding it adds. One that would alter approved
/// numbers is added switched off and named in the answer and in the record of the publication; the others are added switched on.
/// </summary>
public sealed class PublicationApprovedBindingsTests
{
    private const int MethodologyId = 5;
    private const int VersionId = 50;
    private const int TableDefId = 100;
    private const int SheetDefId = 11;
    private const int TemplateVersionId = 10;
    private const string Text = "rows from T1;\nvar h = row.Hours;\noutput OUT_A : t = h;\noutput OUT_B : t = h;";
    private static readonly DateOnly From = new(2099, 6, 1);
    private static readonly DateTime Now = new(2099, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IMethodologyDraftStore _drafts = Substitute.For<IMethodologyDraftStore>();
    private readonly ICalculationBindingStore _bindings = Substitute.For<ICalculationBindingStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IBindingMonthStore _months = Substitute.For<IBindingMonthStore>();
    private readonly ISheetEditGate _gate = Substitute.For<ISheetEditGate>();
    private readonly ICalculationModule _module = Substitute.For<ICalculationModule>();
    private readonly LogLines _log = new();
    private readonly List<CalculationBinding> _added = [];
    private readonly List<PublicationEventRecord> _events = [];
    private readonly Dictionary<string, SignedSheetMonth[]> _signed = new(StringComparer.Ordinal);
    private readonly List<(string Output, bool AnySavedSwitchedOn, bool SwitchesOn)> _asked = [];
    private bool _anySavedSwitchedOn;

    public PublicationApprovedBindingsTests()
    {
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));
        _uow.When(u => u.SaveChangesAsync(Arg.Any<CancellationToken>())).Do(_ => _anySavedSwitchedOn = _added.Any(b => b.IsActive));
        _bindings.ListAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<CalculationBinding>)[]);
        _bindings.When(b => b.Add(Arg.Any<CalculationBinding>())).Do(call => _added.Add(call.Arg<CalculationBinding>()));
        _bindings.FindColumnAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => new BoundColumnRef(TableDefId, call.Arg<int>() == 2 ? "OUT_A" : "OUT_B", CellDataType.Calculated));
        _bindings.ListTableNamesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyDictionary<int, BoundTableName>)new Dictionary<int, BoundTableName> { [TableDefId] = new("T1", Name("T1")) });
        _audit.WritePublicationEventAsync(Arg.Do<PublicationEventRecord>(_events.Add), Arg.Any<CancellationToken>());
        _months.ListSignedWithNumbersAsync(Arg.Any<BindingNumbersQuestion>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var question = call.Arg<BindingNumbersQuestion>();
                _asked.Add((question.OutputCode, _anySavedSwitchedOn, question.SwitchesOn));
                return _signed.GetValueOrDefault(question.OutputCode, []);
            });
        _module.CanHandle(Arg.Any<MethodologyDescriptor>()).Returns(true);
        _module.ExecuteAsync(Arg.Any<CalculationInput>(), Arg.Any<CancellationToken>())
            .Returns(call => new CalculationOutput(
                call.Arg<CalculationInput>().DocumentId, call.Arg<CalculationInput>().SourceRowKey,
                [new CalculationOutputValue(VersionId, null, "OUT_A", 1m, ScriptTestKit.Tonne)], []));
    }

    /// <summary>Two outputs, one of them shown in approved months: only that one is switched off, and the person is told which and why.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Only_the_binding_that_would_alter_approved_numbers_is_added_switched_off()
    {
        _signed["OUT_A"] =
        [
            Sheet(100, 209901, approved: true), Sheet(100, 209902, approved: true), Sheet(100, 209902, approved: true, copy: 5),
            Sheet(200, 209901, approved: true),
        ];

        var diff = await PublishAsync();

        Assert.Equal([("OUT_A", false), ("OUT_B", true)], _added.Select(b => (b.OutputCode, b.IsActive)).Order());
        var warning = Assert.Single(diff.Warnings ?? []);
        foreach (var part in new[] { "OUT_A", "T1", ": 3", "100, 2099-01; 100, 2099-02; 100 (+), 2099-02", "return these sheets to work" })
        {
            Assert.Contains(part, warning, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("OUT_B", warning, StringComparison.Ordinal);
        var named = Assert.Single(diff.SwitchedOffBindings ?? []);
        Assert.Equal(("OUT_A", "T1", false, 3), (named.OutputCode, named.TableCode, named.InUse, named.MonthCount));
        Assert.Equal([(100L, 209901), (100L, 209902), (200L, 209901)], named.Months.Select(m => (m.DocumentId, m.PeriodKey)));
        Assert.Contains("OUT_A", Assert.Single(_events).ResultDiffJson, StringComparison.Ordinal);
        Assert.Contains("switched off", Assert.Single(_log.Written, l => l.Level == LogLevel.Warning).Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// The question is asked while every added binding is off: two bindings of one table would otherwise vouch for each other, see the rule
    /// of the month columns in the store.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Question_is_asked_as_for_switching_on_while_the_added_bindings_are_off()
    {
        await PublishAsync();

        Assert.Equal((false, true), (_asked.First(a => a.Output == "OUT_A").AnySavedSwitchedOn, _asked.First(a => a.Output == "OUT_A").SwitchesOn));
        Assert.Equal((false, true), (_asked.First(a => a.Output == "OUT_B").AnySavedSwitchedOn, _asked.First(a => a.Output == "OUT_B").SwitchesOn));
        Assert.All(_added, b => Assert.True(b.IsActive));
    }

    /// <summary>A sheet whose approval has just finished, or that cannot be locked, counts as approved; the publication goes on.</summary>
    [Theory]
    [InlineData(DocumentStatus.Submitted, false, true)]
    [InlineData(DocumentStatus.Approved, false, false)]
    [InlineData(null, true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Submitted_sheet_is_read_again_under_its_lock(DocumentStatus? after, bool busy, bool active)
    {
        _signed["OUT_A"] = [Sheet(100, 209901, approved: false)];
        _gate.EnterEditsAsync(Arg.Any<IReadOnlyList<SheetEditTarget>>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<SheetEditEntry>)
                [new SheetEditEntry(TemplateVersionId, null, busy ? new ConcurrencyConflictException("ECR-DOC-4091", "busy") : null, after)]);

        var diff = await PublishAsync();

        // A sheet that could not be locked is not called approved: the text says it is in use and to repeat.
        if (!active)
        {
            Assert.Equal(busy, Assert.Single(diff.SwitchedOffBindings ?? []).InUse);
            Assert.Contains(busy ? "in use right now" : "already approved", Assert.Single(diff.Warnings ?? []), StringComparison.Ordinal);
        }

        Assert.Equal(active, _added.Single(b => b.OutputCode == "OUT_A").IsActive);
        Assert.True(_added.Single(b => b.OutputCode == "OUT_B").IsActive);
        await _gate.Received(1).EnterEditsAsync(
            Arg.Is<IReadOnlyList<SheetEditTarget>>(t => t.Single() == new SheetEditTarget(100, 209901, SheetDefId, null, TemplateVersionId)),
            Arg.Any<CancellationToken>());
    }

    /// <summary>Control: a publication that adds no binding asks nothing and warns of nothing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Publication_that_adds_nothing_asks_nothing()
    {
        _bindings.ListAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<CalculationBinding>)
                [new CalculationBinding(TableDefId, 2, MethodologyId, "OUT_A", "{}"), new CalculationBinding(TableDefId, 3, MethodologyId, "OUT_B", "{}")]);

        var diff = await PublishAsync();

        Assert.Empty(_added);
        Assert.Empty(diff.Warnings ?? []);
        await _months.DidNotReceiveWithAnyArgs().ListSignedWithNumbersAsync(default!, default);
    }

    private async Task<MethodologyPublicationDiff> PublishAsync()
    {
        var table = ScriptTestKit.Table(
            "T1",
            [
                ScriptTestKit.Column(1, "Hours"), ScriptTestKit.Column(2, "OUT_A", CellDataType.Calculated),
                ScriptTestKit.Column(3, "OUT_B", CellDataType.Calculated),
            ],
            tableId: TableDefId);
        var store = ScriptTestKit.Store(table);
        store.GetScriptAsync(VersionId, Arg.Any<CancellationToken>())
            .Returns(new MethodologyScript(Text, null, MethodologyEngine.Script, false, NumericMode.Strict));
        var methodology = ScriptTestKit.NewMethodology("OWNER", MethodologyId);
        ScriptTestKit.NewVersion(methodology, VersionId);
        store.FindByVersionAsync(VersionId, Arg.Any<CancellationToken>()).Returns(methodology);
        store.GetTestCasesAsync(VersionId, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<MethodologyTestCase>)
        [
            new MethodologyTestCase(
                "golden",
                new CalculationInput(
                    new MethodologyDescriptor(
                        MethodologyId, VersionId, "OWNER", "1.0", CalculationLevel.Configuration, NumericMode.Strict, CalendarMode.Actual,
                        TraceLevel.Off),
                    DocumentId: 700, TableInstanceId: 500, PeriodKey: new PeriodKey(209901), SourceRowKey: "E-1", Arguments: []),
                new Dictionary<string, decimal> { ["OUT_A"] = 1m }, Tolerance: 0m),
        ]);

        var materializer = new ScriptMaterializer(store, _drafts, ScriptTestKit.Catalog(), _bindings);
        var checks = new ScriptPublishChecks(new ScriptSourceCompiler(_drafts, store), ScriptTestKit.Checker(store, _drafts), materializer, store);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(PublishMethodologyHandler.Permission).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);

        // By type, so that the tests also compile against a handler that does not take the gate of the sheets yet (red run).
        object[] services =
        [
            _module, new[] { _module }, store, Substitute.For<IFormulaEngine>(), _bindings, ScriptTestKit.Catalog(), _uow, _audit, access, user,
            clock, checks, _log, _months, _gate,
        ];
        var constructor = typeof(PublishMethodologyHandler).GetConstructors().Single();
        var handler = (PublishMethodologyHandler)constructor.Invoke(
            [.. constructor.GetParameters().Select(p => services.FirstOrDefault(s => p.ParameterType.IsInstanceOfType(s)))]);

        return await handler.HandleAsync(VersionId, "new outputs", From, CancellationToken.None);
    }

    private static SignedSheetMonth Sheet(long documentId, int period, bool approved, long? copy = null)
        => new(documentId, period, SheetDefId, copy, approved, TemplateVersionId);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class LogLines : ILogger<PublishMethodologyHandler>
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
