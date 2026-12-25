using System.Collections.Concurrent;
using System.Data.Common;
using Ecr.Application;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>The world of the test: three registries, one document with a lookup column, and the layer that notes the reads.</summary>
public sealed partial class MethodologyRegistryReadsTests
{
    private sealed record World(
        TestDocumentBuilder Builder, TestDocument Document, string Tag, int TemplateVersionId, string TableCode, int OutputColumnId,
        long FuelEntry, int MethodologyId, int VersionId, int? LibraryId, ReadLog Log)
    {
        public string Code(string registry) => $"{registry}_{Tag}";
    }

    /// <summary>Registries read from a snapshot (codes, entries) and the text of every SQL command.</summary>
    private sealed class ReadLog : DbCommandInterceptor
    {
        public ConcurrentDictionary<string, byte> Codes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ConcurrentDictionary<long, byte> Entries { get; } = new();

        public ConcurrentBag<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class NotingLoader(IRegistrySnapshotLoader inner, ReadLog log) : IRegistrySnapshotLoader
    {
        public async Task<IRegistrySnapshot> LoadAsync(
            IReadOnlyCollection<int> registryDefIds, DateOnly businessDate, DateTime? registryAsOfUtc, CancellationToken ct)
            => new NotingSnapshot(await inner.LoadAsync(registryDefIds, businessDate, registryAsOfUtc, ct), log);

        public async Task<IRegistrySnapshotSource> LoadSourceAsync(
            IReadOnlyCollection<int> registryDefIds, DateTime? registryAsOfUtc, CancellationToken ct)
            => new NotingSource(await inner.LoadSourceAsync(registryDefIds, registryAsOfUtc, ct), log);
    }

    private sealed class NotingSource(IRegistrySnapshotSource inner, ReadLog log) : IRegistrySnapshotSource
    {
        public IRegistrySnapshot Build(DateOnly businessDate) => new NotingSnapshot(inner.Build(businessDate), log);
    }

    private sealed class NotingSnapshot(IRegistrySnapshot inner, ReadLog log) : IRegistrySnapshot
    {
        public IReadOnlyList<long>? GetEntries(string registryCode) => Note(registryCode, inner.GetEntries(registryCode));

        public IReadOnlyList<long>? FindByPrimaryKey(string registryCode, IReadOnlyList<ExpressionValue> keyParts)
            => Note(registryCode, inner.FindByPrimaryKey(registryCode, keyParts));

        public IReadOnlyList<long>? FindReferencing(string registryCode, string lookupFieldCode, long targetEntryId)
            => Note(registryCode, inner.FindReferencing(registryCode, lookupFieldCode, targetEntryId));

        public ExpressionValue GetField(long entryId, string fieldCode)
        {
            log.Entries.TryAdd(entryId, 0);
            return inner.GetField(entryId, fieldCode);
        }

        private T Note<T>(string registryCode, T value)
        {
            log.Codes.TryAdd(registryCode, 0);
            return value;
        }
    }

    /// <summary>FUEL (FACTOR, GROUP → GROUP registry), GROUP (WEIGHT), PART (composition of FUEL); a table with a lookup column FUEL.</summary>
    private async Task<World> ArrangeAsync(
        MethodologyEngine engine, string? formula = null, string? libraryFormula = null, string? columnDefault = null)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();

        var group = Registry("GROUP_" + tag);
        var fuel = Registry("FUEL_" + tag);
        var part = Registry("PART_" + tag);
        db.RegistryDefs.AddRange(group, fuel, part);
        await db.SaveChangesAsync();
        var weight = new RegistryFieldDef(group.Id, EcrCode.Create("WEIGHT"), Name("weight"), CellDataType.Decimal, 1);
        var factor = new RegistryFieldDef(fuel.Id, EcrCode.Create("FACTOR"), Name("factor"), CellDataType.Decimal, 1);
        var toGroup = new RegistryFieldDef(fuel.Id, EcrCode.Create("GROUP"), Name("group"), CellDataType.Lookup, 2);
        toGroup.PointTo(group.Id);
        var ofFuel = new RegistryFieldDef(part.Id, EcrCode.Create("OWNER"), Name("owner"), CellDataType.Lookup, 1);
        ofFuel.PointTo(fuel.Id);
        ofFuel.ComposeInto(ParentDeletePolicy.Restrict);
        db.RegistryFieldDefs.AddRange(weight, factor, toGroup, ofFuel);
        var (g1, f1, p1) = (Entry(group.Id, "G1"), Entry(fuel.Id, "F1"), Entry(part.Id, "P1"));
        db.RegistryEntries.AddRange(g1, f1, p1);
        await db.SaveChangesAsync();
        db.RegistryValues.AddRange(
            Value(g1.Id, weight.Id, CellDataType.Decimal, 3m), Value(f1.Id, factor.Id, CellDataType.Decimal, 2m),
            Value(f1.Id, toGroup.Id, CellDataType.Lookup, g1.Id), Value(p1.Id, ofFuel.Id, CellDataType.Lookup, f1.Id));

