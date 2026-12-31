using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Retirement;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// The formula path of the publication takes turns as the script path does (the order is at <see cref="IPublicationOrder"/>). The app
/// refuses formula versions (<see cref="FormulaEngineAuthoring.Off"/>); the migration tool still publishes them in a copy.
/// </summary>
public sealed partial class MethodologyRegistryPublishTests
{
    private readonly List<string> _steps = [];

    /// <summary>All locks in the transaction, in the common order, before anything of the publication is written.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "publish-both-at-once")]
    public async Task Formula_publication_of_an_imported_methodology_takes_the_locks_in_order()
    {
        Formulas(Hse301());

        await PublishInOrderAsync(imported: true);

        var rows = _steps.Where(s => s.StartsWith("row ", StringComparison.Ordinal)).ToList();
        Assert.Contains($"row {GasComposition}", rows);
        Assert.Contains($"row {Component}", rows);
        Assert.Equal(rows.Order(StringComparer.Ordinal), rows);
        Assert.Equal(["begin", "publication", "retired-fields", .. rows, "audit"], _steps);
    }

    /// <summary>Control: what nobody imports does not wait for retirements, only for the rows it reads.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "publish-both-at-once")]
    public async Task Formula_publication_that_nothing_imports_leaves_the_lock_of_retirements()
    {
        Formulas([Formula(1, "M", "CST.A * 2")]);

        await PublishInOrderAsync(imported: false);

        Assert.Equal(["begin", "publication", "audit"], _steps);
    }

    /// <summary>
    /// A field retired after the formulas were checked and before the publication has the row: refused, nothing is recorded. The text of the
    /// refusal is the one for the person who publishes.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "publish-both-at-once")]
    public async Task Formula_publication_sees_a_field_retired_while_it_was_checked(bool viewsRegistries)
    {
        _access.BuildProfileAsync(Reviewer, Arg.Any<CancellationToken>()).Returns(Profile(viewsRegistries));
        Formulas(Hse301());
        var field = (await _registries.ListDefinitionsAsync(CancellationToken.None))
            .Single(d => d.Id == GasComposition).Fields.Single(f => f.Code == "MOL_PCT");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => PublishInOrderAsync(imported: false, meanwhile: () => field.Retire(Author, Now)));

        Assert.Equal(
            "err.ECR-REG-0422.publishReadsRetired" + (viewsRegistries ? string.Empty : "Hidden"), error.Details!["messageKey"]);
        Assert.Equal(viewsRegistries, error.Details.ContainsKey("registryCode"));
        Assert.Equal("MOL_PCT", error.Details["fieldCode"]);
        Assert.DoesNotContain("audit", _steps);
    }

    private Task<MethodologyPublicationDiff> PublishInOrderAsync(bool imported, Action? meanwhile = null)
    {
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _steps.Add("begin");
                meanwhile?.Invoke();
                return call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>());
            });
        _audit.When(a => a.WritePublicationEventAsync(Arg.Any<PublicationEventRecord>(), Arg.Any<CancellationToken>()))
            .Do(_ => _steps.Add("audit"));
        _registries.LockDefinitionIsStaleAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _steps.Add($"row {call.ArgAt<int>(0)}");
                return false;
            });

        var order = Substitute.For<IPublicationOrder>();
        order.When(o => o.EnterMethodologyAsync(Arg.Any<CancellationToken>())).Do(_ => _steps.Add("publication"));
        order.When(o => o.EnterRetiredFieldsAsync(Arg.Any<CancellationToken>())).Do(_ => _steps.Add("retired-fields"));

        // Importers that do not count now: the lock is taken, there is nothing to compare.
        var store = Substitute.For<IRegistryFieldReaderStore>();
        store.ListImporterVersionsAsync(OwnerId, Arg.Any<CancellationToken>()).Returns(imported ? new HashSet<int> { 90 } : []);
        store.ListMethodologyVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new List<MethodologyReaderVersion>());
        store.ListUnapprovedMonthsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(new List<UnapprovedMonth>());

        return new PublishMethodologyHandler(
                _module, _store, _formulas, _bindings, _units, _uow, _audit, _access, _user, _clock,
                _registries, _keys, _uses, order: order,
                retiredReaders: new RegistryFieldReaders(store, scripts: null!, _formulas, ruleCompiler: null!, _clock))
            .HandleAsync(VersionId, "order", From, CancellationToken.None);
    }
}
