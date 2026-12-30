// tests/Ecr.Api.Tests/YearResultInApprovedMonthTests.OwnRows.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F377: a table of a year document in which each month has rows of its own. What happens to a row of January is no reason to call an approved May out of date,
/// unless something May reads can see it: then May is still named.
/// </summary>
public sealed partial class YearResultInApprovedMonthTests
{
    private const string OwnRows = "rows-of-one-month";

    /// <summary>What January does with its row.</summary>
    public enum OfJanuary
    {
        /// <summary>A row with nothing in it is added.</summary>
        Added,

        /// <summary>A row that was there at the approval is deleted.</summary>
        Deleted,

        /// <summary>A number is typed over another one.</summary>
        Typed,

        /// <summary>Nothing.</summary>
        Nothing,
    }

    /// <summary>How May comes by the rows of the table.</summary>
    public enum Way
    {
        /// <summary>A script counts the rows and adds the numbers up.</summary>
        Script,

        /// <summary>A script adds up what another methodology works out in each row.</summary>
        ScriptOfNumber,

        /// <summary>A formula adds the numbers up.</summary>
        Formula,

        /// <summary>A script reads a number of the whole year that January makes of its rows.</summary>
        ScriptThroughYear,

        /// <summary>A formula names January.</summary>
        FormulaOfJanuary,

        /// <summary>A script reads what a formula of another table takes from January.</summary>
        ScriptThroughFormula,

        /// <summary>A script reads what a formula takes from a second table with rows of each month, which a methodology fills from the first one.</summary>
        ScriptThroughOwnTable,

        /// <summary>As <see cref="ScriptThroughOwnTable"/>, and the formula stands in the second table itself and names January.</summary>
        ScriptThroughJanuaryOfOwnTable,

        /// <summary>A script reads what a formula makes of a number of the whole year that January makes of its rows.</summary>
        ScriptThroughFormulaOfYear,

        /// <summary>As <see cref="Script"/>, and a formula of May makes a number of the one of the whole year.</summary>
        ScriptAndFormulaOfYear,

        /// <summary>A script reads the sum that a relation makes of the rows.</summary>
        ScriptThroughRelation,

        /// <summary>
        /// As <see cref="Script"/>, and a formula of May reads what the methodology of May alone makes, on another sheet, of a number of the whole year.
        /// </summary>
        ScriptAndFormulaOfMonth,

        /// <summary>As <see cref="Script"/>, and a formula of the sheet reads the sum that a relation makes of the rows.</summary>
        ScriptAndFormulaOfRelation,

        /// <summary>As <see cref="Script"/>, and a second relation takes that sum to the sheet.</summary>
        ScriptAndTwoRelations,

        /// <summary>As <see cref="Script"/>, and the version has a formula of which nothing says what it reads.</summary>
        ScriptBesideUnknownFormula,

        /// <summary>As <see cref="Script"/>, and formulas make a number of May and the total of the year of what the methodologies of the months show.</summary>
        ScriptUnderTotals,

        /// <summary>
        /// As <see cref="Script"/>, and a table of the sheet in which each month has rows of its own adds up what methodologies make of the rows for January and
        /// for May.
        /// </summary>
        ScriptAndSumInOwnTable,
    }

    /// <summary>
    /// May doesn't see the rows of January, so its number before the approval stays when they change, and after it May isn't out of date.
    /// Mutation: <c>ApprovedReadsMark.KeepsRowsByMonth</c> is never true - all red.
    /// </summary>
    /// <param name="way">How May reads the table.</param>
    /// <param name="change">What January does.</param>
    [Theory]
    [Trait("Finding", OwnRows)]
    [InlineData(Way.Script, OfJanuary.Added)]
    [InlineData(Way.Script, OfJanuary.Deleted)]
    [InlineData(Way.ScriptUnderTotals, OfJanuary.Added)]
    [InlineData(Way.ScriptUnderTotals, OfJanuary.Deleted)]
    [InlineData(Way.Formula, OfJanuary.Deleted)]
    [InlineData(Way.Formula, OfJanuary.Typed)]
    public async Task An_approved_May_is_not_out_of_date_for_a_row_that_only_January_has(Way way, OfJanuary change)
    {
        var (number, before, after) = await ChangeJanuaryAsync(TableLayoutKind.Static, way, change);

        Assert.Equal((false, false), (before.Contains(5), after.Contains(5)));
        Assert.Equal(number.Before, number.After);
    }

