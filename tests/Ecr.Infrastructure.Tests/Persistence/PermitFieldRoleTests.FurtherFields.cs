// tests/Ecr.Infrastructure.Tests/Persistence/PermitFieldRoleTests.FurtherFields.cs
using Ecr.Application.Errors;
using Ecr.Application.Permits.Dto;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-permit-header-further-fields: header fields without a role are read, saved and renewed by what the type says about them.
/// </summary>
public sealed partial class PermitFieldRoleTests
{
    private static readonly string[] FurtherCodes = ["Note", "Copies", "Rate", "Signed", "Paper"];

    /// <summary>Mutation: leave the values of the request out in <c>CreatePermitHandler</c> or <c>UpdatePermitHandler</c> - red.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Fields_without_a_role_are_saved_read_cleared_and_kept()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithFurtherFieldsAsync(h);

        await using var create = await h.NextRequestAsync();
        var created = await create.CreatePermit.HandleAsync(
            New("R-1", new() { ["Note"] = " first ", ["Copies"] = "3", ["Rate"] = "0.1234567890123456", ["Signed"] = "2026-02-03", ["Paper"] = "true" }),
            default);
        Assert.Equal(FurtherCodes, created.Fields.Select(f => f.Code));
        Assert.Equal(["String", "Int", "Decimal", "Date", "Bool"], created.Fields.Select(f => f.DataType));
        Assert.Equal(["first", "3", "0.1234567890123456", "2026-02-03", "true"], created.Fields.Select(f => f.Value));

        // A client that says nothing about these fields does not lose them.
        await using var silent = await h.NextRequestAsync();
        var kept = await silent.UpdatePermit.HandleAsync(created.Id, Change(created.RowVersion, "South", null), default);
        Assert.Equal(("South", "first"), (kept.Location, kept.Fields[0].Value));

        await using var update = await h.NextRequestAsync();
        var updated = await update.UpdatePermit.HandleAsync(
            created.Id, Change(kept.RowVersion, "South", new() { ["Note"] = "second", ["Rate"] = null, ["Signed"] = " " }), default);
        Assert.Equal(["second", "3", null, null, "true"], updated.Fields.Select(f => f.Value));

