using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Retirement;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Retiring a registry field against the database: a template publication that reads the field and a retirement of it take turns,
/// and "Used by" costs the same number of commands whatever the number of entries and templates.
/// </summary>
[Collection("SqlServer")]
public sealed partial class RegistryFieldRetirementSqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 24, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>How long the publication holds its transaction open for the retirement to get through, if nothing stops it.</summary>
    private static readonly TimeSpan RivalWindow = TimeSpan.FromSeconds(3);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_retirement_waits_for_a_publication_that_reads_the_field_and_is_refused()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var versionId = await SeedDraftAsync(registry);

        var rivalDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Exception?>? rival = null;

        async Task<Exception?> RetireAsync()
        {
            await using var db = Context();
            var error = await Record.ExceptionAsync(() => Retirement(db).RetireAsync(
                registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));
            rivalDone.TrySetResult();
            return error;
        }

        // The publication has checked the fields and writes its journal inside the same transaction: start the rival there.
        var audit = Substitute.For<IAuditWriter>();
        audit.WritePublicationEventAsync(Arg.Any<PublicationEventRecord>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                rival = Task.Run(RetireAsync);
                await Task.WhenAny(rivalDone.Task, Task.Delay(RivalWindow));
            });

        await PublishAsync(versionId, audit);

        Assert.NotNull(rival);
        var refused = Assert.IsType<BusinessRuleException>(await rival);
        Assert.Equal("err.ECR-REG-0422.retireRead", refused.Details!["messageKey"]);
        await using var check = Context();
        Assert.False(await check.RegistryFieldDefs.AsNoTracking()
            .AnyAsync(f => f.RegistryDefId == registry.Id && f.RetiredAt != null));
    }

    /// <summary>The refusal names the registry only to a publisher who may see it.</summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_publication_that_reads_a_retired_field_is_refused(bool seesRegistry)
    {
        var registry = await SeedRegistryAsync(entries: 1);
        await using (var db = Context())
        {
            await Retirement(db).RetireAsync(
                registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None);
        }

        var versionId = await SeedDraftAsync(registry);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => PublishAsync(versionId, Substitute.For<IAuditWriter>(), seesRegistry));

        Assert.Equal(
            "err.ECR-REG-0422.publishReadsRetired" + (seesRegistry ? string.Empty : "Hidden"), refused.Details!["messageKey"]);
        Assert.Equal("Area", refused.Details["fieldCode"]);
        Assert.Equal(seesRegistry, refused.Details.ContainsKey("registryCode"));
        Assert.Equal(seesRegistry, refused.Message.Contains(registry.Code, StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Used_by_costs_the_same_with_one_entry_and_template_as_with_five()
    {
        var one = await MeasureUsageAsync(1);
        var five = await MeasureUsageAsync(5);

        Assert.Equal(1, one.Readers);
        Assert.Equal(5, five.Readers);
        Assert.True(one.Commands == five.Commands, $"1: {one.Commands}, 5: {five.Commands}\n{one.Detail}\n{five.Detail}");
    }

    /// <summary>A mapping that starts to write holds the registry row: a retirement of the field waits for it.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_retirement_waits_for_a_mapping_that_is_being_started()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        int fieldId;
        await using (var read = Context())
        {
            fieldId = await read.RegistryFieldDefs.Where(f => f.RegistryDefId == registry.Id && !f.IsKey)
                .Select(f => f.Id).SingleAsync();
        }

        await using var db = Context();
        await using var mapping = await db.Database.BeginTransactionAsync();
        Assert.False(await new CollectionStore(db, Actors().Clock).LockRegistryFieldIsRetiredAsync(fieldId, CancellationToken.None));

        var retirement = Task.Run(async () =>
        {
            await using var other = Context();
            await Retirement(other).RetireAsync(
                registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None);
        });
        var first = await Task.WhenAny(retirement, Task.Delay(RivalWindow));
        var waited = first != retirement;
        await mapping.CommitAsync();
        await retirement;

        Assert.True(waited, "The retirement did not wait for the transaction of the mapping.");
    }

    /// <summary>DOCVALUE picks rows of another document by a registry field: a publication with a retired one is refused.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_publication_whose_DOCVALUE_reads_a_retired_field_is_refused()
    {
        var registry = await SeedRegistryAsync(entries: 1);
        await using (var db = Context())
        {
            await Retirement(db).RetireAsync(
                registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None);
        }

        var versionId = await SeedDraftAsync(
            registry, $"DOCVALUE('SRC', REGFIELD(REGFIND('{registry.Code}', [Pick]), 'Area'), 'R1')");

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => PublishAsync(versionId, Substitute.For<IAuditWriter>()));

        Assert.Equal("err.ECR-REG-0422.publishReadsRetired", refused.Details!["messageKey"]);
    }

    private async Task<(int Readers, int Commands, string Detail)> MeasureUsageAsync(int count)
    {
        var registry = await SeedRegistryAsync(entries: count);
        for (var i = 0; i < count; i++)
        {
            await PublishAsync(await SeedDraftAsync(registry), Substitute.For<IAuditWriter>());
        }

        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        counter.Tally.Reset();
        var usage = await Retirement(db).UsageAsync(registry.Code, "Area", CancellationToken.None);
        var seen = counter.Tally.Snapshot();

        Assert.Equal(count, usage.EntriesWithValue);
        return (usage.Uses.Count, seen.Total, seen.Format());
    }

    private RegistryFieldRetirementHandler Retirement(
        EcrDbContext db, IAuditWriter? audit = null, Ecr.Application.Ports.IRegistryBindingLock? bindingLock = null)
    {
        var (user, clock) = Actors();
        var access = Access(Ecr.Application.Registries.SaveRegistryDefinitionHandler.Permission,
            Ecr.Application.Registries.PublishRegistryDefinitionHandler.Permission);
        var methodologies = new MethodologyStore(db, 1000);
        var store = new RegistryFieldReaderStore(db);
        var readers = new RegistryFieldReaders(
            store, new MethodologyDraftStore(db),
            new ScriptSourceCompiler(new MethodologyDraftStore(db), methodologies), new RealFormulaEngine(),
            new Ecr.Application.Registries.Rules.RegistryRuleCompiler(new Ecr.Expressions.Parsing.Parser()), clock);
        return new RegistryFieldRetirementHandler(
            new RegistryStore(db), new RegistryKeyStore(db), store, readers, bindingLock ?? new RegistryBindingLock(db),
            new UnitOfWork(db, clock, user), audit ?? Substitute.For<IAuditWriter>(), access, user, clock);
    }

    private GetRetiredFieldReadsHandler MonthReads(EcrDbContext db, params string[] permissions)
    {
        var (user, clock) = Actors();
        var access = Access(permissions);
        access.CanReadDocumentAsync(Arg.Any<Ecr.Application.Security.AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Ecr.Application.Security.EditDecision.Allow());
        var methodologies = new MethodologyStore(db, 1000);
        var store = new RegistryFieldReaderStore(db);
        var readers = new RegistryFieldReaders(
            store, new MethodologyDraftStore(db),
            new ScriptSourceCompiler(new MethodologyDraftStore(db), methodologies), new RealFormulaEngine(),
            new Ecr.Application.Registries.Rules.RegistryRuleCompiler(new Ecr.Expressions.Parsing.Parser()), clock);
        return new GetRetiredFieldReadsHandler(new RegistryStore(db), store, readers, access, user);
    }

    private async Task PublishAsync(int versionId, IAuditWriter audit, bool seesRegistry = true)
    {
        var access = seesRegistry ? Access("Template.Publish", "Registry.View") : Access("Template.Publish");
        var (user, clock) = Actors();
        await using var db = Context();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        await new PublishTemplateVersionHandler(
            new Repository<TemplateVersion, int>(db), new TemplateVersionStore(db), new RealFormulaEngine(), new CalculationBindingStore(db),
            new MetadataCache(memory, db), new UnitCatalog(db), access, user, audit, new UnitOfWork(db, clock, user),
            clock, new Ecr.Infrastructure.Reporting.ReportViewGenerator(db),
            registries: new RegistryStore(db), registryUses: new RegistryUseStore(db),
            fieldReaders: new RegistryFieldReaderStore(db))
            .PublishAsync(versionId, userId: 9, reason: "Test", CancellationToken.None);
    }

    /// <summary>A registry with a key field and the field <c>Area</c>; every entry has a value of both.</summary>
    private async Task<RegistryDef> SeedRegistryAsync(int entries)
    {
        await using var db = Context();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create("RF" + tag), Text("Retire " + tag), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var name = new RegistryFieldDef(registry.Id, EcrCode.Create("Name"), Text("Name"), CellDataType.String, 1);
        name.MarkKey(true);
        var area = new RegistryFieldDef(registry.Id, EcrCode.Create("Area"), Text("Area"), CellDataType.Decimal, 2);
        db.RegistryFieldDefs.AddRange(name, area);
        await db.SaveChangesAsync();

        for (var i = 0; i < entries; i++)
        {
            var entry = new RegistryEntry(registry.Id, EcrCode.Create($"E{tag}{i}"), Text($"Entry {i}"));
            db.RegistryEntries.Add(entry);
            var value = new RegistryValue(entry, area.Id);
            value.Set(CellDataType.Decimal, 1m, unitId: null);
            db.RegistryValues.Add(value);
        }

        await db.SaveChangesAsync();
        return registry;
    }

    /// <summary>A draft template version whose column formula reads <c>Area</c> through a lookup column.</summary>
    private async Task<int> SeedDraftAsync(RegistryDef registry, string expression = "REGFIELD([Pick], 'Area')")
    {
        await using var db = Context();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var template = new Template(EcrCode.Create($"RF{tag}"), Text("Template"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create($"S{tag}"), Text("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(
            sheet.Id, EcrCode.Create($"T{tag}"), Text("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var pick = new ColumnDef(table.Id, EcrCode.Create("Pick"), Text("Pick"), 1, CellDataType.Lookup);
        pick.SetLookup(registry.Id);
        var total = new ColumnDef(table.Id, EcrCode.Create("Total"), Text("Total"), 2, CellDataType.Decimal);
        db.ColumnDefs.AddRange(pick, total);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("R1"), 1, Text("Row"), RowKind.Item));
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(total.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        return version.Id;
    }

    private static IAccessDecisionService Access(params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = 9 };
        foreach (var permission in permissions)
        {
            builder = builder.Permission(permission);
        }

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(builder.Build());
        return access;
    }

    private static (ICurrentUser User, IClock Clock) Actors()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        user.Language.Returns("en");
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        return (user, clock);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
