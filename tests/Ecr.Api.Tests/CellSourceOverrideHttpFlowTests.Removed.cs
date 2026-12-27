// tests/Ecr.Api.Tests/CellSourceOverrideHttpFlowTests.Removed.cs
using System.Net;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Point 61: a cell whose binding is taken away keeps its last number, and a person can type over it.</summary>
public sealed partial class CellSourceOverrideHttpFlowTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_cell_whose_binding_is_taken_away_keeps_its_number_until_a_person_types()
    {
        var s = await ArrangeAsync(rows: 1, bound: [0], stored: [0], forbidden: []).ConfigureAwait(true);
        var manager = await NewUserAsync(s, GrantLevel.Manage, "Integration.Manage").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, manager).ConfigureAwait(true);
        _ = await ExpectAsync(
            app, HttpStatusCode.NoContent, client.DeleteAsync(new Uri($"/api/v1/cell-bindings/{s.Bindings[0]}", UriKind.Relative))).ConfigureAwait(true);
        Assert.Equal(StoredPi, await StoredAsync(s, s.RowKeys[0]).ConfigureAwait(true));

        // No reason: it is an ordinary input cell now.
        var version = await VersionAsync(client, s, s.RowKeys[0]).ConfigureAwait(true);
        _ = await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, s.RowKeys[0], "7", reason: null, version)).ConfigureAwait(true);

        Assert.Equal(7m, await StoredAsync(s, s.RowKeys[0]).ConfigureAwait(true));
        Assert.Null(await MarkAsync(s, s.RowKeys[0]).ConfigureAwait(true));
    }
}
