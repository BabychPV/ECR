using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// fx-common-column-added-mid-year: a month was submitted, then its document moved to a version with a new required column. The
/// submission never asked for the column, so the approval does and names it: an approved month without a required value could not be
/// repaired afterwards.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait("Requirement", "fx-common-column-added-mid-year")]
public sealed class RequiredAddedAfterSubmissionTests
{
    private const long Document = 7;
    private const long Instance = 70;
    private const long Snapshot = 17;
    private static readonly PeriodKey Period = new(202609);

    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly IWorkflowStore _workflow = Substitute.For<IWorkflowStore>();

    /// <summary>MUTATION: return nothing from <c>RequiredAddedAfterSubmissionAsync</c> - red; ask for every required column - red.</summary>
    [Fact]
    public async Task The_empty_new_column_is_named_and_the_old_one_is_not_asked_again()
    {
        var (refresh, sheet) = Arrange(addedRequired: true, addedDefault: null, addedValue: null);

        var message = Assert.Single(await MessagesAsync(refresh, sheet));

        Assert.Equal(("ADDED", "R1"), (message.ColumnCode, message.RowKey));
    }

    [Theory]
    [InlineData(true, null, 5)] // filled
    [InlineData(true, "3", null)] // the default fills it, as at a submission
    [InlineData(false, null, null)] // not required
    public async Task Nothing_is_missing(bool required, string? byDefault, int? value)
    {
        var (refresh, sheet) = Arrange(required, byDefault, value);

        Assert.Empty(await MessagesAsync(refresh, sheet));
    }

    /// <summary>A sheet submitted in the version it has: its submission has asked for everything, so nothing more is read.</summary>
    [Fact]
    public async Task A_sheet_that_did_not_move_is_not_asked()
    {
        var (refresh, sheet) = Arrange(addedRequired: true, addedDefault: null, addedValue: null);
        _workflow.GetLatestSnapshotKeyAsync(default, default, default, default).ReturnsForAnyArgs((Snapshot, "other"));

        Assert.Empty(await MessagesAsync(refresh, sheet));
        await _rows.DidNotReceiveWithAnyArgs().GetRowIdsBatchAsync(default!, default, default);
    }

    private static async Task<IReadOnlyList<Ecr.Application.Validation.ValidationMessage>> MessagesAsync(ApprovalSnapshotRefresh refresh, int sheet)
    {
        await refresh.RefreshAsync(Document, sheet, Period, userId: 5, DateTime.UtcNow, CancellationToken.None);
        return await refresh.RequiredAddedAfterSubmissionAsync(Period, "en", CancellationToken.None);
    }

    private (ApprovalSnapshotRefresh Refresh, int SheetDefId) Arrange(bool addedRequired, string? addedDefault, int? addedValue)
    {
        var before = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        before.Column(before.Table(before.Sheet("S"), "T"), "OLD").SetRequired(true);

        var after = new TemplateBuilder { TemplateVersionId = 2, NextId = 200 };
        var sheet = after.Sheet("S");
        var table = after.Table(sheet, "T");
        after.Column(table, "OLD").SetRequired(true); // empty as well: the submission let it pass, or an approver emptied it
        var added = after.Column(table, "ADDED");
        added.SetRequired(addedRequired);
        added.SetPresentation(addedDefault, displayFormat: null, styleId: null);

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(1, Arg.Any<CancellationToken>()).Returns(before.Build());
        metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(after.Build());

        _rows.GetTableInstancesAsync(default, default, default).ReturnsForAnyArgs([new TableInstanceRef(Instance, Document, table.Id, 2, Period.Value)]);
        _rows.GetRowIdsBatchAsync(default!, default, default).ReturnsForAnyArgs(
            new Dictionary<long, IReadOnlyDictionary<string, long>> { [Instance] = new Dictionary<string, long> { ["R1"] = 1 } });
        IReadOnlyList<CellRecord> cells = addedValue is { } value
            ? [new CellRecord(new CellAddress(Period, 1, added.Id), table.Id, new CellValueData { ValueNumeric = value })]
            : [];
        _cells.ReadSlicesAsync(default!, default, default)
            .ReturnsForAnyArgs(new Dictionary<long, IReadOnlyList<CellRecord>> { [Instance] = cells });

        // The submission was taken in version 1; on the sheet of version 2 there is none.
        _workflow.GetLatestSnapshotKeyAsync(default, default, default, default).ReturnsForAnyArgs(((long, string)?)null);
        _workflow.FindLatestSnapshotOfSheetCodeAsync(default, default!, default, default, default).ReturnsForAnyArgs((Snapshot, 1));
        _workflow.GetSnapshotPayloadAsync(Snapshot, Arg.Any<CancellationToken>()).Returns("[]");

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetValuesAsync(default, default).ReturnsForAnyArgs(new Dictionary<int, DocumentHeaderValueData>());

        return (
            new ApprovalSnapshotRefresh(
                Substitute.For<ISheetEditGate>(), _cells, _rows, Substitute.For<IDocumentStore>(), metadata, headers, _workflow,
                Substitute.For<ISubmitRecalculation>()),
            sheet.Id);
    }
}
