// tests/Ecr.Infrastructure.Tests/Jobs/ClosedProjectChangeStaleMarkTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-returned-month-old-inputs, question 2: while the project was closed (archived) somebody changed an input of a calculated month;
/// after the project is opened again (<see cref="UnlockedMonthRecalculation.MarkAsync"/>, what the opening calls), the month must not
/// show the old number without a mark. Case (a) another binding, case (b) a registry entry. A published methodology is covered by
/// <c>UnlockedMonthQueryTests</c> (#1550); an approved source document - <c>DocumentSourceIssuesAnyTests</c> (ClosedProject).
/// </summary>
/// <remarks>
/// RED tests (no repair in this lane). The mark is the single freshness source (<see cref="MethodologyStore.GetCalculationFreshnessAsync"/>,
/// read by the calc status, Issues, submit and the card).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-returned-month-old-inputs")]
public sealed class ClosedProjectChangeStaleMarkTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>(a) A binding of another (published) methodology to a column of the table is added while the project is closed.</summary>
    [Fact]
    public async Task Another_binding_added_while_the_project_was_closed_marks_the_month_after_it_opens()
    {
        var f = await ArrangeAsync();
        var other = await PublishedMethodologyAsync(f.Builder, "AB", Now.AddDays(-10));

        await SetStatusAsync(f, ProjectStatus.Archived);
        await using (var db = f.Builder.CreateContext())
        {
            db.CalculationBindings.Add(new CalculationBinding(f.Document.TableDefId, f.Document.ColumnDefIds[1], other, "E_CH4", "{}"));
            await db.SaveChangesAsync();
        }

        await SetStatusAsync(f, ProjectStatus.Active);
        var queued = await OpenAsync(f);

        var freshness = await FreshnessAsync(f);
        Assert.True(
            freshness.IsStale,
            $"expected: month {f.Document.PeriodKey.Value} out of date (a new binding gives the table numbers the run did not calculate); "
            + $"shown: stale={freshness.IsStale}, calculatedAt={freshness.CalculatedAt:O}, inputsChangedAt={freshness.InputsChangedAt:O}, "
            + $"the opening queued {queued} month(s)");
    }

    /// <summary>(b) An entry of a registry that the methodology of the month reads changes while the project is closed.</summary>
    [Fact]
    public async Task Registry_entry_changed_while_the_project_was_closed_marks_the_month_after_it_opens()
    {
        var f = await ArrangeAsync();

        await SetStatusAsync(f, ProjectStatus.Archived);
        await using (var db = f.Builder.CreateContext())
        {
            _ = await db.RegistryDefs.Where(r => r.Id == f.RegistryId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.DataChangedAt, (DateTime?)Now.AddHours(1))
                    .SetProperty(r => r.DataRevision, r => r.DataRevision + 1));
        }

        await SetStatusAsync(f, ProjectStatus.Active);
        var queued = await OpenAsync(f);

        var freshness = await FreshnessAsync(f);
        Assert.True(
            freshness.IsStale && freshness.ChangedRegistryCodes.Contains(f.RegistryCode),
            $"expected: month {f.Document.PeriodKey.Value} out of date, reason registry {f.RegistryCode}; "
            + $"shown: stale={freshness.IsStale}, registries=[{string.Join(",", freshness.ChangedRegistryCodes)}], "
            + $"inputsChangedAt={freshness.InputsChangedAt:O}, the opening queued {queued} month(s)");
    }

    private sealed record Fixture(TestDocumentBuilder Builder, TestDocument Document, int RegistryId, string RegistryCode);

    private async Task<CalculationFreshness> FreshnessAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        return await new MethodologyStore(db).GetCalculationFreshnessAsync(
            f.Document.DocumentId, f.Document.PeriodKey.Value, null, CancellationToken.None);
    }

    private static async Task SetStatusAsync(Fixture f, ProjectStatus status)
    {
        await using var db = f.Builder.CreateContext();
        _ = await db.Projects.Where(p => p.Id == f.Document.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, status));
    }

    /// <summary>The opening of the project: the marks and the months to recalculate, as the window change and the activation ask.</summary>
    private static async Task<int> OpenAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        var trigger = Substitute.For<ICalculationTrigger>();
        _ = trigger.FilterRecalculableAsync(Arg.Any<IReadOnlyCollection<CalculationTarget>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<CalculationTarget>>().ToList());
        var clock = Substitute.For<IClock>();
        _ = clock.UtcNow.Returns(Now.AddHours(2));
        var service = new UnlockedMonthRecalculation(db, trigger, Substitute.For<IBackgroundJobScheduler>(), clock);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var targets = await service.MarkAsync(new UnlockedMonths(f.Document.ProjectId), CancellationToken.None);
        await transaction.CommitAsync();
        return targets.Count;
    }

    /// <summary>
    /// A month calculated by a current run at <see cref="Now"/>: a published methodology bound to the first column gave a result of
    /// the document; its version reads a registry that has not changed since.
    /// </summary>
    private async Task<Fixture> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var methodology = await PublishedMethodologyAsync(builder, "CB", Now.AddDays(-10));

        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create($"CR{tag}"), Name("Registry"), isTemporal: false);
        registry.MarkDataChanged(Now.AddDays(-1));
        db.RegistryDefs.Add(registry);
        var versionId = await db.MethodologyVersions.Where(v => v.MethodologyId == methodology).Select(v => v.Id).SingleAsync();
        db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, document.ColumnDefIds[0], methodology, "E_CO2", "{}"));
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(versionId, "F1", registry.Id, "X"));

        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, triggeredByUserId: null, Now, document.DocumentId);
        run.Complete("Succeeded", Now.AddMinutes(1), """{"inputsScope":"doc"}""", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await new CalculationResultStore(db, new TestClock(Now)).WriteResultsAsync(
            run.Id,
            [new CalculationOutput(document.DocumentId, "R-1", [new CalculationOutputValue(versionId, null, "E_CO2", 1m, unitId)], [])],
            CancellationToken.None);
        await db.SaveChangesAsync();

        await using (var check = builder.CreateContext())
        {
            var before = await new MethodologyStore(check).GetCalculationFreshnessAsync(
                document.DocumentId, document.PeriodKey.Value, null, CancellationToken.None);
            Assert.True(before.CalculatedAt is not null && !before.IsStale, "precondition: the month is calculated and up to date");
        }

        return new Fixture(builder, document, registry.Id, registry.Code);
    }

    private static async Task<int> PublishedMethodologyAsync(TestDocumentBuilder builder, string prefix, DateTime at)
    {
        await using var db = builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"{prefix}{Guid.NewGuid():N}"[..16].ToUpperInvariant()), Name(prefix));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, at);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.MethodologyFormulas.Add(version.AddFormula(EcrCode.Create("F1"), "1", FormulaResultType.Number, null));
        version.Publish(1, "test", new DateOnly(2025, 1, 1), testsPassed: true, at);
        await db.SaveChangesAsync();
        return methodology.Id;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
