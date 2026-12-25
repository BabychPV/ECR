using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-methodology-substance-registry-use: a methodology that uses a registry WITHOUT naming it in a formula or a script (its
/// substance list, constants narrowed to a substance, the row activity filter) records that use when it is published, so a change
/// of the registry makes its results out of date and lists the open month for recalculation.
/// </summary>
/// <remarks>
/// Every case creates its own registry, methodology, project and document. Mutation proof (local, not committed): return no rows
/// from <c>MethodologyImplicitRegistryUses</c> - every positive case here is red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-methodology-substance-registry-use")]
public sealed partial class MethodologyImplicitRegistryUseTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>How the methodology uses the registry; none of them names it in a text.</summary>
    public enum UseKind
    {
        /// <summary>Substance list of a formula version (saved before the publication).</summary>
        FormulaSubstances,

        /// <summary>Substance list of a script version (written by the publication itself, in the same save).</summary>
        ScriptSubstances,

        /// <summary>Constant narrowed to a registry entry.</summary>
        ConstantScope,

        /// <summary>Row activity filter of the methodology ("REGISTRY:ENTRY").</summary>
        RowActivityFilter,
    }

    /// <summary>An edited code: open month - out of date and listed for recalculation; closed month - out of date only.</summary>
    [Theory]
    [InlineData(UseKind.FormulaSubstances)]
    [InlineData(UseKind.ScriptSubstances)]
    [InlineData(UseKind.ConstantScope)]
    [InlineData(UseKind.RowActivityFilter)]
    public async Task Edited_registry_makes_results_of_an_implicit_user_out_of_date(UseKind kind)
    {
        var registry = await RegistryAsync("A");
        var version = await PublishAsync(kind, registry, "1");
        var open = await MonthAsync(version, PeriodState.Open);
        var closed = await MonthAsync(version, PeriodState.Closed);
        Assert.False(await StaleAsync(open));
        Assert.False(await StaleAsync(closed));

        await EditCodeAsync(registry);

        Assert.True(await StaleAsync(open));
        Assert.True(await StaleAsync(closed));
        await using var db = Context();
        var listed = await new RegistryImpactStore(db).ListImpactedAsync(registry.DefId, null, 100, CancellationToken.None);
        Assert.Equal([open.DocumentId], listed.Select(r => r.DocumentId));
    }

    /// <summary>AC-U: two registries, two methodologies - each registry touches only its own user.</summary>
    [Fact]
    public async Task Each_registry_touches_only_its_own_methodology()
    {
        var (first, second) = (await RegistryAsync("A"), await RegistryAsync("B"));
        var ofFirst = await MonthAsync(await PublishAsync(UseKind.FormulaSubstances, first, "1"), PeriodState.Open);
        var ofSecond = await MonthAsync(await PublishAsync(UseKind.ScriptSubstances, second, "2"), PeriodState.Open);

        await EditCodeAsync(second);

        Assert.False(await StaleAsync(ofFirst));
        Assert.True(await StaleAsync(ofSecond));
    }

    private sealed record Registry(int DefId, string Code, long EntryId);

    private async Task<Registry> RegistryAsync(string suffix)
    {
        await using var db = Context();
        var def = new RegistryDef(EcrCode.Create($"IU{_tag}{suffix}"), Text("Registry"), isTemporal: false);
        db.RegistryDefs.Add(def);
        await db.SaveChangesAsync();
        var field = new RegistryFieldDef(def.Id, EcrCode.Create("SUBSTANCE_CODE"), Text("Code"), CellDataType.String, 1).InRole("substance.code");
        var entry = new RegistryEntry(def.Id, EcrCode.Create("E1"), Text("Entry"));
        db.RegistryFieldDefs.Add(field);
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        var value = new RegistryValue(entry.Id, field.Id);
        value.Set(CellDataType.String, "0301", null);
        db.RegistryValues.Add(value);
        await db.SaveChangesAsync();
        return new Registry(def.Id, def.Code, entry.Id);
    }

    /// <summary>The save of a registry entry: the value and the data revision in one unit of work.</summary>
    private async Task EditCodeAsync(Registry registry)
    {
        await using var db = Context();
        var value = await db.RegistryValues.SingleAsync(v => v.RegistryEntryId == registry.EntryId);
        value.Set(CellDataType.String, "0302", null);
        (await db.RegistryDefs.SingleAsync(d => d.Id == registry.DefId)).BumpDataRevision();
        await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// The registry part of a publication of a version whose text names no registry: the handlers pass an empty list of named uses
    /// to <see cref="RegistryUseStore"/> and save everything together.
    /// </summary>
    private async Task<int> PublishAsync(UseKind kind, Registry registry, string suffix)
    {
        await using var db = Context();
        var version = await DraftAsync(db, kind, registry, suffix);
        if (kind == UseKind.ScriptSubstances)
        {
            await new MethodologyStore(db).ReplaceScriptSubstancesAsync(version.Id, [registry.EntryId], CancellationToken.None);
        }

        await new RegistryUseStore(db).ReplaceMethodologyUsesAsync(version.Id, [], CancellationToken.None);
        version.Publish(2, "test", new DateOnly(2026, 1, 1), testsPassed: true, DateTime.UtcNow);
        await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None);
        return version.Id;
    }

    private async Task<MethodologyVersion> DraftAsync(EcrDbContext db, UseKind kind, Registry registry, string suffix)
    {
        var methodology = new Methodology(EcrCode.Create($"IM{_tag}{suffix}"), Text("m"));
        if (kind == UseKind.RowActivityFilter)
        {
            methodology.SetRowActivityFilter($"{registry.Code}:E1");
        }

        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var engine = kind == UseKind.ScriptSubstances ? MethodologyEngine.Script : MethodologyEngine.Formulas;
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, DateTime.UtcNow, engine);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        if (kind == UseKind.FormulaSubstances)
        {
            db.MethodologySubstances.Add(new MethodologySubstance(version.Id, registry.EntryId));
        }
        else if (kind == UseKind.ConstantScope)
        {
            var unit = await UnitAsync(db);
            var constant = new MethodologyConstant(version.Id, EcrCode.Create("K1"), 1m, unit);
            constant.SetScope(null, registry.EntryId);
            db.MethodologyConstants.Add(constant);
        }

        await db.SaveChangesAsync();
        return version;
    }

    /// <summary>A document month with one current result of the version, calculated an hour ago.</summary>
    private async Task<TestDocument> MonthAsync(int versionId, PeriodState state)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        var calculated = DateTime.UtcNow.AddHours(-1);
        var period = await db.Periods.SingleAsync(
            p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value);
        period.TransitionTo(PeriodState.Open, calculated);
        if (state == PeriodState.Closed)
        {
            period.TransitionTo(PeriodState.Closed, calculated);
        }

        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, calculated, document.DocumentId);
        run.Complete("Succeeded", calculated, null, null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        await new CalculationResultStore(db, new TestClock(calculated)).WriteResultsAsync(
            run.Id,
            [new CalculationOutput(
                document.DocumentId, "R-1", [new CalculationOutputValue(versionId, null, "tons", 1m, await UnitAsync(db))], [])],
            CancellationToken.None);
        await db.SaveChangesAsync();

        // The builder journals the cells it writes: the run must be the latest event of the month.
        // The clock of the application, as in the product: the edit that follows has it too, the one of the server may be some ms away.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalculationRun SET StartedAt = {DateTime.UtcNow}, InputsAsOfUtc = NULL WHERE Id = {run.Id}");
        return document;
    }

    /// <summary>Out of date in the document card, in the period map and in the results panel - all three must agree.</summary>
    private async Task<bool> StaleAsync(TestDocument document)
    {
        await using var db = Context();
        var period = document.PeriodKey.Value;
        var card = await StaleResultsByIdsQuery.Documents(db, period, [document.DocumentId]).AnyAsync();
        var list = await StaleResultsQuery.Documents(db, period).AnyAsync(r => r.DocumentId == document.DocumentId);
        var panel = (await new MethodologyStore(db)
            .GetCalculationFreshnessAsync(document.DocumentId, period, null, CancellationToken.None)).IsStale;
        Assert.Equal((card, card), (list, panel));
        return card;
    }

    private static Task<int> UnitAsync(EcrDbContext db)
        => db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

    private EcrDbContext Context() => new TestDocumentBuilder(sql.ConnectionString).CreateContext();

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
