using System.Diagnostics;
using System.Globalization;
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A measurement, not a test: it always fails and says the numbers. Not to be joined.</summary>
public sealed partial class MethodologyScriptApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Measure_a_library_publication_with_thirty_importers_and_twelve_editions()
    {
        long locked = 0;
        using var app = new EcrApiFactory(sql);
        using var timed = app.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped<IPublicationOrder>(
            p => new TimedOrder(new PublicationOrder(p.GetRequiredService<EcrDbContext>()), () => locked = Stopwatch.GetTimestamp()))));
        var (publisher, _) = await SignInAsync(timed, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);
        var seeded = await SeedImporterAsync().ConfigureAwait(true);
        var tag = seeded.Target[2..];
        var other = await SeedScriptAsync("IW" + tag, MethodologyKind.Library, "function add(a) = a + 0;").ConfigureAwait(true);
        for (var i = 1; i <= 12; i++)
        {
            await SeedOtherEditionAsync(other, i).ConfigureAwait(true);
        }

        var sum = string.Concat(Enumerable.Range(1, 100).Select(i => $" + IW{tag}.add({i.ToString(CultureInfo.InvariantCulture)})"));
        for (var i = 1; i < 30; i++)
        {
            await SeedScriptAsync(
                $"N{i.ToString("00", CultureInfo.InvariantCulture)}{tag}", MethodologyKind.DataDriven,
                $"import {seeded.Library};\nimport IW{tag};\nrows from T1;\n"
                + $"output O : kg = REGFIELD({seeded.Library}.up(REGFIND(\"IF{tag}\", \"x\")), \"Area\"){sum};",
                seeded.LibraryId, other).ConfigureAwait(true);
        }

        await using (var db = Context())
        {
            var field = await db.RegistryFieldDefs
                .SingleAsync(f => f.Code == "Area" && db.RegistryDefs.Any(r => r.Id == f.RegistryDefId && r.Code == seeded.Target))
                .ConfigureAwait(true);
            field.Retire(1, Seeded);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var numbers = new List<string>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var alone = await SeedOtherLibraryAsync().ConfigureAwait(true);
                numbers.Add("no importers " + await TimeAsync(alone, "1.0", 1).ConfigureAwait(true));
            }

            for (var i = 1; i <= 3; i++)
            {
                numbers.Add("30 importers " + await TimeAsync(seeded, $"{(i + 1).ToString(CultureInfo.InvariantCulture)}.0", i).ConfigureAwait(true));
            }
        }
        finally
        {
            await BringAreaBackAsync(seeded).ConfigureAwait(true);
        }

        Assert.Fail("Milliseconds from the publication lock to the answer: " + string.Join("; ", numbers));

        async Task<string> TimeAsync(Importer library, string number, int day)
        {
            var draft = await SeedEditionAsync(library, number, "P1", effectiveFrom: null).ConfigureAwait(false);
            using var response = await PostAsync(
                publisher, $"/api/v1/methodologies/{library.LibraryId}/versions/{draft}/publish",
                new { changeReason = "measure", effectiveFrom = $"2099-03-0{day.ToString(CultureInfo.InvariantCulture)}" }).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(locked);
            using var answer = await JsonAsync(response, HttpStatusCode.OK).ConfigureAwait(false);
            return elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture);
        }
    }

    private async Task SeedOtherEditionAsync(int libraryId, int number)
    {
        var text = $"function add(a) = a + {number.ToString(CultureInfo.InvariantCulture)};";
        await using var db = Context();
        var version = new MethodologyVersion(
            libraryId, $"{(number + 1).ToString(CultureInfo.InvariantCulture)}.0", CalculationLevel.Configuration, 1, Seeded, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "test", new DateOnly(2099, 3, 10).AddDays(number * 7), testsPassed: true, Seeded);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private sealed class TimedOrder(IPublicationOrder inner, Action entered) : IPublicationOrder
    {
        public Task EnterTemplateAsync(CancellationToken ct) => inner.EnterTemplateAsync(ct);

        public async Task EnterMethodologyAsync(CancellationToken ct)
        {
            await inner.EnterMethodologyAsync(ct).ConfigureAwait(false);
            entered();
        }

        public Task EnterRetiredFieldsAsync(CancellationToken ct) => inner.EnterRetiredFieldsAsync(ct);
    }
}
