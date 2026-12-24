// tests/Ecr.Api.Tests/ScriptMethodologyRunSqlTests.RegistryDefinitionReads.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// perf-registry-definition-repeat-reads on a real SQL Server, through the real <c>RecalculationJob</c>: every sheet has a script
/// methodology and a formula methodology of its own, and all of them take a factor from the same registry.
/// </summary>
/// <remarks>
/// RED PROOF (local, not committed): with the product code from before the change the ceiling is red - 3 reads of definitions for one
/// sheet, 21 for ten - and so is the registry added while the job runs: a part of the methodologies of the job sees it.
/// </remarks>
public sealed partial class ScriptMethodologyRunSqlTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(1)]
    [InlineData(10)]
    public async Task A_job_reads_the_definition_of_a_registry_once_however_many_sheets_name_it(int sheets)
    {
        var f = await ArrangeAsync(209903);
        await AddFactorAsync(f, "RD", 2m);
        await ArrangeRegistrySheetsAsync(f, sheets, _ => "RD");

        var (texts, total) = await MeasureJobAsync(f);

        Assert.Equal(ExpectedOf(sheets, 2m), await ShapeAsync(f));
        var reads = texts.Count(IsDefinitionRead);
        Assert.True(reads == 1, $"definitions of registries: {reads} reads per job of {sheets} sheets (ceiling 1); commands {total}");

        // Nothing outlives the job: the next one asks again and takes the changed factor.
        await AddFactorAsync(f, "RD", 3m);
        var (again, _) = await MeasureJobAsync(f);

        Assert.Equal(ExpectedOf(sheets, 3m), await ShapeAsync(f));
        Assert.Equal(1, again.Count(IsDefinitionRead));
    }

    /// <summary>
    /// A registry that appears after the job looked for it: "there is none" is not kept, so every methodology that asks later sees it,
    /// and only the one that asked before has no value; the next job sees it on every sheet.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_registry_added_while_the_job_runs_is_seen_by_whoever_asks_later_and_by_every_sheet_of_the_next_job()
    {
        const int sheets = 3;
        var f = await ArrangeAsync(209904);
        await ArrangeRegistrySheetsAsync(f, sheets, _ => "RL");

        // One branch: which methodology asks before the registry appears does not depend on the threads.
        await using var provider = Provider(s => s.AddSingleton(new CalculationLimits { MaxParallelism = 1 }));
        var asked = false;
        var added = false;
        using (new SqlClientCommandCounter(new CommandTally(), command =>
               {
                   if (!MeasuringCommands.Value || added)
                   {
                       return false;
                   }

                   if (asked)
                   {
                       added = true;
                       AddFactorAsync(f, "RL", 2m).GetAwaiter().GetResult();
                   }

                   asked = IsDefinitionRead(command.CommandText);
                   return true;
               }))
        {
            MeasuringCommands.Value = true;
            try
            {
                await RunJobAsync(provider, f.Document);
            }
            finally
            {
                MeasuringCommands.Value = false;
            }
        }

        Assert.True(added, "the registry was not added during the job");
        Assert.Equal(ExpectedOf(sheets, 2m).Where(v => !v.StartsWith("S1|", StringComparison.Ordinal)), await ShapeAsync(f));

        await RunJobAsync(provider, f.Document);
        Assert.Equal(ExpectedOf(sheets, 2m), await ShapeAsync(f));
    }

    /// <summary>A read of registry definitions by code; the snapshot reads the same table by id.</summary>
    private static bool IsDefinitionRead(string? text)
        => text is not null && DefinitionByCode().IsMatch(text);

    [GeneratedRegex(@"FROM \[cfg\]\.\[RegistryDef\] AS \[(\w+)\].*WHERE \[\1\]\.\[Code\]", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex DefinitionByCode();

    /// <summary>Row values 1, 2, 3 of sheet n plus 10n, times the factor: by the script (<c>S</c>) and, plus one, by the formula (<c>F</c>).</summary>
    private static List<string> ExpectedOf(int sheets, decimal factor)
        => [.. Enumerable.Range(1, sheets)
            .SelectMany(n => Enumerable.Range(1, 3).SelectMany(r => new[]
            {
                string.Create(CultureInfo.InvariantCulture, $"S{n}|{((10 * n) + r) * factor:0.####}"),
                string.Create(CultureInfo.InvariantCulture, $"F{n}|{(((10 * n) + r) * factor) + 1:0.####}"),
            }))
            .Order(StringComparer.Ordinal)];

    private Task<List<string>> ExactAsync(Fixture f) => ShapeAsync(f);

    /// <summary>The registry <paramref name="key"/> with the entry C1 and its FACTOR; an existing one takes the new factor.</summary>
    private static async Task AddFactorAsync(Fixture f, string key, decimal factor)
    {
        await using var db = f.Builder.CreateContext();
        var code = EcrCode.Create($"{key}_{f.Tag}");
        var registry = await db.RegistryDefs.SingleOrDefaultAsync(r => r.Code == code).ConfigureAwait(false);
        if (registry is null)
        {
            await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
            registry = new RegistryDef(code, Name("factors"), isTemporal: false);
            db.RegistryDefs.Add(registry);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var field = new RegistryFieldDef(registry.Id, EcrCode.Create("FACTOR"), Name("factor"), CellDataType.Decimal, 1);
            var name = new RegistryFieldDef(registry.Id, EcrCode.Create("CODE"), Name("code"), CellDataType.String, 2);
            name.Update(Name("code"), 2, isRequired: true);
            db.RegistryFieldDefs.AddRange(field, name);
            var entry = new RegistryEntry(registry.Id, EcrCode.Create("C1"), Name("c1"), 1, Now);
            entry.SetOrdinal(1);
            db.RegistryEntries.Add(entry);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var created = new RegistryValue(entry.Id, field.Id);
            created.Set(CellDataType.Decimal, factor, null);
            var named = new RegistryValue(entry.Id, name.Id);
            named.Set(CellDataType.String, "C1", null);
            db.RegistryValues.AddRange(created, named);
            db.RegistryKeyDefs.Add(new RegistryKeyDef(
                registry.Id, EcrCode.Create("PK"), Name("key"), [name], isPrimary: true, ignoreCase: true, 1, Now));
            await db.SaveChangesAsync().ConfigureAwait(false);
            await transaction.CommitAsync().ConfigureAwait(false);
            return;
        }

        var value = await db.RegistryValues.SingleAsync(
            v => v.ValueNumeric != null && db.RegistryEntries.Any(e => e.Id == v.RegistryEntryId && e.RegistryDefId == registry.Id)).ConfigureAwait(false);
        value.Set(CellDataType.Decimal, factor, null);
        registry.BumpDataRevision();
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Gives the document this many sheets (the first is its own), each with a script and a formula methodology.</summary>
    private async Task ArrangeRegistrySheetsAsync(Fixture f, int sheets, Func<int, string> registryOf)
    {
        for (var n = 1; n <= sheets; n++)
        {
            var (tableId, tableCode, input) = n == 1
                ? (f.Document.TableDefId, f.TableCode, f.C2)
                : await AddRegistrySheetAsync(f, n);
            int script;
            int formula;
            await using (var db = f.Builder.CreateContext())
            {
                var s = new ColumnDef(tableId, EcrCode.Create($"RS{n}_{f.Tag}"), Name("script"), 80, CellDataType.Calculated);
                var m = new ColumnDef(tableId, EcrCode.Create($"RF{n}_{f.Tag}"), Name("formula"), 81, CellDataType.Calculated);
                db.ColumnDefs.AddRange(s, m);
                if (n == 1)
                {
                    db.CellValues.AddRange(f.Document.RowIds.Select((row, i) => new CellValue(
                        new CellAddress(f.Document.PeriodKey, row, f.Document.ColumnDefIds[1]), tableId,
                        new CellValueData { ValueNumeric = 11 + i })));
                }

                await db.SaveChangesAsync();
                (script, formula) = (s.Id, m.Id);
            }

            var registry = $"{registryOf(n)}_{f.Tag}";
            await PublishScriptAsync(
                f, $"RS{n}",
                $"rows from {tableCode};\nvar e = entry(\"{registry}\", \"C1\");\n"
                + $"var k = REGFIELD(REGFIND(\"{registry}\", \"C1\"), \"FACTOR\");\noutput S{n}: kg = row.{input} * (k + REGFIELD(e, \"FACTOR\")) / 2;",
                [($"S{n}", script)], tableId);
            await PublishFormulaAsync(f, n, $"@{input} * REGFIELD(REGFIND('{registry}', 'C1'), 'FACTOR') + 1", formula, tableId);
        }
    }

    private async Task<(int TableId, string TableCode, string Input)> AddRegistrySheetAsync(Fixture f, int n)
    {
        await using var db = f.Builder.CreateContext();
        var sheet = new SheetDef(f.Document.TemplateVersionId, EcrCode.Create($"RSH{n}_{f.Tag}"), Name($"Sheet {n}"), 10 + n);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(
            sheet.Id, EcrCode.Create($"RTB{n}_{f.Tag}"), Name($"Table {n}"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var input = new ColumnDef(table.Id, EcrCode.Create($"RIN{n}_{f.Tag}"), Name("Input"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(input);
        await db.SaveChangesAsync();

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", 3, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(f.Document.PeriodKey, instanceId, f.Document.DocumentId, table.Id, Now));
        for (var r = 0; r < 3; r++)
        {
            db.TableRows.Add(new TableRow(
                f.Document.PeriodKey, firstRow + r, instanceId, RowKey.Create($"RR{n}_{r + 1}_{f.Tag}"), r + 1, Now));
        }

        await db.SaveChangesAsync();
        for (var r = 0; r < 3; r++)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(f.Document.PeriodKey, firstRow + r, input.Id), table.Id, new CellValueData { ValueNumeric = (10 * n) + r + 1 }));
        }

        await db.SaveChangesAsync();
        return (table.Id, table.Code, input.Code);
    }

    private static async Task PublishFormulaAsync(Fixture f, int n, string expression, int columnId, int tableDefId)
    {
        await using var db = f.Builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"FM{n}_{f.Tag}"), Name("formula"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.Publish(2, "test", new DateOnly(2099, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        var formula = new MethodologyFormula(version.Id, EcrCode.Create($"F{n}"), expression);
        formula.SetResultType(FormulaResultType.Number);
        formula.SetScope(MethodologyFormulaScope.Row);
        formula.SetEvaluationOrder(1);
        db.MethodologyFormulas.Add(formula);
        db.MethodologyRules.Add(new MethodologyRule(version.Id, EcrCode.Create("ALL"), "{}", 100));
        var output = new MethodologyOutput(version.Id, EcrCode.Create($"F{n}"), f.UnitId, 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);
        db.CalculationBindings.Add(new CalculationBinding(tableDefId, columnId, methodology.Id, $"F{n}", "{}"));
        await db.SaveChangesAsync();
    }

    private static async Task RunJobAsync(ServiceProvider provider, TestDocument document)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRecalculationJob>().ExecuteAsync(
            new RecalculationRequest(document.ProjectId, document.DocumentId, document.PeriodKey.Value, TriggeredByUserId: 7),
            new NoOpProgress(),
            CancellationToken.None);
    }
}
