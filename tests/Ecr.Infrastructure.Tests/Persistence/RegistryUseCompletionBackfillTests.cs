using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-registry-use-complete: versions published before the rule get their uses at the start of the application - once, by one instance, and
/// never over a publication.
/// </summary>
/// <remarks>
/// Every case has its own state key and names its versions: the database is shared. Mutation proof: drop the comparison under the lock -
/// the publication case is red; drop the failed ids from the state - the retry case is red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-registry-use-complete")]
public sealed partial class RegistryUseCompletionBackfillTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    private string StateKey => "Test.UseCompletion." + _tag;

    /// <summary>Both kinds are recorded, the second start adds nothing, and no use of a methodology looks like a named one.</summary>
    [Fact]
    public async Task Published_versions_get_their_uses_once()
    {
        var named = await RegistryAsync("N");
        var reached = await RegistryAsync("R");
        var document = await _builder.BuildAsync();
        var lookup = await LookupColumnAsync(document, reached);
        var formula = await FormulaAsync(document, $"REGCOUNT('{named.Code}') + REGFIELD([{lookup}], 'RATE')");
        await PublishTemplateAsync(document);
        var version = await MethodologyAsync("M", $"REGCOUNT('{named.Code}') + REGFIELD(@{lookup}, 'RATE')", document);

        Assert.True(await RunAsync([document.TemplateVersionId], [version]) >= 4);
        var first = await UsesAsync(formula, version);
        Assert.Equal(0, await RunAsync([document.TemplateVersionId], [version]));

        Assert.Equal(first, await UsesAsync(formula, version));
        Assert.Equal(
            new[] { named.Id, reached.Id }.Order(),
            first.Where(u => u.Kind == RegistryUse.TemplateFormulaSource).Select(u => u.Registry).Distinct().Order());
        var ofMethodology = first.Where(u => u.Kind == RegistryUse.MethodologyVersionSource).ToList();
        Assert.Equal(new[] { named.Id, reached.Id }.Order(), ofMethodology.Select(u => u.Registry).Order());

        // ⛔ A named use would change the composition of the calculation subjects and queue their months.
        Assert.All(ofMethodology, u => Assert.StartsWith(RegistryReadReasons.Mark, u.Code, StringComparison.Ordinal));
        await using var db = _builder.CreateContext();
        Assert.False(await db.RegistryUses.Named().AnyAsync(u => u.SourceKind == RegistryUse.MethodologyVersionSource && u.SourceId == version));
        var state = await StateAsync();
        Assert.True(state.Done);
        Assert.Equal((document.TemplateVersionId, version), (state.Templates.LastId, state.Methodologies.LastId));
    }

    /// <summary>Drafts are not read: their publication records them.</summary>
    [Fact]
    public async Task Draft_is_left_to_its_publication()
    {
        var registry = await RegistryAsync("N");
        var document = await _builder.BuildAsync();
        var formula = await FormulaAsync(document, $"REGCOUNT('{registry.Code}')");

        Assert.Equal(0, await RunAsync([document.TemplateVersionId], []));

        Assert.Empty(await UsesAsync(formula, 0));
    }

    /// <summary>A script reads through its library; every published version that imports a library gets what the library reads.</summary>
    [Fact]
    public async Task Importer_of_a_library_gets_its_registries()
    {
        var registry = await RegistryAsync("L");
        var library = await MethodologyAsync("LIB", $"REGCOUNT('{registry.Code}')", document: null, library: true);
        var importer = await MethodologyAsync("IMP", "1 + 1", document: null, imports: library);

        await RunAsync([], [library, importer]);

        await using var db = _builder.CreateContext();
        Assert.Equal(
            [RegistryReadReasons.Library],
            await db.RegistryUses.Where(u => u.SourceKind == 1 && u.SourceId == importer && u.RegistryDefId == registry.Id)
                .Select(u => u.FormulaCode!).ToListAsync());
    }

    /// <summary>A methodology that is no library can be imported by formulas too; the importer reads what its later editions read.</summary>
    [Fact]
    public async Task Importer_of_an_ordinary_methodology_gets_the_registries_of_its_later_edition()
    {
        var registry = await RegistryAsync("O");
        var ordinary = await MethodologyAsync("ORD", "1 + 1", document: null);
        var importer = await MethodologyAsync("IMP", "1 + 1", document: null, imports: ordinary);
        int later;
        await using (var db = _builder.CreateContext())
        {
            var methodologyId = await db.MethodologyVersions.Where(v => v.Id == ordinary).Select(v => v.MethodologyId).SingleAsync();
            var version = new MethodologyVersion(
                methodologyId, "2.0", CalculationLevel.Configuration, 1, DateTime.UtcNow, MethodologyEngine.Formulas);
            version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync();
            db.MethodologyFormulas.Add(new MethodologyFormula(version.Id, EcrCode.Create("F1"), $"REGCOUNT('{registry.Code}')"));
            await db.SaveChangesAsync();
            version.Publish(2, "test", new DateOnly(2026, 6, 1), testsPassed: true, DateTime.UtcNow);
            await db.SaveChangesAsync();
            later = version.Id;
        }

        await RunAsync([], [ordinary, importer, later]);

        await using var read = _builder.CreateContext();
        Assert.Equal(
            [RegistryReadReasons.Library],
            await read.RegistryUses.Where(u => u.SourceKind == 1 && u.SourceId == importer && u.RegistryDefId == registry.Id)
                .Select(u => u.FormulaCode!).ToListAsync());
    }

    /// <summary>A version that cannot be read stops nobody: it stays in the state, and the next start tries it again.</summary>
    [Fact]
    public async Task Failed_version_is_kept_and_tried_again()
    {
        var registry = await RegistryAsync("N");
        var broken = await MethodologyAsync("BAD", "1 +", document: null);
        var good = await MethodologyAsync("OK", $"REGCOUNT('{registry.Code}')", document: null);

        Assert.Equal(1, await RunAsync([], [broken, good]));
        Assert.Equal((true, good), ((await StateAsync()).Done, (await StateAsync()).Methodologies.LastId));
        Assert.Equal([broken], (await StateAsync()).Methodologies.Failed);

        // Still broken: tried once more, still kept, nothing else is read again.
        Assert.Equal(0, await RunAsync([], [broken, good]));
        Assert.Equal([broken], (await StateAsync()).Methodologies.Failed);
    }

    /// <summary>The reason of the failure is gone: the next start records the uses and forgets the version.</summary>
    [Fact]
    public async Task Failure_that_is_gone_is_forgotten()
    {
        var registry = await RegistryAsync("N");
        var version = await MethodologyAsync("M", $"REGCOUNT('{registry.Code}')", document: null);

        Assert.Equal(0, await RunAsync([], [version], () => throw new InvalidOperationException("synthetic")));
        Assert.Equal([version], (await StateAsync()).Methodologies.Failed);
        Assert.Empty(await UsesAsync(0, version));

        Assert.Equal(1, await RunAsync([], [version]));
        Assert.Empty((await StateAsync()).Methodologies.Failed);
    }

    /// <summary>Published again between the reading and the write: the uses of the publication stay as they are.</summary>
    [Fact]
    public async Task Publication_in_between_wins()
    {
        var old = await RegistryAsync("N");
        var published = await RegistryAsync("P");
        var version = await MethodologyAsync("M", $"REGCOUNT('{old.Code}')", document: null);

        var added = await RunAsync([], [version], async () =>
        {
            await using var other = _builder.CreateContext();
            await new RegistryUseStore(other).ReplaceMethodologyUsesAsync(
                version, [RegistryUse.ForMethodologyFormula(version, "F1", published.Id, null)], CancellationToken.None);
            await other.SaveChangesAsync();
        });

        Assert.Equal(0, added);
        Assert.Equal([(published.Id, "F1")], (await UsesAsync(0, version)).Select(u => (u.Registry, u.Code)));
        Assert.Empty((await StateAsync()).Methodologies.Failed);
    }

    /// <summary>A publication that holds the version is not waited for: the version is tried by the next start.</summary>
    [Fact]
    public async Task Version_held_by_a_publication_is_left_for_the_next_start()
    {
        var registry = await RegistryAsync("N");
        var version = await MethodologyAsync("M", $"REGCOUNT('{registry.Code}')", document: null);
        await using (var other = _builder.CreateContext())
        {
            await using var publication = await other.Database.BeginTransactionAsync();
            await other.Database.ExecuteSqlAsync($"UPDATE calc.MethodologyVersion SET Status = Status WHERE Id = {version}");

            Assert.Equal(0, await RunAsync([], [version]));
        }

        Assert.Equal([version], (await StateAsync()).Methodologies.Failed);
        Assert.Equal(1, await RunAsync([], [version]));
    }

    /// <summary>Two instances start together: one does the work, the other one goes on without waiting.</summary>
    [Fact]
    public async Task Second_instance_skips_the_work()
    {
        var registry = await RegistryAsync("N");
        var version = await MethodologyAsync("M", $"REGCOUNT('{registry.Code}')", document: null);
        var second = -1;

        var first = await RunAsync([], [version], async () => second = await RunAsync([], [version]));

        Assert.Equal((1, 0), (first, second));
        Assert.Single(await UsesAsync(0, version));
        await using var db = _builder.CreateContext();
        await using var free = await SqlDistributedLock.TryAcquireAsync(sql.ConnectionString, Backfill(db, [], []).LockResource, default);
        Assert.NotNull(free);
    }

    /// <summary>The process stops in the middle: the next start goes on with the versions that are left.</summary>
    [Fact]
    public async Task Stopped_start_goes_on_from_the_same_place()
    {
        var registry = await RegistryAsync("N");
        var first = await MethodologyAsync("M1", $"REGCOUNT('{registry.Code}')", document: null);
        var last = await MethodologyAsync("M2", $"REGCOUNT('{registry.Code}')", document: null);
        using var stop = new CancellationTokenSource();
        var read = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync([], [first, last], () =>
        {
            if (++read == 2)
            {
                stop.Cancel();
            }

            return Task.CompletedTask;
        }, ct: stop.Token));
        Assert.Equal((false, first), ((await StateAsync()).Done, (await StateAsync()).Methodologies.LastId));

        read = 10;
        Assert.Equal(1, await RunAsync([], [first, last], () =>
        {
            read++;
            return Task.CompletedTask;
        }));
        Assert.Equal(11, read);
        Assert.True((await StateAsync()).Done);
    }

    /// <summary>A new revision of the rule reads every version again and adds only what is missing.</summary>
    [Fact]
    public async Task New_revision_reads_everything_again()
    {
        var registry = await RegistryAsync("N");
        var version = await MethodologyAsync("M", $"REGCOUNT('{registry.Code}')", document: null);
        Assert.Equal(1, await RunAsync([], [version]));
        await using (var db = _builder.CreateContext())
        {
            await db.RegistryUses.Where(u => u.SourceKind == 1 && u.SourceId == version).ExecuteDeleteAsync();
        }

        Assert.Equal(0, await RunAsync([], [version]));
        Assert.Equal(1, await RunAsync([], [version], revision: RegistryUseCompletionBackfill.CurrentRevision + 1));
    }

    /// <summary>F374: not the answer «nothing to do»: the caller must repeat the step.</summary>
    [Fact]
    public async Task Failure_of_the_step_is_told()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => RegistryUseCompletionBackfill.QueueAtStartAsync(services, NullLogger.Instance, CancellationToken.None));
    }

    /// <summary>The start queues the job while something is left: nothing read yet, a new revision, a stopped run, a failed version.</summary>
    /// <param name="state">What was saved.</param>
    /// <param name="left">Something is left.</param>
    [Theory]
    [InlineData("none", true)]
    [InlineData("stopped", true)]
    [InlineData("failed", true)]
    [InlineData("older rule", true)]
    [InlineData("done", false)]
    public void Start_queues_the_job_only_while_something_is_left(string state, bool left)
    {
        var saved = state == "none" ? null : new RegistryUseCompletionState { Revision = 2, Done = state != "stopped" };
        if (state == "failed")
        {
            saved!.Libraries.Failed.Add(7);
        }

        Assert.Equal(left, RegistryUseCompletionBackfill.HasWork(saved, state == "older rule" ? 3 : 2));
    }

    /// <summary>The progress starts at 0, never goes back and never says 100 before the end.</summary>
    [Fact]
    public async Task Progress_grows_with_the_versions()
    {
        var registry = await RegistryAsync("P");
        var first = await MethodologyAsync("P1", $"REGCOUNT('{registry.Code}')", document: null);
        var second = await MethodologyAsync("P2", $"REGCOUNT('{registry.Code}')", document: null);
        var told = new List<int>();
        await using var db = _builder.CreateContext();

        await Backfill(db, [], [first, second], report: (percent, _) => { told.Add(percent); return Task.CompletedTask; })
            .RunAsync(CancellationToken.None);

        Assert.Equal(2, told.Count);
        Assert.Equal(0, told[0]);
        Assert.Equal(told.Order(), told);
        Assert.All(told, percent => Assert.InRange(percent, 0, 99));
    }

    private async Task<int> RunAsync(
        IReadOnlyCollection<int> templates, IReadOnlyCollection<int> methodologies, Func<Task>? afterRead = null, int? revision = null,
        CancellationToken ct = default)
    {
        await using var db = _builder.CreateContext();
        return await Backfill(db, templates, methodologies, afterRead, revision).RunAsync(ct);
    }

    private RegistryUseCompletionBackfill Backfill(
        EcrDbContext db, IReadOnlyCollection<int> templates, IReadOnlyCollection<int> methodologies, Func<Task>? afterRead = null,
        int? revision = null, Microsoft.Extensions.Logging.ILogger? logger = null, Func<int, CancellationToken, Task>? report = null,
        string? build = null)
    {
        var store = new MethodologyStore(db);
        var reader = new PublishedRegistryUseReader(
            new TemplateVersionStore(db), store, new CalculationBindingStore(db), new RegistryStore(db), new RegistryKeyStore(db),
            new RealFormulaEngine(), new ScriptSourceCompiler(new MethodologyDraftStore(db), store));
        return new RegistryUseCompletionBackfill(db, reader, new RegistryUseStore(db), logger)
        {
            StateKey = StateKey,
            Revision = revision ?? RegistryUseCompletionBackfill.CurrentRevision,
            OnlyTemplates = templates,
            OnlyMethodologies = methodologies,
            Build = build ?? RegistryUseCompletionBackfill.CurrentBuild,
            AfterRead = afterRead,
            Report = report,
        };
    }

    /// <summary>
    /// A formula of an earlier publication that the parser refuses today: the other formulas of the version are recorded, and the log says
    /// which one is missing - version, sheet, table and place - with its reason, not only that something was skipped.
    /// </summary>
    [Fact]
    public async Task Formula_that_does_not_parse_is_named_in_the_log()
    {
        var registry = await RegistryAsync("P");
        var document = await _builder.BuildAsync();
        await FormulaAsync(document, $"REGCOUNT('{registry.Code}'");
        var good = await FormulaAsync(document, $"REGCOUNT('{registry.Code}')");
        await PublishTemplateAsync(document);
        var log = new ListLogger();

        await using (var db = _builder.CreateContext())
        {
            await Backfill(db, [document.TemplateVersionId], [], afterRead: null, revision: null, log).RunAsync(CancellationToken.None);
        }

        Assert.Equal(registry.Id, Assert.Single(await UsesAsync(good, 0)).Registry);
        await using var read = _builder.CreateContext();
        var table = await read.TableDefs.Where(t => t.Id == document.TableDefId).Select(t => t.Code).SingleAsync();
        var column = await read.ColumnDefs.Where(c => c.Id == document.ColumnDefIds[1]).Select(c => c.Code).SingleAsync();
        var line = Assert.Single(log.Lines, l => l.Contains($"{document.SheetCode} / {table} / {column}", StringComparison.Ordinal));
        Assert.Contains(document.TemplateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture), line, StringComparison.Ordinal);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    private async Task<RegistryUseCompletionState> StateAsync()
    {
        await using var db = _builder.CreateContext();
        return Assert.IsType<RegistryUseCompletionState>(await RegistryUseCompletionState.ReadAsync(db, StateKey, CancellationToken.None));
    }

    private sealed record Use(long Id, byte Kind, int Registry, string? Code);

    private async Task<List<Use>> UsesAsync(int formulaId, int versionId)
    {
        await using var db = _builder.CreateContext();
        return await db.RegistryUses.AsNoTracking()
            .Where(u => (u.SourceKind == 0 && u.SourceId == formulaId) || (u.SourceKind == 1 && u.SourceId == versionId))
            .OrderBy(u => u.Id)
            .Select(u => new Use(u.Id, u.SourceKind, u.RegistryDefId, u.FormulaCode))
            .ToListAsync();
    }

    private async Task<RegistryDef> RegistryAsync(string suffix)
    {
        await using var db = _builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"RC{_tag}{suffix}"), Text("Registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        db.RegistryFieldDefs.Add(new RegistryFieldDef(registry.Id, EcrCode.Create("RATE"), Text("Rate"), CellDataType.Decimal, 1));
        await db.SaveChangesAsync();
        return registry;
    }

    /// <summary>A lookup column of the table of the document; the answer is its code.</summary>
    private async Task<string> LookupColumnAsync(TestDocument document, RegistryDef registry)
    {
        await using var db = _builder.CreateContext();
        var column = new ColumnDef(document.TableDefId, EcrCode.Create("FUEL" + registry.Id), Text("Fuel"), 50, CellDataType.Lookup);
        column.SetLookup(registry.Id);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        return column.Code;
    }

    private async Task<int> FormulaAsync(TestDocument document, string expression)
    {
        await using var db = _builder.CreateContext();
        var formula = new FormulaDef(document.TableDefId, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        return formula.Id;
    }

    /// <summary>Published by an older build: no uses are recorded.</summary>
    private async Task PublishTemplateAsync(TestDocument document)
    {
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}");
    }

    /// <summary>A published version with one formula and without recorded uses.</summary>
    private async Task<int> MethodologyAsync(
        string suffix, string expression, TestDocument? document, bool library = false, int? imports = null)
    {
        await using var db = _builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"MC{_tag}{suffix}"), Text("m"));
        if (library)
        {
            methodology.SetKind(MethodologyKind.Library);
        }

        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, DateTime.UtcNow, MethodologyEngine.Formulas);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.MethodologyFormulas.Add(new MethodologyFormula(version.Id, EcrCode.Create("F1"), expression));
        if (document is not null)
        {
            db.CalculationBindings.Add(
                new CalculationBinding(document.TableDefId, document.ColumnDefIds[2], methodology.Id, "OUT", "{}"));
        }

        if (imports is { } libraryVersion)
        {
            var imported = await db.MethodologyVersions.Where(v => v.Id == libraryVersion).Select(v => v.MethodologyId).SingleAsync();
            db.MethodologyImports.Add(new MethodologyImport(version.Id, imported, methodology.Id));
        }

        await db.SaveChangesAsync();
        version.Publish(2, "test", new DateOnly(2026, 1, 1), testsPassed: true, DateTime.UtcNow);
        await db.SaveChangesAsync();
        return version.Id;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
