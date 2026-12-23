// tests/Ecr.Application.Tests/Documents/PatchCellsTests.ClearRequired.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>fx-clear-required-cell: the value of a required column can be replaced, not removed.</summary>
public sealed partial class PatchCellsTests
{
    private async Task RequireVolumeAsync(CellValueData? stored, bool text = false)
    {
        var column = (await _metadata.GetAsync(2, CancellationToken.None)).ColumnsById[VolumeColumnId];
        column.SetRequired(true);
        if (text)
        {
            typeof(ColumnDef).GetProperty(nameof(ColumnDef.DataType))!.SetValue(column, CellDataType.String);
        }

        _cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
              .Returns(stored is null
                  ? new Dictionary<CellAddress, CellValueData>()
                  : new Dictionary<CellAddress, CellValueData>
                  {
                      [new CellAddress(new PeriodKey(Period), 1001L, VolumeColumnId)] = stored,
                  });
    }

    private Task<PatchCellsResponse> SendVolumeAsync(object? value, bool isEmpty = false)
        => Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", value, IsEmpty: isEmpty)])),
            CancellationToken.None);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "fx-clear-required-cell")]
    [InlineData(false, null, false)]
    [InlineData(false, null, true)]
    [InlineData(true, null, false)]
    [InlineData(true, "", false)]
    [InlineData(true, "  ", false)]
    [InlineData(true, null, true)]
    public async Task Stored_value_of_a_required_column_is_not_removed_whatever_empty_is_sent_as(
        bool text, string? value, bool isEmpty)
    {
        await RequireVolumeAsync(
            text ? new CellValueData { ValueString = "five" } : new CellValueData { ValueNumeric = 5m }, text);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => SendVolumeAsync(value, isEmpty));

        Assert.Equal("ECR-CELL-0422", refused.ErrorCode);
        Assert.Equal("err.ECR-CELL-0422.validationBlocked", refused.Details!["messageKey"]);
        Assert.Contains("Volume", System.Text.Json.JsonSerializer.Serialize(refused.Details["cells"]), StringComparison.Ordinal);
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A row that is still being filled in: a cell that never had a value may stay without one.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "fx-clear-required-cell")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_cell_of_a_required_column_may_stay_empty(bool newRow)
    {
        await RequireVolumeAsync(stored: null);
        _rows.CreateRowsAsync(default, default, default!, default, default).ReturnsForAnyArgs([1002L]);

        await Handler().HandleAsync(
            Request(newRow
                ? new PatchRow("NEW1", null, [new PatchCell("Volume", null)])
                : new PatchRow("7001001", "0x0A", [new PatchCell("Volume", null)])),
            CancellationToken.None);
    }

    /// <summary>A collection keeps its present behaviour: a source that has no value any more removes the cell.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "fx-clear-required-cell")]
    public async Task Integration_still_removes_the_value_of_a_required_column()
    {
        await RequireVolumeAsync(new CellValueData { ValueNumeric = 5m });
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessProfile
        {
            CacheKey = "p1", UserId = 9, SecurityStamp = "s", IsIntegrationWriter = true,
            Permissions = new HashSet<string> { "Registry.View", "Document.View" }, Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(), RoleIds = new HashSet<int>(), OwnerScopedProjectIds = new HashSet<int>(),
        });

        await SendVolumeAsync(null);

        await _cells.Received(1).ApplyAsync(Arg.Is<CellChangeSet>(c => c.Deletes.Count == 1), Arg.Any<CancellationToken>());
    }
}
