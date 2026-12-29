// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.TableMonthRows.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A script that counts the rows of a table it reads by name depends on every new row, but on an edit of a row it had only by the columns it names. In each
/// case the marks and the months that are calculated again are the same.
/// </summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>January changes in a row that every month was calculated with. Mutation: "not known" stands for any month again - the first seven are red.</summary>
    /// <param name="expression">The script; the changed column is <c>QTY</c> of January.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Count(T)", new int[0])]
    [InlineData("Count(T where T.QTY[period.Month] > 0)", new int[0])]
    [InlineData("Sum(T.QTY[period.Month] / T.QTY[period.Month])", new int[0])]
    [InlineData("Sum(T.QTY[period.Month] where T.QTY[period.Month] / T.OTHER > 1)", new int[0])]
    [InlineData("Sum(T.QTY[period.Month] == 1 ? 1 : 2)", new int[0])]
    [InlineData("Sum(T.Duration)", new int[0])]
    [InlineData("Sum(T.QTY[period.Month - 1] / T.QTY[period.Month])", new[] { Feb })]
    [InlineData("Count(T) + Sum(T.QTY[1])", new[] { Feb, Mar })]
    [InlineData("Count(T where T.QTY[1] > 0)", new[] { Feb, Mar })]
    public async Task An_edit_of_a_row_counts_only_for_the_months_the_script_names(string expression, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, s.Doc.RowIds[0]));
    }

    /// <summary>
    /// The value is typed into a new row. Mutation: a new row that is taken for an old one - the two whole tables are red; every row taken for a new one -
    /// the test above is.
    /// </summary>
    /// <param name="expression">The script.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Count(T)", new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[period.Month] / T.QTY[period.Month])", new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[2])", new int[0])]
    [InlineData("Sum(T.QTY[period.Month])", new int[0])]
    public async Task A_new_row_counts_for_every_month_that_counts_rows(string expression, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        var row = await AddRowAsync(s, "ADDED", EditAt);

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, row));
    }

    /// <summary>
    /// A month calculated after the row was added has counted it. Mutation: the moment of the run not asked - red. February is calculated before it, March
    /// after it.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_row_the_month_was_calculated_with_is_not_new()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        var row = await AddRowAsync(s, "ADDED", RunAt.AddHours(1));
        await CalculateAsync(s, Mar, RunAt.AddHours(2));

        Assert.Equal(SameMonths([Feb]), await JanuaryChangesAsync(s, row));
    }

    /// <summary>A row was added, but the value is typed into another one: the marks know the row. Mutation: the rows not told to the question - red.</summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_new_row_beside_the_edited_one_marks_nothing()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        await AddRowAsync(s, "ADDED", EditAt);

        Assert.Equal(string.Empty, (await JanuaryChangesAsync(s, s.Doc.RowIds[0])).Marked);
    }

    /// <summary>
    /// A new row has the defaults of the columns nobody typed into, also those of the columns of other months, and nothing is written about them.
    /// Mutation: <c>AddMonth</c> without the defaults - the cases with a month are red.
    /// </summary>
    /// <param name="expression">The script: <c>DEF</c> of February has a default, and so does the common column <c>OTHER</c>.</param>
    /// <param name="added">The value is typed into a new row.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.DEF[2])", true, new[] { Feb, Mar })]
    [InlineData("Sum(T.DEF[period.Month])", true, new[] { Feb })]
    [InlineData("Sum(T.DEF_M02)", true, new[] { Feb, Mar })]
    [InlineData("Sum(T.OTHER)", true, new[] { Feb, Mar })]
    [InlineData("Sum(T.DEF[3])", true, new int[0])]
    [InlineData("Sum(T.DEF[2])", false, new int[0])]
    [InlineData("Sum(T.OTHER)", false, new int[0])]
    public async Task The_defaults_of_a_new_row_count(string expression, bool added, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        await using (var db = s.Builder.CreateContext())
        {
            var column = new ColumnDef(
                s.Doc.TableDefId, EcrCode.Create("DEF_M02"), new LocalizedText(new Dictionary<string, string> { ["en"] = "d" }), 42, CellDataType.Decimal);
            column.SetMonth(true, 2);
            column.SetPresentation("5", displayFormat: null, styleId: null);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
            await db.ColumnDefs.Where(c => c.Id == s.Doc.ColumnDefIds[0]).ExecuteUpdateAsync(x => x.SetProperty(c => c.DefaultValue, "5"));
        }

        var row = added ? await AddRowAsync(s, "ADDED", EditAt) : s.Doc.RowIds[0];

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, row));
    }

    /// <summary>A month never calculated has no number that could be old: it gets no mark, and an edit still has it calculated for a script that counts rows.</summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_month_never_calculated_is_calculated_and_not_marked()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn, calculated: [Jan, Mar]);
        await ReadTableByNameAsync(s, "Count(T)");

        Assert.Equal((string.Empty, $"{Feb}"), await JanuaryChangesAsync(s, s.Doc.RowIds[0]));
    }

    /// <summary>
    /// March is approved, and takes January from the table by its name. A row it has marks it; a row added after the approval is no part of it.
    /// Mutation: <c>MarkByTablesAsync</c> without the rows - the added one is red.
    /// </summary>
    /// <param name="expression">The script.</param>
    /// <param name="later">The row was added after the approval.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.QTY[1])", false)]
    [InlineData("Sum(T.QTY[1])", true)]
    [InlineData("Count(T)", true)]
    public async Task An_approved_month_is_marked_only_for_a_row_it_has(string expression, bool later)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        await ApproveAsync(s, Mar);
        await using (var db = s.Builder.CreateContext())
        {
            var mark = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE wf.ApprovalState SET ApprovedRowMark = {mark} WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {Mar}");
        }

        var row = later ? await AddRowAsync(s, "ADDED", EditAt) : s.Doc.RowIds[0];

        Assert.Equal(string.Join(',', later ? [Feb] : LaterMonths), (await JanuaryChangesAsync(s, row)).Marked);
    }

    /// <summary>
    /// The library a script imports reads the table. Mutation: <c>OfTablesIn</c> that asks the version alone - the first case is red.
    /// </summary>
    /// <param name="body">What the function of the library gives.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.QTY[1])", new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[period.Month])", new int[0])]
    [InlineData("Count(T)", new int[0])]
    public async Task A_library_that_reads_the_table_counts_as_the_script(string body, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByLibraryAsync(s, body);

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, s.Doc.RowIds[0]));
    }

    /// <summary>
    /// March stands on the next version of the template, January and February on the old one: the ids of the table and of its columns differ, the script names
    /// both by their codes. The row was added under the old version.
    /// </summary>
    /// <param name="expression">The script.</param>
    /// <param name="added">The value is typed into a new row.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.QTY[1])", false, new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[period.Month - 2])", false, new[] { Mar })]
    [InlineData("Count(T)", false, new int[0])]
    [InlineData("Count(T)", true, new[] { Feb, Mar })]
    public async Task A_month_on_another_version_of_the_template_is_asked_too(string expression, bool added, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        await MoveAsync(s, Mar);
        var row = added ? await AddRowAsync(s, "ADDED", EditAt) : s.Doc.RowIds[0];

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, row));
    }

    /// <summary>
    /// Whoever approves February is told that January was changed and by whom, if the script takes it from the table; an edit the script does not take is not
    /// named, only the mark is. Mutation: <c>ChangedInputStore.IsRead</c> without the months of tables - the cases with a name are red.
    /// </summary>
    /// <param name="expression">The script.</param>
    /// <param name="added">The value is typed into a new row.</param>
    /// <param name="named">January is named.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.QTY[1])", false, true)]
    [InlineData("Sum(T.QTY[period.Month - 1])", false, true)]
    [InlineData("Sum(T.QTY[period.Month])", false, false)]
    [InlineData("Count(T)", false, false)]
    [InlineData("Count(T)", true, true)]
    public async Task The_reason_names_the_month_that_was_taken_from_the_table(string expression, bool added, bool named)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        if (added)
        {
            await AddRowAsync(s, "ADDED", EditAt);
        }

        await EditAsync(s, s.MonthColumn);
        await using var db = s.Builder.CreateContext();
        await OutOfDateMarks.MarkAsync(
            db, new TestClock(EditAt.AddMinutes(1)), s.Doc.ProjectId, [new OutOfDateMarks.SheetMonth(s.Doc.DocumentId, Feb, s.Doc.SheetDefId)],
            CellChangeOrigins.ReadByOtherMonth, CancellationToken.None);
        await db.SaveChangesAsync();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var snapshot = await new MetadataCache(memory, db).GetAsync(s.Doc.TemplateVersionId, CancellationToken.None);
        var methodologyId = await db.CalculationBindings.Where(b => b.TableDefId == s.Doc.TableDefId).Select(b => b.MethodologyId).SingleAsync();

        var changed = await new ChangedInputStore(db)
            .LastBySheetAsync(s.Doc.DocumentId, Feb, RunAt, tableDefIds: null, [methodologyId], snapshot, CancellationToken.None);

        Assert.Equal(named ? (Jan, 1) : ((int?)null, (int?)null), Assert.Single(changed.Select(c => (c.PeriodKey, c.ByUserId))));
    }

    private static (string Marked, string Calculated) SameMonths(int[] months) => (string.Join(',', months), string.Join(',', months));

    /// <summary>A value of January is typed into the row.</summary>
    /// <returns>The other months that are marked, and those that are calculated again.</returns>
    private static async Task<(string Marked, string Calculated)> JanuaryChangesAsync(Scenario s, long row)
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        await using var db = s.Builder.CreateContext();
        var metadata = new MetadataCache(memory, db);
        var marks = Marks(db, s, metadata: metadata);
        using (marks.FollowFormulas([Jan]))
        {
            await marks.OnMonthInputsAsync([(s.Doc.DocumentId, Jan, s.MonthColumn, row)], CancellationToken.None);
        }

        var calculated = await new EditAutoRecalculation(db, Substitute.For<ICalculationTrigger>(), metadata: metadata, layouts: Layouts(s))
            .WithReaderMonthsAsync(
                s.Doc.DocumentId, [Jan], new HashSet<int> { s.Doc.TemplateVersionId },
                new Dictionary<int, IReadOnlySet<int>> { [Jan] = new HashSet<int> { s.MonthColumn } }, CancellationToken.None);
        return (string.Join(',', await MarkedAsync(s)), string.Join(',', calculated.Where(m => m != Jan)));
    }

    /// <summary>A row of January, with the entry of the journal that every way of adding one writes.</summary>
    private async Task<long> AddRowAsync(Scenario s, string key, DateTime at)
    {
        var row = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        await using var db = s.Builder.CreateContext();
        db.TableRows.Add(new TableRow(new PeriodKey(Jan), row, s.Doc.TableInstanceId, RowKey.Create(key), 99, at));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange
                    (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             VALUES ({at}, {s.Doc.DocumentId}, {Jan}, {s.Doc.TableInstanceId}, {s.Doc.TableDefId}, {row}, {key}, {(byte)RowChangeAction.Added}, 1,
                     {CellChangeOrigins.UserEdit})
             """);
        return row;
    }

    /// <summary>The only methodology of the table names no table itself: the function of its library does.</summary>
    private static async Task ReadTableByLibraryAsync(Scenario s, string body)
    {
        await using var db = s.Builder.CreateContext();
        var table = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        var code = $"RL{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var library = await AddAsync(code, MethodologyKind.Library, $"table T = {table};\nfunction january() = {body};");
        var script = await AddAsync(
            $"RT{Guid.NewGuid():N}"[..20].ToUpperInvariant(), kind: null, $"import {code};\nrows from {table};\noutput OUT : kg = {code}.january();");
        db.MethodologyReadTables.Add(new MethodologyReadTable(library.Id, table));
        db.MethodologyImports.Add(new MethodologyImport(script.Id, library.MethodologyId, script.MethodologyId));
        await db.CalculationBindings.Where(b => b.TableDefId == s.Doc.TableDefId).ExecuteDeleteAsync();
        db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, s.Doc.ColumnDefIds[2], script.MethodologyId, "OUT", "{}"));
        await db.SaveChangesAsync();

        async Task<MethodologyVersion> AddAsync(string name, MethodologyKind? kind, string text)
        {
            var methodology = new Methodology(EcrCode.Create(name), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
            if (kind is { } known)
            {
                methodology.SetKind(known);
            }

            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, RunAt, MethodologyEngine.Script);
            version.SetScript(text, ScriptCompiler.Hash(text));
            version.Publish(2, "reader months", new DateOnly(2026, 1, 1), testsPassed: true, RunAt);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync();
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
            return version;
        }
    }
}
