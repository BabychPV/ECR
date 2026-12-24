using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Common;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>What the other readers of <c>cfg.RegistryUse</c> show for an implicit use: a clear name, never the raw source marker.</summary>
public sealed partial class MethodologyImplicitRegistryUseTests
{
    /// <summary>"Where used": one line per use, with its own kind and no marker in the name.</summary>
    [Theory]
    [InlineData(UseKind.FormulaSubstances, UsageKinds.MethodologySubstance)]
    [InlineData(UseKind.ScriptSubstances, UsageKinds.MethodologySubstance)]
    [InlineData(UseKind.ConstantScope, UsageKinds.MethodologyConstant)]
    [InlineData(UseKind.RowActivityFilter, UsageKinds.MethodologyRowFilter)]
    public async Task Where_used_names_the_implicit_use(UseKind kind, string expected)
    {
        var registry = await RegistryAsync("A");
        _ = await PublishAsync(kind, registry, "1");
        await using var db = Context();

        var usage = await new RegistryStore(db).FindDefinitionUsageAsync(registry.DefId, 50, CancellationToken.None);

        var item = Assert.Single(usage.Items);
        Assert.Equal(1, usage.Total);
        Assert.Equal(expected, item.Kind);
        Assert.DoesNotContain("(", item.Label, StringComparison.Ordinal);
    }

    /// <summary>A use nobody named: the kind tells how much we know, "possibly read" is never shown as a fact.</summary>
    [Theory]
    [InlineData(RegistryReadReasons.LookupColumn, UsageKinds.MethodologyIndirectRead)]
    [InlineData(RegistryReadReasons.ThroughRegistry, UsageKinds.MethodologyIndirectRead)]
    [InlineData(RegistryReadReasons.Library, UsageKinds.MethodologyIndirectRead)]
    [InlineData(RegistryReadReasons.ColumnDefault, UsageKinds.MethodologyIndirectRead)]
    [InlineData(RegistryReadReasons.PossibleLookupColumn, UsageKinds.MethodologyPossibleRead)]
    public async Task Where_used_tells_a_possible_read_from_a_proven_one(string reason, string expected)
    {
        var (used, substances) = (await RegistryAsync("A"), await RegistryAsync("B"));
        var version = await PublishAsync(UseKind.FormulaSubstances, substances, "1");
        await using var db = Context();
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version, reason, used.DefId, fieldPath: null));
        await db.SaveChangesAsync();

        var item = Assert.Single((await new RegistryStore(db).FindDefinitionUsageAsync(used.DefId, 50, CancellationToken.None)).Items);
        Assert.Equal(expected, item.Kind);
        Assert.DoesNotContain("(", item.Label, StringComparison.Ordinal);
    }

    /// <summary>
    /// Deletion: the registry is still in use, and the reason is the substance, the constant or the filter itself. The record adds no
    /// second reason "formula or rule".
    /// </summary>
    [Theory]
    [InlineData(UseKind.FormulaSubstances, "calc.MethodologySubstance.SubstanceEntryId")]
    [InlineData(UseKind.ConstantScope, "calc.MethodologyConstant.SubstanceEntryId")]
    [InlineData(UseKind.RowActivityFilter, "row activity filter")]
    public async Task Deletion_is_refused_by_the_reference_itself(UseKind kind, string reason)
    {
        var registry = await RegistryAsync("A");
        _ = await PublishAsync(kind, registry, "1");
        await using var db = Context();

        var facts = await new RegistryDeletionStore(db).ReadFactsAsync(registry.Code, lockForChange: false, CancellationToken.None);

        Assert.NotNull(facts);
        var reasons = facts.References.Select(r => r.Location).Concat(facts.Texts.Select(t => t.Location)).ToList();
        Assert.Contains(reasons, r => r.Contains(reason, StringComparison.Ordinal));
        Assert.DoesNotContain("cfg.RegistryUse.RegistryDefId", reasons);
    }

    /// <summary>The dependency graph (publish cycle check, cascades from source documents) keeps only the named reads.</summary>
    [Fact]
    public async Task Dependency_graph_reads_only_named_uses()
    {
        var registry = await RegistryAsync("A");
        var version = await PublishAsync(UseKind.FormulaSubstances, registry, "1");
        await using var db = Context();
        Assert.DoesNotContain(await new MethodologyRegistryEdges(db).ListReadsAsync(default), r => r.MethodologyVersionId == version);

        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version, "F1", registry.DefId, "X"));
        await db.SaveChangesAsync();
        Assert.Equal("F1", Assert.Single(await new MethodologyRegistryEdges(db).ListReadsAsync(default), r => r.MethodologyVersionId == version).FormulaCode);
    }

    /// <summary>
    /// The column allows NULL and no constraint forbids it for a methodology version; only <see cref="RegistryUse.ForMethodologyFormula"/>
    /// does. A record without a source is an ordinary use: it is reported before a retired registry is deleted and stays a named read.
    /// </summary>
    [Fact]
    public async Task Use_without_a_source_is_not_an_implicit_one()
    {
        var registry = await RegistryAsync("A");
        await using var db = Context();
        await db.RegistryDefs.Where(d => d.Id == registry.DefId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeletionPolicy, RegistryDeletionPolicy.Retired));

        // No such version: the use of a version that no longer calculates anything.
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO cfg.RegistryUse (SourceKind, SourceId, FormulaCode, RegistryDefId, FieldPath) VALUES (1, {int.MaxValue}, NULL, {registry.DefId}, NULL)");

        var facts = await new RegistryDeletionStore(db).ReadFactsAsync(registry.Code, lockForChange: false, CancellationToken.None);

        Assert.NotNull(facts);
        Assert.Equal(1, Assert.Single(facts.ReportedReferences!).Count);
        Assert.True(await db.RegistryUses.Named().AnyAsync(u => u.RegistryDefId == registry.DefId));
    }
}
