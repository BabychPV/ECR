// tests/Ecr.Api.Tests/TemplatePackageImportApiTests.FormerRoles.cs
using System.Net;
using System.Text.Json.Nodes;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Review of 24.12 (M1): a package from before the field roles writes the roles it gets back, not only shows them in the plan.</summary>
/// <remarks>
/// Mutation: drop <c>TemplatePackageFormerRoles.Fill</c> in <c>ImportTemplatePackageHandler</c> - the plan is the same, but both fields
/// are written without a role.
/// </remarks>
public sealed partial class TemplatePackageImportApiTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Package_without_roles_creates_its_registry_and_header_with_the_roles_of_the_former_codes()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await using (var db = Context())
        {
            await db.RegistryFieldDefs
                .Where(f => db.RegistryDefs.Any(r => r.Id == f.RegistryDefId && r.Code == seeded.RegistryCode))
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.Code, "SUBSTANCE_CODE")).ConfigureAwait(true);
            db.HeaderFieldDefs.Add(new HeaderFieldDef(seeded.VersionId, EcrCode.Create("Facility"), Name("Facility"), 1, CellDataType.String));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Creator).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        Assert.DoesNotContain("substance.code", package.ToJsonString(), StringComparison.Ordinal);
        package["template"]!["code"] = seeded.TemplateCode + "R";
        var newRegistry = seeded.RegistryCode + "R";
        RenameRegistry(package, seeded.RegistryCode, newRegistry);
        var accept = new JsonObject
        {
            ["createRegistries"] = new JsonArray(newRegistry),
            ["extendRegistries"] = null,
            ["createPermitTypes"] = null,
            ["extendPermitTypes"] = null,
        };

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true, accept: accept).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);
        var created = await JsonAsync(
                await PostAsync(client, package, dryRun: false, plan.GetProperty("planHash").GetString(), accept).ConfigureAwait(true),
                HttpStatusCode.OK)
            .ConfigureAwait(true);

        var versionId = created.GetProperty("templateVersionId").GetInt32();
        await using var read = Context();
        Assert.Equal(
            "substance.code",
            await (from f in read.RegistryFieldDefs
                   join r in read.RegistryDefs on f.RegistryDefId equals r.Id
                   where r.Code == newRegistry && f.Code == "SUBSTANCE_CODE"
                   select f.SystemRole).SingleAsync().ConfigureAwait(true));
        Assert.Equal(
            "document.facility",
            await read.HeaderFieldDefs.Where(f => f.TemplateVersionId == versionId).Select(f => f.SystemRole).SingleAsync().ConfigureAwait(true));
    }
}
