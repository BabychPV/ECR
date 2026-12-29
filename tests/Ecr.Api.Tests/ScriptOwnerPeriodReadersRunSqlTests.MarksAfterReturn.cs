using System.Collections.Concurrent;
using System.Diagnostics;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A year sheet is approved, a row is added to the year, and an approved sheet reads the table with the row. The approved number is the one a
/// calculation gives today, or the month is marked.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>What happens around the row that was added after the read sheet was approved.</summary>
    public enum LateRowStory
    {
        /// <summary>The reader is approved after the row was added, then the read sheet is returned to work: the row is a row of the month again.</summary>
        ReadSheetReturned,

        /// <summary>The reader was approved before the row was added; the read sheet stays approved.</summary>
        ReaderApprovedBefore,
    }

    /// <summary>
    /// February is the control of the return: it has no row of its own until the return adds one, and that is recorded. The first month holds
    /// the rows of the year and gets none, so its return records the rows it left out until then.
    /// </summary>
    [Theory]
    [InlineData(1, LateRowStory.ReadSheetReturned)]
    [InlineData(2, LateRowStory.ReadSheetReturned)]
    [InlineData(1, LateRowStory.ReaderApprovedBefore)]
    [InlineData(2, LateRowStory.ReaderApprovedBefore)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task An_approved_number_over_a_late_row_is_the_one_of_today_or_marked(int month, LateRowStory story)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var read = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], "V");
        await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, Code("X", month)), "Z",
            $"rows from {world.TableCode};\ntable Src = {read.Code};\noutput Z: kg = Sum(Src.V) * 2;");
        await SetCellAsync(world, read, month: 1, row: 0, "V", 10m);
        await RunMonthAsync(world, month, minutes: 0);
        Assert.Equal("Z|20", await ReaderValueAsync(world, month));
        await ApproveWithMarkAsync(world, read.SheetDefId, month);
        if (story == LateRowStory.ReaderApprovedBefore)
        {
            await ApproveWithMarkAsync(world, world.Doc.SheetDefId, month);
        }

        await AddLateRowAsync(world, read, 20m);
        // A month whose sheets are all approved is not calculated.
        if (story == LateRowStory.ReadSheetReturned)
        {
            await RunMonthAsync(world, month, minutes: 2);
            await ApproveWithMarkAsync(world, world.Doc.SheetDefId, month, Now.AddMinutes(5));
        }

        var approved = await ReaderValueAsync(world, month);
        if (story == LateRowStory.ReadSheetReturned)
        {
            await ReturnSheetAsync(world, read.SheetDefId, month, minutes: 6);
            await RunMonthAsync(world, month, minutes: 10);
            Assert.Equal(approved, await ReaderValueAsync(world, month));
        }

        var marked = await MarkedAsync(world);

        // What the number would be: the reader is returned too and calculated.
        await ReturnSheetAsync(world, world.Doc.SheetDefId, month, minutes: 20);
        await RunMonthAsync(world, month, minutes: 25);
        var today = await ReaderValueAsync(world, month);

        output.WriteLine($"month {month}, {story}: approved with {approved}, today {today}, marked [{string.Join(", ", marked)}]");
        Assert.True(
            approved == today || marked.Contains(Period(month)),
            $"Month {month} of the reader is approved with {approved}, a calculation gives {today} today, and nothing says so ({story}).");
    }

    /// <summary>Which columns the script of the open sheet fills.</summary>
    public enum FilledColumns
    {
        /// <summary>One of January.</summary>
        OfTheMonth,

        /// <summary>One without a month: the first month keeps it for the whole year.</summary>
        OfTheYear,

        /// <summary>Both, in one pass over the same rows.</summary>
        Both,

        /// <summary>Both, and the one of January by a <c>visible var</c>, which is no output of the script but may fill a column (D-175).</summary>
        OfTheYearAndAVisibleVarOfTheMonth,

        /// <summary>One without a month, beside an output that fills no column: that one stands in the list of results of January.</summary>
        OfTheYearAndAnOutputWithoutColumn,
    }

    /// <summary>
    /// The read sheet of January is approved with a row of 10 and stays so; a row of 20 is added to the year after it. January does not count the new
    /// row (<c>LateRowRule</c>), so no number of another, open sheet does before January is returned to work: neither one of January nor one of the
    /// year, which stands in January (F13).
    /// </summary>
    [Theory]
    [InlineData(FilledColumns.OfTheMonth)]
    [InlineData(FilledColumns.OfTheYear)]
    [InlineData(FilledColumns.Both)]
    [InlineData(FilledColumns.OfTheYearAndAVisibleVarOfTheMonth)]
    [InlineData(FilledColumns.OfTheYearAndAnOutputWithoutColumn)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", LateRows)]
    public async Task An_open_sheet_counts_no_row_added_after_the_approval_of_the_sheet_it_reads(FilledColumns filled)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var read = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], "V");
        var (ofMonth, ofYear) = (filled != FilledColumns.OfTheYear, filled != FilledColumns.OfTheMonth);
        var visible = filled == FilledColumns.OfTheYearAndAVisibleVarOfTheMonth;
        var withoutColumn = filled == FilledColumns.OfTheYearAndAnOutputWithoutColumn;
        var yearFirst = visible || withoutColumn;
        var text = $"rows from {world.TableCode};\ntable Src = {read.Code};"
                   + (ofMonth ? $"\n{(visible ? "visible var" : "output")} M: kg = Sum(Src.V) * 2;" : string.Empty)
                   + (ofYear ? "\noutput Z: kg = Sum(Src.V) * 3;" : string.Empty);
        var methodologyId = await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, ofMonth && !yearFirst ? Code("X", 1) : "ZRES"), ofMonth && !yearFirst ? "M" : "Z", text);
        if (filled == FilledColumns.Both)
        {
            await AddOutputAsync(world, methodologyId, "Z", await ColumnIdAsync(world, "ZRES"));
        }
        else if (withoutColumn)
        {
            await AddOutputAsync(world, methodologyId, "M", columnId: null);
        }
        else if (visible)
        {
            await BindAsync(world, methodologyId, "M", await ColumnIdAsync(world, Code("X", 1)));
        }

        await SetCellAsync(world, read, month: 1, row: 0, "V", 10m);
        await ApproveWithMarkAsync(world, read.SheetDefId, 1);
        var late = await AddLateRowAsync(world, read, 20m);
        await using (var db = world.Builder.CreateContext())
        {
            var state = await db.ApprovalStates.AsNoTracking()
                .SingleAsync(a => a.DocumentId == world.Doc.DocumentId && a.SheetDefId == read.SheetDefId);
            Assert.True(late > state.ApprovedRowMark, $"row {late}, mark {state.ApprovedRowMark}");
        }

        await RunMonthAsync(world, 1, minutes: 2);

        var wanted = (ofMonth ? "M|20 " : string.Empty) + (ofYear ? "Z|30 " : string.Empty);
        var found = (ofMonth ? await ReaderValueAsync(world, 1, "M") + " " : string.Empty) + (ofYear ? await ReaderValueAsync(world, 1) + " " : string.Empty);
        Assert.True(
            found == wanted,
            $"The read sheet is approved for January with a row of 10, a row of 20 was added later. M (twice the sum) is of January, Z (three times the "
            + $"sum) of the year: {found}instead of {wanted}({filled}).");
    }

    /// <summary>One more output of the script, bound to a column of the table that the script goes through, or to none.</summary>
    /// <summary>
    /// The same total of the year three times on an open sheet - by a script, by a formula and by a relation - over the rows of an approved sheet
    /// that has got a row after its approval: one number, without the late row.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    public async Task A_script_a_formula_and_a_relation_give_one_total_over_an_approved_sheet_with_a_late_row()
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var read = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], "V");
        await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, "ZRES"), "Z",
            $"rows from {world.TableCode};\ntable Src = {read.Code};\noutput Z: kg = Sum(Src.V);");
        var (byFormula, byRelation) = await AddTotalsAsync(world, read);
        await SetCellAsync(world, read, month: 1, row: 0, "V", 10m);
        await ApproveWithMarkAsync(world, read.SheetDefId, 1);
        await AddLateRowAsync(world, read, 20m);

        await RunMonthAsync(world, 1, minutes: 2);
        await using (var harness = new Harness(sql.ConnectionString, Now.AddMinutes(5)))
        {
            await harness.RefreshRegistryAsync();
            await harness.UseAsync(services => services.GetRequiredService<RecalculationService>()
                .RecalculateAllAsync(world.Doc.DocumentId, Key(1), CancellationToken.None));
        }

        await using var db = world.Builder.CreateContext();
        var row = world.Rows[1];
        var numbers = await db.CellValues.AsNoTracking()
            .Where(c => c.TableRowId == row && (c.ColumnDefId == byFormula || c.ColumnDefId == byRelation))
            .ToDictionaryAsync(c => c.ColumnDefId, c => c.ValueNumeric);
        var found = FormattableString.Invariant(
            $"script {await ReaderValueAsync(world, 1)}, formula {numbers.GetValueOrDefault(byFormula):0.##}, relation {numbers.GetValueOrDefault(byRelation):0.##}");
        Assert.Equal("script Z|10, formula 10, relation 10", found);
    }

    /// <summary>
    /// A document without an approved sheet has no late row, and its run knows that from the read of its tables: no command asks for them. With an
    /// approved sheet one does.
    /// </summary>
    /// <param name="ownSheet">The script reads a table of its own sheet; that one approved, the month is not calculated.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F13")]
    public async Task A_script_asks_for_late_rows_only_when_a_sheet_of_the_month_is_approved(bool ownSheet)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var read = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet, [], "V");
        await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, "ZRES"), "Z",
            $"rows from {world.TableCode};\ntable Src = {read.Code};\noutput Z: kg = Sum(Src.V);");
        await SetCellAsync(world, read, month: 1, row: 0, "V", 10m);

        using var questions = new LateRowQuestions(world.Instances[1]);
        await RunMonthAsync(world, 1, minutes: 0);
        Assert.Equal("Z|10", await ReaderValueAsync(world, 1));
        Assert.Empty(questions.Seen);
        if (ownSheet)
        {
            return;
        }

        await ApproveWithMarkAsync(world, read.SheetDefId, 1);
        await RunMonthAsync(world, 1, minutes: 2);
        Assert.NotEmpty(questions.Seen);
    }

    /// <summary>A formula and a relation that add up V of another sheet, each in its own column of the year.</summary>
    /// <returns>The two columns.</returns>
    private static async Task<(int ByFormula, int ByRelation)> AddTotalsAsync(World world, AddedTable read)
    {
        await using var db = world.Builder.CreateContext();
        var sheet = await db.SheetDefs.AsNoTracking().Where(x => x.Id == read.SheetDefId).Select(x => x.Code).SingleAsync();
        // People add rows only to such a table, and only over such a one a formula may have a condition: over a fixed one it is #REF.
        await db.TableDefs.Where(t => t.Id == read.TableDefId).ExecuteUpdateAsync(t => t.SetProperty(x => x.RowMode, TableRowMode.Mixed));
        var byFormula = new ColumnDef(world.Doc.TableDefId, EcrCode.Create("FTOTAL"), Name("By formula"), 201, CellDataType.Formula);
        var byRelation = new ColumnDef(world.Doc.TableDefId, EcrCode.Create("RTOTAL"), Name("By relation"), 202, CellDataType.Formula);
        db.ColumnDefs.AddRange(byFormula, byRelation);
        await db.SaveChangesAsync();

        var formula = new FormulaDef(
            world.Doc.TableDefId, FormulaScope.Column, $"SUM([{sheet}].[{read.Code}].[WHERE [V] >= 0].[V])", ExpressionDialect.Template);
        formula.AssignColumn(byFormula.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, read.TableDefId, rowKey: null, read.Columns["V"], """{"where":"[V] >= 0"}""", periodOffset: null, sortOrder: 0));

        var relation = new TableRelationDef(
            EcrCode.Create($"RL{Guid.NewGuid():N}"[..12].ToUpperInvariant()), read.TableDefId, world.Doc.TableDefId, TableRelationKind.Rollup,
            """{"keys":[]}""");
        relation.Update(
            read.TableDefId, world.Doc.TableDefId, TableRelationKind.Rollup, relation.MatchJson,
            """{"sourceColumn":"V","targetColumn":"RTOTAL","aggregate":"sum"}""", TableRelationDef.OnSourceChangeRecalc, isActive: true);
        db.Add(relation);
        await db.SaveChangesAsync();
        return (byFormula.Id, byRelation.Id);
    }

    /// <summary>The commands that ask for the late rows (<c>LateRowReader</c>) of one table instance, or of several with it.</summary>
    private sealed class LateRowQuestions : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _instance;
        private readonly ConcurrentBag<IDisposable> _subscriptions = [];
        private readonly ConcurrentQueue<string> _seen = new();

        public LateRowQuestions(long tableInstanceId)
        {
            _instance = tableInstanceId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public IReadOnlyList<string> Seen => [.. _seen];

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal)
                && value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is SqlCommand command
                && command.CommandText.Contains("r.Id > t.ApprovedRowMark", StringComparison.Ordinal)
                && command.Parameters.Cast<SqlParameter>().Any(p => p.Value is string ids && ids.Contains(_instance, StringComparison.Ordinal)))
            {
                _seen.Enqueue(command.CommandText);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }
        }
    }

    private static async Task AddOutputAsync(World world, int methodologyId, string output, int? columnId)
    {
        await using var db = world.Builder.CreateContext();
        var version = await db.MethodologyVersions.AsNoTracking().SingleAsync(v => v.MethodologyId == methodologyId);
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var row = new Ecr.Domain.Entities.Calculations.MethodologyOutput(version.Id, EcrCode.Create(output), unitId, 2);
        row.SetPerSubstance(false);
        db.MethodologyOutputs.Add(row);
        await db.SaveChangesAsync();
        if (columnId is { } column)
        {
            await BindAsync(world, methodologyId, output, column);
        }
    }

    private static async Task BindAsync(World world, int methodologyId, string output, int columnId)
    {
        await using var db = world.Builder.CreateContext();
        db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(world.Doc.TableDefId, columnId, methodologyId, output, "{}"));
        await db.SaveChangesAsync();
    }

    // ── steps ────────────────────────────────────────────────────────────

    /// <summary>A row that somebody adds while March is open: one in the first month, one in March, both in the journal, and its common value.</summary>
    private static async Task<long> AddLateRowAsync(World world, AddedTable table, decimal value)
    {
        var (first, mirror) = (await NewRowIdAsync(world), await NewRowIdAsync(world));
        await using var db = world.Builder.CreateContext();
        foreach (var (month, id) in new[] { (1, first), (3, mirror) })
        {
            var period = Period(month);
            var instance = await db.TableInstances.AsNoTracking()
                .Where(i => i.DocumentId == world.Doc.DocumentId && i.TableDefId == table.TableDefId && i.PeriodKeyValue == period)
                .Select(i => i.Id)
                .SingleAsync();
            db.TableRows.Add(new TableRow(Key(month), id, instance, RowKey.Create("LATE"), 100, Now.AddMinutes(1)));
            await db.SaveChangesAsync();
            await new RowChangeAudit(db).WriteRowChangesAsync(
                [new RowChangeRecord(
                    Now.AddMinutes(1), world.Doc.DocumentId, period, instance, table.TableDefId, id, "LATE", RowChangeAction.Added, 7,
                    CellChangeOrigins.UserEdit, CorrelationId: null)],
                CancellationToken.None);
        }

        var added = table with { Rows = new Dictionary<int, long[]> { [1] = [first] } };
        await SetCellAsync(world, added, month: 1, row: 0, "V", value);
        await JournalOfAsync(
            world, added, month: 1, row: 0, "V", before: null, value.ToString(System.Globalization.CultureInfo.InvariantCulture), minutes: 1);
        return first;
    }

    private async Task ReturnSheetAsync(World world, int sheetDefId, int month, int minutes)
    {
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(minutes));
        await harness.RefreshRegistryAsync();
        await harness.ReturnAsync(world, sheetDefId, month, Now.AddMinutes(minutes));
    }
}
