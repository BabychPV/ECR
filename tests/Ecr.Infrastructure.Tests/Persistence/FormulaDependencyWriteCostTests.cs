using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The publication writes what the formulas read inside its transaction, and a trigger checks every statement: the number of commands must
/// not grow with the number of edges.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-published-template-structure-trigger")]
public sealed class FormulaDependencyWriteCostTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Fact]
    public async Task Any_number_of_edges_is_replaced_with_the_same_commands()
    {
        var few = await ReplaceTwiceAsync(100);
        var many = await ReplaceTwiceAsync(2000);

        Assert.True(few.First > 0, "the commands were not seen");
        Assert.Equal(few, many);
    }

    /// <summary>
    /// The columns of the insert are written by hand, three times: a new column of the table has to be added to them, or it is lost without
    /// a word.
    /// </summary>
    [Fact]
    public async Task The_insert_names_every_column_of_the_table()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        var formula = new FormulaDef(document.TableDefId, FormulaScope.Column, "[C1]", ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[2]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        var texts = new List<string>();
        using (new SqlClientCommandCounter(new CommandTally(), c =>
        {
            if (Measuring.Value is { Value: true } && c.CommandText.Contains("INSERT INTO cfg.FormulaDependency", StringComparison.Ordinal))
            {
                texts.Add(c.CommandText);
            }

            return true;
        }))
        {
            Measuring.Value = new StrongBox<bool>(true);
            try
            {
                await new TemplateVersionStore(db).ReplaceFormulaDependenciesAsync(
                    document.TemplateVersionId,
                    [FormulaDependency.ForFormula(formula.Id, 0, document.TableDefId, "R1", document.ColumnDefIds[0], null, null, 0)],
                    CancellationToken.None);
            }
            finally
            {
                Measuring.Value = null;
            }
        }

        var text = Assert.Single(texts);
        var table = db.Model.FindEntityType(typeof(FormulaDependency))!;
        var expected = table.GetProperties().Where(p => !p.IsPrimaryKey()).Select(p => p.GetColumnName()).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, Names(text, @"cfg\.FormulaDependency\s*\((?<list>[^)]*)\)"));
        Assert.Equal(expected, Names(text, @"SELECT\s(?<list>.*?)\sFROM"));
        Assert.Equal(expected, Names(text.Replace("(max)", string.Empty, StringComparison.Ordinal), @"WITH\s*\((?<list>[^)]*)\)"));

        static List<string> Names(string text, string pattern)
            => [.. Regex.Match(text, pattern, RegexOptions.Singleline, TimeSpan.FromSeconds(5)).Groups["list"].Value
                .Split(',', StringSplitOptions.TrimEntries)
                .Select(n => n.Split(' ')[0].Replace("e.", string.Empty, StringComparison.Ordinal))
                .Where(n => n != "N")   // the order of the edges, not a column
                .Order(StringComparer.Ordinal)];
    }

    /// <summary>Writes the edges, then replaces them by as many others; every field comes back as it was given, in the same order.</summary>
    private async Task<(int First, int Second)> ReplaceTwiceAsync(int count)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(ct: CancellationToken.None);
        int formulaId;
        await using (var db = builder.CreateContext())
        {
            var formula = new FormulaDef(document.TableDefId, FormulaScope.Column, "[C1]", ExpressionDialect.Template);
            formula.AssignColumn(document.ColumnDefIds[2]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            formulaId = formula.Id;
        }

        return (await ReplaceAsync("A"), await ReplaceAsync("B"));

        async Task<int> ReplaceAsync(string name)
        {
            // Backwards, so that the order kept is the one given and not one the server likes.
            var edges = Enumerable.Range(0, count).Reverse().Select(i => FormulaDependency.ForFormula(
                formulaId,
                0,
                document.TableDefId,
                $"{name}'\u00e9\u0416{i}",
                i % 2 == 0 ? document.ColumnDefIds[0] : null,
                i % 3 == 0 ? $"{{\"k\":\"v{i}\"}}" : null,
                i % 5 == 0 ? (short)-1 : null,
                i)).ToList();
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
            await using (var db = builder.CreateContext())
            {
                var clock = Stopwatch.StartNew();
                Measuring.Value = new StrongBox<bool>(true);
                try
                {
                    Assert.Equal(
                        count, await new TemplateVersionStore(db).ReplaceFormulaDependenciesAsync(document.TemplateVersionId, edges, CancellationToken.None));
                }
                finally
                {
                    Measuring.Value = null;
                }

                output.WriteLine($"{count} edges, {name}: {counter.Tally.Snapshot().Total} commands, {clock.ElapsedMilliseconds} ms");
            }

            await using var read = builder.CreateContext();
            var saved = await read.FormulaDependencies.AsNoTracking().Where(d => d.FormulaDefId == formulaId).OrderBy(d => d.Id).ToListAsync();
            Assert.Equal(edges.Select(Fields), saved.Select(Fields));
            return counter.Tally.Snapshot().Total;
        }
    }

    private static (byte, int?, byte, int?, string?, int?, string?, short?, int, int?, byte?) Fields(FormulaDependency d)
        => (d.SourceKind, d.FormulaDefId, d.DependsOnKind, d.TableDefId, d.RowKey, d.ColumnDefId, d.FilterJson, d.PeriodOffset, d.SortOrder,
            d.SourceTemplateId, d.SourceTableKind);
}
