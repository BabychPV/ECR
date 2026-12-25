using Ecr.Application.Calculations.RegistryReads;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The world of the tests: one document, its source, and the ways to depend on a registry or to change one.</summary>
public sealed partial class NightlyDependentDocumentsTests
{
    private static readonly DateTime Since = new(2090, 6, 15, 1, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Changed = Since.AddHours(1);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private async Task<World> WorldAsync(DbCommandCounter? counter = null)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var db = counter is null
            ? builder.CreateContext()
            : new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await db.Database.BeginTransactionAsync();
        var world = new World(db, document, source, _tag);
        await world.StateAsync([], [], []);
        return world;
    }

    /// <summary>A document on a published template, everything in one transaction.</summary>
    private sealed partial class World(EcrDbContext db, TestDocument document, TestDocument source, string tag) : IAsyncDisposable
    {
        private int _next;

        private bool _withSource;

        private bool _draft;

        /// <summary>The decision; the templates are published here, because the structure of a published version cannot be changed.</summary>
        public async Task<NightlyReason?> ReasonAsync(bool published = false, bool cellBranch = true)
        {
            foreach (var id in _draft || published ? [] : new[] { document.TemplateVersionId, source.TemplateVersionId })
            {
                (await db.TemplateVersions.SingleAsync(v => v.Id == id)).Publish(1, DateTime.UtcNow);
            }

            await db.SaveChangesAsync();
            var probe = new NightlyInputProbe(
                document.ProjectId, document.DocumentId, Since, [document.TemplateVersionId], _withSource ? [source.DocumentId] : []);
            return cellBranch
                ? Assert.Single(await NightlyPassChanges.FirstChangesAsync(db, [probe], CancellationToken.None))
                : await NightlyInputChangeQuery.FirstChangeAsync(db, probe, cellBranch: false, CancellationToken.None);
        }

        public async Task<RegistryDef> RegistryAsync(string code)
        {
            var registry = new RegistryDef(EcrCode.Create($"{code}{tag}{++_next}"), Text("Registry"), isTemporal: false);
            db.RegistryDefs.Add(registry);
            await db.SaveChangesAsync();
            return registry;
        }

        /// <summary>A published version of a new methodology that no document uses.</summary>
        public async Task<int> MethodologyAsync(string suffix, string script = "output OUT : kg = 1;", string? filter = null)
        {
            var methodology = new Methodology(EcrCode.Create($"ND{tag}{suffix}{++_next}"), Text("Methodology"));
            methodology.SetRowActivityFilter(filter);
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var version = new MethodologyVersion(
                methodology.Id, "1.0", CalculationLevel.Configuration, 1, DateTime.UtcNow, MethodologyEngine.Script);
            version.SetScript(script, [1]);
            version.Publish(2, "test", new DateOnly(2026, 1, 1), testsPassed: true, DateTime.UtcNow);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync();
            return version.Id;
        }

        /// <summary>A published version whose methodology calculates a column of the document.</summary>
        public async Task<int> BoundAsync(string script = "output OUT : kg = 1;", string? filter = null)
        {
            var version = await MethodologyAsync("B", script, filter);
            db.CalculationBindings.Add(new CalculationBinding(
                document.TableDefId, document.ColumnDefIds[0], await MethodologyOfAsync(version), $"OUT{_next}", "{}"));
            await db.SaveChangesAsync();
            return version;
        }

        /// <summary>A published library the version imports.</summary>
        public async Task<int> LibraryOfAsync(int version)
        {
            var library = await MethodologyAsync("L");
            db.MethodologyImports.Add(new MethodologyImport(version, await MethodologyOfAsync(library), await MethodologyOfAsync(version)));
            await db.SaveChangesAsync();
            return library;
        }

        /// <summary>A version that gave the current results of the document and is bound to nothing any more.</summary>
        public async Task<int> CalculatedByAsync()
        {
            var version = await MethodologyAsync("P");
            var at = DateTime.UtcNow.AddHours(-1);
            var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, at, document.DocumentId);
            run.Complete("Succeeded", at, null, null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await new CalculationResultStore(db, new TestClock(at)).WriteResultsAsync(
                run.Id,
                [new Application.Ports.CalculationOutput(
                    document.DocumentId, "R-1", [new Application.Ports.CalculationOutputValue(version, null, "tons", 1m, unit)], [])],
                CancellationToken.None);
            await db.SaveChangesAsync();
            return version;
        }

