using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Retirement;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F158: which formulas and scripts read a value of a record, asked before the changed value is saved.</summary>
public sealed partial class RegistryFieldRetirementSqlTests
{
    private const string EditData = Ecr.Application.Registries.UpsertRegistryEntryHandler.Permission;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_changed_text_names_the_formula_that_reads_it_and_a_changed_number_asks_nothing()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        await PublishAsync(await SeedDraftAsync(registry, "REGFIELD([Pick], 'Name')"), Substitute.For<IAuditWriter>());
        await PublishAsync(await SeedDraftAsync(registry), Substitute.For<IAuditWriter>());

        await using var db = Context();
        var named = await ValueReaders(db, EditData, Ecr.Application.Registries.GetRegistryUsageHandler.Permission)
            .HandleAsync(registry.Code, ["Name"], CancellationToken.None);
        var counted = await ValueReaders(db, EditData).HandleAsync(registry.Code, ["Name"], CancellationToken.None);
        var number = await ValueReaders(db, EditData).HandleAsync(registry.Code, ["Area"], CancellationToken.None);

        // A library another test left in this database may read any registry: it counts as one of which it cannot be told.
        Assert.Equal((1, true), (named.Total - named.MayRead, named.NamesShown));
        Assert.Equal(UsageKinds.TemplateFormula, named.Items[0].Kind);
        Assert.Equal((named.Total, false, 0), (counted.Total, counted.NamesShown, counted.Items.Count));
        Assert.Equal(0, number.Total);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Without_the_right_to_the_data_of_the_registry_nothing_is_said()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        await using var db = Context();

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => ValueReaders(db).HandleAsync(registry.Code, ["Name"], CancellationToken.None));
    }

    /// <summary>What finds a record by its key is recorded with the registry only; it is named when a part of the key changes.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_changed_part_of_the_key_names_what_looks_the_record_up()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var script = await SeedLibraryAsync("rows from T1; output O : kg = 1;", MethodologyKind.DataDriven);
        await using (var db = Context())
        {
            var area = await db.RegistryFieldDefs.SingleAsync(f => f.RegistryDefId == registry.Id && f.DataType == CellDataType.Decimal);
            area.Update(Text("Area"), 2, isRequired: true);
            db.RegistryKeyDefs.Add(new RegistryKeyDef(
                registry.Id, EcrCode.Create("PK"), Text("pk"), [area], isPrimary: true, ignoreCase: true, 1, Now));
            var rule = new RegistryRuleDef(
                registry.Id, EcrCode.Create("FINDS"), RegistryRuleKind.RequiredWhen, "1 = 1", ValidationSeverity.Warning, Text("Rule"));
            db.RegistryRuleDefs.Add(rule);
            await db.SaveChangesAsync();
            db.RegistryUses.AddRange(
                RegistryUse.ForRegistryRule(rule.Id, registry.Id, fieldPath: null),
                RegistryUse.ForMethodologyFormula(script.VersionId, "script", registry.Id, fieldPath: null),
                RegistryUse.ForMethodologyFormula(script.VersionId, "(lookup column)", registry.Id, fieldPath: null));
            await db.SaveChangesAsync();
        }

        await using var read = Context();
        var handler = ValueReaders(read, EditData, Ecr.Application.Registries.GetRegistryUsageHandler.Permission);
        var key = await handler.HandleAsync(registry.Code, ["Area"], CancellationToken.None);
        var name = await handler.HandleAsync(registry.Code, ["Name"], CancellationToken.None);

        Assert.Equal(key.Total, key.MayRead);
        Assert.Contains(key.Items, i => i.Label.StartsWith(script.Code + " v1.0", StringComparison.Ordinal));
        Assert.Contains(key.Items, i => i.Label.EndsWith(".FINDS", StringComparison.Ordinal));
        Assert.DoesNotContain(name.Items, i => i.Label.StartsWith(script.Code, StringComparison.Ordinal));
        Assert.DoesNotContain(name.Items, i => i.Label.EndsWith(".FINDS", StringComparison.Ordinal));
    }

    /// <summary>The price of a save does not grow with the templates that read the value.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_number_of_commands_does_not_grow_with_the_templates()
    {
        var one = await CommandsAsync(1);
        var four = await CommandsAsync(4);

        Assert.Equal((1, 4), (one.Certain, four.Certain));
        Assert.True(one.Commands == four.Commands, one.Text + Environment.NewLine + four.Text);
    }

    private async Task<(int Certain, int Commands, string Text)> CommandsAsync(int templates)
    {
        var registry = await SeedRegistryAsync(entries: 0);
        for (var i = 0; i < templates; i++)
        {
            await PublishAsync(await SeedDraftAsync(registry, "REGFIELD([Pick], 'Name')"), Substitute.For<IAuditWriter>());
        }

        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        counter.Tally.Reset();
        var answer = await ValueReaders(db, EditData).HandleAsync(registry.Code, ["Name"], CancellationToken.None);
        var seen = counter.Tally.Snapshot();
        return (answer.Total - answer.MayRead, seen.Total, seen.Format());
    }

    private static GetRegistryValueReadersHandler ValueReaders(EcrDbContext db, params string[] permissions)
    {
        var (user, clock) = Actors();
        var readers = new RegistryFieldReaders(
            new RegistryFieldReaderStore(db),
            new ScriptSourceCompiler(new MethodologyDraftStore(db), new MethodologyStore(db, 1000)), new RealFormulaEngine(),
            new Ecr.Application.Registries.Rules.RegistryRuleCompiler(new Ecr.Expressions.Parsing.Parser()), clock);
        return new GetRegistryValueReadersHandler(new RegistryStore(db), new RegistryKeyStore(db), readers, Access(permissions), user);
    }
}
