// tests/Ecr.Api.Tests/ApprovedMarkForecastTests.OwnRows.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;
using SharedCell = Ecr.Api.Tests.DocumentVersionMigrationTests.SharedCell;

namespace Ecr.Api.Tests;

/// <content>
/// F383: a table of a year in which each month has rows of its own. The number of one month is no number of the year: an approved month has its own one, the
/// open months get theirs, and who reads the table reads the rows of its own month unless it names another one.
/// </content>
public sealed partial class ApprovedMarkForecastTests
{
    private const int February = 209902;

    /// <summary>How the second sheet reads the table.</summary>
    public enum ReadsRows
    {
        /// <summary>A formula names the month before.</summary>
        FormulaOfMonthBefore,

        /// <summary>A formula reads its own month.</summary>
        Formula,

        /// <summary>A script reads its own month.</summary>
        Script,

        /// <summary>A formula names the month before, and C2 adds up two columns of months: it is a number of each month all the same.</summary>
        TotalOfMonthBefore,

        /// <summary>A formula reads a total that all months share, and the total takes the rows of the month it is calculated in.</summary>
        SharedTotal,

        /// <summary>As <see cref="SharedTotal"/>, of C2 itself, which adds up two columns of months: a move may change it while January is open.</summary>
        SharedTotalOfTotal,
    }

    /// <summary>
    /// C2 of the table gets another formula. The approved months that are marked after the move and the calculation are the ones the check named, and no other.
    /// </summary>
    /// <remarks>January is approved on the sheet that would be marked: while it is open there, the move itself is refused (<c>lockedMonthsChange</c>).</remarks>
    /// <param name="reads">How the second sheet reads C2.</param>
    /// <param name="mainApproved">Approved months of the table.</param>
    /// <param name="readerApproved">Approved months of the reader.</param>
    /// <param name="expected">The months.</param>
    [Theory]

    // Its own number would be another one today, in whatever month.
    [InlineData(ReadsRows.Formula, new[] { January }, new int[0], "MAIN|209901")]
    [InlineData(ReadsRows.Formula, new[] { January, March }, new int[0], "MAIN|209901;MAIN|209903")]

    // The other months are written although one is approved.
    [InlineData(ReadsRows.FormulaOfMonthBefore, new[] { January }, new[] { March }, "MAIN|209901;SHR|209903")]
    [InlineData(ReadsRows.Formula, new[] { January }, new[] { March }, "MAIN|209901;SHR|209903")]
    [InlineData(ReadsRows.Script, new[] { January }, new[] { March }, "MAIN|209901;SHR|209903")]

    [InlineData(ReadsRows.Formula, new int[0], new[] { January, March }, "SHR|209901;SHR|209903")]

    // The month that is read is approved: its number stays.
    [InlineData(ReadsRows.FormulaOfMonthBefore, new[] { January, February }, new[] { March }, "MAIN|209901;MAIN|209902")]

    // The rows of February are not those of March, and nothing is calculated in March: both sheets are approved.
    [InlineData(ReadsRows.Script, new[] { January, March }, new[] { March }, "MAIN|209901")]
    [InlineData(ReadsRows.Formula, new[] { January, March }, new[] { March }, "MAIN|209901")]

    // There, only what is written in February can mark March.
    [InlineData(ReadsRows.FormulaOfMonthBefore, new[] { January, March }, new[] { March }, "MAIN|209901;SHR|209903")]
    [InlineData(ReadsRows.TotalOfMonthBefore, new[] { January, March }, new[] { March }, "MAIN|209901;SHR|209903")]

    // The total is calculated with January. January keeps its number here: the total stays, and so does what reads it.
    [InlineData(ReadsRows.SharedTotal, new[] { January, February, April }, new[] { March }, "MAIN|209901;MAIN|209902;MAIN|209904")]
    [InlineData(ReadsRows.SharedTotal, new[] { January, February }, new[] { April }, "MAIN|209901;MAIN|209902")]

