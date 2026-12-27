using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// What is wrong in another methodology does not stop the publication of a library: it stops only when this edition makes a sound
/// importer read a retired field. What it breaks or finds broken is said in the answer.
/// </summary>
public sealed partial class MethodologyScriptApiTests
{
    /// <summary>
    /// F95a: an importer reads a field that was retired while the months of that version were approved; then one of them is opened again and the version
    /// counts anew. The edition changes nothing about it, whether the library is another one or the importer's own.
    /// </summary>
    /// <param name="own">The edition belongs to the library the importer uses.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95a")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_importer_that_read_a_retired_field_before_does_not_stop_a_library(bool own)
    {
        using var app = new EcrApiFactory(sql);
        var (administrator, _) = await SignInAsync(app, RegistryAdministrator).ConfigureAwait(true);
        var (publisher, _) = await SignInAsync(app, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);

        // A year of its own for each case: a month of any project that is not approved counts, other tests leave such months in 2099 and each case leaves one.
        var year = own ? 2096 : 2094;
        var seeded = await SeedImporterAsync(year).ConfigureAwait(true);
        await SeedLaterImporterVersionAsync(seeded, year).ConfigureAwait(true);
        var document = await ApprovedMonthAsync((year * 100) + 4).ConfigureAwait(true);
        var second = seeded with { Target = "IB" + seeded.Target[2..] };
        try
        {
            using (var retired = await RetireAreaAsync(administrator, second).ConfigureAwait(true))
            {
                Assert.True(retired.IsSuccessStatusCode, await retired.Content.ReadAsStringAsync().ConfigureAwait(true));
            }

            await using (var db = Context())
            {
                Assert.Equal(1, await db.ApprovalStates.Where(a => a.DocumentId == document).ExecuteDeleteAsync().ConfigureAwait(true));
            }

            var library = own ? seeded : await SeedOtherLibraryAsync().ConfigureAwait(true);
            var draft = await SeedEditionAsync(library, own ? "2.0" : "1.0", "P1", effectiveFrom: null).ConfigureAwait(true);

            using var response = await PublishEditionAsync(publisher, library, draft, year).ConfigureAwait(true);
            using var answer = await JsonAsync(response, HttpStatusCode.OK).ConfigureAwait(true);

            Assert.Equal(own, WarningsOf(answer).Contains(ImporterOf(seeded), StringComparison.Ordinal));
        }
        finally
        {
            await BringAreaBackAsync(second).ConfigureAwait(true);
        }
    }

    /// <summary>F95b: the edition lacks the function that an importer calls: the edition is published and the answer names the importer.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95b")]
    public async Task A_library_edition_that_stops_an_importer_names_it_in_the_answer()
    {
        using var app = new EcrApiFactory(sql);
        var (publisher, _) = await SignInAsync(app, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);
        var seeded = await SeedImporterAsync().ConfigureAwait(true);
        var draft = await SeedEditionAsync(seeded, "2.0", "P1", effectiveFrom: null, function: "down").ConfigureAwait(true);

        using var response = await PublishEditionAsync(publisher, seeded, draft).ConfigureAwait(true);
        using var answer = await JsonAsync(response, HttpStatusCode.OK).ConfigureAwait(true);

        Assert.True(
            WarningsOf(answer).Contains(ImporterOf(seeded), StringComparison.Ordinal),
            $"{ImporterOf(seeded)} calls up(), which the new edition does not have, and is not named; the answer: {answer.RootElement.GetRawText()}");
    }

    private static string ImporterOf(Importer seeded) => "IS" + seeded.Target[2..];

    private static string WarningsOf(JsonDocument answer)
        => answer.RootElement.TryGetProperty("warnings", out var warnings) ? warnings.GetRawText() : string.Empty;

    /// <summary>From June on the importer has a version that reads nothing: the first one counts only for months before.</summary>
    private async Task SeedLaterImporterVersionAsync(Importer seeded, int year)
    {
        const string text = "rows from T1;\noutput O : kg = 1;";
        var importer = ImporterOf(seeded);
        await using var db = Context();
        var methodologyId = await db.Methodologies.Where(m => m.Code == importer).Select(m => m.Id).SingleAsync().ConfigureAwait(false);
        var version = new MethodologyVersion(methodologyId, "2.0", CalculationLevel.Configuration, 1, Seeded, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "test", new DateOnly(year, 6, 1), testsPassed: true, Seeded);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<Importer> SeedOtherLibraryAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = Context();
        var library = new Methodology(EcrCode.Create("IO" + tag), Name("Other library " + tag));
        library.SetKind(MethodologyKind.Library);
        db.Methodologies.Add(library);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return new Importer(library.Code, library.Id, string.Empty, 0);
    }

    /// <summary>A document whose only sheet is approved for the month.</summary>
    private async Task<long> ApprovedMonthAsync(int periodKey)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey).ConfigureAwait(false);
        await using var db = Context();
        db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
        var state = new ApprovalState(document.DocumentId, document.SheetDefId, periodKey);
        state.Submit(1, Seeded);
        state.Approve(1, Seeded);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return document.DocumentId;
    }
}