    /// <summary>
    /// A number typed in January, and May reads the table by a script: May isn't out of date. Until January is calculated it is still named, by the mark the
    /// edit itself writes (<c>ReaderMonthMarks</c>): that asks neither for the layout of the table nor for what is made of the rows.
    /// Mutation: <c>ApprovedReadsMark.KeepsRowsByMonth</c> is never true, or the values (the numbers of a run) are compared without <c>ownMonth</c> - red.
    /// </summary>
    /// <param name="way">How May reads the table.</param>
    [Theory]
    [Trait("Finding", OwnRows)]
    [InlineData(Way.Script)]
    [InlineData(Way.ScriptOfNumber)]
    public async Task A_number_typed_in_January_names_May_only_until_January_is_calculated(Way way)
    {
        int[] compared = [5];
        int[] calculated = [5];
        var edits = 0;
        var (number, before, after) = await ChangeJanuaryAsync(TableLayoutKind.Static, way, OfJanuary.Typed, async (app, w) =>
        {
            using var scope = app.Services.CreateScope();
            compared = [.. (await LiveAsync(scope.ServiceProvider, w)).Select(m => m.PeriodKey % 100)];
            await using var db = w.Builder.CreateContext();
            edits = await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.RowChange WHERE DocumentId = {w.Doc.DocumentId} AND PeriodKey = {Period(5)} AND Origin = {CellChangeOrigins.ReadByOtherMonth}")
                .SingleAsync();
            using var worker = await SignInAsync(app, await RecalculatorAsync(w));
            await RecalculateYearAsync(app, worker, w, 1);
            calculated = [.. await MonthsOutOfDateAsync(app, worker, w), .. (await LiveAsync(scope.ServiceProvider, w)).Select(m => m.PeriodKey % 100)];
        });

        Assert.DoesNotContain(5, compared);
        Assert.Equal((false, true, true), (before.Contains(5), after.Contains(5), edits > 0));
        Assert.DoesNotContain(5, calculated);
        Assert.Equal(way == Way.ScriptOfNumber, calculated.Contains(1));
        Assert.Equal(number.Before, number.After);
    }

    /// <summary>
    /// The other side: the months share the rows, or May comes by them another way. May stays named. Mutation: <c>KeepsRowsByMonth</c> doesn't ask for
    /// the layout, or <c>SeesOtherMonthsAsync</c> doesn't follow what is made of the rows (by methodologies, formulas, relations), or takes a formula of
    /// which nothing is known for one that reads nothing, or a sum in a table with rows of each month for a total of the year - red.
    /// </summary>
    /// <remarks>Rows that the months share and a formula of an approved month reads can be neither deleted nor changed over HTTP: nothing to mark.</remarks>
    /// <param name="layout">Layout of the table.</param>
    /// <param name="way">How May reads the table.</param>
    /// <param name="change">What January does.</param>
    [Theory]
    [Trait("Finding", OwnRows)]
    [InlineData(TableLayoutKind.PerPeriodInstance, Way.Script, OfJanuary.Added)]
    [InlineData(TableLayoutKind.PerPeriodInstance, Way.Script, OfJanuary.Deleted)]
    [InlineData(TableLayoutKind.PerPeriodInstance, Way.Script, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughYear, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughYear, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, Way.FormulaOfJanuary, OfJanuary.Deleted)]
    [InlineData(TableLayoutKind.Static, Way.FormulaOfJanuary, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughFormula, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughFormula, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughOwnTable, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughOwnTable, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughJanuaryOfOwnTable, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughFormulaOfYear, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptAndFormulaOfYear, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptAndFormulaOfMonth, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptAndSumInOwnTable, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptAndFormulaOfRelation, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptAndTwoRelations, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughRelation, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptThroughRelation, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, Way.ScriptBesideUnknownFormula, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, Way.ScriptBesideUnknownFormula, OfJanuary.Typed)]
    public async Task An_approved_May_that_comes_by_the_rows_of_January_is_out_of_date(TableLayoutKind layout, Way way, OfJanuary change)
    {
        // The comparison itself says so, not only a mark that an edit left.
        int[] compared = [];
        var (_, before, after) = await ChangeJanuaryAsync(layout, way, change, async (app, w) =>
        {
            using var scope = app.Services.CreateScope();
            compared = [.. (await LiveAsync(scope.ServiceProvider, w)).Select(m => m.PeriodKey % 100)];
        });

        Assert.Equal((false, true, true), (before.Contains(5), after.Contains(5), compared.Contains(5)));
    }

    /// <summary>
    /// To find out that May doesn't see the row asks the database nothing more: the readers of the tables are known by then. Mutation:
    /// <c>ReadersOfTablesAsync</c> doesn't look for a wider answer - one command more, red.
    /// </summary>
    /// <param name="way">How May comes by the rows.</param>
    [Theory]
    [Trait("Finding", OwnRows)]
    [InlineData(Way.Script)]
    [InlineData(Way.ScriptThroughYear)]
    public async Task The_question_whose_the_rows_are_costs_no_command(Way way)
    {
        var shared = await PriceAsync(TableLayoutKind.PerPeriodInstance, way);
        var ofMonth = await PriceAsync(TableLayoutKind.Static, way);

        Assert.True(ofMonth.Commands <= shared.Commands, $"rows of the year {shared}, rows of each month {ofMonth}");
    }