    // Only January gets another number, and the sheet of the total is approved in January: the total is written as long as another month is open.
    [InlineData(ReadsRows.SharedTotalOfTotal, new[] { February, March, April }, new[] { January }, "MAIN|209902;MAIN|209903;MAIN|209904;SHR|209901")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F383")]
    public async Task The_check_names_the_months_that_are_marked_where_each_month_has_rows_of_its_own(
        ReadsRows reads, int[] mainApproved, int[] readerApproved, string expected)
    {
        FromMonthWorld? built = null;
        try
        {
            using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions
            {
                Migrate = false,
                FromPeriodKey = January,
                OpenPeriods = YearMonths,
                BeforeMigrateAsync = async world =>
                {
                    built = world;
                    await AddOwnRowsAsync(world, reads, mainApproved, readerApproved).ConfigureAwait(false);
                },
            }).ConfigureAwait(true);
            Assert.Empty(await MarkedAsync(w).ConfigureAwait(true));
            Assert.True(w.App.Services.GetRequiredService<ITemplateLayoutRegistry>().IsYearVersion(w.TargetVersionId));

            var named = await NamedAsync(w).ConfigureAwait(true);
            await MigrateFromMonthAsync(w).ConfigureAwait(true);
            await CalculateAsync(w, YearMonths.Where(m => !mainApproved.Contains(m) || !readerApproved.Contains(m))).ConfigureAwait(true);

            var marked = string.Join(';', await MarkedAsync(w).ConfigureAwait(true));
            var names = string.Join(';', named.Select(m => $"{m.Sheet}|{m.PeriodKey}").Order(StringComparer.Ordinal));
            Assert.True(
                (names, marked) == (expected, string.Join(';', expected.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(m => m.Split('|')[1]).Distinct().Order())),
                $"named: {names}\nmarked: {marked}\n{await WhyAsync(w).ConfigureAwait(true)}");
        }
        finally
        {
            if (built is not null)
            {
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                await YearLayoutCleanup.ResetAsync(db, [built.SourceVersionId, built.TargetVersionId]).ConfigureAwait(true);
            }
        }
    }

