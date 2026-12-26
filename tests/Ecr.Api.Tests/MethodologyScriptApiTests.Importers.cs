using System.Net;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A library function that returns an entry changes what its importers read: a later edition of the library is judged through
/// them, when a field is retired and when the edition is published. Invented codes.
/// </summary>
public sealed partial class MethodologyScriptApiTests
{
    private static readonly string[] RegistryAdministrator = ["Registry.View", "Registry.EditDefinition", "Registry.Publish"];

    private static readonly DateTime Seeded = new(2026, 1, 10, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_field_an_importer_reads_through_a_later_edition_of_a_library_is_not_retired()
    {
        using var app = new EcrApiFactory(sql);
        var (administrator, _) = await SignInAsync(app, RegistryAdministrator).ConfigureAwait(true);
        var seeded = await SeedImporterAsync().ConfigureAwait(true);
        await SeedEditionAsync(seeded, "2.0", "P2", new DateOnly(2099, 3, 1)).ConfigureAwait(true);

        using var response = await RetireAreaAsync(administrator, seeded).ConfigureAwait(true);
        using var problem = await JsonAsync(response, HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);

        Assert.Equal("err.ECR-REG-0422.retireRead", problem.RootElement.GetProperty("messageKey").GetString());
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_library_edition_that_makes_an_importer_read_a_retired_field_is_not_published(bool seesRegistry)
    {
        using var app = new EcrApiFactory(sql);
        var (administrator, _) = await SignInAsync(app, RegistryAdministrator).ConfigureAwait(true);
        string[] permissions = seesRegistry
            ? ["Calculation.View", "Calculation.Publish", "Registry.View"]
            : ["Calculation.View", "Calculation.Publish"];
        var (publisher, _) = await SignInAsync(app, permissions).ConfigureAwait(true);
        var seeded = await SeedImporterAsync().ConfigureAwait(true);
        var draft = await SeedEditionAsync(seeded, "2.0", "P2", effectiveFrom: null).ConfigureAwait(true);

        using (var retired = await RetireAreaAsync(administrator, seeded).ConfigureAwait(true))
        {
            Assert.True(retired.IsSuccessStatusCode, await retired.Content.ReadAsStringAsync().ConfigureAwait(true));
        }

        using var response = await PostAsync(
            publisher, $"/api/v1/methodologies/{seeded.LibraryId}/versions/{draft}/publish",
            new { changeReason = "next edition", effectiveFrom = "2099-03-01" }).ConfigureAwait(true);
        using var problem = await JsonAsync(response, HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);

        Assert.Equal(
            "err.ECR-REG-0422.publishReadsRetired" + (seesRegistry ? string.Empty : "Hidden"),
            problem.RootElement.GetProperty("messageKey").GetString());
        Assert.Equal(seesRegistry, problem.RootElement.GetRawText().Contains(seeded.Target, StringComparison.Ordinal));
    }

    /// <summary>The retirement has looked at the readers and hasn't committed yet: now the edition is published.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_library_publication_that_starts_during_a_retirement_waits_and_is_refused()
    {
        var audit = Substitute.For<IAuditWriter>();
        using var app = new EcrApiFactory(sql);
        using var racing = app.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped(_ => audit)));
        var (administrator, _) = await SignInAsync(racing, RegistryAdministrator).ConfigureAwait(true);
        var (publisher, _) = await SignInAsync(racing, ["Calculation.View", "Calculation.Publish", "Registry.View"]).ConfigureAwait(true);
        var seeded = await SeedImporterAsync().ConfigureAwait(true);
        var draft = await SeedEditionAsync(seeded, "2.0", "P2", effectiveFrom: null).ConfigureAwait(true);
        Task<HttpResponseMessage>? rival = null;
        try
        {
            audit.WriteStructureChangeAsync(Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    rival = Task.Run(() => PublishEditionAsync(publisher, seeded, draft));
                    await Task.WhenAny(rival, Task.Delay(RaceWindow)).ConfigureAwait(false);
                });

            using var retired = await RetireAreaAsync(administrator, seeded).ConfigureAwait(true);
            Assert.True(retired.IsSuccessStatusCode, await retired.Content.ReadAsStringAsync().ConfigureAwait(true));

            Assert.NotNull(rival);
            using var response = await rival.ConfigureAwait(true);
            using var problem = await JsonAsync(response, HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);
            Assert.Equal("err.ECR-REG-0422.publishReadsRetired", problem.RootElement.GetProperty("messageKey").GetString());
        }
        finally
        {
            await BringAreaBackAsync(seeded).ConfigureAwait(true);
        }
    }

    /// <summary>The edition has passed its check and hasn't committed yet: now the field is retired.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_retirement_that_starts_during_a_library_publication_waits_and_is_refused()
    {
        var audit = Substitute.For<IAuditWriter>();
        using var app = new EcrApiFactory(sql);
        using var racing = app.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped(_ => audit)));
        var (administrator, _) = await SignInAsync(racing, RegistryAdministrator).ConfigureAwait(true);
        var (publisher, _) = await SignInAsync(racing, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);
        var seeded = await SeedImporterAsync().ConfigureAwait(true);
        var draft = await SeedEditionAsync(seeded, "2.0", "P2", effectiveFrom: null).ConfigureAwait(true);
        Task<HttpResponseMessage>? rival = null;
        try
        {
            audit.WritePublicationEventAsync(Arg.Any<PublicationEventRecord>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    rival = Task.Run(() => RetireAreaAsync(administrator, seeded));
                    await Task.WhenAny(rival, Task.Delay(RaceWindow)).ConfigureAwait(false);
                });

            using var published = await PublishEditionAsync(publisher, seeded, draft).ConfigureAwait(true);
            Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync().ConfigureAwait(true));

            Assert.NotNull(rival);
            using var response = await rival.ConfigureAwait(true);
            using var problem = await JsonAsync(response, HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);
            Assert.Equal("err.ECR-REG-0422.retireRead", problem.RootElement.GetProperty("messageKey").GetString());
        }
        finally
        {
            await BringAreaBackAsync(seeded).ConfigureAwait(true);
        }
    }

    /// <summary>How long the first one holds its transaction open for the second to get through, if nothing stops it.</summary>
    private static readonly TimeSpan RaceWindow = TimeSpan.FromSeconds(2);

    private static Task<HttpResponseMessage> PublishEditionAsync(HttpClient publisher, Importer seeded, int draft)
        => PostAsync(
            publisher, $"/api/v1/methodologies/{seeded.LibraryId}/versions/{draft}/publish",
            new { changeReason = "next edition", effectiveFrom = "2099-03-01" });

    private async Task BringAreaBackAsync(Importer seeded)
    {
        await using var db = Context();
        var field = await db.RegistryFieldDefs
            .SingleAsync(f => f.Code == "Area" && db.RegistryDefs.Any(r => r.Id == f.RegistryDefId && r.Code == seeded.Target))
            .ConfigureAwait(false);
        if (field.IsRetired)
        {
            field.BringBack();
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }

    private sealed record Importer(string Library, int LibraryId, string Target, int TargetVersion);

    private static async Task<HttpResponseMessage> RetireAreaAsync(HttpClient client, Importer seeded)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, new Uri($"/api/v1/registries/{seeded.Target}/fields/Area/retire", UriKind.Relative))
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { reason = "no longer collected" }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{seeded.TargetVersion}\"");
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    /// <summary>
    /// Registries: an entry of the third one points to the second (P1) and to the first (P2). The library returns the entry
    /// behind P1; the importer reads Area of whatever the library returns.
    /// </summary>
    private async Task<Importer> SeedImporterAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = Context();
        var first = new RegistryDef(EcrCode.Create("IA" + tag), Name("First " + tag), isTemporal: false);
        var second = new RegistryDef(EcrCode.Create("IB" + tag), Name("Second " + tag), isTemporal: false);
        var third = new RegistryDef(EcrCode.Create("IF" + tag), Name("Third " + tag), isTemporal: false);
        db.RegistryDefs.AddRange(first, second, third);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RegistryFieldDefs.AddRange(
            new RegistryFieldDef(first.Id, EcrCode.Create("Area"), Name("Area"), CellDataType.Decimal, 1),
            new RegistryFieldDef(second.Id, EcrCode.Create("Area"), Name("Area"), CellDataType.Decimal, 1));
        var toSecond = new RegistryFieldDef(third.Id, EcrCode.Create("P1"), Name("P1"), CellDataType.Lookup, 1);
        toSecond.PointTo(second.Id);
        var toFirst = new RegistryFieldDef(third.Id, EcrCode.Create("P2"), Name("P2"), CellDataType.Lookup, 2);
        toFirst.PointTo(first.Id);
        db.RegistryFieldDefs.AddRange(toSecond, toFirst);
        var library = new Methodology(EcrCode.Create("IL" + tag), Name("Library " + tag));
        library.SetKind(MethodologyKind.Library);
        var importer = new Methodology(EcrCode.Create("IS" + tag), Name("Importer " + tag));
        db.Methodologies.AddRange(library, importer);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var seeded = new Importer(library.Code, library.Id, first.Code, first.DefinitionVersion);
        await SeedEditionAsync(seeded, "1.0", "P1", new DateOnly(2099, 1, 1)).ConfigureAwait(false);

        var text = $"import {library.Code};\nrows from T1;\n"
                   + $"output O : kg = REGFIELD({library.Code}.up(REGFIND(\"{third.Code}\", \"x\")), \"Area\");";
        var version = new MethodologyVersion(importer.Id, "1.0", CalculationLevel.Configuration, 1, Seeded, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "test", new DateOnly(2099, 1, 1), testsPassed: true, Seeded);
        db.MethodologyImports.Add(new MethodologyImport(version.Id, library.Id, importer.Id));
        db.RegistryUses.AddRange(
            RegistryUse.ForMethodologyFormula(version.Id, "SCRIPT", third.Id, fieldPath: null),
            RegistryUse.ForMethodologyFormula(version.Id, "SCRIPT", second.Id, fieldPath: null));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return seeded;
    }

    /// <summary>An edition of the library whose function returns the entry behind <paramref name="field"/>.</summary>
    private async Task<int> SeedEditionAsync(Importer seeded, string number, string field, DateOnly? effectiveFrom)
    {
        var text = $"function up(k) = REGFIELD(k, \"{field}\");";
        await using var db = Context();
        var version = new MethodologyVersion(
            seeded.LibraryId, number, CalculationLevel.Configuration, 1, Seeded, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (effectiveFrom is { } from)
        {
            version.Publish(2, "test", from, testsPassed: true, Seeded);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return version.Id;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
