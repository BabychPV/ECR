// tests/Ecr.Infrastructure.Tests/Persistence/PermitFieldRoleTests.FurtherRights.cs
using Ecr.Application.Errors;
using Ecr.Application.Permits.Dto;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>integ-permit-header-further-fields, AC-3: fields without a role behave as the known fields of the header.</summary>
public sealed partial class PermitFieldRoleTests
{
    /// <summary>
    /// Decision of 23.12: a report shows the header of a permit as it is now, so an approved month refuses no change of the header, neither
    /// of a known field nor of a further one. The approved month itself still belongs to the same permit.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Approved_month_treats_a_further_field_as_a_known_one()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithFurtherFieldsAsync(h);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(
            new CreatePermitRequest(TypeCode, "R-1", "North", Issued, From, To, Flags, new Dictionary<string, string?> { ["Note"] = "first" }), default);
        await using var activate = await h.NextRequestAsync();
        var active = await activate.ActivatePermit.HandleAsync(permit.Id, default);
        var subject = await StreamAsync((await h.Get.HandleAsync(TypeCode, default)).HeaderFields.Single(f => f.SystemRole == "report.form300").Code);
        Assert.Equal("R-1", await ReportedPermitAsync(subject));

        await using var known = await h.NextRequestAsync();
        var moved = await known.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(active.RowVersion, "R-1", "South", Issued, From, To, null, Flags), default);
        Assert.Equal(("South", "first"), (moved.Location, moved.Fields[0].Value));

        await using var further = await h.NextRequestAsync();
        var noted = await further.UpdatePermit.HandleAsync(
            permit.Id,
            new UpdatePermitRequest(
                moved.RowVersion, "R-1", "South", Issued, From, To, null, Flags, new Dictionary<string, string?> { ["Note"] = "second" }),
            default);
        Assert.Equal(("South", "second"), (noted.Location, noted.Fields[0].Value));
        Assert.Equal("R-1", await ReportedPermitAsync(subject));
    }

    /// <summary>Who may only read sees the values and changes neither a known field nor a further one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Right_to_read_only_shows_further_fields_and_saves_none()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithFurtherFieldsAsync(h);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(New("R-1", new() { ["Note"] = "first" }), default);

        await using var reader = await PermitHarness.CreateAsync(sql, ["Registry.View"], h.UserId);
        Assert.Equal("first", (await reader.GetPermit.HandleAsync(permit.Id, null, default)).Fields[0].Value);
        await Assert.ThrowsAsync<AccessDeniedException>(
            () => reader.UpdatePermit.HandleAsync(permit.Id, Change(permit.RowVersion, "South", null), default));
        await using var again = await PermitHarness.CreateAsync(sql, ["Registry.View"], h.UserId);
        await Assert.ThrowsAsync<AccessDeniedException>(
            () => again.UpdatePermit.HandleAsync(permit.Id, Change(permit.RowVersion, "North", new() { ["Note"] = "second" }), default));

        await using var read = await h.NextRequestAsync();
        var kept = await read.GetPermit.HandleAsync(permit.Id, null, default);
        Assert.Equal(("North", "first", permit.RowVersion), (kept.Location, kept.Fields[0].Value, kept.RowVersion));
    }
}
