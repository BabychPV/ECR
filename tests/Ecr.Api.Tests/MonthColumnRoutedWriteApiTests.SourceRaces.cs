// tests/Ecr.Api.Tests/MonthColumnRoutedWriteApiTests.SourceRaces.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A source writes from October into a cell that is kept in November.</summary>
public sealed partial class MonthColumnRoutedWriteApiTests
{
    /// <summary>
    /// The source has read November; a person enters 42 there; the source writes. It is told of it, as it would be of a new version of a row of October, and 42
    /// stays with the person in the journal. In a batch the refusal is of the table that writes from October, not of the one of November, which goes through.
    /// </summary>
    /// <param name="stored">The value before; <c>null</c> - none.</param>
    /// <param name="batch">The table of November writes a cell of its own in the same batch.</param>
    /// <remarks>
    /// Mutations: no expected values for a source in <c>RouteForeignOwnersAsync</c> - 5 replaces 42; blame the instance that is named in <c>Culprit</c> - the
    /// table of November is refused too.
    /// </remarks>
    [Theory]
    [InlineData("7", false)]
    [InlineData(null, false)]
    [InlineData("7", true)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", NoChange)]
    public async Task A_source_does_not_write_over_what_a_person_has_entered_meanwhile_in_the_month_of_the_cell(string? stored, bool batch)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11], rowCount: 2).ConfigureAwait(true);
        var meanwhile = new BeforeTheCells();
        using var app = Routed(meanwhile.Watch);
        using var person = await EnterAsync(app, s.UserName).ConfigureAwait(true);
        if (stored is not null)
        {
            await SavedAsync(app, person, s, 202611, new Put("M11", stored)).ConfigureAwait(true);
        }

        var version = (await RowAsync(person, s, Oct).ConfigureAwait(true)).GetProperty("rowVersion").GetString()!;
        var beside = (await GetSliceAsync(person, s, 202611).ConfigureAwait(true)).GetProperty("rows").EnumerateArray()
            .First(r => r.GetProperty("rowKey").GetString() != s.RowKey);
        List<PatchCellsRequest> requests = [Of(Oct, s.RowKey, version, 5m)];
        if (batch)
        {
            requests.Add(Of(202611, beside.GetProperty("rowKey").GetString()!, beside.GetProperty("rowVersion").GetString()!, 3m));
        }

        meanwhile.Arm(() => SavedAsync(app, person, s, 202611, new Put("M11", "42")));
        IReadOnlyList<PatchCellsOutcome> outcomes;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(true);
            outcomes = await scope.ServiceProvider.GetRequiredService<PatchCellsHandler>().HandleManyAsync(requests, CancellationToken.None).ConfigureAwait(true);
        }

        Assert.True(meanwhile.Done);
        Assert.Equal(ErrorCodes.CellConflict, Assert.IsAssignableFrom<EcrException>(outcomes[0].Refusal).ErrorCode);
        Assert.All(outcomes.Skip(1), o => Assert.True(o.Refusal is null, o.Refusal?.ToString()));
        decimal[] left = batch ? [3m, 42m] : [42m];
        Assert.Equal(
            left,
            (await StoredAsync(s, "M11").ConfigureAwait(true)).Select(c => c.Value).Order());
        Assert.Equal((stored is null ? 1 : 2) + (batch ? 1 : 0), (await AuditPeriodsAsync(s, "M11").ConfigureAwait(true)).Count);

        PatchCellsRequest Of(int period, string rowKey, string rowVersion, decimal value)
            => new(InstanceOf(s, period), period, CellChangeOrigins.Integration, [new PatchRow(rowKey, rowVersion, [new PatchCell(s.ColumnCodes["M11"], value)])]);
    }
}