        var column = new ColumnDef(document.TableDefId, EcrCode.Create("FUEL"), Name("fuel"), 90, CellDataType.Lookup);
        column.SetLookup(fuel.Id);
        column.SetPresentation(columnDefault, null, null);
        db.ColumnDefs.Add(column);

        int? libraryId = null;
        if (libraryFormula is not null)
        {
            libraryId = (await VersionAsync(db, "ML" + tag, engine, MethodologyKind.Library, "LIBF", Text(libraryFormula, tag))).MethodologyId;
        }

        var (methodologyId, versionId) = await VersionAsync(db, "MM" + tag, engine, MethodologyKind.DataDriven, "OUT", Text(formula, tag));
        if (libraryId is { } imported)
        {
            db.MethodologyImports.Add(new MethodologyImport(versionId, imported, methodologyId));
        }

        db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, document.ColumnDefIds[^1], methodologyId, "OUT", "{}"));
        await db.SaveChangesAsync();

        var tableCode = await db.TableDefs.Where(t => t.Id == document.TableDefId).Select(t => t.Code).SingleAsync();
        return new World(
            builder, document, tag, document.TemplateVersionId, tableCode, document.ColumnDefIds[^1], f1.Id, methodologyId, versionId, libraryId,
            new ReadLog());
    }

    private static string? Text(string? expression, string tag) => expression?.Replace("{FUEL}", "FUEL_" + tag, StringComparison.Ordinal);

    private static async Task<(int MethodologyId, int VersionId)> VersionAsync(
        EcrDbContext db, string code, MethodologyEngine engine, MethodologyKind kind, string formulaCode, string? expression, int? methodologyId = null,
        DateOnly? from = null)
    {
        if (methodologyId is null)
        {
            var methodology = new Methodology(EcrCode.Create(code), Name(code));
            methodology.SetKind(kind);
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            methodologyId = methodology.Id;
        }

        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var version = new MethodologyVersion(methodologyId.Value, from is null ? "1.0" : "2.0", CalculationLevel.Configuration, 1, now, engine);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        if (expression is not null)
        {
            db.MethodologyFormulas.Add(new MethodologyFormula(version.Id, EcrCode.Create(formulaCode), expression));
            if (kind != MethodologyKind.Library)
            {
                db.MethodologyOutputs.Add(new MethodologyOutput(version.Id, EcrCode.Create(formulaCode), await KgAsync(db), 1));
            }
        }

        // The state a published version has; its records are written by the product code under test.
        await db.SaveChangesAsync();
        version.Publish(2, "test", from ?? From, testsPassed: true, now);
        await db.SaveChangesAsync();
        return (methodologyId.Value, version.Id);
    }

    /// <summary>The records of a script publication (<see cref="ScriptMaterializer"/>), with the script stored in the version.</summary>
    private static async Task<int> PublishScriptAsync(ServiceProvider provider, World w, string text)
    {
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.Empty(compiled.Diagnostics);
        await using (var db = w.Builder.CreateContext())
        {
            await db.MethodologyVersions.Where(v => v.Id == w.VersionId).ExecuteUpdateAsync(s => s
                .SetProperty(v => v.ScriptText, text).SetProperty(v => v.ScriptHash, ScriptCompiler.Hash(text)));
        }

        await using var scope = provider.CreateAsyncScope();
        var table = new LiveTable(
            w.Document.TemplateId, "T", w.TemplateVersionId, w.Document.TableDefId, w.TableCode,
            [new LiveColumn(1, "FUEL", CellDataType.Lookup, false, null, null)], []);
        var materializer = scope.ServiceProvider.GetRequiredService<ScriptMaterializer>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        // As the switch of the engine does: inside a transaction, the rows of the registries stay locked until the end of it.
        await uow.ExecuteInTransactionAsync(async ct =>
        {
            await materializer.WriteForSwitchAsync(
                w.VersionId, w.MethodologyId, compiled.Script!, new ScriptEnvironment([], [table], []), ct);
            await uow.SaveChangesAsync(ct);
        }, default);
        return w.VersionId;
    }

    /// <summary>The records of a formula publication: the same pass as in the publish handler, without the golden set.</summary>
    private static async Task PublishFormulasAsync(ServiceProvider provider, int versionId)
    {
        await using var scope = provider.CreateAsyncScope();
        var methodology = await scope.ServiceProvider.GetRequiredService<IMethodologyStore>().FindByVersionAsync(versionId, default);
        await scope.ServiceProvider.GetRequiredService<IFormulaLinkRebuilder>()
            .RebuildAsync(methodology!, methodology!.Versions.Single(v => v.Id == versionId), default);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(default);
    }

    /// <summary>One row with <c>FUEL = F1</c> through the module that the recalculation would use.</summary>
    private static async Task CalculateAsync(ServiceProvider provider, World w, int versionId)
    {
        await using var scope = provider.CreateAsyncScope();
        MethodologyDescriptor descriptor;
        await using (var db = w.Builder.CreateContext())
        {
            var v = await db.MethodologyVersions.AsNoTracking().SingleAsync(x => x.Id == versionId);
            descriptor = new MethodologyDescriptor(
                v.MethodologyId, v.Id, "MM" + w.Tag, v.Version, v.Level, v.NumericMode, v.CalendarMode, v.TraceLevel, v.Engine);
        }

        var module = scope.ServiceProvider.GetServices<ICalculationModule>().First(m => m.CanHandle(descriptor));
        var output = await module.ExecuteAsync(
            new CalculationInput(
                descriptor, w.Document.DocumentId, w.Document.TableInstanceId, w.Document.PeriodKey, "R1",
                [new CalculationArgument("FUEL", null, null, null, w.FuelEntry)]),
            default);
        Assert.True(output.StepError is null, $"{output.StepError?.StepCode}: {output.StepError?.ErrorCode}");
        Assert.NotEmpty(output.Values);
    }

    /// <summary>Read ⊆ recorded, and the registries the case is about are recorded.</summary>
    private static async Task AssertRecordedAsync(World w, int versionId, string name, string expected)
    {
        await using var db = w.Builder.CreateContext();
        var entries = w.Log.Entries.Keys.ToList();
        var read = await db.RegistryEntries.Where(e => entries.Contains(e.Id))
            .Join(db.RegistryDefs, e => e.RegistryDefId, d => d.Id, (e, d) => d.Code).Distinct().ToListAsync();
        var recorded = await RecordedAsync(w, versionId);
        var missing = read.Concat(w.Log.Codes.Keys).Concat(expected.Split(',').Select(w.Code))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(c => !recorded.Contains(c, StringComparer.OrdinalIgnoreCase))
            .Select(c => c.Replace("_" + w.Tag, string.Empty, StringComparison.Ordinal))
            .ToList();
        Assert.True(missing.Count == 0, $"{name}: read but not recorded: {string.Join(", ", missing)}");
    }

    private static async Task<List<string>> RecordedAsync(World w, int versionId)
    {
        await using var db = w.Builder.CreateContext();
        return await db.RegistryUses.Where(u => u.SourceKind == RegistryUse.MethodologyVersionSource && u.SourceId == versionId)
            .Join(db.RegistryDefs, u => u.RegistryDefId, d => d.Id, (u, d) => d.Code).Distinct().ToListAsync();
    }

    private ServiceProvider Provider(World w)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(1);
        user.Language.Returns("en");
        services.AddSingleton(user);
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        services.AddScoped(_ => new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(w.Log).Options));
        services.AddScoped<IRegistrySnapshotLoader>(p => new NotingLoader(new RegistrySnapshotLoader(p.GetRequiredService<EcrDbContext>()), w.Log));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private static Task<int> KgAsync(EcrDbContext db) => db.Units.Where(u => u.Code == "kg").Select(u => u.Id).SingleAsync();

    private static RegistryDef Registry(string code) => new(EcrCode.Create(code), Name(code), isTemporal: false);

    private static RegistryEntry Entry(int registryId, string code) => new(registryId, EcrCode.Create(code), Name(code), 1);

    private static RegistryValue Value(long entryId, int fieldId, CellDataType type, object value)
    {
        var result = new RegistryValue(entryId, fieldId);
        result.Set(type, value, null);
        return result;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
