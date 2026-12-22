using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>fx-binding-change-marks-months: what a publication writes to the log about approved months of the bindings it added.</summary>
public sealed class ApprovedBindingNumbersTests
{
    private readonly IBindingMonthStore _store = Substitute.For<IBindingMonthStore>();
    private readonly Lines _log = new();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Publication_names_version_column_output_and_approved_months()
    {
        _store.ListApprovedOfAddedAsync(7, 2, ApprovedBindingNumbers.MaxLoggedBindings, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<AddedBindingApprovedMonths>)
                [new AddedBindingApprovedMonths("T1", "MASS", "OUT1", 5, 2, "document 100 month 202601, document 100 month 202602")]);

        await LogAsync(added: 2);

        var line = Assert.Single(_log.Written);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal(
            "Publication of methodology M1 version 2.0 bound output OUT1 to column T1.MASS, whose sheet is approved in 5 months; in 2 of them "
            + "the shown number changes at once. First months: document 100 month 202601, document 100 month 202602.",
            line.Text);
    }

    /// <summary>Control: without added bindings nothing is read; a failed read is logged and does not break the publication.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Nothing_added_reads_nothing_and_a_failure_does_not_throw()
    {
        await LogAsync(added: 0);
        await _store.DidNotReceiveWithAnyArgs().ListApprovedOfAddedAsync(default, default, default, default);
        Assert.Empty(_log.Written);

        _store.ListApprovedOfAddedAsync(default, default, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("down"));
        await LogAsync(added: 1);
        Assert.Equal(LogLevel.Error, Assert.Single(_log.Written).Level);
    }

    private Task LogAsync(int added)
        => ApprovedBindingNumbers.LogPublicationAsync(_store, _log, "M1", 7, "2.0", added, CancellationToken.None);

    private sealed class Lines : ILogger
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
