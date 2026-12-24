// tests/Ecr.Infrastructure.Tests/Persistence/PermitFieldRoleTests.FurtherHistory.cs
using Ecr.Application.Common;
using Ecr.Application.Registries.Rows;
using Ecr.Application.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>integ-permit-header-further-fields AC-4: the history of a permit names a changed field without a role.</summary>
public sealed partial class PermitFieldRoleTests
{
    /// <summary>Mutation: write the further fields past <c>RegistryEntryWriter.ApplyValuesAsync</c>, or rewrite unchanged ones - red.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task History_of_a_permit_names_the_changed_further_field()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithFurtherFieldsAsync(h);
        await using var create = await h.NextRequestAsync();
        var created = await create.CreatePermit.HandleAsync(New("R-1", new() { ["Note"] = "first", ["Copies"] = "3" }), default);
        await using var update = await h.NextRequestAsync();
        await update.UpdatePermit.HandleAsync(created.Id, Change(created.RowVersion, "North", new() { ["Note"] = "second", ["Copies"] = "3" }), default);

        await using var read = await h.NextRequestAsync();
        var header = await (from t in read.Db.PermitTypeDefs.AsNoTracking()
                            join r in read.Db.RegistryDefs on t.HeaderRegistryDefId equals r.Id
                            where t.Code == TypeCode
                            select r.Code).SingleAsync();
        var access = Substitute.For<IAccessDecisionService>();
        var profile = new AccessBuilder { UserId = h.UserId }.Permission(GetRegistryEntryHistoryHandler.Permission).Build();
        access.BuildProfileAsync(h.UserId, Arg.Any<CancellationToken>()).Returns(profile);

        var history = await new GetRegistryEntryHistoryHandler(read.Registries, read.RowsQuery, access, read.User)
            .HandleAsync(header, created.Id, new CursorRequest(), default);
        // The known dates the request leaves empty also have rows (nothing before, nothing after); the unchanged Copies has none.
        var change = Assert.Single(history.Items, i => i.Kind == GetRegistryEntryHistoryHandler.ValueChanged && i.Field is "Note" or "Copies");
        Assert.Equal(("Note", "first", "second", h.UserId), (change.Field, change.OldValue, change.NewValue, change.ByUserId));
    }
}
