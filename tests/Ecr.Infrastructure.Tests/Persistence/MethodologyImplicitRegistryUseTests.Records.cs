using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The records themselves: publication, start-up backfill, change of the row activity filter, archived projects.</summary>
public sealed partial class MethodologyImplicitRegistryUseTests
{
    /// <summary>The start-up backfill gives a published version the records its publication writes now; the second start adds nothing.</summary>
    [Theory]
    [InlineData(UseKind.FormulaSubstances)]
    [InlineData(UseKind.ScriptSubstances)]
    [InlineData(UseKind.ConstantScope)]
    [InlineData(UseKind.RowActivityFilter)]
    public async Task Backfill_equals_the_publication_and_is_idempotent(UseKind kind)
    {
        var registry = await RegistryAsync("A");
        var version = await PublishAsync(kind, registry, "1");
        var published = await UsesAsync(version);
        Assert.Single(published);
        await using var db = Context();
        await db.RegistryUses.Where(u => u.SourceKind == 1 && u.SourceId == version).ExecuteDeleteAsync();

        Assert.Equal(1, await new MethodologyRegistryUseBackfill(db) { OnlyVersions = [version] }.RunAsync(CancellationToken.None));
        Assert.Equal(published, await UsesAsync(version));
        Assert.Equal(0, await new MethodologyRegistryUseBackfill(db) { OnlyVersions = [version] }.RunAsync(CancellationToken.None));
        Assert.Equal(published, await UsesAsync(version));
    }

    /// <summary>A draft gets no records: it gives no results.</summary>
    [Fact]
    public async Task Backfill_skips_a_draft()
    {
        await using var db = Context();
        var draft = await DraftAsync(db, UseKind.FormulaSubstances, await RegistryAsync("A"), "1");

        Assert.Equal(0, await new MethodologyRegistryUseBackfill(db) { OnlyVersions = [draft.Id] }.RunAsync(CancellationToken.None));
    }

    /// <summary>
    /// The backfill of the registries named in a script looks at versions without records; an implicit record must not hide such a version.
    /// </summary>
    [Fact]
    public async Task Implicit_record_does_not_hide_a_script_without_named_records()
    {
        var (named, substances) = (await RegistryAsync("A"), await RegistryAsync("B"));
        var version = await PublishAsync(UseKind.ScriptSubstances, substances, "1");
        var text = $"rows from SRC;\nvar f = REGFIELD(REGFIND(\"{named.Code}\", \"C1\"), \"FACTOR\");\noutput Y: kg = row.Volume * f;";
        await using var db = Context();
        await db.MethodologyVersions.Where(v => v.Id == version).ExecuteUpdateAsync(
            s => s.SetProperty(v => v.ScriptText, text).SetProperty(v => v.ScriptHash, ScriptCompiler.Hash(text)));

        Assert.Equal(1, await new MethodologyRegistryUseBackfill(db) { OnlyVersions = [version] }.RunAsync(CancellationToken.None));
        Assert.Equal(
            [$"{MethodologyImplicitRegistryUses.Substances}:{substances.DefId}", $"{ScriptMaterializer.RegistryUseSource}:{named.DefId}"],
            await UsesAsync(version));
    }

    /// <summary>A repeated publication replaces the records: a substance removed by a script takes its use with it.</summary>
    [Fact]
    public async Task Publication_replaces_the_implicit_records()
    {
        var (first, second) = (await RegistryAsync("A"), await RegistryAsync("B"));
        var version = await PublishAsync(UseKind.ScriptSubstances, first, "1");
        await using (var db = Context())
        {
            await new MethodologyStore(db).ReplaceScriptSubstancesAsync(version, [second.EntryId], CancellationToken.None);
            await new RegistryUseStore(db).ReplaceMethodologyUsesAsync(
                version, [RegistryUse.ForMethodologyFormula(version, "F1", first.DefId, "X")], CancellationToken.None);
            await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None);
        }