    /// <summary>
    /// Whether other months can be seen is asked of what is already read: three approved months of the reader cost the commands of one, and three changed tables,
    /// each with a script of its own that reads it, those of one table; so do thousands of rows with a formula each.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F383")]
    public async Task The_commands_of_the_check_do_not_grow_with_the_months_and_tables_that_have_rows_of_their_own()
    {
        FromMonthWorld? built = null;
        var others = new List<(int Read, int Filled)>();
        try
        {
            using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions
            {
                Migrate = false,
                FromPeriodKey = January,
                OpenPeriods = YearMonths,
                BeforeMigrateAsync = async world =>
                {
                    built = world;
                    await AddOwnRowsAsync(world, ReadsRows.Script, [January], [March]).ConfigureAwait(false);
                    others.Add(await AddTableWithScriptAsync(world, "OWN1").ConfigureAwait(false));
                    others.Add(await AddTableWithScriptAsync(world, "OWN2").ConfigureAwait(false));
                },
            }).ConfigureAwait(true);
            var asked = new OtherDocumentForecast(new ApprovedMonthToMark(w.DocumentId, w.S.Doc.SheetCode, April));
            using (var app = new EcrApiFactory(sql) { ExtraServices = services => services.AddSingleton<IApprovedMarkForecast>(asked) })
            using (var client = await SignedInAsync(app, w.S.UserName).ConfigureAwait(true))
            {
                await CheckAsync(w, client).ConfigureAwait(true);
            }

            var move = asked.Question! with
            {
                Calculated = [.. asked.Question!.Calculated.Where(c => !others.Exists(o => o.Read == c.ColumnDefId))],
                Results = [.. asked.Question!.Results.Where(c => !others.Exists(o => o.Filled == c))],
                Late = [],
            };
            var one = await ForecastAsync(w, move).ConfigureAwait(true);
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                var reader = await db.SheetDefs.Where(s => s.TemplateVersionId == w.SourceVersionId && s.Id != w.S.Doc.SheetDefId)
                    .Select(s => s.Id).SingleAsync().ConfigureAwait(true);
                Approve(db, w, reader, February);
                Approve(db, w, reader, April);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            var three = await ForecastAsync(w, move).ConfigureAwait(true);
            Assert.True(
                (one.Months, three.Months, one.Commands.Total) == (2, 4, three.Commands.Total),
                $"1 month, {one.Months} named:\n{one.Commands.Format()}\n3 months, {three.Months} named:\n{three.Commands.Format()}");

            MovedCells[] tables3 = [.. move.Calculated, .. others.Select(o => new MovedCells(o.Read, null))];
            var tables = await ForecastAsync(w, move with { Calculated = tables3 }).ConfigureAwait(true);
            Assert.True(three.Commands.Total == tables.Commands.Total, $"1 table:\n{three.Commands.Format()}\n3 tables:\n{tables.Commands.Format()}");

            // The months before the first one of the move stay on the version they are on.
            var stay = move with { FromPeriodKey = April };
            var before = await ForecastAsync(w, stay).ConfigureAwait(true);
            var beforeOfTables = await ForecastAsync(w, stay with { Calculated = tables3 }).ConfigureAwait(true);
            Assert.True(
                before.Commands.Total == beforeOfTables.Commands.Total,
                $"Older version, 1 table:\n{before.Commands.Format()}\n3 tables:\n{beforeOfTables.Commands.Format()}");

            var rows = await ForecastAsync(
                w, move with { Calculated = [.. Enumerable.Range(1, 3_000).Select(n => new MovedCells(w.S.TargetColumns["C2"], $"N{n}"))] }).ConfigureAwait(true);
            Assert.True(
                three.Commands.Total == rows.Commands.Total && rows.Elapsed < TimeSpan.FromSeconds(5),
                $"1 cell: {three.Commands.Total} commands, {three.Elapsed}; 3000 rows: {rows.Commands.Total} commands, {rows.Elapsed}");
        }
        finally
        {
            if (built is not null)
            {
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                await YearLayoutCleanup.ResetAsync(db, [built.SourceVersionId, built.TargetVersionId]).ConfigureAwait(true);
            }
        }
    }

    private async Task<(int Months, CommandTallySnapshot Commands, TimeSpan Elapsed)> ForecastAsync(FromMonthWorld w, ApprovedMarkQuestion move)
    {
        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await using var scope = w.App.Services.CreateAsyncScope();
        var forecast = new ApprovedMarkForecast(
            db, scope.ServiceProvider.GetRequiredService<IDependencyGraphProvider>(), scope.ServiceProvider.GetRequiredService<IMetadataCache>(),
            router: scope.ServiceProvider.GetRequiredService<IMonthColumnRouter>());

        // The first question fills what is kept of the versions.
        await forecast.FindAsync(w.S.Doc.ProjectId, _ => Task.FromResult(move), CancellationToken.None).ConfigureAwait(false);
        counter.Tally.Reset();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var found = await forecast.FindAsync(w.S.Doc.ProjectId, _ => Task.FromResult(move), CancellationToken.None).ConfigureAwait(false);
        return (found.Months.Count, counter.Tally.Snapshot(), watch.Elapsed);
    }

    private async Task AddOwnRowsAsync(FromMonthWorld w, ReadsRows reads, int[] mainApproved, int[] readerApproved)
    {
        await AddCalculationAsync(w, otherFormula: true, mainApproved, readerApproved, YearMonths).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        foreach (var (version, table) in new[] { (w.SourceVersionId, w.S.Doc.TableDefId), (w.TargetVersionId, w.S.TargetTableDefId) })
        {
            await InDraftAsync(db, version, async () => await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id = {version};
                 UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.Static} WHERE Id = {table};
                 """).ConfigureAwait(false)).ConfigureAwait(false);
        }

        var monthBefore = reads is ReadsRows.FormulaOfMonthBefore or ReadsRows.TotalOfMonthBefore;
        await ReadC2Async(db, w, monthBefore).ConfigureAwait(false);

        // C2 as it is now; January has no month before it.
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE v SET ValueNumeric = CASE WHEN {monthBefore} = 1 AND v.PeriodKey = {January} THEN NULL ELSE 42 END
               FROM doc.CellValue AS v JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
               JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId JOIN cfg.TableDef AS t ON t.Id = v.TableDefId
              WHERE i.DocumentId = {w.DocumentId} AND t.Code = N'TSR'
             """).ConfigureAwait(false);
        if (reads == ReadsRows.Script)
        {
            await AddScriptAsync(db, w).ConfigureAwait(false);
        }
        else if (reads is ReadsRows.TotalOfMonthBefore or ReadsRows.SharedTotal or ReadsRows.SharedTotalOfTotal)
        {
            await AddMonthsAsync(db, w, addsUp: reads != ReadsRows.SharedTotal, isShared: reads != ReadsRows.TotalOfMonthBefore).ConfigureAwait(false);
        }

        await w.App.Services.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Columns of March and April in the table. C2 adds them up, or March takes C2. A shared total stands in a table of the second sheet that all months share:
    /// it takes C2, or adds up the two months.
    /// </summary>
    private static async Task AddMonthsAsync(EcrDbContext db, FromMonthWorld w, bool addsUp, bool isShared)
    {
        var rowKey = await db.TableRows.Where(r => r.Id == w.S.Doc.RowIds[0]).Select(r => r.RowKeyValue).FirstAsync().ConfigureAwait(false);
        foreach (var (version, tableId, c2) in new[]
                 {
                     (w.SourceVersionId, w.S.Doc.TableDefId, w.S.Doc.ColumnDefIds[1]),
                     (w.TargetVersionId, w.S.TargetTableDefId, w.S.TargetColumns["C2"]),
                 })
        {
            var months = await AddMonthsToVersionAsync(db, version, tableId).ConfigureAwait(false);
            var isSource = version == w.SourceVersionId;
            if (addsUp)
            {
                var sum = isSource ? "[MARCH] + [APRIL]" : "([MARCH] + [APRIL]) * 2";
                await InDraftAsync(db, version, async () => await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.FormulaDef SET Expression = {sum} WHERE ColumnDefId = {c2}").ConfigureAwait(false)).ConfigureAwait(false);
                await AddReadsOfTotalAsync(db, version, tableId).ConfigureAwait(false);
            }

            if (isSource)
            {
                foreach (var (month, value) in new[] { (months.March, addsUp ? 21m : 42m), (months.April, addsUp ? 21m : 1m) })
                {
                    await db.Database.ExecuteSqlAsync(
                        $"""
                         INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                         SELECT r.PeriodKey, r.Id, {month}, i.TableDefId, {value}, {!addsUp && month == months.March}, 0
                           FROM doc.TableInstance AS i JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
                          WHERE i.DocumentId = {w.DocumentId} AND i.TableDefId = {tableId}
                         """).ConfigureAwait(false);
                }
            }

            if (isShared)
            {
                var number = addsUp ? 42m : 43m;
                var total = await AddSharedTotalAsync(db, w, version, tableId, c2, months, rowKey, ofC2: addsUp).ConfigureAwait(false);
                if (isSource)
                {
                    // One number for the year, in January. The other months have their page.
                    foreach (var month in YearMonths)
                    {
                        await PutSharedAsync(
                            db, w.DocumentId, total, month, [new SharedCell(month, "RSS1", null, Calculated: month == January ? number : null)]).ConfigureAwait(false);
                    }

                    await db.Database.ExecuteSqlAsync(
                        $"""
                         UPDATE v SET ValueNumeric = {number}
                           FROM doc.CellValue AS v JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
                           JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId JOIN cfg.TableDef AS t ON t.Id = v.TableDefId
                          WHERE i.DocumentId = {w.DocumentId} AND t.Code = N'TSR'
                         """).ConfigureAwait(false);
                }
            }
        }
    }

    private static Task<SharedStructure> AddSharedTotalAsync(
        EcrDbContext db, FromMonthWorld w, int version, int tableId, int c2, (int March, int April) months, string rowKey, bool ofC2)
        => InDraftAsync(db, version, async () =>
        {
            var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Total" });
            var reader = await db.TableDefs
                .Where(t => t.Code == "TSR" && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == version))
                .Select(t => new { t.Id, t.SheetDefId, Sheet = db.SheetDefs.Where(s => s.Id == t.SheetDefId).Select(s => s.Code).Single() })
                .SingleAsync().ConfigureAwait(false);
            var tableCode = await db.TableDefs.Where(t => t.Id == tableId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
            var c2Code = await db.ColumnDefs.Where(c => c.Id == c2).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
            var table = new TableDef(reader.SheetDefId, EcrCode.Create("TSS"), name, 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var column = new ColumnDef(table.Id, EcrCode.Create("T"), name, 1, CellDataType.Formula);
            var row = new RowDef(table.Id, RowKey.Create("RSS1"), 1, name, RowKind.Item);
            db.ColumnDefs.Add(column);
            db.RowDefs.Add(row);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var cell = $"[{w.S.Doc.SheetCode}].[{tableCode}].[{rowKey}]";
            var total = new FormulaDef(
                table.Id, FormulaScope.Column, ofC2 ? $"{cell}.[{c2Code}]" : $"{cell}.[MARCH] + {cell}.[APRIL]", ExpressionDialect.Template);
            total.AssignColumn(column.Id);
            db.FormulaDefs.Add(total);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var order = 0;
            foreach (var read in ofC2 ? new[] { c2 } : [months.March, months.April])
            {
                db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                    total.Id, dependsOnKind: 0, tableId, rowKey, read, filterJson: null, periodOffset: null, sortOrder: ++order));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            if (ofC2)
            {
                // A number that a methodology may fill is no total.
                await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Formula} WHERE Id = {c2}").ConfigureAwait(false);
            }
            else
            {
                var march = new FormulaDef(tableId, FormulaScope.Column, $"[{c2Code}]", ExpressionDialect.Template);
                march.AssignColumn(months.March);
                db.FormulaDefs.Add(march);
                await db.SaveChangesAsync().ConfigureAwait(false);
                db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                    march.Id, dependsOnKind: 0, tableId, rowKey: null, c2, filterJson: null, periodOffset: null, sortOrder: 1));
                await db.SaveChangesAsync().ConfigureAwait(false);
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Calculated} WHERE Id = {months.March}").ConfigureAwait(false);
            }

            var ofTotal = $"[{reader.Sheet}].[TSS].[RSS1].[T]";
            await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE cfg.FormulaDef SET Expression = {ofTotal} WHERE TableDefId = {reader.Id};
                 UPDATE d SET TableDefId = {table.Id}, ColumnDefId = {column.Id}
                   FROM cfg.FormulaDependency AS d JOIN cfg.FormulaDef AS f ON f.Id = d.FormulaDefId WHERE f.TableDefId = {reader.Id};
                 """).ConfigureAwait(false);
            return new SharedStructure(reader.SheetDefId, table.Id, column.Id, column.Id, Month: null, row.Id);
        });

    /// <summary>The formula of the second sheet takes C2 of the first row, so its number does change with it.</summary>
    private static async Task ReadC2Async(EcrDbContext db, FromMonthWorld w, bool monthBefore)
    {
        var row = await db.TableRows.Where(r => r.Id == w.S.Doc.RowIds[0]).Select(r => r.RowKeyValue).FirstAsync().ConfigureAwait(false);
        foreach (var (version, c2) in new[] { (w.SourceVersionId, w.S.Doc.ColumnDefIds[1]), (w.TargetVersionId, w.S.TargetColumns["C2"]) })
        {
            var (table, column) = await db.ColumnDefs.Where(c => c.Id == c2)
                .Select(c => new ValueTuple<string, string>(db.TableDefs.Where(t => t.Id == c.TableDefId).Select(t => t.Code).Single(), c.Code)).SingleAsync().ConfigureAwait(false);
            var formula = $"{(monthBefore ? "[Period:-1]." : string.Empty)}[{w.S.Doc.SheetCode}].[{table}].[{row}].[{column}]";
            await InDraftAsync(db, version, async () => await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE f SET Expression = {formula}
                   FROM cfg.FormulaDef AS f JOIN cfg.TableDef AS t ON t.Id = f.TableDefId JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                  WHERE s.TemplateVersionId = {version} AND t.Code = N'TSR';
                 UPDATE d SET DependsOnKind = {(byte)(monthBefore ? 3 : 0)}, PeriodOffset = {(monthBefore ? (short?)-1 : null)}
                   FROM cfg.FormulaDependency AS d JOIN cfg.FormulaDef AS f ON f.Id = d.FormulaDefId JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
                   JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                  WHERE s.TemplateVersionId = {version} AND t.Code = N'TSR'
                 """).ConfigureAwait(false)).ConfigureAwait(false);
        }
    }

    /// <summary>A script fills the column of the second sheet instead of the formula: it adds up C2.</summary>
    private static async Task AddScriptAsync(EcrDbContext db, FromMonthWorld w)
    {
        var codes = await db.TableDefs.Where(t => t.Id == w.S.Doc.TableDefId || t.Id == w.S.TargetTableDefId).Select(t => t.Code).Distinct().ToListAsync().ConfigureAwait(false);
        var c2 = w.S.Doc.ColumnDefIds[1];
        var column2 = await db.ColumnDefs.Where(c => c.Id == c2).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        var methodology = await AddMethodologyAsync(db, Assert.Single(codes), column2).ConfigureAwait(false);
        foreach (var (id, c1Id, c2Id) in new[]
                 {
                     (w.SourceVersionId, w.S.Doc.ColumnDefIds[0], w.S.Doc.ColumnDefIds[1]),
                     (w.TargetVersionId, w.S.TargetColumns["C1"], w.S.TargetColumns["C2"]),
                 })
        {
            var column = await db.ColumnDefs
                .Where(c => c.Code == "BSR" && db.TableDefs.Any(t => t.Id == c.TableDefId && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == id)))
                .Select(c => new { c.Id, c.TableDefId }).SingleAsync().ConfigureAwait(false);
            await InDraftAsync(db, id, async () =>
            {
                db.CalculationBindings.Add(new CalculationBinding(column.TableDefId, column.Id, methodology, "Q", "{}"));

                // Without any dependency nothing says what the formula of C2 reads, and then every month counts.
                var ofC2 = await db.FormulaDefs.Where(f => f.ColumnDefId == c2Id).Select(f => new { f.Id, f.TableDefId }).SingleAsync().ConfigureAwait(false);
                db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                    ofC2.Id, dependsOnKind: 0, ofC2.TableDefId, rowKey: null, c1Id, filterJson: null, periodOffset: null, sortOrder: 1));
                await db.SaveChangesAsync().ConfigureAwait(false);
                return await db.Database.ExecuteSqlAsync(
                    $"""
                     DELETE d FROM cfg.FormulaDependency AS d JOIN cfg.FormulaDef AS f ON f.Id = d.FormulaDefId WHERE f.TableDefId = {column.TableDefId};
                     DELETE FROM cfg.FormulaDef WHERE TableDefId = {column.TableDefId};
                     UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Calculated} WHERE Id = {column.Id};
                     """).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
    }

    /// <summary>One more table of both versions with rows of each month, and a script that reads it and fills a new column of the second sheet.</summary>
    /// <returns>The columns of the new version.</returns>
    private async Task<(int Read, int Filled)> AddTableWithScriptAsync(FromMonthWorld w, string code)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = code });
        var methodology = await AddMethodologyAsync(db, code, "V").ConfigureAwait(false);
        await AddToVersionAsync(w.SourceVersionId, w.S.Doc.SheetDefId).ConfigureAwait(false);
        return await AddToVersionAsync(w.TargetVersionId, w.S.TargetSheetDefId).ConfigureAwait(false);

        Task<(int Read, int Filled)> AddToVersionAsync(int version, int sheet) => InDraftAsync(db, version, async () =>
        {
            var reader = await db.TableDefs
                .Where(t => t.Code == "TSR" && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == version))
                .Select(t => t.Id).SingleAsync().ConfigureAwait(false);
            var table = new TableDef(sheet, EcrCode.Create(code), name, 20, TableLayoutKind.Static, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var read = new ColumnDef(table.Id, EcrCode.Create("V"), name, 1, CellDataType.Calculated);
            var filled = new ColumnDef(reader, EcrCode.Create("B" + code), name, 20, CellDataType.Calculated);
            db.ColumnDefs.AddRange(read, filled);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.CalculationBindings.Add(new CalculationBinding(reader, filled.Id, methodology, "Q", "{}"));
            await db.SaveChangesAsync().ConfigureAwait(false);
            return (read.Id, filled.Id);
        });
    }

    /// <summary>A published script of the second sheet that adds up a column.</summary>
    private static async Task<int> AddMethodologyAsync(EcrDbContext db, string table, string column)
    {
        var text = $"rows from TSR;\ntable Src = {table};\noutput Q: kg = Sum(Src.{column});";
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Own rows" });
        var methodology = new Methodology(EcrCode.Create("OR" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()), name);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, at, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(2026, 1, 1), testsPassed: true, at);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var output = new MethodologyOutput(version.Id, EcrCode.Create("Q"), await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false), 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);
        db.MethodologyReadTables.AddRange(compiled.Script!.ReadTables.Select(code => new MethodologyReadTable(version.Id, code)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return methodology.Id;
    }
}
