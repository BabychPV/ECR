// tests/Ecr.Infrastructure.Tests/Persistence/RegistryFieldRoleTests.cs
using Ecr.Application.Errors;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Dto;
using Ecr.Application.Registries.Hierarchy;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-registry-field-roles: a person gives a role to a registry field, moves it and removes it; the system refuses what would
/// make the role ambiguous and marks the data of the registry as changed when a role moves.
/// </summary>
/// <remarks>
/// Mutation proof: drop <c>BumpDataRevision</c> in <c>ApplyFieldRoles</c> - "moved role" goes red: results would keep numbers read
/// from the former field.
/// </remarks>
[Collection("SqlServer")]
public sealed class RegistryFieldRoleTests(SqlServerFixture sql)
{
    private readonly string _code = $"FRR{Guid.NewGuid():N}"[..16].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-registry-field-roles")]
    public async Task Moved_role_changes_both_fields_and_the_moment_of_the_registry_data()
    {
        await CreateAsync();
        await SaveAsync(("Cas", RegistryFieldRoles.SubstanceCode), ("Other", null));
        var before = await ReadAsync();
        Assert.Equal(["Cas=substance.code", "Other="], Roles(before));

        await SaveAsync(("Cas", ""), ("Other", RegistryFieldRoles.SubstanceCode));
        var moved = await ReadAsync();
        Assert.Equal(["Cas=", "Other=substance.code"], Roles(moved));
        Assert.True(moved.DataRevision > before.DataRevision);
        Assert.NotNull(moved.DataChangedAt);

        // A client that knows nothing about roles changes nothing.
        await SaveAsync(("Cas", null), ("Other", null));
        var untouched = await ReadAsync();
        Assert.Equal(Roles(moved), Roles(untouched));
        Assert.Equal(moved.DataRevision, untouched.DataRevision);
    }

    [Theory]
    [InlineData("substance.code", "substance.code", "fieldRoleTaken")]
    [InlineData("permit.number", null, "fieldRoleUnknown")]
    [InlineData("nae.code", null, "fieldRoleType", "Decimal")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-registry-field-roles")]
    public async Task Doubled_foreign_or_unfit_role_is_refused(string first, string? second, string reason, string type = "String")
    {
        await CreateAsync(type);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => SaveAsync(("Cas", first), ("Other", second)));

        Assert.Equal("err.ECR-REG-0422." + reason, error.Details!["messageKey"]);
        Assert.Equal(["Cas=", "Other="], Roles(await ReadAsync()));
    }

    /// <summary>
    /// Review of 24.12 (M3): the NAE tree writes the number by the code of its field, so the role of the readers stays there. Mutation:
    /// drop the check in <c>ApplyFieldRoles</c> - the tree writes one field, the import and the reports read the other.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-registry-field-roles")]
    public async Task Role_of_the_number_stays_on_its_field_in_the_nae_tree()
    {
        await using (var db = sql.CreateContext())
        {
            var definition = new RegistryDef(EcrCode.Create(_code), PermitHarness.Text(_code), isTemporal: false);
            definition.UseHierarchy(true);
            db.RegistryDefs.Add(definition);
            await db.SaveChangesAsync();
            var ordinal = 0;
            foreach (var field in new[] { "NaeCode", "RegionCode", "AreaCode", "Other" })
            {
                var added = new RegistryFieldDef(definition.Id, EcrCode.Create(field), PermitHarness.Text(field), CellDataType.String, ++ordinal);
                added.MarkKey(ordinal == 1);
                db.RegistryFieldDefs.Add(added);
            }

            await db.SaveChangesAsync();
        }

        // Giving the role to the field of the tree is allowed: this is how a missing one is repaired.
        await SaveAsync(("NaeCode", RegistryFieldRoles.NaeCode), ("RegionCode", null), ("AreaCode", null), ("Other", null));
        foreach (var (own, other) in new[] { ("", RegistryFieldRoles.NaeCode), ("", (string?)null), (RegistryFieldRoles.SubstanceCode, null) })
        {
            var error = await Assert.ThrowsAsync<BusinessRuleException>(
                () => SaveAsync(("NaeCode", own), ("RegionCode", null), ("AreaCode", null), ("Other", other)));
            Assert.Equal("err.ECR-REG-0422.fieldRoleOfNaeTree", error.Details!["messageKey"]);
            Assert.Equal("NaeCode", error.Details["allowed"]);
        }

        Assert.Equal(["NaeCode=nae.code", "RegionCode=", "AreaCode=", "Other="], Roles(await ReadAsync()));
    }