        Assert.Equal([$"{MethodologyImplicitRegistryUses.Substances}:{second.DefId}", $"F1:{first.DefId}"], await UsesAsync(version));
    }

    /// <summary>AC-P: the implicit uses come with the read of the recorded ones - one read command, as before.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public async Task Publication_reads_the_uses_in_one_command(int substances)
    {
        var registry = await RegistryAsync("A");
        await using var arrange = Context();
        var version = await DraftAsync(arrange, UseKind.FormulaSubstances, registry, "1");
        var entries = Enumerable.Range(2, substances - 1)
            .Select(i => new Ecr.Domain.Entities.Dictionaries.RegistryEntry(registry.DefId, EcrCode.Create($"E{i}"), Text("Entry")))
            .ToList();
        arrange.RegistryEntries.AddRange(entries);
        await arrange.SaveChangesAsync();
        arrange.MethodologySubstances.AddRange(entries.Select(e => new MethodologySubstance(version.Id, e.Id)));
        await arrange.SaveChangesAsync();

        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await new RegistryUseStore(db).ReplaceMethodologyUsesAsync(version.Id, [], CancellationToken.None);

        var seen = counter.Tally.Snapshot();
        Assert.True(seen.Total == 1, seen.Format());
        Assert.Single(db.ChangeTracker.Entries<RegistryUse>(), e => e.State == EntityState.Added);
    }

    /// <summary>The filter changes without a publication: the uses of all published versions follow it.</summary>
    [Fact]
    public async Task Changed_row_filter_moves_the_use_to_the_new_registry()
    {
        var (first, second) = (await RegistryAsync("A"), await RegistryAsync("B"));
        var version = await PublishAsync(UseKind.RowActivityFilter, first, "1");
        Assert.Equal([$"{MethodologyImplicitRegistryUses.RowFilter}:{first.DefId}"], await UsesAsync(version));

        await FilterAsync(version, second.Code);
        Assert.Equal([$"{MethodologyImplicitRegistryUses.RowFilter}:{second.DefId}"], await UsesAsync(version));

        await FilterAsync(version, null);
        Assert.Empty(await UsesAsync(version));
    }

    /// <summary>An archived project: never listed for recalculation, the result row stays as it was.</summary>
    [Fact]
    public async Task Archived_project_is_not_listed_and_keeps_its_numbers()
    {
        var registry = await RegistryAsync("A");
        var month = await MonthAsync(await PublishAsync(UseKind.FormulaSubstances, registry, "1"), PeriodState.Closed);
        await using var db = Context();
        await db.Projects.Where(p => p.Id == month.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProjectStatus.Archived));
        var before = await ResultAsync(month);

        await EditCodeAsync(registry);

        var impact = new RegistryImpactStore(db);
        Assert.Empty(await impact.ListImpactedAsync(registry.DefId, null, 100, CancellationToken.None));

        // The job reads the month in any state; the trigger refuses an archived project.
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var trigger = new CalculationTrigger(
            jobs, new PeriodStore(db, new TestClock(DateTime.UtcNow)), new WorkflowStore(db), new DocumentStore(db), new DocumentSheetCopyStore(db));
        await new RegistryImpactRecalculationJob(impact, trigger).ExecuteAsync(
            new RegistryImpactRecalculationRequest(registry.DefId, [month.DocumentId], "test"), Substitute.For<IJobProgress>(), CancellationToken.None);
        Assert.DoesNotContain(jobs.ReceivedCalls(), c => c.GetMethodInfo().Name.StartsWith("Enqueue", StringComparison.Ordinal));
        Assert.Equal(before, await ResultAsync(month));
    }

    private async Task<string> ResultAsync(TestDocument month)
    {
        await using var db = Context();
        return string.Join('|', await db.CalculationResults.AsNoTracking()
            .Where(r => r.DocumentId == month.DocumentId)
            .OrderBy(r => r.Id)
            .Select(r => r.Id + ":" + r.CalculationRunId + ":" + r.Value)
            .ToListAsync());
    }

    private async Task FilterAsync(int versionId, string? registryCode)
    {
        await using var db = Context();
        var methodologyId = await db.MethodologyVersions.Where(v => v.Id == versionId).Select(v => v.MethodologyId).SingleAsync();
        await new RegistryUseStore(db).ReplaceRowFilterUsesAsync(methodologyId, registryCode, CancellationToken.None);
        await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Methodology uses of the version as "source:registry".</summary>
    private async Task<string[]> UsesAsync(int versionId)
    {
        await using var db = Context();
        var uses = await db.RegistryUses.AsNoTracking()
            .Where(u => u.SourceKind == RegistryUse.MethodologyVersionSource && u.SourceId == versionId)
            .ToListAsync();
        return [.. uses.Select(u => $"{u.FormulaCode}:{u.RegistryDefId}").Order(StringComparer.Ordinal)];
    }
}
