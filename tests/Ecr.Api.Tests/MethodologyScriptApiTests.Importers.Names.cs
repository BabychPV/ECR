using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>An importer that a library stops through another library, and whose names the answer of a publication gives.</summary>
public sealed partial class MethodologyScriptApiTests
{
    /// <summary>The methodology imports a library that calls the published one: a function that is gone stops the methodology too.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95b")]
    public async Task A_library_edition_that_stops_a_methodology_through_another_library_names_the_methodology()
    {
        using var app = new EcrApiFactory(sql);
        var (publisher, _) = await SignInAsync(app, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);
        var seeded = await SeedImporterAsync().ConfigureAwait(true);
        var tag = seeded.Target[2..];
        var middle = await SeedScriptAsync(
            "IK" + tag, MethodologyKind.Library, $"import {seeded.Library};\nfunction pass(k) = {seeded.Library}.up(k);", seeded.LibraryId)
            .ConfigureAwait(true);
        await SeedScriptAsync(
            "IM" + tag, MethodologyKind.DataDriven,
            $"import IK{tag};\nrows from T1;\noutput O : kg = REGFIELD(IK{tag}.pass(REGFIND(\"IF{tag}\", \"x\")), \"Area\");", middle)
            .ConfigureAwait(true);
        var draft = await SeedEditionAsync(seeded, "2.0", "P1", effectiveFrom: null, function: "down").ConfigureAwait(true);

        using var response = await PublishEditionAsync(publisher, seeded, draft).ConfigureAwait(true);
        using var answer = await JsonAsync(response, HttpStatusCode.OK).ConfigureAwait(true);

        Assert.Contains("IM" + tag, WarningsOf(answer), StringComparison.Ordinal);
    }

    /// <summary>Names follow the reader's rights: the refusal.</summary>
    /// <param name="denied">The registry is denied to the person; otherwise the right to see methodologies is missing.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95a")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_refusal_of_a_library_edition_names_only_what_the_person_may_open(bool denied)
    {
        using var app = new EcrApiFactory(sql);
        var (administrator, _) = await SignInAsync(app, RegistryAdministrator).ConfigureAwait(true);
        var seeded = await SeedImporterAsync().ConfigureAwait(true);
        var publisher = await PublisherAsync(app, seeded.Target, denied).ConfigureAwait(true);
        var draft = await SeedEditionAsync(seeded, "2.0", "P2", effectiveFrom: null).ConfigureAwait(true);
        try
        {
            using (var retired = await RetireAreaAsync(administrator, seeded).ConfigureAwait(true))
            {
                Assert.True(retired.IsSuccessStatusCode, await retired.Content.ReadAsStringAsync().ConfigureAwait(true));
            }

            using var response = await PublishEditionAsync(publisher, seeded, draft).ConfigureAwait(true);
            using var problem = await JsonAsync(response, HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);

            Assert.Equal("err.ECR-REG-0422.libraryReadsRetiredHidden", problem.RootElement.GetProperty("messageKey").GetString());
            var body = problem.RootElement.GetRawText();
            Assert.DoesNotContain(ImporterOf(seeded), body, StringComparison.Ordinal);
            Assert.DoesNotContain(seeded.Target, body, StringComparison.Ordinal);
        }
        finally
        {
            await BringAreaBackAsync(seeded).ConfigureAwait(true);
        }
    }

    /// <summary>Names follow the reader's rights: the remark is counted.</summary>
    /// <param name="denied">The registry is denied to the person; otherwise the right to see methodologies is missing.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95a")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_remark_about_an_importer_names_only_what_the_person_may_open(bool denied)
    {
        using var app = new EcrApiFactory(sql);
        var seeded = await SeedImporterAsync().ConfigureAwait(true);
        var second = seeded with { Target = "IB" + seeded.Target[2..] };
        var publisher = await PublisherAsync(app, second.Target, denied).ConfigureAwait(true);
        var draft = await SeedEditionAsync(seeded, "2.0", "P1", effectiveFrom: null).ConfigureAwait(true);
        await using (var db = Context())
        {
            // Through the application this needs months that were approved and opened again; here only the state matters.
            var field = await db.RegistryFieldDefs
                .SingleAsync(f => f.Code == "Area" && db.RegistryDefs.Any(r => r.Id == f.RegistryDefId && r.Code == second.Target))
                .ConfigureAwait(true);
            field.Retire(1, Seeded);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        try
        {
            using var response = await PublishEditionAsync(publisher, seeded, draft).ConfigureAwait(true);
            using var answer = await JsonAsync(response, HttpStatusCode.OK).ConfigureAwait(true);

            Assert.Equal(1, answer.RootElement.GetProperty("warnings").GetArrayLength());
            Assert.DoesNotContain(ImporterOf(seeded), WarningsOf(answer), StringComparison.Ordinal);
            Assert.DoesNotContain(second.Target, WarningsOf(answer), StringComparison.Ordinal);
        }
        finally
        {
            await BringAreaBackAsync(second).ConfigureAwait(true);
        }
    }

    private async Task<HttpClient> PublisherAsync(EcrApiFactory app, string registryCode, bool denied)
    {
        string[] permissions = denied ? ["Calculation.View", "Calculation.Publish"] : ["Calculation.Publish"];
        var (publisher, userId) = await SignInAsync(app, permissions).ConfigureAwait(false);
        if (denied)
        {
            await using var db = Context();
            var registryId = await db.RegistryDefs.Where(r => r.Code == registryCode).Select(r => r.Id).SingleAsync().ConfigureAwait(false);
            var role = new Role(EcrCode.Create($"D{Guid.NewGuid():N}"[..12]), Name("registry deny"));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Registry, registryId, GrantLevel.Read, isDeny: true));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, userId, principalSid: null));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return publisher;
    }

    /// <summary>A methodology whose first version is published for 2099 and imports one library.</summary>
    /// <returns>The methodology.</returns>
    private async Task<int> SeedScriptAsync(string code, MethodologyKind kind, string text, params int[] imports)
    {
        await using var db = Context();
        var methodology = new Methodology(EcrCode.Create(code), Name(code));
        methodology.SetKind(kind);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Seeded, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "test", new DateOnly(2099, 1, 1), testsPassed: true, Seeded);
        db.MethodologyImports.AddRange(imports.Select(id => new MethodologyImport(version.Id, id, methodology.Id)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return methodology.Id;
    }
}
