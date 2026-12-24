// tests/Ecr.Infrastructure.Tests/Persistence/PermitFieldRoleTests.FurtherLifecycle.cs
using Ecr.Application.Errors;
using Ecr.Application.Permits.Dto;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A header field became required after permits were made: a draft is not activated without it, an active permit can still be ended.</summary>
public sealed partial class PermitFieldRoleTests
{
    private const string Required = "Decision number (Decision)";

    /// <summary>Mutation: drop <c>RequireFilled</c> in <c>ActivatePermitHandler</c> - the draft becomes active with a gap.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Draft_with_an_empty_required_field_is_not_activated_and_the_refusal_names_the_field()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithFurtherFieldsAsync(h);
        await using var create = await h.NextRequestAsync();
        var draft = await create.CreatePermit.HandleAsync(New("R-1", null), default);
        await RequireDecisionInTypeAsync(h);

        await using var activate = await h.NextRequestAsync();
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => activate.ActivatePermit.HandleAsync(draft.Id, default));
        Assert.Equal(("err.ECR-PRM-0422.fieldsRequired", Required), (refused.Details!["messageKey"], refused.Details["fields"]));
        await using var read = await h.NextRequestAsync();
        var kept = await read.GetPermit.HandleAsync(draft.Id, null, default);
        Assert.Equal("Draft", kept.Status);

        await using var update = await h.NextRequestAsync();
        await update.UpdatePermit.HandleAsync(draft.Id, Change(kept.RowVersion, "North", new() { ["Decision"] = "D-1" }), default);
        await using var again = await h.NextRequestAsync();
        Assert.NotEqual("Draft", (await again.ActivatePermit.HandleAsync(draft.Id, default)).Status);
    }

    /// <summary>Mutation: end the permit without <c>keepStoredGaps</c> - refused, and the permit could not be ended at all.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Active_permit_is_ended_although_a_field_became_required_later()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithFurtherFieldsAsync(h);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(New("R-1", new() { ["Note"] = "kept" }), default);
        await using var activate = await h.NextRequestAsync();
        await activate.ActivatePermit.HandleAsync(permit.Id, default);
        await RequireDecisionInTypeAsync(h);

        await using var end = await h.NextRequestAsync();
        var ended = await end.EndPermit.HandleAsync(permit.Id, new EndPermitRequest("closed early in the test", null), default);
        Assert.NotNull(ended.ActualEnd);
        Assert.Equal(("kept", (string?)null), (ended.Fields[0].Value, ended.Fields[^1].Value));
    }

    /// <summary>The only way with permits in place: a new field is added optional (<c>newFieldRequired</c>), then it is made required.</summary>
    private async Task RequireDecisionInTypeAsync(PermitHarness h)
    {
        var added = await DraftWithAsync(h, HeaderField("Decision", "String") with { NameL10n = PermitFixtures.Name("Decision number") });
        await PublishAsync(h, added);
        await MakeDecisionRequiredAsync(h);
    }

    private async Task MakeDecisionRequiredAsync(PermitHarness h)
    {
        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        await using var put = await h.NextRequestAsync();
        await PublishAsync(h, await put.Replace.HandleAsync(
            TypeCode, Request(opened, [.. opened.HeaderFields.Select(f => f.Code == "Decision" ? f with { Required = true } : f)]), default));
    }

    private async Task PublishAsync(PermitHarness h, PermitTypeDto draft)
    {
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("the header changes in the test", draft.RowVersion), default);
    }
}