    /// <summary>
    /// The next version of the template gives each month rows of its own where they shared them, or the other way round. January changed before that, so it isn't
    /// known what May sees of it: May stays named. Mutation: the layout is asked only of the version of May (<c>SameColumns.ByMonth</c>), or only
    /// of the one January changed in (<c>KeepsRowsByMonth</c>) - red.
    /// </summary>
    /// <remarks>
    /// Shared rows are written down for every month, so May has its own record of the row and is named by that (asserted below). Where it is missing:
    /// <see cref="A_record_of_January_alone_names_May_only_if_its_table_kept_the_rows_once"/>.
    /// </remarks>
    /// <param name="was">Layout of the table when January changed.</param>
    /// <param name="now">Its layout in the next version.</param>
    /// <param name="way">How May reads the table.</param>
    /// <param name="change">What January does.</param>
    [Theory]
    [Trait("Finding", OwnRows)]
    [InlineData(TableLayoutKind.PerPeriodInstance, TableLayoutKind.Static, Way.Script, OfJanuary.Added)]
    [InlineData(TableLayoutKind.PerPeriodInstance, TableLayoutKind.Static, Way.Script, OfJanuary.Deleted)]
    [InlineData(TableLayoutKind.PerPeriodInstance, TableLayoutKind.Static, Way.Script, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, TableLayoutKind.PerPeriodInstance, Way.Script, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, TableLayoutKind.PerPeriodInstance, Way.Script, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, TableLayoutKind.Static, Way.Script, OfJanuary.Added)]
    [InlineData(TableLayoutKind.Static, TableLayoutKind.Static, Way.Script, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, TableLayoutKind.Static, Way.Formula, OfJanuary.Deleted)]
    [InlineData(TableLayoutKind.Static, TableLayoutKind.Static, Way.Formula, OfJanuary.Typed)]
    [InlineData(TableLayoutKind.Static, TableLayoutKind.PerPeriodInstance, Way.Formula, OfJanuary.Deleted)]
    [InlineData(TableLayoutKind.Static, TableLayoutKind.PerPeriodInstance, Way.Formula, OfJanuary.Typed)]
    public async Task After_a_move_May_is_named_unless_each_month_had_and_has_rows_of_its_own(
        TableLayoutKind was, TableLayoutKind now, Way way, OfJanuary change)
    {
        int[] marked = [];
        await ChangeJanuaryAsync(was, way, change, async (app, w) =>
        {
            await using var db = w.Builder.CreateContext();
            if (change != OfJanuary.Typed)
            {
                var (key, action) = change == OfJanuary.Added ? ("LATER", RowChangeAction.Added) : ("OWN", RowChangeAction.Deleted);
                var months = await db.Database
                    .SqlQuery<int>($"SELECT PeriodKey % 100 AS Value FROM aud.RowChange WHERE DocumentId = {w.Doc.DocumentId} AND RowKey = {key} AND Action = {(byte)action}")
                    .ToListAsync();
                Assert.Equal((true, was != TableLayoutKind.Static), (months.Contains(1), months.Contains(5)));
            }

            await MoveToLayoutAsync(app, w, way, now);
            marked = await ComparedAnewAsync(w);
        });

        Assert.Equal((was, now) != (TableLayoutKind.Static, TableLayoutKind.Static), marked.Contains(5));
    }

