// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.TableColumns.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F338.1: a script reads the table of the edited column by name. Only a column it takes makes the other months out of date.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// Mutation: <c>ChangedNames.IsReadFrom</c> without <c>Overlaps</c> (the table alone, as before) - "another column" is red; without
    /// <c>read is null</c> - "the rows are counted" and "a text with a mistake" are red.
    /// </summary>
    /// <param name="expression">The script: <c>EDITED</c> - the edited column, <c>OTHER</c> - another common one.</param>
    /// <param name="marked">The later months are marked.</param>
    [Theory]
    [Trait("Finding", "F338")]
    [InlineData("Sum(T.EDITED)", true)]
    [InlineData("Sum(T.OTHER where T.EDITED == 1)", true)]
    [InlineData("Sum(T.OTHER)", false)]
    [InlineData("Count(T)", true)]
    [InlineData("Sum(T.OTHER) + nowhere", true)]
    public async Task Of_a_table_read_by_name_only_the_columns_the_script_takes_count(string expression, bool marked)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        await EditAsync(s, s.Common);

        Assert.Equal(marked ? LaterMonths : None, await MarkedAsync(s));
    }

    /// <summary>
    /// The value may be typed into a new row, and such a row has the default of the column the script takes. Mutation: <c>CommonColumnsAsync</c>
    /// without <c>DefaultValue</c> - red.
    /// </summary>
    [Fact]
    [Trait("Finding", "F338")]
    public async Task A_default_of_the_column_the_script_takes_counts_with_any_other_column()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Sum(T.OTHER)");
        await using (var db = s.Builder.CreateContext())
        {
            await db.ColumnDefs.Where(c => c.Id == s.Doc.ColumnDefIds[0]).ExecuteUpdateAsync(x => x.SetProperty(c => c.DefaultValue, "5"));
        }

        await EditAsync(s, s.Common);

        Assert.Equal(LaterMonths, await MarkedAsync(s));
    }

    /// <summary>
    /// The script takes a formula of the edited column. The formula is written by a job later, and a month submitted before that must be held by the
    /// edit already. Mutation: <c>CommonColumnsAsync</c> without the formulas - "column", "month" and "row" are red; without
    /// <c>ColumnDefId IS NULL</c> - "row"; with <c>*</c> for every column - "another"; with the deleted ones - "deleted".
    /// </summary>
    /// <param name="formula">What the formula of the table writes: the column the script takes, another one, a month column, a row.</param>
    /// <param name="marked">The later months are marked by the edit itself.</param>
    [Theory]
    [Trait("Finding", "F338")]
    [InlineData("column", true)]
    [InlineData("month", true)]
    [InlineData("row", true)]
    [InlineData("another", false)]
    [InlineData("deleted", false)]
    public async Task A_formula_the_script_takes_counts_before_it_is_written(string formula, bool marked)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Sum(T.OTHER)");
        await using (var db = s.Builder.CreateContext())
        {
            var made = new FormulaDef(s.Doc.TableDefId, formula == "row" ? FormulaScope.Row : FormulaScope.Column, "1", ExpressionDialect.Template);
            if (formula == "row")
            {
                made.AssignRow(await db.RowDefs.Where(r => r.TableDefId == s.Doc.TableDefId).Select(r => r.Id).FirstAsync());
            }
            else
            {
                made.AssignColumn(formula switch
                {
                    "month" => s.MonthColumn,
                    "another" => s.Doc.ColumnDefIds[2],
                    _ => s.Doc.ColumnDefIds[0],
                });
            }

            db.FormulaDefs.Add(made);
            await db.SaveChangesAsync();
            if (formula == "deleted")
            {
                await db.FormulaDefs.Where(f => f.Id == made.Id).ExecuteUpdateAsync(x => x.SetProperty(f => f.IsDeleted, true));
            }
        }

        await EditAsync(s, s.Common);

        Assert.Equal(marked ? LaterMonths : None, await MarkedAsync(s));
    }

    /// <summary>The only methodology of the table reads it by name.</summary>
    private static async Task ReadTableByNameAsync(Scenario s, string expression)
    {
        await using var db = s.Builder.CreateContext();
        var table = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        var codes = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId).ToDictionaryAsync(c => c.Id, c => c.Code);
        var text = $"rows from {table};\ntable T = {table};\noutput OUT : kg = "
                   + expression
                       .Replace("EDITED", codes[s.Common], StringComparison.Ordinal)
                       .Replace("OTHER", codes[s.Doc.ColumnDefIds[0]], StringComparison.Ordinal)
                   + ";";
        var methodology = new Methodology(
            EcrCode.Create($"RT_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, RunAt, MethodologyEngine.Script);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "reader months", new DateOnly(2026, 1, 1), testsPassed: true, RunAt);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
        db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, table));
        await db.CalculationBindings.Where(b => b.TableDefId == s.Doc.TableDefId).ExecuteDeleteAsync();
        db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, s.Doc.ColumnDefIds[2], methodology.Id, "OUT", "{}"));
        await db.SaveChangesAsync();
    }
}