        await using var stale = await h.NextRequestAsync();
        await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => stale.UpdatePermit.HandleAsync(created.Id, Change(kept.RowVersion, "South", new() { ["Note"] = "third" }), default));
        await using var read = await h.NextRequestAsync();
        Assert.Equal("second", (await read.GetPermit.HandleAsync(created.Id, null, default)).Fields[0].Value);
    }

    [Theory]
    [InlineData("Absent", "x", "fieldUnknown")]
    [InlineData("note", "x", "fieldUnknown")]
    [InlineData("Copies", "1.5", "fieldValueInvalid")]
    [InlineData("Rate", "1,5", "fieldValueInvalid")]
    [InlineData("Signed", "03.02.2026", "fieldValueInvalid")]
    [InlineData("Paper", "yes", "fieldValueInvalid")]
    [InlineData("Rate", "0.12345678901234567", "fieldNumberTooLong")]
    [InlineData("Rate", "1234567890123456789", "fieldNumberTooLong")]
    [InlineData("Rate", "123456789012345678.12345678901", "fieldNumberTooLong")]
    [InlineData("Copies", "-1234567890123456789", "fieldNumberTooLong")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Value_that_does_not_fit_the_field_is_refused_by_name(string code, string value, string key)
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithFurtherFieldsAsync(h);
        await using var create = await h.NextRequestAsync();
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => create.CreatePermit.HandleAsync(New("R-1", new() { [code] = value }), default));
        Assert.Equal(($"err.ECR-PRM-0422.{key}", code), (refused.Details!["messageKey"], refused.Details["item"]));
    }

    /// <summary>A field with a role has its own place in the request: the same value can't be given twice.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Field_with_a_role_is_neither_shown_nor_taken_as_a_further_one()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithOtherCodesAsync(h);
        await using var create = await h.NextRequestAsync();
        Assert.Empty((await create.CreatePermit.HandleAsync(New("R-1", null), default)).Fields);
        await using var twice = await h.NextRequestAsync();
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => twice.CreatePermit.HandleAsync(New("R-2", new() { ["Ref"] = "R-3" }), default));
        Assert.Equal("err.ECR-PRM-0422.fieldUnknown", refused.Details!["messageKey"]);
    }

    /// <summary>
    /// The type gets a required field while permits exist. A draft of the type changes nothing for them; after publishing every save asks
    /// for the value, and an ended permit, which can't be changed, is renewed with the value in the request. Mutation: drop the check of
    /// stored values in <c>PermitFurtherFields.AddTo</c>, or <c>takeOver</c> in the renewal - red.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Field_that_became_required_later_is_asked_for_and_a_renewal_takes_the_values_over()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithFurtherFieldsAsync(h);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(New("R-1", new() { ["Note"] = "kept", ["Copies"] = "2" }), default);
        await using var activate = await h.NextRequestAsync();
        await activate.ActivatePermit.HandleAsync(permit.Id, default);

        var draft = await DraftWithAsync(h, HeaderField("Decision", "String") with { Required = true });
        // The type shows its draft in the editor, and what a new permit is filled with is still the published version.
        Assert.Equal(FurtherCodes, draft.FurtherFields.Select(f => f.Code));
        await using var before = await h.NextRequestAsync();
        Assert.Equal(FurtherCodes, (await before.GetPermit.HandleAsync(permit.Id, null, default)).Fields.Select(f => f.Code));
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("the decision is required now", draft.RowVersion), default);

        await using var read = await h.NextRequestAsync();
        var current = await read.GetPermit.HandleAsync(permit.Id, null, default);
        Assert.Equal(("Decision", true, (string?)null), (current.Fields[^1].Code, current.Fields[^1].Required, current.Fields[^1].Value));

        await RequiresDecisionAsync(h, r => r.UpdatePermit.HandleAsync(permit.Id, Change(current.RowVersion, "North", null), default));
        await RequiresDecisionAsync(h, r => r.CreatePermit.HandleAsync(New("R-2", null), default));
        await RequiresDecisionAsync(h, r => r.RenewPermit.HandleAsync(permit.Id, null, default));

        await using var renew = await h.NextRequestAsync();
        var renewed = await renew.RenewPermit.HandleAsync(
            permit.Id, new RenewPermitRequest(null, new Dictionary<string, string?> { ["Decision"] = "D-1", ["Copies"] = "5" }), default);
        Assert.Equal(["kept", "5", null, null, null, "D-1"], renewed.Fields.Select(f => f.Value));
        await using var source = await h.NextRequestAsync();
        Assert.Equal("2", (await source.GetPermit.HandleAsync(permit.Id, null, default)).Fields[1].Value);
    }

    /// <summary>Reading asks the database the same number of times for 1 field and for 30; a save may only need more batches of rows.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Number_of_fields_does_not_multiply_the_commands()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        var one = await CountAsync(h, 0, 1, "R-1");
        var thirty = await CountAsync(h, 1, 30, "R-2");
        Assert.True(thirty.Read == one.Read, $"read: {one.Read} -> {thirty.Read}");
        Assert.True(thirty.Save <= one.Save + 2, $"save: {one.Save} -> {thirty.Save}");
    }

    /// <summary>Extends the type to the given number of fields and counts the commands of one save with all of them and of one read.</summary>
    private async Task<(int Save, int Read)> CountAsync(PermitHarness h, int has, int wanted, string number)
    {
        var draft = await DraftWithAsync(h, [.. Enumerable.Range(has, wanted - has).Select(i => HeaderField($"X{i}", "String"))]);
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("more fields for the count", draft.RowVersion), default);
        await using var create = await h.NextRequestAsync();
        var created = await create.CreatePermit.HandleAsync(New(number, null), default);

        var counter = new DbCommandCounter();
        await using var counted = await PermitHarness.CreateAsync(sql, h.Permissions, h.UserId, counter);
        var fields = Enumerable.Range(0, wanted).ToDictionary(i => $"X{i}", string? (i) => $"v{i}");
        await counted.UpdatePermit.HandleAsync(
            created.Id, new UpdatePermitRequest(created.RowVersion, number, "North", null, From, To, null, null, fields), default);
        var save = counter.Tally.Snapshot().Total;

        counter.Tally.Reset();
        await using var reading = await PermitHarness.CreateAsync(sql, h.Permissions, h.UserId, counter);
        Assert.Equal(wanted, (await reading.GetPermit.HandleAsync(created.Id, null, default)).Fields.Count(f => f.Value is not null));
        return (save, counter.Tally.Snapshot().Total);
    }

    private static async Task RequiresDecisionAsync(PermitHarness h, Func<PermitHarness, Task> action)
    {
        await using var request = await h.NextRequestAsync();
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => action(request));
        Assert.Equal(("err.ECR-PRM-0422.fieldsRequired", "Decision"), (refused.Details!["messageKey"], refused.Details["fields"]));
    }

    private CreatePermitRequest New(string number, Dictionary<string, string?>? fields)
        => new(TypeCode, number, "North", null, From, To, null, fields);

    private static UpdatePermitRequest Change(string rowVersion, string location, Dictionary<string, string?>? fields)
        => new(rowVersion, "R-1", location, null, From, To, null, null, fields);

    private async Task PublishWithFurtherFieldsAsync(PermitHarness h)
    {
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        var draft = await DraftWithAsync(
            h, HeaderField("Note", "String"), HeaderField("Copies", "Int"), HeaderField("Rate", "Decimal"), HeaderField("Signed", "Date"),
            HeaderField("Paper", "Bool"));
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("fields without a role", draft.RowVersion), default);
    }

    private async Task<PermitTypeDto> DraftWithAsync(PermitHarness h, params PermitTypeColumnDto[] added)
    {
        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        var last = opened.HeaderFields.Max(f => f.Order);
        await using var put = await h.NextRequestAsync();
        return await put.Replace.HandleAsync(
            TypeCode, Request(opened, [.. opened.HeaderFields, .. added.Select((f, i) => f with { Order = last + 1 + i })]), default);
    }
}
