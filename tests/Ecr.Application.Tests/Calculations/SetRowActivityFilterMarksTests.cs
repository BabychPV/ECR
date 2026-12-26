using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// fx-row-filter-change-marks-months: a changed row filter leaves a record that marks the months and queues the open ones; the same value
/// does nothing; approved months are neither queued nor a reason to refuse.
/// </summary>
public sealed class SetRowActivityFilterMarksTests
{
    private const int TableDefId = 3;
    private const int OtherTableDefId = 4;
    private const int Closed = 202603;

    private readonly IMethodologyDraftStore _drafts = Substitute.For<IMethodologyDraftStore>();
    private readonly IRegistryUseStore _uses = Substitute.For<IRegistryUseStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly ICalculationBindingStore _bindings = Substitute.For<ICalculationBindingStore>();
    private readonly IBindingMonthStore _months = Substitute.For<IBindingMonthStore>();
    private readonly ICalculationTrigger _trigger = Substitute.For<ICalculationTrigger>();
    private readonly List<(long DocumentId, int[] Periods)> _jobs = [];
    private readonly List<StructureChangeRecord> _records = [];
    private int _marks;

    public SetRowActivityFilterMarksTests()
    {
        _user.UserId.Returns(9);
        _clock.UtcNow.Returns(new DateTime(2026, 9, 29, 9, 0, 0, DateTimeKind.Utc));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(SetMethodologyRowActivityFilterHandler.Permission).Build());
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));
        _audit.WriteStructureChangeAsync(Arg.Do<StructureChangeRecord>(_records.Add), Arg.Any<CancellationToken>());
        _months.MarkAsync(
            Arg.Any<IReadOnlyCollection<int>>(), Arg.Do<IReadOnlyList<CalculatedTableMonth>>(m => _marks += m.Count > 0 ? 1 : 0), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyList<CalculatedTableMonth>>().Count);
        _trigger.RequestSourceCascadeAsync(
                Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CascadeOrigins>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int[] periods = [.. call.ArgAt<IReadOnlyCollection<int>>(2).Order()];
                _jobs.Add((call.ArgAt<long>(0), periods));
                return new SourceCascadeEnqueued("job", periods);
            });

        // Two tables: one question for both, and one job for the document.
        _bindings.ListAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<CalculationBinding>)
                [new CalculationBinding(TableDefId, 42, 7, "OUT1", "{}"), new CalculationBinding(OtherTableDefId, 43, 7, "OUT2", "{}")]);
        _months.ListCalculatedAsync(
                Arg.Is<IReadOnlyCollection<int>>(t => t.Order().SequenceEqual(new[] { TableDefId, OtherTableDefId }.Order())), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<CalculatedTableMonth>)
                [Month(100, Closed), Month(100, 202608, approved: true), Month(100, 202609), Month(100, 202610)]);
    }

    [Theory]
    [InlineData(null, "STATUS:Running")]
    [InlineData("STATUS:Running", "STATUS:Idle")]
    [InlineData("STATUS:Running", null)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Changed_filter_is_recorded_and_queues_the_months_not_approved_once(string? before, string? after)
    {
        await SaveAsync(before, after, MethodologyEngine.Formulas);

        Assert.Equal(("calc.MethodologyRowFilter", 0), (Assert.Single(_records).EntityType, _records[0].TemplateVersionId));
        Assert.Equal("Update", _records[0].Operation);
        Assert.Equal(1, _marks);
        Assert.Equal([Closed, 202609, 202610], Assert.Single(_jobs).Periods);
    }

    /// <summary>
    /// A filter that reaches 1,000 documents, each with four months in two tables: one job for a document with all its months that are not
    /// approved, one question for the months and one mark for all. The save asks
    /// the stores as often for 10 documents; what the statements behind them cost is in <c>BindingMonthStoreCostTests</c>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    [Trait("AC", "AC-P")]
    public async Task A_thousand_documents_get_one_job_each()
    {
        const int documents = 1000;
        // As the queue in the database does: the jobs are asked for in portions.
        _trigger.RequestsCascadesInBatch.Returns(true);
        _trigger.RequestSourceCascadesAsync(
                Arg.Any<IReadOnlyCollection<CalculationTarget>>(), Arg.Any<int>(), Arg.Any<CascadeOrigins>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var asked = call.ArgAt<IReadOnlyCollection<CalculationTarget>>(0).GroupBy(t => t.DocumentId)
                    .Select(g => (g.Key, Periods: g.Select(t => t.PeriodKey.Value).Order().ToArray())).ToList();
                _jobs.AddRange(asked);
                return (IReadOnlyList<SourceCascadeEnqueued>)[.. asked.Select(a => new SourceCascadeEnqueued("job", a.Periods))];
            });
        var ofTen = await SaveForAsync(10);
        _jobs.Clear();
        _marks = 0;
        _trigger.ClearReceivedCalls();
        var ofAll = await SaveForAsync(documents);

        Assert.True(ofTen > 0, "The questions to the stores are not counted.");
        Assert.Equal(ofTen, ofAll);
        Assert.Equal(Enumerable.Range(1, documents).Select(d => (long)d), _jobs.Select(j => j.DocumentId).Order());
        Assert.All(_jobs, job => Assert.Equal([Closed, 202609, 202610], job.Periods));
        Assert.Equal(1, _marks);
        await _months.Received(1).ListCalculatedAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
        await _trigger.Received(documents / SourceCascadeRequests.PortionSize).RequestSourceCascadesAsync(
            Arg.Any<IReadOnlyCollection<CalculationTarget>>(), Arg.Any<int>(), Arg.Any<CascadeOrigins>(), Arg.Any<CancellationToken>());
        await _trigger.DidNotReceive().RequestSourceCascadeAsync(
            Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CascadeOrigins>(), Arg.Any<CancellationToken>());

        async Task<int> SaveForAsync(int count)
        {
            _months.ListCalculatedAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<CalculatedTableMonth>)
                    [.. Enumerable.Range(1, count).SelectMany(d => new[]
                    {
                        Month(d, Closed), Month(d, 202608, approved: true), Month(d, 202609), Month(d, 202610),
                    })]);
            object[] stores = [_drafts, _uses, _uow, _access, _audit, _bindings, _months];
            foreach (var store in stores)
            {
                store.ClearReceivedCalls();
            }

            await SaveAsync(null, "STATUS:Running", MethodologyEngine.Formulas);
            return stores.Sum(s => s.ReceivedCalls().Count());
        }
    }

    /// <summary>The same value, also with spaces around it or as an empty text: no save, no record, no job.</summary>
    [Theory]
    [InlineData("STATUS:Running", " STATUS:Running ")]
    [InlineData(null, "  ")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Same_filter_does_nothing(string? before, string after)
    {
        await SaveAsync(before, after, MethodologyEngine.Formulas);

        Assert.Empty(_records);
        Assert.Empty(_jobs);
        await _uow.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    /// <summary>The change is saved: a browser closed at that moment does not leave the months without their recalculation.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Recalculation_is_queued_also_when_the_request_is_cancelled_after_the_save()
    {
        using var request = new CancellationTokenSource();

        await SaveAsync(null, "STATUS:Running", MethodologyEngine.Formulas, request.Token);

        await _trigger.Received(1).RequestSourceCascadeAsync(
            100, 2026, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), CascadeOrigins.SettingsChanged,
            Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
    }

    /// <summary>Control: a script chooses its rows itself, so the change is recorded and no month is queued.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Filter_of_a_script_methodology_queues_nothing()
    {
        await SaveAsync(null, "STATUS:Running", MethodologyEngine.Script);

        Assert.Equal("Update", Assert.Single(_records).Operation);
        Assert.Empty(_jobs);
    }

    /// <summary>No calculated month is reached: the change is journalled, and its record marks nothing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Filter_that_reaches_no_calculated_month_leaves_a_record_that_marks_nothing()
    {
        _months.ListCalculatedAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<CalculatedTableMonth>)[]);

        await SaveAsync(null, "STATUS:Running", MethodologyEngine.Formulas);

        Assert.Equal("Update", Assert.Single(_records).Operation);
        Assert.Equal(0, _marks);
        Assert.Empty(_jobs);
    }

    /// <summary>A calculation that ran while the filter was being saved gets a mark later than the run.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Calculation_during_the_save_is_marked_again()
    {
        var now = new DateTime(2026, 9, 29, 9, 0, 0, DateTimeKind.Utc);
        _clock.UtcNow.Returns(_ => now = now.AddSeconds(1));
        _months.RunOverlapsAsync(Arg.Is<IReadOnlyCollection<int>>(t => t.Contains(OtherTableDefId)), Arg.Any<DateTime>(), false, Arg.Any<CancellationToken>()).Returns(true);

        await SaveAsync(null, "STATUS:Running", MethodologyEngine.Formulas);

        Assert.Single(_records);
        Assert.Equal(2, _marks);
        Assert.Equal([Closed, 202609, 202610], Assert.Single(_jobs).Periods);
    }

    /// <summary>
    /// F233: the first calculation of a month goes on while the filter changes: the month is marked in the transaction of the change and queued after it. A script
    /// chooses its rows itself, so its month gets nothing.
    /// </summary>
    /// <remarks>Mutation: list only the calculated months - red.</remarks>
    [Theory]
    [InlineData(MethodologyEngine.Formulas, 1)]
    [InlineData(MethodologyEngine.Script, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "F233")]
    public async Task First_calculation_that_goes_on_is_marked_with_the_change_and_queued(MethodologyEngine engine, int expected)
    {
        _months.ListCalculatedAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<CalculatedTableMonth>)[]);
        _months.ListCalculatedDuringAsync(
                Arg.Is<IReadOnlyCollection<int>>(t => t.Contains(OtherTableDefId)), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns([Month(300, 202609)]);
        var inside = -1;
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None);
                inside = _marks;
            });

        await SaveAsync(null, "STATUS:Running", engine);

        Assert.Equal(expected, inside);
        Assert.Equal(expected, _marks);
        Assert.Equal(expected, _jobs.Count);
        Assert.All(_jobs, job => Assert.Equal([202609], job.Periods));
    }

    private async Task SaveAsync(string? before, string? after, MethodologyEngine engine, CancellationToken ct = default)
    {
        var methodology = new Methodology(EcrCode.Create("M1"), Name("M1"));
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, _clock.UtcNow, engine: engine);
        methodology.AddVersion(version);
        version.Publish(2, "first", new DateOnly(2026, 1, 1), testsPassed: true, _clock.UtcNow);
        methodology.SetRowActivityFilter(before);
        _drafts.FindAsync(7, Arg.Any<CancellationToken>()).Returns(methodology);

        await Handler().HandleAsync(7, after, ct);
        Assert.Equal(string.IsNullOrWhiteSpace(after) ? null : after.Trim(), methodology.RowActivityFilter);
    }

    /// <summary>By type, so that the tests also compile against a handler that does not take the new services yet (red run).</summary>
    private SetMethodologyRowActivityFilterHandler Handler()
    {
        object[] services = [_drafts, _uses, _uow, _access, _user, _audit, _clock, _bindings, _months, _trigger];
        var constructor = typeof(SetMethodologyRowActivityFilterHandler).GetConstructors().Single();
        return (SetMethodologyRowActivityFilterHandler)constructor.Invoke(
            [.. constructor.GetParameters().Select(p => services.FirstOrDefault(s => p.ParameterType.IsInstanceOfType(s)))]);
    }

    private static CalculatedTableMonth Month(long documentId, int period, bool approved = false)
        => new(documentId, period, new DateOnly(period / 100, period % 100, DateTime.DaysInMonth(period / 100, period % 100)), approved);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
