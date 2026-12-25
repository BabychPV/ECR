// tests/Ecr.Api.Tests/RowWindowMapsApiTests.OneWriter.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// one-writer-of-a-cell: the time windows of the rows fill a whole column, a field mapping one row of it. Both on one column would write
/// the same cell in turn, so the second one is refused. Found by reading; green at the first run means that there is no such fault.
/// </summary>
public sealed partial class RowWindowMapsApiTests
{
    /// <summary>The second one is refused, whichever came first.</summary>
    /// <param name="windowFirst">The row windows were there first; otherwise the mapping.</param>
    /// <remarks>Suspected red in both cases: 201.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    public async Task A_column_takes_either_row_windows_or_a_field_mapping(bool windowFirst)
    {
        await using var stand = await ArrangeAsync();
        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage);

        HttpResponseMessage second;
        if (windowFirst)
        {
            await CreateAsync(manager, stand, stand.TargetA);
            second = await manager.PostAsJsonAsync(
                new Uri("/api/v1/entity-field-maps", UriKind.Relative),
                new
                {
                    sourceEntityId = stand.EntityId,
                    sourceField = "Flare.Month",
                    targetKind = "Column",
                    targetColumnDefId = stand.TargetA,
                    targetRowKey = "EF-1",
                    aggregation = "Sum",
                });
        }
        else
        {
            await using (var db = NewDb())
            {
                var map = EntityFieldMap.ToColumn(stand.EntityId, "Flare.Month", stand.TargetA);
                map.SetMaterialization("EF-1", AggregationKind.Sum);
                db.EntityFieldMaps.Add(map);
                await db.SaveChangesAsync();
            }

            second = await manager.PostAsJsonAsync(Maps, Body(stand, stand.TargetA));
        }

        Assert.True(
            second.StatusCode == HttpStatusCode.Conflict,
            $"Expected a refusal (409), got {(int)second.StatusCode}: {await second.Content.ReadAsStringAsync()}");
    }
}