    /// <summary>Moves the document to the next version, in which the table has another layout.</summary>
    /// <returns>The table in both versions.</returns>
    private static async Task<(int Before, int After)> MoveToLayoutAsync(EcrApiFactory app, World w, Way way, TableLayoutKind layout)
    {
        await using var db = w.Builder.CreateContext();
        var before = await db.TableInstances.Where(i => i.Id == w.Results[1]).Select(i => i.TableDefId).SingleAsync();
        var code = await db.TableDefs.Where(t => t.Id == before).Select(t => t.Code).SingleAsync();
        await MoveToNextVersionAsync(app, w, w.Doc.SheetDefId);
        var after = await db.TableDefs.Where(t => t.Id != before && t.Code == code
                                                  && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId != w.Doc.TemplateVersionId
                                                                           && db.TemplateVersions.Any(v => v.Id == s.TemplateVersionId && v.TemplateId == w.Doc.TemplateId)))
            .Select(t => t.Id).SingleAsync();
        await db.TableDefs.Where(t => t.Id == after).ExecuteUpdateAsync(x => x.SetProperty(t => t.LayoutKind, layout));
        Assert.Equal(way == Way.Formula ? 1 : 0, await CopyDependenciesAsync(db, w));
        return (before, after);
    }

    /// <summary>The months the comparison names. The versions are kept in memory: another process reads them anew.</summary>
    private async Task<int[]> ComparedAnewAsync(World w)
    {
        using var next = WithoutAutoRecalculation();
        using var scope = next.Services.CreateScope();
        return [.. (await LiveAsync(scope.ServiceProvider, w)).Select(m => m.PeriodKey % 100)];
    }

    /// <summary>
    /// The journal has a deleted row of January and no record of it in May, in the table of the version of before. Where that kept the rows once, May could see
    /// the row. Mutation: <c>RowsChanged.ByMonth</c> is always true - red.
    /// </summary>
    /// <param name="was">Layout of the table the record names.</param>
    [Theory]
    [Trait("Finding", OwnRows)]
    [InlineData(TableLayoutKind.PerPeriodInstance)]
    [InlineData(TableLayoutKind.Static)]
    public async Task A_record_of_January_alone_names_May_only_if_its_table_kept_the_rows_once(TableLayoutKind was)
    {
        int[] marked = [];
        await ChangeJanuaryAsync(was, Way.Script, OfJanuary.Nothing, async (app, w) =>
        {
            await using var db = w.Builder.CreateContext();
            var row = await db.TableRows.Where(r => r.TableInstanceId == w.Results[1] && r.RowKeyValue == "OWN").Select(r => r.Id).SingleAsync();
            var (before, _) = await MoveToLayoutAsync(app, w, Way.Script, TableLayoutKind.Static);
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
                 VALUES (SYSUTCDATETIME(), {w.Doc.DocumentId}, {Period(1)}, {w.Results[1]}, {before}, {row}, N'OWN', {(byte)RowChangeAction.Deleted}, 1, N'UserEdit')
                 """);
            marked = await ComparedAnewAsync(w);
        });

        Assert.Equal(was != TableLayoutKind.Static, marked.Contains(5));
    }

    /// <summary>What the formulas of the next version read. Publishing writes it; the move of these tests publishes without the handler.</summary>
    /// <returns>How many were written.</returns>
    private static async Task<int> CopyDependenciesAsync(EcrDbContext db, World w)
    {
        var tables = await db.TableDefs
            .Join(db.SheetDefs, t => t.SheetDefId, s => s.Id, (t, s) => new { t.Id, t.Code, Sheet = s.Code, s.TemplateVersionId })
            .Where(t => db.TemplateVersions.Any(v => v.Id == t.TemplateVersionId && v.TemplateId == w.Doc.TemplateId))
            .ToListAsync();
        var next = tables.Where(t => t.TemplateVersionId != w.Doc.TemplateVersionId).ToDictionary(t => (t.Sheet, t.Code), t => t.Id);
        var ids = tables.Where(t => t.TemplateVersionId == w.Doc.TemplateVersionId).ToDictionary(t => t.Id, t => next[(t.Sheet, t.Code)]);
        var known = await db.FormulaDependencies.AsNoTracking()
            .Join(db.FormulaDefs, d => d.FormulaDefId, f => f.Id, (d, f) => new { Dependency = d, f.TableDefId, f.Expression })
            .Where(d => ids.Keys.Contains(d.TableDefId))
            .ToListAsync();
        // A published version takes no new formula.
        var version = await db.TemplateVersions.Where(v => v.TemplateId == w.Doc.TemplateId && v.Id != w.Doc.TemplateVersionId)
            .Select(v => new { v.Id, v.Status }).SingleAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {version.Id}");
        foreach (var d in known)
        {
            var (formulaTable, sourceTable) = (ids[d.TableDefId], ids[d.Dependency.TableDefId!.Value]);
            var formula = await db.FormulaDefs.Where(f => f.TableDefId == formulaTable && f.Expression == d.Expression).Select(f => f.Id).SingleAsync();
            var code = await db.ColumnDefs.Where(c => c.Id == d.Dependency.ColumnDefId).Select(c => c.Code).SingleAsync();
            var column = await db.ColumnDefs.Where(c => c.TableDefId == sourceTable && c.Code == code).Select(c => c.Id).SingleAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula, d.Dependency.DependsOnKind, sourceTable, rowKey: null, column, filterJson: null, d.Dependency.PeriodOffset, sortOrder: 0));
        }

        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = {(int)version.Status} WHERE Id = {version.Id}");
        return known.Count;
    }

    private static Task<IReadOnlyList<ApprovedReadsMark.Live>> LiveAsync(IServiceProvider services, World w)
        => ApprovedReadsMark.LiveAsync(
            services.GetRequiredService<EcrDbContext>(), w.Doc.DocumentId, services.GetRequiredService<MonthColumnCodes>(), cache: null,
            services.GetRequiredService<IMetadataCache>(), services.GetService<IColumnRenameMap>(), services.GetRequiredService<IMonthColumnRouter>(),
            CancellationToken.None);

    private async Task<(int Commands, long Pages)> PriceAsync(TableLayoutKind layout, Way way)
    {
        var price = (Commands: 0, Pages: 0L);
        await ChangeJanuaryAsync(layout, way, OfJanuary.Typed, async (app, w) =>
        {
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            using var counter = new SqlClientCommandCounter(new CommandTally(), c => ReferenceEquals(c.Connection, db.Database.GetDbConnection())
                                                                                     && !c.CommandText.Contains("dm_exec_sessions", StringComparison.Ordinal));
            var (pages, _) = await PagesOf.SmallestAsync(db, async () =>
            {
                counter.Tally.Reset();
                return await LiveAsync(scope.ServiceProvider, w);
            });
            counter.AssertObserved();
            price = (counter.Tally.Snapshot().Total, pages);
        });
        return price;
    }

    /// <summary>
    /// January has a row with 1, May one with 10. May is calculated, submitted and approved; then January changes.
    /// </summary>
    /// <returns>
    /// The number of May with January as it was and with January changed once while May was open; the months out of date before the change after the approval,
    /// and after it.
    /// </returns>
    private async Task<((decimal? Before, decimal? After) Number, int[] Before, int[] After)> ChangeJanuaryAsync(
        TableLayoutKind layout, Way way, OfJanuary change, Func<EcrApiFactory, World, Task>? then = null)
    {
        var w = await ArrangeAsync(SharedColumn.InYearTable, rowMode: TableRowMode.Mixed);
        var (table, code, typed) = await MakeTableAsync(w, layout);
        var reader = await AddReaderOfRowsAsync(w, table, code, typed, way);
        using var app = WithoutAutoRecalculation();
        using var worker = await SignInAsync(app, await RecalculatorAsync(w));
        using var approver = await SignInAsync(app, w.Approver);
        await AddRowAsync(app, worker, w, "OWN");
        await TypeAsync(app, worker, w, 1, "OWN", 1m);
        await TypeAsync(app, worker, w, layout == TableLayoutKind.Static ? 5 : 1, await FixedRowAsync(w), 10m);

        await RecalculateYearAsync(app, worker, w, 1, 5);
        var first = await NumberOfMayAsync(w, reader);

        // An open May shows whether it sees January at all.
        await TypeAsync(app, worker, w, 1, "OWN", 2m);
        await RecalculateYearAsync(app, worker, w, 1, 5);
        var second = await NumberOfMayAsync(w, reader);

        foreach (var month in way == Way.ScriptOfNumber ? new[] { 1, 5 } : [5])
        {
            using var submitted = await worker.PostAsJsonAsync(
                Uri(w, "submit"), new { sheetDefId = reader, periodKey = Period(month), acknowledgeWarnings = true });
            await AssertOkAsync(app, "submit", submitted);
            var approved = await ApproveAsync(approver, w, reader, Period(month), null);
            Assert.True(approved.Status == HttpStatusCode.NoContent, $"{(int)approved.Status} {approved.Body}");
        }

        var before = await MonthsOutOfDateAsync(app, worker, w);

        switch (change)
        {
            case OfJanuary.Nothing:
                break;
            case OfJanuary.Added:
                await AddRowAsync(app, worker, w, "LATER");
                break;
            case OfJanuary.Deleted:
                using (var gone = await worker.DeleteAsync(Uri(w, $"tables/{w.Results[1].ToString(CultureInfo.InvariantCulture)}/rows/OWN")))
                {
                    await AssertOkAsync(app, "delete row", gone);
                }

                break;
            default:
                await TypeAsync(app, worker, w, 1, "OWN", 3m);
                break;
        }

        await DrainAsync(app, w);
        var after = await MonthsOutOfDateAsync(app, worker, w);
        if (then is not null)
        {
            await then(app, w);
        }

        return ((first, second), before, after);
    }

    /// <summary>The second table of the first sheet: people add rows to it, and it has a typed number.</summary>
    private static async Task<(int Id, string Code, ColumnDef Typed)> MakeTableAsync(World w, TableLayoutKind layout)
    {
        await using var db = w.Builder.CreateContext();
        var table = await db.TableInstances.Where(i => i.Id == w.Results[1])
            .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => new { t.Id, t.Code }).SingleAsync();
        await db.TableDefs.Where(t => t.Id == table.Id).ExecuteUpdateAsync(
            x => x.SetProperty(t => t.RowMode, TableRowMode.Mixed).SetProperty(t => t.LayoutKind, layout));
        var typed = new ColumnDef(table.Id, EcrCode.Create("AMOUNT"), Name("Amount"), 10, CellDataType.Decimal);
        db.ColumnDefs.Add(typed);
        await db.SaveChangesAsync();
        return (table.Id, table.Code, typed);
    }

    /// <summary>A second sheet with a number of May, made of the rows of the table.</summary>
    private static async Task<int> AddReaderOfRowsAsync(World w, int tableDefId, string code, ColumnDef typed, Way way)
    {
        int sheetId;
        await using (var db = w.Builder.CreateContext())
        {
            var sheet = new SheetDef(w.Doc.TemplateVersionId, EcrCode.Create("READER"), Name("Reader"), 20);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            sheetId = sheet.Id;
            db.DocumentSheets.Add(new DocumentSheet(w.Doc.DocumentId, sheetId));
            await db.SaveChangesAsync();
        }

        var target = await w.Builder.AddTableAsync(
            w.Doc with { SheetDefId = sheetId }, TableLayoutKind.MonthsInColumns, monthColumns: 0, columnCount: 1, rowCount: 1);
        for (var m = 2; m <= Months; m++)
        {
            await w.Builder.AddPeriodInstanceAsync(target, new PeriodKey(Period(m)));
        }

        await using var context = w.Builder.CreateContext();
        var own = await context.TableDefs.Where(t => t.Id == target.TableDefId).Select(t => t.Code).SingleAsync();
        var first = await context.TableDefs.Where(t => t.Id == w.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        var sheetCode = await context.SheetDefs.Where(s => s.Id == w.Doc.SheetDefId).Select(s => s.Code).SingleAsync();
        var rows = $"[{sheetCode}].[{code}].[WHERE [AMOUNT] >= 0].[AMOUNT]";
        var ofFormula = way is Way.Formula or Way.FormulaOfJanuary;
        var number = new ColumnDef(target.TableDefId, EcrCode.Create("Q_M05"), Name("Q"), 30, ofFormula ? CellDataType.Formula : CellDataType.Calculated);
        number.SetMonth(true, 5);
        context.ColumnDefs.Add(number);
        var ofYear = new ColumnDef(
            w.Doc.TableDefId, EcrCode.Create("OFYEAR"), Name("Of the year"), 60, way == Way.ScriptThroughFormula ? CellDataType.Formula : CellDataType.Calculated);
        if (way is Way.ScriptThroughYear or Way.ScriptThroughFormula)
        {
            context.ColumnDefs.Add(ofYear);
        }

        await context.SaveChangesAsync();
        var made = "Count(Src) + Sum(Src.AMOUNT)";
        switch (way)
        {
            case Way.Formula:
                await AddFormulaOfRowsAsync(context, w, number, $"SUM({rows})", tableDefId, typed.Id, kind: 0, month: null);
                break;
            case Way.FormulaOfJanuary:
                await AddFormulaOfRowsAsync(context, w, number, $"SUM([Period:#1].{rows})", tableDefId, typed.Id, kind: 5, month: 1);
                break;
            case Way.ScriptThroughYear:
                var source = await PublishAsync(context, $"rows from {first};\ntable Src = {code};\noutput C: kg = {made};", "C", ofYear);
                var taker = await PublishAsync(context, $"rows from {own};\ntable Src = {first};\noutput Q: kg = Sum(Src.OFYEAR);", "Q", number);
                context.MethodologyDependencies.Add(new MethodologyDependency(taker, source));
                await context.SaveChangesAsync();
                break;
            case Way.ScriptOfNumber:
                var twice = new ColumnDef(tableDefId, EcrCode.Create("TWICE"), Name("Twice"), 20, CellDataType.Calculated);
                var ofJanuary = new ColumnDef(target.TableDefId, EcrCode.Create("R_M01"), Name("R"), 40, CellDataType.Calculated);
                ofJanuary.SetMonth(true, 1);
                context.ColumnDefs.AddRange(twice, ofJanuary);
                await context.SaveChangesAsync();
                var each = await PublishAsync(context, $"rows from {code};\noutput D: kg = row.AMOUNT * 2;", "D", twice);
                var adder = await PublishAsync(context, $"rows from {own};\ntable Src = {code};\noutput Q: kg = Sum(Src.TWICE);", "Q", number);
                context.MethodologyDependencies.Add(new MethodologyDependency(adder, each));

                // An approved January of the same sheet reads it too: only then does the run of January write its numbers down.
                var january = await PublishAsync(context, $"rows from {own};\ntable Src = {code};\noutput R: kg = Sum(Src.TWICE);", "R", ofJanuary);
                context.MethodologyDependencies.Add(new MethodologyDependency(january, each));
                await context.SaveChangesAsync();
                break;
            case Way.ScriptThroughOwnTable:
            case Way.ScriptThroughJanuaryOfOwnTable:
                var second = await w.Builder.AddTableAsync(w.Doc, TableLayoutKind.Static, monthColumns: 0, columnCount: 1, rowCount: 1);
                for (var m = 2; m <= Months; m++)
                {
                    await w.Builder.AddPeriodInstanceAsync(second, new PeriodKey(Period(m)));
                }

                var secondCode = await context.TableDefs.Where(t => t.Id == second.TableDefId).Select(t => t.Code).SingleAsync();
                var passed = new ColumnDef(second.TableDefId, EcrCode.Create("PASSED"), Name("Passed"), 20, CellDataType.Calculated);
                var ofFirst = way == Way.ScriptThroughJanuaryOfOwnTable;
                var taken = ofFirst ? new ColumnDef(second.TableDefId, EcrCode.Create("OFJANUARY"), Name("Of January"), 30, CellDataType.Formula) : ofYear;
                context.ColumnDefs.AddRange(passed, taken);
                await context.SaveChangesAsync();
                await PublishAsync(context, $"rows from {secondCode};\ntable Src = {code};\noutput D: kg = {made};", "D", passed);
                await AddFormulaOfRowsAsync(
                    context, w, taken, $"SUM({(ofFirst ? "[Period:#1]." : "")}[{sheetCode}].[{secondCode}].[WHERE [PASSED] >= 0].[PASSED])", second.TableDefId, passed.Id,
                    kind: (byte)(ofFirst ? 5 : 0), month: ofFirst ? (short)1 : null);
                await PublishAsync(
                    context, $"rows from {own};\ntable Src = {code};\ntable Taken = {(ofFirst ? secondCode : first)};\noutput Q: kg = Count(Src) + Sum(Taken.{taken.Code});",
                    "Q", number);
                break;
            case Way.ScriptThroughFormulaOfYear:
            case Way.ScriptAndFormulaOfYear:
                var byScript = way == Way.ScriptThroughFormulaOfYear;
                var twiceTheYear = new ColumnDef(
                    byScript ? w.Doc.TableDefId : target.TableDefId, EcrCode.Create(byScript ? "TWICE" : "T_M05"), Name("Twice"), 70, CellDataType.Formula);
                if (!byScript)
                {
                    twiceTheYear.SetMonth(true, 5);
                }

                context.ColumnDefs.AddRange(ofYear, twiceTheYear);
                await context.SaveChangesAsync();
                await PublishAsync(context, $"rows from {first};\ntable Src = {code};\noutput C: kg = {made};", "C", ofYear);
                await AddFormulaOfRowsAsync(
                    context, w, twiceTheYear, byScript ? "[OFYEAR] * 2" : $"SUM([{sheetCode}].[{first}].[WHERE [OFYEAR] >= 0].[OFYEAR])", w.Doc.TableDefId, ofYear.Id,
                    kind: 0, month: null);
                if (!byScript)
                {
                    goto default;
                }

                await PublishAsync(
                    context, $"rows from {own};\ntable Src = {code};\ntable First = {first};\noutput Q: kg = Count(Src) + Sum(First.TWICE);", "Q", number);
                break;
            case Way.ScriptAndFormulaOfMonth:
                var other = new ColumnDef(w.Doc.TableDefId, EcrCode.Create("OFMAY"), Name("X"), 65, CellDataType.Calculated);
                other.SetMonth(true, 5);
                var ofOther = new ColumnDef(target.TableDefId, EcrCode.Create("Y_M05"), Name("Y"), 70, CellDataType.Formula);
                ofOther.SetMonth(true, 5);
                context.ColumnDefs.AddRange(ofYear, other, ofOther);
                await context.SaveChangesAsync();
                var year = await PublishAsync(context, $"rows from {first};\ntable Src = {code};\noutput C: kg = {made};", "C", ofYear);
                var ofMay = await PublishAsync(context, $"rows from {first};\ntable Src = {first};\noutput X: kg = Sum(Src.OFYEAR);", "X", other);
                context.MethodologyDependencies.Add(new MethodologyDependency(ofMay, year));
                await context.SaveChangesAsync();
                await AddFormulaOfRowsAsync(
                    context, w, ofOther, $"SUM([{sheetCode}].[{first}].[WHERE [OFMAY] >= 0].[OFMAY])", w.Doc.TableDefId, other.Id, kind: 0, month: null);
                goto default;
            case Way.ScriptAndSumInOwnTable:
                var sums = await w.Builder.AddTableAsync(w.Doc with { SheetDefId = sheetId }, TableLayoutKind.Static, monthColumns: 0, columnCount: 1, rowCount: 1);
                for (var m = 2; m <= Months; m++)
                {
                    await w.Builder.AddPeriodInstanceAsync(sums, new PeriodKey(Period(m)));
                }

                var (x1, x5) = (new ColumnDef(w.Doc.TableDefId, EcrCode.Create("W_M01"), Name("W"), 65, CellDataType.Calculated),
                    new ColumnDef(w.Doc.TableDefId, EcrCode.Create("W_M05"), Name("W"), 66, CellDataType.Calculated));
                x1.SetMonth(true, 1);
                x5.SetMonth(true, 5);
                var sumOfBoth = new ColumnDef(sums.TableDefId, EcrCode.Create("BOTH"), Name("Both"), 20, CellDataType.Formula);
                context.ColumnDefs.AddRange(x1, x5, sumOfBoth);
                await context.SaveChangesAsync();
                await PublishAsync(context, $"rows from {first};\ntable Src = {code};\noutput A: kg = {made};", "A", x1);
                await PublishAsync(context, $"rows from {first};\ntable Src = {code};\noutput B: kg = {made};", "B", x5);
                var ofFirstTable = $"[{sheetCode}].[{first}].[WHERE";
                await AddFormulaOfRowsAsync(
                    context, w, sumOfBoth, $"SUM({ofFirstTable} [W_M01] >= 0].[W_M01]) + SUM({ofFirstTable} [W_M05] >= 0].[W_M05])", w.Doc.TableDefId, x1.Id,
                    kind: 0, month: null, alsoColumnDefId: x5.Id);
                goto default;
            case Way.ScriptThroughRelation:
            case Way.ScriptAndFormulaOfRelation:
            case Way.ScriptAndTwoRelations:
                context.ColumnDefs.Add(ofYear);
                await context.SaveChangesAsync();
                await AddSumAsync(context, w, tableDefId, "AMOUNT", w.Doc.TableDefId, "OFYEAR");
                if (way == Way.ScriptThroughRelation)
                {
                    await PublishAsync(
                        context, $"rows from {own};\ntable Src = {code};\ntable First = {first};\noutput Q: kg = Count(Src) + Sum(First.OFYEAR);", "Q", number);
                    break;
                }

                var ofSum = new ColumnDef(
                    target.TableDefId, EcrCode.Create("OFSUM"), Name("Of the sum"), 70, way == Way.ScriptAndTwoRelations ? CellDataType.Decimal : CellDataType.Formula);
                context.ColumnDefs.Add(ofSum);
                await context.SaveChangesAsync();
                if (way == Way.ScriptAndTwoRelations)
                {
                    await AddSumAsync(context, w, w.Doc.TableDefId, "OFYEAR", target.TableDefId, "OFSUM");
                }
                else
                {
                    await AddFormulaOfRowsAsync(
                        context, w, ofSum, $"SUM([{sheetCode}].[{first}].[WHERE [OFYEAR] >= 0].[OFYEAR])", w.Doc.TableDefId, ofYear.Id, kind: 0, month: null);
                }

                goto default;
            case Way.ScriptBesideUnknownFormula:
                context.ColumnDefs.Add(ofYear);
                await context.SaveChangesAsync();
                var unknown = new FormulaDef(ofYear.TableDefId, FormulaScope.Column, "1 + 1", ExpressionDialect.Template);
                unknown.AssignColumn(ofYear.Id);
                await InDraftAsync(context, w, () => context.FormulaDefs.Add(unknown));
                goto default;
            case Way.ScriptUnderTotals:
                var januaryToo = new ColumnDef(target.TableDefId, EcrCode.Create("Q_M01"), Name("Q"), 25, CellDataType.Calculated);
                januaryToo.SetMonth(true, 1);
                var twiceOfMay = new ColumnDef(target.TableDefId, EcrCode.Create("T_M05"), Name("T"), 45, CellDataType.Formula);
                twiceOfMay.SetMonth(true, 5);
                var total = new ColumnDef(target.TableDefId, EcrCode.Create("YEAR"), Name("Year"), 50, CellDataType.Formula);
                context.ColumnDefs.AddRange(januaryToo, twiceOfMay, total);
                await context.SaveChangesAsync();
                await PublishAsync(context, $"rows from {own};\ntable Src = {code};\noutput S: kg = {made};", "S", januaryToo);
                await AddFormulaOfRowsAsync(context, w, twiceOfMay, "[Q_M05] * 2", target.TableDefId, number.Id, kind: 0, month: null);
                await AddFormulaOfRowsAsync(
                    context, w, total, "[Q_M01] + [Q_M05]", target.TableDefId, number.Id, kind: 0, month: null, alsoColumnDefId: januaryToo.Id);
                goto default;
            case Way.ScriptThroughFormula:
                await AddFormulaOfRowsAsync(context, w, ofYear, $"SUM({rows})", tableDefId, typed.Id, kind: 0, month: null);
                await PublishAsync(
                    context, $"rows from {own};\ntable Src = {code};\ntable First = {first};\noutput Q: kg = Count(Src) + Sum(First.OFYEAR);", "Q", number);
                break;
            default:
                await PublishAsync(context, $"rows from {own};\ntable Src = {code};\noutput Q: kg = {made};", "Q", number);
                break;
        }

        return sheetId;
    }

    private static async Task AddFormulaOfRowsAsync(
        EcrDbContext db, World w, ColumnDef target, string text, int tableDefId, int columnDefId, byte kind, short? month, int? alsoColumnDefId = null)
    {
        var formula = new FormulaDef(target.TableDefId, FormulaScope.Column, text, ExpressionDialect.Template);
        formula.AssignColumn(target.Id);
        await InDraftAsync(db, w, () => db.FormulaDefs.Add(formula));
        int[] read = alsoColumnDefId is { } also ? [columnDefId, also] : [columnDefId];
        await InDraftAsync(db, w, () => db.FormulaDependencies.AddRange(read.Select((c, i) => FormulaDependency.ForFormula(
            formula.Id, kind, tableDefId, rowKey: null, c, filterJson: null, periodOffset: month, sortOrder: i))));
    }

    /// <summary>A relation sums the column up into one of another table.</summary>
    private static async Task AddSumAsync(EcrDbContext db, World w, int fromTableDefId, string fromColumn, int toTableDefId, string toColumn)
    {
        var sum = new TableRelationDef(
            EcrCode.Create($"RL{Guid.NewGuid():N}"[..12].ToUpperInvariant()), fromTableDefId, toTableDefId, TableRelationKind.Rollup, """{"keys":[]}""");
        sum.Update(
            fromTableDefId, toTableDefId, TableRelationKind.Rollup, sum.MatchJson,
            $$"""{"sourceColumn":"{{fromColumn}}","targetColumn":"{{toColumn}}","aggregate":"sum"}""", TableRelationDef.OnSourceChangeRecalc, isActive: true);
        await InDraftAsync(db, w, () => db.Add(sum));
    }

    /// <summary>A published version takes no change of its structure.</summary>
    private static async Task InDraftAsync(EcrDbContext db, World w, Action change)
    {
        var status = await db.TemplateVersions.Where(v => v.Id == w.Doc.TemplateVersionId).Select(v => v.Status).SingleAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {w.Doc.TemplateVersionId}");
        change();
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = {(int)status} WHERE Id = {w.Doc.TemplateVersionId}");
    }

    private static async Task AddRowAsync(EcrApiFactory app, HttpClient client, World w, string key)
    {
        using var added = await client.PostAsJsonAsync(Uri(w, "rows"), new { tableInstanceId = w.Results[1], rowKey = key });
        await AssertOkAsync(app, "new row", added);
        await DrainAsync(app, w);
    }

    private static async Task<string> FixedRowAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        return await db.TableRows.Where(r => r.TableInstanceId == w.Results[5] && r.RowKeyValue != "OWN").Select(r => r.RowKeyValue).SingleAsync();
    }

    private static async Task TypeAsync(EcrApiFactory app, HttpClient client, World w, int month, string key, decimal value)
    {
        var row = await RowAsync(client, w, w.Results[month], key);
        using var response = await client.PatchAsJsonAsync(Uri(w, "cells"), new
        {
            tableInstanceId = w.Results[month],
            periodKey = Period(month),
            origin = "UserEdit",
            rows = new[]
            {
                new
                {
                    rowKey = key,
                    baseVersion = row.GetProperty("rowVersion").GetString(),
                    cells = new[] { new { columnCode = "AMOUNT", value = (object)value.ToString(CultureInfo.InvariantCulture), expected = new { value = Value(row, "AMOUNT") } } },
                },
            },
        });
        await AssertOkAsync(app, "PATCH", response);
        await DrainAsync(app, w);
    }

    /// <summary>January first: it makes the numbers that all months share.</summary>
    private static async Task RecalculateYearAsync(EcrApiFactory app, HttpClient client, World w, params int[] months)
    {
        foreach (var month in months)
        {
            using var response = await client.PostAsJsonAsync(Uri(w, "recalculate"), new { periodKey = Period(month) });
            await AssertOkAsync(app, "recalculate", response);
            var job = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("jobId").GetString();
            await DrainAsync(app, w);
            await AssertSucceededAsync(app, w, job);
        }
    }

    /// <summary>The number of May on the second sheet: a cell of a formula, or a result.</summary>
    private static async Task<decimal?> NumberOfMayAsync(World w, int sheetDefId)
    {
        await using var db = w.Builder.CreateContext();
        var cell = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == Period(5) && db.ColumnDefs.Any(d => d.Id == c.ColumnDefId && d.Code == "Q_M05"
                                                                                && db.TableDefs.Any(t => t.Id == d.TableDefId && t.SheetDefId == sheetDefId)))
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync();
        return cell ?? (await NumbersOfMayAsync(w)).Second;
    }

    /// <summary>The months whose results are out of date. An answer is kept for four seconds, so it is asked for anew.</summary>
    private static async Task<int[]> MonthsOutOfDateAsync(EcrApiFactory app, HttpClient client, World w)
    {
        ((MemoryCache)app.Services.GetRequiredService<IMemoryCache>()).Clear();
        var status = await client.GetFromJsonAsync<JsonElement>(new Uri(
            $"/api/v1/documents/{w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/calc-status?periodKey={Period(5).ToString(CultureInfo.InvariantCulture)}",
            UriKind.Relative));
        return [.. status.GetProperty("staleMonths").EnumerateArray().Select(m => m.GetProperty("periodKey").GetInt32() % 100)];
    }
}