    /// <summary>
    /// A tree made by hand without a role: the number gets it with the save that makes the registry a tree, and with any later save of
    /// the fields (a tree from before). Mutation: drop <c>GiveNumberItsRole</c> in either handler - its half goes red.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-registry-field-roles")]
    public async Task Number_of_a_tree_made_by_hand_gets_its_role(bool byLevels)
    {
        string[] codes = ["NaeCode", "RegionCode", "AreaCode"];
        await using (var db = sql.CreateContext())
        {
            var definition = new RegistryDef(EcrCode.Create(_code), PermitHarness.Text(_code), isTemporal: false);
            definition.UseHierarchy(!byLevels);
            db.RegistryDefs.Add(definition);
            await db.SaveChangesAsync();
            for (var i = 0; i < codes.Length; i++)
            {
                var field = new RegistryFieldDef(definition.Id, EcrCode.Create(codes[i]), PermitHarness.Text(codes[i]), CellDataType.String, i + 1);
                field.MarkKey(i == 0);
                db.RegistryFieldDefs.Add(field);
            }

            await db.SaveChangesAsync();
        }

        var before = await ReadAsync();
        if (byLevels)
        {
            // Fields alone are no tree yet: nothing is given.
            await SaveAsync([.. codes.Select(c => (c, (string?)null))]);
            Assert.Equal(["NaeCode=", "RegionCode=", "AreaCode="], Roles(await ReadAsync()));

            await using var h = await PermitHarness.CreateAsync(sql, [SaveRegistryHierarchyHandler.Permission]);
            await new SaveRegistryHierarchyHandler(h.Registries, new RegistryHierarchyStore(h.Db), h.Uow, h.Audit, h.Access, h.User, h.Clock)
                .HandleAsync(_code, new SaveRegistryHierarchyRequest(true, [new RegistryLevelInput("SRC", PermitHarness.Text("Source"), false)]), default);
        }
        else
        {
            await SaveAsync([.. codes.Select(c => (c, (string?)null))]);
        }

        var tree = await ReadAsync();
        Assert.Equal(["NaeCode=nae.code", "RegionCode=", "AreaCode="], Roles(tree));
        Assert.True(tree.DataRevision > before.DataRevision);
    }

    private static string[] Roles(RegistryDef definition)
        => [.. definition.Fields.OrderBy(f => f.Ordinal).Select(f => $"{f.Code}={f.SystemRole}")];

    private async Task CreateAsync(string type = "String")
    {
        await using var db = sql.CreateContext();
        var definition = new RegistryDef(EcrCode.Create(_code), PermitHarness.Text(_code), isTemporal: false);
        db.RegistryDefs.Add(definition);
        await db.SaveChangesAsync();
        var key = new RegistryFieldDef(definition.Id, EcrCode.Create("Cas"), PermitHarness.Text("Cas"), Enum.Parse<CellDataType>(type), 1);
        key.MarkKey(true);
        db.RegistryFieldDefs.AddRange(
            key, new RegistryFieldDef(definition.Id, EcrCode.Create("Other"), PermitHarness.Text("Other"), CellDataType.String, 2));
        await db.SaveChangesAsync();
    }

    private async Task<RegistryDef> ReadAsync()
    {
        await using var db = sql.CreateContext();
        return await db.RegistryDefs.AsNoTracking().Include(d => d.Fields).SingleAsync(d => d.Code == _code);
    }

    private async Task SaveAsync(params (string Code, string? Role)[] roles)
    {
        await using var h = await PermitHarness.CreateAsync(sql, [SaveRegistryDefinitionHandler.Permission, "Registry.Publish"]);
        var handler = new SaveRegistryDefinitionHandler(
            h.Registries, h.Uow, h.Audit, h.Access, h.User, h.Clock, new UnitCatalog(h.Db), h.Keys, h.KeyService);
        var current = await ReadAsync();
        var fields = current.Fields.OrderBy(f => f.Ordinal).Select(f => new RegistryFieldSaveDto(
            f.Id, f.Code, f.NameL10n, f.DataType.ToString(), f.Ordinal, f.IsRequired, f.IsKey, null, null,
            SystemRole: roles.Single(r => r.Code == f.Code).Role)).ToList();
        await handler.HandleAsync(_code, new SaveRegistryDefinitionDto(fields, [], "roles of the fields in a test"), default,
            current.DefinitionVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
