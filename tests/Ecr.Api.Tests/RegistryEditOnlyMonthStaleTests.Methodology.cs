// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.Methodology.cs
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>fx-registry-change-month-without-run: why the marks do not follow the uses of methodology versions.</summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    /// <summary>
    /// A methodology number exists only as a result of a current run. A month without one shows none, so a change of a registry that only
    /// a methodology reads leaves no old number there, and no mark is written.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task A_registry_read_only_by_a_methodology_leaves_a_month_without_a_run_unmarked()
    {
        var s = await ArrangeAsync(extra: ["Calculation.View"]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);

        var registryId = await BindMethodologyThatReadsAnotherRegistryAsync(s).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);

        await using (var db = s.Builder.CreateContext())
        {
            (await db.RegistryDefs.SingleAsync(r => r.Id == registryId).ConfigureAwait(true)).BumpDataRevision();
            _ = await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None).ConfigureAwait(true);

            // The job is run by hand whether or not the change asked for it: it writes nothing for this registry either.
            _ = await new RegistryMonthMarkIntentHandler(db, new SystemClock())
                .DispatchAsync(JsonSerializer.Serialize(new RecalcIntents.RegistryMonthMarkPayload(registryId), JsonSerializerOptions.Web), CancellationToken.None)
                .ConfigureAwait(true);
            var marks = await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.RowChange WHERE DocumentId = {s.Document.DocumentId} AND Origin = {CellChangeOrigins.RegistryChanged}")
                .SingleAsync().ConfigureAwait(true);
            Assert.Equal(0, marks);
        }

        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);

        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        var status = await StatusAsync(app, client, s).ConfigureAwait(true);
        var numbers = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"/api/v1/documents/{s.Document.DocumentId}/calculation-results?periodKey={s.PeriodKey}"),
                    UriKind.Relative)))
            .ConfigureAwait(true);

        Assert.Equal("[]", numbers);
        Assert.True(!freshness.Stale && !Listed(status, s.PeriodKey), "no number, no mark; " + Describe(status, freshness));
    }

    /// <summary>A published methodology bound to the table of the document, with a recorded use of a registry of its own.</summary>
    private static async Task<int> BindMethodologyThatReadsAnotherRegistryAsync(Scenario s)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await using var db = s.Builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"RMTH{tag}"), Name("Read by the methodology"), isTemporal: false);
        var methodology = new Methodology(EcrCode.Create($"MRM{tag}"), Name("m"));
        db.RegistryDefs.Add(registry);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, at);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "test", new DateOnly(2020, 1, 1), testsPassed: true, at);
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "OUT", registry.Id, fieldPath: null));
        db.CalculationBindings.Add(new CalculationBinding(s.Document.TableDefId, s.Document.ColumnDefIds[0], methodology.Id, "OUT", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return registry.Id;
    }
}
