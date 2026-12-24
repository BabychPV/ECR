using Ecr.Application.Errors;
using Ecr.Application.Permits;
using Ecr.Application.Permits.Dto;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The header in the draft of a permit type: its fields and roles go through replace, publish, a new version and a copy.</summary>
public sealed partial class PermitFieldRoleTests
{
    private static readonly string[] InitialRoles =
        ["permit.number", "permit.location", "permit.issueDate", "permit.actualEnd", "report.form300", "report.form301", "report.form302", "report.tox"];

    /// <summary>Mutation: publish the header the system creates instead of the one of the draft - red.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task New_type_is_published_with_the_header_of_its_draft()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var created = await h.Create.HandleAsync(new CreatePermitTypeRequest(TypeCode, PermitFixtures.Name(TypeCode), "Air"), default);
        Assert.Equal(InitialRoles, created.HeaderFields.Select(f => f.SystemRole));
        Assert.Equal(["permit.number", "permit.actualEnd"], created.HeaderRoles.Where(r => r.Required).Select(r => r.Code));
        Assert.Equal(4, created.HeaderRoles.Count(r => r.ReportColumn));

        PermitTypeColumnDto[] header =
        [
            HeaderField("Ref_No", "String") with { Key = true, SystemRole = "permit.number" },
            HeaderField("Closed", "Date") with { SystemRole = "permit.actualEnd" },
            HeaderField("Note", "String"),
        ];
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(TypeCode, Request(created, header, Limits()), default);
        Assert.Equal(["Ref_No", "Closed", "Note"], draft.HeaderFields.Select(f => f.Code));
        await using var publish = await h.NextRequestAsync();
        var published = await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("first version of the type", draft.RowVersion), default);

        Assert.Equal("Closed", published.HeaderRoles.Single(r => r.Code == "permit.actualEnd").PublishedField);
        Assert.Equal(["Ref_No=permit.number", "Closed=permit.actualEnd", "Note="], await StoredHeaderAsync());

        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(new CreatePermitRequest(TypeCode, "R-1", null, null, From, To, null), default);
        Assert.Equal("R-1", permit.Number);
    }

    /// <summary>
    /// The end date moves to another field, and two flags exchange their roles. Mutation: assign the new roles without giving the old
    /// ones up first - the database refuses the exchange.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Moved_and_exchanged_roles_are_read_from_the_new_fields_after_publishing()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(new CreatePermitRequest(TypeCode, "R-1", "North", Issued, From, To, Flags), default);

        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        string FieldOf(string role) => opened.HeaderFields.Single(f => f.SystemRole == role).Code;
        var (first, second, end) = (FieldOf("report.form300"), FieldOf("report.form301"), FieldOf("permit.actualEnd"));
        var next = WithRole([.. opened.HeaderFields, HeaderField("Extended", "Date")], "permit.actualEnd", "Extended")
            .Select(f => f.Code == first ? f with { SystemRole = "report.form301" } : f.Code == second ? f with { SystemRole = "report.form300" } : f)
            .ToList();
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(TypeCode, Request(opened, next), default);
        Assert.Equal(end, draft.HeaderRoles.Single(r => r.Code == "permit.actualEnd").PublishedField);

        await using var before = await h.NextRequestAsync();
        Assert.Equal((true, false), await FlagsAsync(before));
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("the roles move to other fields", draft.RowVersion), default);

        await using var after = await h.NextRequestAsync();
        Assert.Equal((false, true), await FlagsAsync(after));
        await using var update = await h.NextRequestAsync();
        await update.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(permit.RowVersion, "R-1", "North", Issued, From, To, new DateOnly(2026, 9, 1), null), default);
        await using var db = sql.CreateContext();
        var stored = await (from v in db.RegistryValues.AsNoTracking()
                            join f in db.RegistryFieldDefs on v.RegistryFieldDefId equals f.Id
                            where v.RegistryEntryId == permit.Id && v.ValueDate == new DateTime(2026, 9, 1)
                            select f.Code).ToListAsync();
        Assert.Equal(["Extended"], stored);

        async Task<(bool, bool)> FlagsAsync(PermitHarness request)
        {
            var flags = (await request.GetPermit.HandleAsync(permit.Id, null, default)).ReportingFlags;
            return (flags.Form300, flags.Form301);
        }
    }

    /// <summary>A client (or the system) that says nothing about the header does not lose what the draft has.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Request_without_the_header_keeps_the_header_of_the_draft_and_a_copy_takes_it_too()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(TypeCode, Request(opened, [.. opened.HeaderFields, HeaderField("Note", "String")]), default);

        await using var silent = await h.NextRequestAsync();
        var kept = await silent.Replace.HandleAsync(TypeCode, Request(draft, header: null), default);
        Assert.Equal([.. opened.HeaderFields.Select(f => f.Code), "Note"], kept.HeaderFields.Select(f => f.Code));

        await using var copy = await h.NextRequestAsync();
        var copied = await copy.Create.HandleAsync(
            new CreatePermitTypeRequest($"C{TypeCode}", PermitFixtures.Name("Copy"), "Air", TypeCode), default);
        Assert.Equal(kept.HeaderFields.Select(f => (f.Code, f.SystemRole)), copied.HeaderFields.Select(f => (f.Code, f.SystemRole)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Published_field_is_not_removed_and_a_version_without_a_required_role_is_not_published()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);

        await using var remove = await h.NextRequestAsync();
        var removed = await Assert.ThrowsAsync<BusinessRuleException>(
            () => remove.Replace.HandleAsync(TypeCode, Request(opened, [.. opened.HeaderFields.Where(f => f.SystemRole != "permit.location")]), default));
        Assert.Equal("err.ECR-PRM-0422.headerFieldRemoved", removed.Details!["messageKey"]);

        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(TypeCode, Request(opened, WithRole(opened.HeaderFields, "permit.actualEnd", null)), default);
        await using var publish = await h.NextRequestAsync();
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("without the end date role", draft.RowVersion), default));
        Assert.Equal("err.ECR-PRM-0422.headerRoleRequired", refused.Details!["messageKey"]);
        Assert.Equal("permit.actualEnd", refused.Details["role"]);
        Assert.Contains(await StoredHeaderAsync(), f => f.EndsWith("=permit.actualEnd", StringComparison.Ordinal));
    }

    private static ReplacePermitTypeRequest Request(
        PermitTypeDto type, IReadOnlyList<PermitTypeColumnDto>? header, params PermitTypeTableDto[] tables)
        => new(type.RowVersion, type.NameL10n, type.Category, tables.Length > 0 ? tables : type.Tables, type.Rules, header);

    /// <summary>The role leaves its field and goes to the given one; <c>null</c> - to none.</summary>
    private static List<PermitTypeColumnDto> WithRole(IReadOnlyList<PermitTypeColumnDto> fields, string role, string? code)
        => [.. fields.Select(f => f.Code == code ? f with { SystemRole = role } : f.SystemRole == role ? f with { SystemRole = null } : f)];

    private static PermitTypeTableDto Limits() => new("Limits", PermitFixtures.Name("Limits"), 1, [Column("Name", key: true, 1)], []);

    private static PermitTypeColumnDto HeaderField(string code, string type) => Column(code, key: false, 1) with { DataType = type };

    private async Task<List<string>> StoredHeaderAsync()
    {
        await using var db = sql.CreateContext();
        return await (from t in db.PermitTypeDefs.AsNoTracking()
                      join f in db.RegistryFieldDefs on t.HeaderRegistryDefId equals f.RegistryDefId
                      where t.Code == TypeCode
                      orderby f.Ordinal
                      select f.Code + "=" + (f.SystemRole ?? string.Empty)).ToListAsync();
    }
}
