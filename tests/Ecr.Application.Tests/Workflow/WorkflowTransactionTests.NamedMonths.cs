// tests/Ecr.Application.Tests/Workflow/WorkflowTransactionTests.NamedMonths.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Application.Tests.Documents;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>A refusal of a submission or an approval names a month only to a person whose role reaches it, of the document or of its source.</summary>
public sealed partial class WorkflowTransactionTests
{
    private const int NextMonth = PeriodKeyValue + 1;
    private const long SourceOfDocument = 900_000_001;

    /// <summary>
    /// A publish keeps failing for two months. The own document and the source are limited separately, so that the limits of one are not
    /// taken for the other.
    /// </summary>
    [Theory]
    [InlineData(false, true, NextMonth, PeriodKeyValue, "publishFailingNoRight", true)]
    [InlineData(false, true, PeriodKeyValue, NextMonth, "publishFailingHidden", false)]
    [InlineData(true, true, PeriodKeyValue, NextMonth, "publishSourceFailing", true)]
    [InlineData(true, true, NextMonth, PeriodKeyValue, "publishSourceFailingMonthsHidden", false)]
    [InlineData(true, false, NextMonth, NextMonth, "publishSourceFailingHidden", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-named-months-by-right")]
    public async Task Failing_publish_names_only_months_the_person_sees(
        bool ofSource, bool opensSource, int ownUntil, int sourceUntil, string key, bool named)
    {
        var gate = CascadeGate(CascadePendingReason.PublishedMethodology);
        gate.GetPublishHoldAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new PublishHold(
            7, "Flaring", 5, Now, 10, [PeriodKeyValue, NextMonth], ofSource ? "P1 / SRC" : null, ofSource ? SourceOfDocument : null));

        var draft = await ArrangeAsync().ConfigureAwait(true);
        await using (var db = CreateContext())
        {
            Check(await Assert.ThrowsAsync<BusinessRuleException>(
                () => Submit(draft, db, Limited(Access(), draft, ownUntil, sourceUntil, opensSource), cascadeGate: gate)
                    .HandleAsync(draft.DocumentId, draft.SheetDefId, PeriodKeyValue, CancellationToken.None)).ConfigureAwait(true));
        }

        var submitted = await ArrangeAsync(submitted: true).ConfigureAwait(true);
        await using (var db = CreateContext())
        {
            Check(await Assert.ThrowsAsync<BusinessRuleException>(
                () => new ApproveSheetHandler(
                        new WorkflowStore(db), Limited(AccessAt(Step(2, null)), submitted, ownUntil, sourceUntil, opensSource), new UnitOfWork(db),
                        Approver(), new TestClock(Now), new AuditWriter(db), WithSheet(submitted), cascadeGate: gate)
                    .HandleAsync(submitted.DocumentId, submitted.SheetDefId, PeriodKeyValue, true, null, CancellationToken.None)).ConfigureAwait(true));
        }

        void Check(BusinessRuleException error)
        {
            AssertCascadeRefusal(error, $"err.ECR-SUB-4221.{key}");
            Assert.Equal(named ? "2026-01, 2026-02" : null, error.Details!.GetValueOrDefault("months"));
            Assert.Equal(ofSource && opensSource ? "P1 / SRC" : null, error.Details!.GetValueOrDefault("sourceDocument"));
        }
    }

    /// <summary>Another month of the sheet is busy during the submission or the approval: it is named only to a person who sees it.</summary>
    [Theory]
    [InlineData(false, NextMonth, "otherMonthBusy", true)]
    [InlineData(false, PeriodKeyValue, "otherMonthBusyHidden", false)]
    [InlineData(true, NextMonth, "otherMonthBusy", true)]
    [InlineData(true, PeriodKeyValue, "otherMonthBusyHidden", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-named-months-by-right")]
    public async Task Busy_other_month_is_named_only_to_a_person_who_sees_it(bool approval, int until, string key, bool named)
    {
        var world = await ArrangeAsync(submitted: approval).ConfigureAwait(true);
        var month = NextMonth.ToString(CultureInfo.InvariantCulture);
        var busy = new ConcurrencyConflictException(
            ErrorCodes.SheetBusy, $"Month {month} is busy.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-4091.otherMonthBusy",
                ["month"] = "02.2026",
                ["sheetDefId"] = world.SheetDefId.ToString(CultureInfo.InvariantCulture),
                ["periodKey"] = month,
            });
        var recalculation = Substitute.For<ISubmitRecalculation>();
        recalculation.RecalculateSheetForSubmitAsync(default, default, default, default, default)
            .ReturnsForAnyArgs<Task<IReadOnlyList<FormulaErrorCell>>>(_ => throw busy);

        await using var db = CreateContext();
        var access = Limited(approval ? AccessAt(Step(2, null)) : Access(), world, until, until, opensSource: true);
        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => approval
            ? new ApproveSheetHandler(
                    new WorkflowStore(db), access, new BusyUnitOfWork(busy), Approver(), new TestClock(Now), new AuditWriter(db), WithSheet(world))
                .HandleAsync(world.DocumentId, world.SheetDefId, PeriodKeyValue, true, null, CancellationToken.None)
            : Submit(world, db, access, recalculation: recalculation)
                .HandleAsync(world.DocumentId, world.SheetDefId, PeriodKeyValue, CancellationToken.None)).ConfigureAwait(true);

        Assert.Equal((ErrorCodes.SheetBusy, $"err.ECR-DOC-4091.{key}"), (error.ErrorCode, error.Details!["messageKey"]));
        Assert.Equal(named ? "02.2026" : null, error.Details!.GetValueOrDefault("month"));
        Assert.Equal(named ? month : null, error.Details!.GetValueOrDefault("periodKey"));
        Assert.Equal(named, error.Message.Contains(month, StringComparison.Ordinal));
    }

    /// <summary>The transaction of the approval ends with the refusal of the recalculation inside it.</summary>
    private sealed class BusyUnitOfWork(ConcurrencyConflictException busy) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken ct) => throw busy;

        public Task<IAsyncDisposable> BeginTransactionAsync(CancellationToken ct) => throw busy;

        public Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken ct) => Task.FromException(busy);
    }

    /// <summary>The document is known to have its sheet.</summary>
    private static IDocumentStore WithSheet(World world)
    {
        var documents = Documents(world);
        documents.HasSheetAsync(world.DocumentId, world.SheetDefId, Arg.Any<CancellationToken>()).Returns(true);
        documents.GetIncludedSheetIdsAsync(world.DocumentId, Arg.Any<CancellationToken>()).Returns([world.SheetDefId]);
        return documents;
    }

    /// <summary>A person whose role covers the months from January to the given one, of the document and of its source.</summary>
    private static IAccessDecisionService Limited(IAccessDecisionService access, World world, int ownUntil, int sourceUntil, bool opensSource)
    {
        var template = new TemplateBuilder { NextId = world.SheetDefId };
        template.Column(template.Table(template.Sheet("S"), "T"), "C");
        var snapshot = template.Build();
        DocumentReadScope Until(int month)
            => DocumentReadScope.For(NarrowedReader.Of(PeriodKeyValue, month), AccessBuilder.ProjectId, snapshot);

        access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(NarrowedReader.Of(PeriodKeyValue, ownUntil));
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => Until(call.ArgAt<long>(1) == SourceOfDocument ? sourceUntil : ownUntil));
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), SourceOfDocument, Arg.Any<CancellationToken>())
            .Returns(opensSource ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant));
        return access;
    }
}
