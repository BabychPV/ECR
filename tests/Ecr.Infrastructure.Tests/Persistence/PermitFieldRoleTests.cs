// tests/Ecr.Infrastructure.Tests/Persistence/PermitFieldRoleTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Permits;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-permit-field-roles (human 21.12, no hard-coding): the number, the location, the dates and the report flags of a permit
/// are found by the role of the header field, whatever the codes of the fields are.
/// </summary>
/// <remarks>
/// The type is published in the usual way, then every header field gets a code the application has never seen. Mutation proof:
/// look one field up by its former code again (<c>PermitHeaderRoles</c>) - the lifecycle test goes red.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class PermitFieldRoleTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly DateOnly From = new(2026, 1, 1);
    private static readonly DateOnly To = new(2027, 1, 1);
    private static readonly DateOnly Issued = new(2025, 12, 20);
    private static readonly PermitReportingFlags Flags = new(true, false, true, false);

    /// <summary>Codes of the test type in the order of the header fields.</summary>
    private static readonly string[] OtherCodes = ["Ref", "Place", "Given", "Closed", "Rep_A", "Rep_B", "Rep_C", "Rep_D"];

    private readonly string _tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    private string TypeCode => $"FR{_tag}";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Permit_of_a_type_with_other_field_codes_is_created_changed_ended_renewed_and_listed()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var headerId = await PublishWithOtherCodesAsync(h);

        await using var create = await h.NextRequestAsync();
        var created = await create.CreatePermit.HandleAsync(
            new CreatePermitRequest(TypeCode, "R-1", "North", Issued, From, To, Flags), default);
        Assert.Equal(("R-1", "North", (DateOnly?)Issued), (created.Number, created.Location, created.IssueDate));
        Assert.Equal(Flags, created.ReportingFlags);
        Assert.Equal("R-1", await StoredTextAsync(headerId, created.Id, "Ref"));

        await using var update = await h.NextRequestAsync();
        var updated = await update.UpdatePermit.HandleAsync(
            created.Id, new UpdatePermitRequest(created.RowVersion, "R-2", "South", Issued, From, To, null, Flags), default);
        Assert.Equal(("R-2", "South"), (updated.Number, updated.Location));

        await using var activate = await h.NextRequestAsync();
        Assert.Equal("Active", (await activate.ActivatePermit.HandleAsync(created.Id, default)).Status);

        await using var end = await h.NextRequestAsync();
        var endDate = new DateOnly(2026, 10, 1);
        var ended = await end.EndPermit.HandleAsync(created.Id, new EndPermitRequest("closed early in the test", endDate), default);
        Assert.Equal(((DateOnly?)endDate, "Expired"), (ended.ActualEnd, ended.Status));

        await using var renew = await h.NextRequestAsync();
        var renewed = await renew.RenewPermit.HandleAsync(created.Id, null, default);
        Assert.Equal(("R-2", "South", Flags), (renewed.Number, renewed.Location, renewed.ReportingFlags));

        await using var list = await h.NextRequestAsync();
        var page = await list.ListPermits.HandleAsync(new CursorRequest(10), TypeCode, null, "south", null, default);
        Assert.Equal(["R-2", "R-2"], page.Items.Select(i => i.Number));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Permit_is_chosen_by_facility_when_the_location_field_has_another_code()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var headerId = await PublishWithOtherCodesAsync(h);
        var permitId = await SeedActiveAsync(h, headerId);

        await using var read = await h.NextRequestAsync();
        var resolver = new PermitResolver(read.Registries);
        var byFacility = await resolver.ResolveAsync(
            new PermitResolveRequest(headerId, PermitSelectionRule.ByFacilityPeriodEnd, new DateOnly(2026, 3, 31), ["North"], null), default);
        Assert.Equal((permitId, "R-9"), (byFacility.EntryId, byFacility.Number));

        var fromHeader = await resolver.ResolveAsync(
            new PermitResolveRequest(headerId, PermitSelectionRule.FromHeaderLookup, new DateOnly(2026, 3, 31), [], permitId), default);
        Assert.Equal((permitId, "R-9"), (fromHeader.EntryId, fromHeader.Number));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Publishing_the_type_again_keeps_the_codes_and_adds_no_second_field()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var headerId = await PublishWithOtherCodesAsync(h);

        await using var open = await h.NextRequestAsync();
        var draft = await open.OpenVersion.HandleAsync(TypeCode, default);
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("second version of the type", draft.RowVersion), default);

        await using var read = await h.NextRequestAsync();
        var header = (await read.Registries.FindDefinitionByIdAsync(headerId, default))!;
        Assert.Equal(OtherCodes, header.Fields.OrderBy(f => f.Ordinal).Select(f => f.Code));

        var shown = await read.Get.HandleAsync(TypeCode, default);
        Assert.Equal(OtherCodes, shown.HeaderFields.Select(f => f.Code));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Value_without_a_field_of_its_role_is_refused_until_the_role_is_given_in_the_type()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE f SET f.SystemRole = NULL
                  FROM cfg.RegistryFieldDef AS f JOIN cfg.PermitTypeDef AS t ON t.HeaderRegistryDefId = f.RegistryDefId
                 WHERE t.Code = {TypeCode} AND f.SystemRole = {PermitFieldRoles.Location}
                """);
        }

        Assert.Equal("consistency.finding.FIELD_ROLE_MISSING", await FindingKeyAsync(PermitFieldRoles.Location));

        await using var refused = await h.NextRequestAsync();
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => refused.CreatePermit.HandleAsync(
            new CreatePermitRequest(TypeCode, "R-1", "North", null, From, To, null), default));
        Assert.Equal("err.ECR-PRM-0422.headerRoleMissing", error.Details!["messageKey"]);
        Assert.Equal((PermitFieldRoles.Location, $"PRM_{TypeCode}"), (error.Details["role"], error.Details["registryCode"]));

        // Nothing to lose - nothing to refuse.
        await using var empty = await h.NextRequestAsync();
        Assert.Null((await empty.CreatePermit.HandleAsync(new CreatePermitRequest(TypeCode, "R-2", null, null, From, To, null), default)).Location);

        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        Assert.Null(opened.HeaderRoles.Single(r => r.Code == PermitFieldRoles.Location).PublishedField);
        var location = opened.HeaderFields.Single(f => f.Order == 2);
        await using var change = await h.NextRequestAsync();
        var draft = await change.Replace.HandleAsync(TypeCode, Request(opened, WithRole(opened.HeaderFields, PermitFieldRoles.Location, location.Code)), default);
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("give the role back to the field", draft.RowVersion), default);

        Assert.Null(await FindingKeyAsync(PermitFieldRoles.Location));
        await using var create = await h.NextRequestAsync();
        Assert.Equal("North", (await create.CreatePermit.HandleAsync(
            new CreatePermitRequest(TypeCode, "R-3", "North", null, From, To, null), default)).Location);
    }

    /// <summary>
    /// Review of 24.12 (H1): the database ignores case, so the one-time fill also gives a role to <c>Substance_Code</c> of a permit
    /// table. The type stays editable and the column keeps the role.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Type_whose_column_got_a_registry_role_from_the_upgrade_is_changed_and_published()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var created = await h.Create.HandleAsync(new CreatePermitTypeRequest(TypeCode, PermitFixtures.Name(TypeCode), "Air"), default);
        var limits = new PermitTypeTableDto("Limits", PermitFixtures.Name("Limits"), 1, [Column("Substance_Code", key: true, 1)], []);
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(
            TypeCode, new ReplacePermitTypeRequest(created.RowVersion, PermitFixtures.Name(TypeCode), "Air", [limits], []), default);
        await using var first = await h.NextRequestAsync();
        await first.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("before the upgrade", draft.RowVersion), default);
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync(FieldRolesMigrationSql.FillRegistryAndHeaderRoles);
        }

        await using var open = await h.NextRequestAsync();
        var next = await open.OpenVersion.HandleAsync(TypeCode, default);
        var table = Assert.Single(next.Tables);
        Assert.Equal("substance.code", Assert.Single(table.Columns).SystemRole);
        await using var change = await h.NextRequestAsync();
        var changed = await change.Replace.HandleAsync(
            TypeCode,
            new ReplacePermitTypeRequest(
                next.RowVersion, next.NameL10n, next.Category, [table with { Columns = [.. table.Columns, Column("Note", key: false, 2)] }], []),
            default);
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("a column after the upgrade", changed.RowVersion), default);

        await using var read = await h.NextRequestAsync();
        var stored = await PermitFixtures.TableDefAsync(read, TypeCode, "Limits");
        Assert.Equal(
            ["PERMIT=", "Substance_Code=substance.code", "Note="], stored.Fields.OrderBy(f => f.Ordinal).Select(f => $"{f.Code}={f.SystemRole}"));
    }

    /// <summary>Review of 24.12: the report views show such a type, the import does not know it - somebody has to be told.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Type_with_only_one_of_the_two_emission_tables_is_reported()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        Assert.Null(await FindingKeyAsync("air.sourceSubstances"));
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE t SET t.SystemRole = N'air.sources'
                  FROM cfg.PermitTypeTable AS t JOIN cfg.PermitTypeDef AS p ON p.Id = t.PermitTypeDefId
                 WHERE p.Code = {TypeCode} AND t.Code = N'Limits'
                """);
        }

        Assert.Equal("consistency.finding.FIELD_ROLE_MISSING", await FindingKeyAsync("air.sourceSubstances"));
    }

    private static PermitTypeColumnDto Column(string code, bool key, int order)
        => new(code, PermitFixtures.Name(code), "String", null, key, key, null, null, null, null, null, null, null, order);

    /// <summary>Message key of the nightly finding about this type naming the role; <c>null</c> - no such finding.</summary>
    private async Task<string?> FindingKeyAsync(string role)
    {
        await using var db = sql.CreateContext();
        var outcomes = await new DataIntegrityInvariantChecks(db, DateTime.UtcNow).RunAllAsync(1000, default);
        var finding = outcomes.SelectMany(o => o.Findings).SingleOrDefault(f =>
            f.RuleCode == DataIntegrityInvariantChecks.FieldRoleMissingRule && f.Message.Contains($"\"PRM_{TypeCode}\"", StringComparison.Ordinal));
        return finding is null ? null : finding.Message.Contains($"\"{role}\"", StringComparison.Ordinal) ? "consistency.finding." + finding.RuleCode : finding.Message;
    }

    /// <summary>Publishes the usual test type, then renames every header field to a code unknown to the application.</summary>
    private async Task<int> PublishWithOtherCodesAsync(PermitHarness h)
    {
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        await using var db = sql.CreateContext();
        var headerId = await db.PermitTypeDefs.AsNoTracking().Where(t => t.Code == TypeCode).Select(t => t.HeaderRegistryDefId).SingleAsync();
        var ids = await db.RegistryFieldDefs.AsNoTracking().Where(f => f.RegistryDefId == headerId).OrderBy(f => f.Ordinal).Select(f => f.Id).ToListAsync();
        Assert.Equal(OtherCodes.Length, ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryFieldDef SET Code = {OtherCodes[i]} WHERE Id = {ids[i]}");
        }

        return headerId;
    }

    /// <summary>An active permit written by the registry writer with the codes of the type (not by the code under test).</summary>
    private async Task<long> SeedActiveAsync(PermitHarness h, int headerId)
    {
        await using var write = await h.NextRequestAsync();
        var result = await write.Writer.WriteAsync(
            new Ecr.Application.Registries.RegistryEntryWriteBatch(
                headerId,
                [
                    new Ecr.Application.Registries.RegistryEntryWrite($"E{_tag}", new Dictionary<string, object?> { ["Ref"] = "R-9", ["Place"] = "North" })
                    {
                        Validity = new Ecr.Domain.ValueObjects.ValidityWindow(From, To),
                    },
                ]),
            default);
        Assert.True(result.Applied, string.Join(";", result.Errors.Select(e => e.MessageKey)));
        return result.Rows.Single().Entry.Id;
    }

    private async Task<string?> StoredTextAsync(int headerId, long entryId, string fieldCode)
    {
        await using var db = sql.CreateContext();
        return await (from v in db.RegistryValues.AsNoTracking()
                      join f in db.Set<RegistryFieldDef>() on v.RegistryFieldDefId equals f.Id
                      where f.RegistryDefId == headerId && v.RegistryEntryId == entryId && f.Code == fieldCode
                      select v.ValueString).SingleOrDefaultAsync();
    }
}