        public async Task UseAsync(int version, RegistryDef registry, string source)
        {
            db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version, source, registry.Id, null));
            await db.SaveChangesAsync();
        }

        public async Task DependAsync(string way, RegistryDef registry)
        {
            switch (way)
            {
                case "library":
                    await UseAsync(await LibraryOfAsync(await BoundAsync()), registry, "F1");
                    break;
                case "library of a library":
                    await UseAsync(await LibraryOfAsync(await LibraryOfAsync(await BoundAsync())), registry, "F1");
                    break;
                case "template formula":
                    await FormulaUseAsync(document, registry);
                    break;
                case "substance list":
                    // Not recorded: a list changed past the publication.
                    var entry = await EntryAsync(registry);
                    db.MethodologySubstances.Add(new MethodologySubstance(await BoundAsync(), entry));
                    await db.SaveChangesAsync();
                    break;
                case "row filter":
                    await BoundAsync(filter: $"{registry.Code}:E1");
                    break;
                case "lookup column bound later":
                    await LookupColumnAsync(registry);
                    await BoundAsync("output OUT : kg = regfield(key(row.FUEL), \"FACTOR\");");
                    break;
                case "path from a lookup column bound later":
                    var first = await RegistryAsync("FIRST");
                    var reference = new RegistryFieldDef(first.Id, EcrCode.Create("GROUP"), Text("Group"), CellDataType.Lookup, 1);
                    reference.PointTo(registry.Id);
                    db.RegistryFieldDefs.Add(reference);
                    await LookupColumnAsync(first);
                    await BoundAsync("output OUT : kg = REGFIELD(key(row.FUEL), \"GROUP.WEIGHT\");");
                    break;
                case "owner of a named registry added later":
                    // The run loads everything a registry refers to, and a part of a closed owner is not visible.
                    var part = await RegistryAsync("PART");
                    await UseAsync(await BoundAsync(), part, "F1");
                    var owner = new RegistryFieldDef(part.Id, EcrCode.Create("OWNER"), Text("Owner"), CellDataType.Lookup, 1);
                    owner.PointTo(registry.Id);
                    owner.ComposeInto(ParentDeletePolicy.Restrict);
                    db.RegistryFieldDefs.Add(owner);
                    await db.SaveChangesAsync();
                    break;
                case "results of an earlier binding":
                    await UseAsync(await CalculatedByAsync(), registry, "F1");
                    break;
                case "source document":
                    _withSource = true;
                    await FormulaUseAsync(source, registry);
                    break;
                default:
                    await UseAsync(await BoundAsync(), registry, way is "named" or "gas composition" ? "F1" : way);
                    break;
            }
        }

        public async Task MakeUnknownAsync(string unknown, int version)
        {
            switch (unknown)
            {
                case "no state":
                    await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {RegistryUseCompletionState.Key}");
                    break;
                case "damaged state":
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE sys_ecr.SystemSetting SET Value = N'{{' WHERE [Key] = {RegistryUseCompletionState.Key}");
                    break;
                case "older rule":
                    await SaveAsync(new RegistryUseCompletionState { Revision = RegistryUseCompletionBackfill.CurrentRevision - 1, Done = true });
                    break;
                case "not finished":
                    await SaveAsync(new RegistryUseCompletionState { Revision = RegistryUseCompletionBackfill.CurrentRevision });
                    break;
                case "failed template":
                    await StateAsync([document.TemplateVersionId], [], []);
                    break;
                case "failed methodology":
                    await StateAsync([], [version], []);
                    break;
                case "failed library":
                    await StateAsync([], [], [await LibraryOfAsync(version)]);
                    break;
                case "given up template":
                    await SaveAsync(GivenUp(s => s.Templates, document.TemplateVersionId));
                    break;
                case "given up methodology":
                    await SaveAsync(GivenUp(s => s.Methodologies, version));
                    break;
                case "given up library":
                    await SaveAsync(GivenUp(s => s.Libraries, await LibraryOfAsync(version)));
                    break;
                case "draft template":
                    _draft = true;
                    break;
            }
        }

        public Task StateAsync(List<int> templates, List<int> methodologies, List<int> libraries)
            => SaveAsync(new RegistryUseCompletionState
            {
                Revision = RegistryUseCompletionBackfill.CurrentRevision,
                Done = true,
                Templates = new() { Failed = templates },
                Methodologies = new() { Failed = methodologies },
                Libraries = new() { Failed = libraries },
            });

        /// <summary>A rule of <paramref name="registry"/> reads another registry.</summary>
        public async Task RuleAsync(RegistryDef registry, RegistryDef read)
        {
            var rule = new RegistryRuleDef(
                registry.Id, EcrCode.Create($"RULE{++_next}"), RegistryRuleKind.CrossRegistry, "1 = 1", ValidationSeverity.Error, Text("Rule"));
            db.RegistryRuleDefs.Add(rule);
            await db.SaveChangesAsync();
            db.RegistryUses.Add(RegistryUse.ForRegistryRule(rule.Id, read.Id, null));
            await db.SaveChangesAsync();
        }

        public async Task ChangeAsync(RegistryDef registry, string change)
        {
            switch (change)
            {
                case "data":
                    await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET DataChangedAt = {Changed} WHERE Id = {registry.Id}");
                    break;
                case "definition":
                    await StructureAsync("cfg.RegistryDef", registry.Id);
                    break;
                case "entry":
                    await StructureAsync("dic.RegistryEntry", (int)await EntryAsync(registry));
                    break;
                case "external key":
                    // The key is unlinked: only the record names the registry.
                    await StructureAsync("dic.RegistryExternalKey", int.MaxValue, $"{{\"registry\":\"{registry.Code}\"}}");
                    break;
                case "csv import":
                    await StructureAsync("dic.RegistryEntry", 0, $"{{\"registryCode\":\"{registry.Code}\"}}");
                    break;
                case "purged entry":
                    await StructureAsync("dic.RegistryEntry", int.MaxValue);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change), change, null);
            }
        }

        public Task<int> PublicationAsync(string entityType, int id)
            => db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.PublicationEvent (ChangedAt, EntityType, EntityId, ChangeReason, ChangedByUserId)
                VALUES ({Changed}, {entityType}, {id}, N'test', 1)
                """);

        public Task<int> OtherChangeAsync(string other)
            => other switch
            {
                "template" => PublicationAsync("TemplateVersion", int.MaxValue),
                "binding" => StructureAsync("cfg.CalculationBinding", int.MaxValue),
                "row filter" => StructureAsync("calc.MethodologyRowFilter", int.MaxValue),
                "package" => StructureAsync("calc.MethodologyPackage", int.MaxValue),
                _ => db.Database.ExecuteSqlAsync($"UPDATE doc.Document SET ModifiedAt = {Changed} WHERE Id = {document.DocumentId}"),
            };

        /// <summary>Rolls everything back.</summary>
        public ValueTask DisposeAsync() => db.DisposeAsync();

        private Task<int> MethodologyOfAsync(int version)
            => db.MethodologyVersions.Where(v => v.Id == version).Select(v => v.MethodologyId).SingleAsync();

        private static RegistryUseCompletionState GivenUp(Func<RegistryUseCompletionState, RegistryUseCompletionPart> part, int id)
        {
            var state = new RegistryUseCompletionState { Revision = RegistryUseCompletionBackfill.CurrentRevision, Done = true };
            part(state).GivenUp[id] = "cannot be read";
            return state;
        }

        private Task SaveAsync(RegistryUseCompletionState state)
            => state.SaveAsync(db, RegistryUseCompletionState.Key, CancellationToken.None);

        private Task<int> StructureAsync(string entityType, int id, string? json = null)
            => db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, NewJson, ChangedByUserId)
                VALUES ({Changed}, 0, {entityType}, {id}, 0, N'Update', {json}, 1)
                """);

        private async Task<long> EntryAsync(RegistryDef registry)
        {
            var entry = new RegistryEntry(registry.Id, EcrCode.Create($"E{++_next}"), Text("Entry"));
            db.RegistryEntries.Add(entry);
            await db.SaveChangesAsync();
            return entry.Id;
        }

        private async Task LookupColumnAsync(RegistryDef registry)
        {
            var column = new ColumnDef(document.TableDefId, EcrCode.Create("FUEL"), Text("Fuel"), 90, CellDataType.Lookup);
            column.SetLookup(registry.Id);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
        }

        private async Task FormulaUseAsync(TestDocument reader, RegistryDef registry)
        {
            var formula = new FormulaDef(reader.TableDefId, FormulaScope.Column, $"REGCOUNT('{registry.Code}')", ExpressionDialect.Template);
            formula.AssignColumn(reader.ColumnDefIds[^1]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
            await db.SaveChangesAsync();
        }

        private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
    }
}
