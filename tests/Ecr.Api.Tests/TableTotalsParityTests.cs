using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging §4 (AC-D): <c>GET …/totals</c> equals the sums over the full <c>/compact</c> slice THIS reader gets, on a
/// year-layout table where almost no column is a plain stored cell: month columns owned by other periods (Q-17), month
/// columns of a calculation row, <c>Calculated</c> columns with methodology numbers (one chosen by a predicate on another
/// column), row and column defaults - for a reader without limits, with a column Deny, and with a role scope that masks the
/// months outside it. The slice stays the reference; the totals must not use it. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableTotalsParityTests(PagingDatabase database, ITestOutputHelper output) : IClassFixture<PagingDatabase>
{
    private const int Rows = 12;
    private const int Jan = 202601, Mar = 202603, Nov = 202611;
    private static readonly DateTime Now = new(2026, 3, 15, 10, 0, 0, DateTimeKind.Utc);
    private readonly SqlServerFixture sql = database.Sql;

    [Fact]
    public async Task Totals_equal_the_slice_for_every_mask_with_owner_months_calculated_columns_and_rows()
    {
        var s = await ArrangeAsync(sql).ConfigureAwait(true);
        var (all, _) = await TableRowsPagingApiTests.ReaderAsync(sql, s.Doc, denyColumn: false).ConfigureAwait(true);
        var (deny, _) = await TableRowsPagingApiTests.ReaderAsync(sql, s.Doc, denyColumn: true).ConfigureAwait(true);
        var march = await ScopedReaderAsync(sql, s.Doc, Mar, Mar).ConfigureAwait(true);
        var toNovember = await ScopedReaderAsync(sql, s.Doc, Jan, Nov).ConfigureAwait(true);
        var denyPredicate = await DenyAsync(sql, s.Doc, s.Doc.ColumnDefIds[0]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var table = $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}";
        var seen = new Dictionary<string, Dictionary<string, (decimal Sum, int Count)>>(StringComparer.Ordinal);
        foreach (var (name, user) in new[] { ("all", all), ("deny", deny), ("march", march), ("toNovember", toNovember), ("denyPredicate", denyPredicate) })
        {
            using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
            using var slice = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact").ConfigureAwait(true);
            var expected = TableRowsPagingApiTests.ExpectedTotals(slice.RootElement);
            using var totals = await TableRowsPagingApiTests.GetAsync(client, $"{table}/totals").ConfigureAwait(true);
            var actual = TableRowsPagingApiTests.TotalsOf(totals.RootElement);
            foreach (var code in expected.Keys.Union(actual.Keys).Order(StringComparer.Ordinal))
            {
                Assert.True(
                    expected.GetValueOrDefault(code) == actual.GetValueOrDefault(code),
                    $"{name}, {code}: slice {expected.GetValueOrDefault(code)}, totals {actual.GetValueOrDefault(code)}");
            }

            Assert.Equal(JsonValueKind.String, totals.RootElement.GetProperty("watermark").ValueKind);
            seen[name] = actual;
        }

        // Controls: each special source really shows in the sums, and the masks really hide - else the equality proves little.
        var full = seen["all"];
        // The calculation row takes its month cells from its own output, so it has neither of the two numbers.
        Assert.Equal((111m * (Rows - 1), Rows - 1), full[s.Codes["CC11"]]);        // methodology numbers of November, the owner
        Assert.Equal((500m * s.Matched, s.Matched), full[s.Codes["CM"]]);          // only the rows the predicate chose
        Assert.InRange(s.Matched, 1, Rows - 1);
        Assert.Contains(s.Codes["M11"], full.Keys);
        Assert.DoesNotContain(s.Codes["CC11"], seen["march"].Keys);                // outside the role scope: masked
        Assert.NotEqual(full[s.Codes["M11"]], seen["march"].GetValueOrDefault(s.Codes["M11"]));
        Assert.Equal(full[s.Codes["M11"]], seen["toNovember"][s.Codes["M11"]]);

        // Denied, hidden, owner-blocked: absent from the totals. (An owner-blocked column with a column default shows the
        // default in every row, for the slice and the totals alike: M11.)
        Assert.DoesNotContain(s.Codes["C3"], seen["deny"].Keys);
        Assert.All(seen.Values, t => Assert.DoesNotContain(s.Codes["M1"], t.Keys));
        Assert.DoesNotContain(s.Codes["C2"], seen["march"].Keys);
        Assert.Contains(s.Codes["C2"], full.Keys);
        Assert.Equal((1.5m * (Rows - 1) + 0.75m, Rows), seen["march"][s.Codes["M11"]]);

        // The predicate column is denied: its values take no part, the number it chooses is still the slice's.
        Assert.Equal(full[s.Codes["CM"]], seen["denyPredicate"][s.Codes["CM"]]);
        Assert.Contains(s.Codes["C3"], full.Keys);
    }

    /// <summary>
    /// R4: an approved month shows the results of its own approval. A binding changed afterwards, now without a condition on a text column,
    /// changes neither the slice nor the totals nor a filter by that column.
    /// </summary>
    [Fact]
    public async Task An_approved_month_is_summed_and_filtered_by_the_bindings_of_its_approval()
    {
        var s = await ArrangeAsync(sql).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, s.Doc, denyColumn: false).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(true);
            var content = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(true);
            var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, Mar);
            state.Submit(1, Now);
            state.Approve(1, Now);
            state.HoldApprovedContent(content.BindingSetId, content.RowMark);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.CalculationBinding SET MatchJson = N'{{}}' WHERE TableDefId = {s.Doc.TableDefId} AND OutputCode = N'OUT_CM'").ConfigureAwait(true));
            await tx.CommitAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}";
        using var slice = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact").ConfigureAwait(true);
        using var totals = await TableRowsPagingApiTests.GetAsync(client, $"{table}/totals").ConfigureAwait(true);
        var filtered = await TableQueryApiTests.QueryAsync(
            client, table, new TableViewQuery([new QueryFilter(s.Codes["CM"], "ge", "1")], [])).ConfigureAwait(true);

        var shown = TableRowsPagingApiTests.ExpectedTotals(slice.RootElement)[s.Codes["CM"]];
        Assert.Equal((500m * s.Matched, s.Matched), shown);
        Assert.Equal(shown, TableRowsPagingApiTests.TotalsOf(totals.RootElement).GetValueOrDefault(s.Codes["CM"]));
        Assert.Equal(shown.Sum, filtered.Totals.GetValueOrDefault(s.Codes["CM"])?.Sum ?? 0);
    }

    /// <summary>D-491: a cell left empty on purpose has no default, also in a month column owned by another period (the projected read).</summary>
    [Fact]
    public async Task Cells_left_empty_on_purpose_have_no_default_in_the_totals()
    {
        var s = await ArrangeAsync(sql).ConfigureAwait(true);
        int blank;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            blank = await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.CellValue SET ValueNumeric = NULL, IsEmpty = 1 WHERE PeriodKey = {Nov} AND ColumnDefId = {s.Doc.MonthColumnDefIds[10]}").ConfigureAwait(true);
        }

        Assert.InRange(blank, 2, Rows);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, s.Doc, denyColumn: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}";
        using var slice = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact").ConfigureAwait(true);
        using var totals = await TableRowsPagingApiTests.GetAsync(client, $"{table}/totals").ConfigureAwait(true);
        var actual = TableRowsPagingApiTests.TotalsOf(totals.RootElement).GetValueOrDefault(s.Codes["M11"]);

        Assert.Equal(TableRowsPagingApiTests.ExpectedTotals(slice.RootElement).GetValueOrDefault(s.Codes["M11"]), actual);
        Assert.InRange(actual.Count, 1, Rows - blank + 1); // the number of the calculation row replaces its cell
    }

    /// <summary>Overlay columns cost a constant number of commands too: the same at 12 and at 1 200 rows, and no slice read.</summary>
    [Fact]
    public async Task Commands_of_overlay_columns_do_not_grow_with_the_table()
    {
        var counts = new List<int>();
        foreach (var rows in new[] { Rows, 1200 })
        {
            var s = await ArrangeAsync(sql, rows).ConfigureAwait(true);
            var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, s.Doc, denyColumn: false).ConfigureAwait(true);
            using var app = PinnedCaches.Create(sql);
            app.Server.PreserveExecutionContext = true;
            using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
            var url = $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/totals";
            (await TableRowsPagingApiTests.GetAsync(client, url).ConfigureAwait(true)).Dispose();
            var texts = new List<string>();
            using (var counter = new SqlClientCommandCounter(new CommandTally(), command =>
                   {
                       if (Measuring.Value)
                       {
                           lock (texts)
                           {
                               texts.Add(((DbCommand)command).CommandText);
                           }
                       }

                       return Measuring.Value;
                   }))
            {
                Measuring.Value = true;
                (await TableRowsPagingApiTests.GetAsync(client, url).ConfigureAwait(true)).Dispose();
                Measuring.Value = false;
                counter.AssertObserved();
                output.WriteLine($"{rows} rows: {counter.Tally.Snapshot().Total} commands");
                output.WriteLine(counter.Tally.Snapshot().Format());
            }

            counts.Add(texts.Count);
            Assert.DoesNotContain(texts, t => t.Contains("CellStyle", StringComparison.Ordinal)
                || t.Contains("ConditionalFormatRule", StringComparison.Ordinal) || t.Contains("StyleDef", StringComparison.Ordinal)
                || t.Contains("PeriodAccessRuleDef", StringComparison.Ordinal)
                // The bindings of an approved month are its results (R4), read with the present ones; the rights of the sheet are not.
                // The table asks in its own command whether an approval of the year has late columns: the sums leave them out.
                || (t.Contains("ApprovalState", StringComparison.Ordinal) && !t.Contains("cfg.CalculationBinding", StringComparison.Ordinal)
                    && !IsLateColumnQuestion(t) && !IsListOfTables(t)));
            Assert.Single(texts, IsLateColumnQuestion);
        }

        Assert.Equal(counts[0], counts[1]);

        // The dearest table there is: every overlay at once, results of two owner periods (a plain table: 9, without the two
        // session reads counted here).
        Assert.InRange(counts[0], 1, 41);
    }

    private static bool IsLateColumnQuestion(string text)
        => text.Contains("[TableInstance]", StringComparison.Ordinal) && text.Contains("[ApprovedLateColumn]", StringComparison.Ordinal);

    /// <summary>The tables of the document, each with whether its month has an approved sheet: one command.</summary>
    private static bool IsListOfTables(string text)
        => text.Contains(" AS HasApprovedSheet", StringComparison.Ordinal);

    private static readonly AsyncLocal<bool> Measuring = new();

    internal sealed record Scenario(TestDocument Doc, Dictionary<string, string> Codes, int Matched);

    /// <summary>
    /// March document of a year-layout version: C1 (text), C2, C3 (owner: January, the anchor), M1..M12, <c>Calculated</c> CC11
    /// (November) and CM (March, chosen by the value of C2), a calculation row. Cells of January, March and November name
    /// their period: 1xxx, 3xxx, 11xxx; some are absent, some explicitly empty.
    /// </summary>
    internal static async Task<Scenario> ArrangeAsync(SqlServerFixture sql, int rowCount = Rows)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Mar, columnCount: 3, rowCount: rowCount, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);
        var codes = new Dictionary<string, string>(StringComparer.Ordinal);
        int versionId;
        await using (var db = builder.CreateContext())
        {
            var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var methodology = new Methodology(
                EcrCode.Create($"TT{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Totals parity" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
            db.MethodologyVersions.Add(version);
            foreach (var (name, month, match) in new[]
                     {
                         ("CC11", 11, "{}"),
                         ("CM", 3, $$"""{"{{doc.ColumnDefIds[0]}}":"pick"}"""),
                     })
            {
                var column = new ColumnDef(
                    doc.TableDefId, EcrCode.Create($"{name}_{doc.TableDefId}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = name }), 200 + month, CellDataType.Calculated);
                column.SetMonth(true, (byte)month);
                db.ColumnDefs.Add(column);
                await db.SaveChangesAsync().ConfigureAwait(false);
                codes[name] = column.Code;
                db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, column.Id, methodology.Id, $"OUT_{name}", match));
            }

            var template = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false);
            db.Entry(template).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = (2026 * 100) + m;
                var period = key == Mar
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Mar).ConfigureAwait(false)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            versionId = version.Id;
            foreach (var column in await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId).ToListAsync().ConfigureAwait(false))
            {
                codes.TryAdd(column.Code[..column.Code.IndexOf('_', StringComparison.Ordinal)], column.Code);
            }
        }

        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Jan)).ConfigureAwait(false);
        var november = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov)).ConfigureAwait(false);
        var matched = 0;
        await using (var db = builder.CreateContext())
        {
            var rowKeys = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == Mar && r.TableInstanceId == doc.TableInstanceId)
                .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(false);

            // Row 2 is a calculation row: its month cells are methodology numbers. Defaults: M3 on row 3, column M4, column M11.
            var defaults = JsonSerializer.Serialize(new Dictionary<string, string> { [codes["M3"]] = "0.25", [codes["M11"]] = "0.75" });
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE cfg.RowDef SET CalculationRole = {(byte)RowCalculationRole.Calculated}, IsReadOnly = 1 WHERE Id = {doc.RowDefIds[2]};
                UPDATE cfg.RowDef SET CellDefaultsJson = {defaults} WHERE Id = {doc.RowDefIds[3]};
                UPDATE cfg.ColumnDef SET IsHidden = 1 WHERE Id = {doc.MonthColumnDefIds[0]};
                UPDATE cfg.ColumnDef SET DefaultValue = N'1.5' WHERE Id IN ({doc.MonthColumnDefIds[3]}, {doc.MonthColumnDefIds[10]});
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, IsCalculated, IsEmpty)
                SELECT x.PeriodKey, x.RowId, x.ColumnId, x.TableDefId,
                       CASE WHEN x.NoValue = 1 OR x.DataType = 0 THEN NULL ELSE x.Num END,
                       CASE WHEN x.NoValue = 1 OR x.DataType <> 0 THEN NULL WHEN x.Ordinal % 3 = 0 THEN N'pick' ELSE N'other' END,
                       0, x.NoValue
                  FROM (SELECT r.PeriodKey, r.Id AS RowId, r.Ordinal, c.Id AS ColumnId, c.TableDefId, c.DataType,
                               (r.PeriodKey % 100) * 1000 + (r.Ordinal * 7 + c.Ordinal * 3) % 90 AS Num,
                               CASE WHEN c.DataType <> 0 AND (r.Ordinal + c.Ordinal) % 7 = 0 THEN 1 ELSE 0 END AS NoValue,
                               r.Ordinal + c.Ordinal * 2 AS Mix
                          FROM doc.TableRow AS r
                          JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
                          JOIN cfg.ColumnDef AS c ON c.TableDefId = ti.TableDefId AND c.DataType <> {(int)CellDataType.Calculated}
                         WHERE ti.DocumentId = {doc.DocumentId}) AS x
                 WHERE x.DataType = 0 OR x.Mix % 5 <> 0
                """).ConfigureAwait(false);

            var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
            foreach (var (period, instance, outputs) in new[]
                     {
                         (Mar, doc.TableInstanceId, new[] { ("OUT_CM", 500m, -1), ("OUT_CC11", 999m, -1), (codes["M3"], 33m, 2) }),
                         (Nov, november.TableInstanceId, new[] { ("OUT_CC11", 111m, -1), (codes["M11"], 77m, 2) }),
                     })
            {
                var run = new CalculationRun(doc.ProjectId, period, triggeredByUserId: null, Now);
                run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
                run.MakeCurrent();
                db.CalculationRuns.Add(run);
                await db.SaveChangesAsync().ConfigureAwait(false);
                foreach (var (code, value, onlyRow) in outputs)
                {
                    var keys = JsonSerializer.Serialize(onlyRow < 0 ? rowKeys : [rowKeys[onlyRow]]);
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO calc.CalculationResult
                            (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                        SELECT NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {versionId}, {period}, {doc.DocumentId},
                               CAST(j.value AS nvarchar(100)), {code}, {value}, {unit}, {instance}
                          FROM OPENJSON({keys}) AS j
                        """).ConfigureAwait(false);
                }
            }

            // The predicate of CM: C1 is 'pick' on every third row; the first of them is the calculation row.
            matched = (rowCount / 3) - 1;
        }

        return new Scenario(doc, codes, matched);
    }

    /// <summary>Document.View on the project, Deny on one column.</summary>
    internal static async Task<string> DenyAsync(SqlServerFixture sql, TestDocument doc, int columnDefId)
    {
        var (name, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var roleId = await db.RoleAssignments
            .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == name)).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.ResourceGrants.Add(new ResourceGrant(roleId, ResourceKind.Column, columnDefId, GrantLevel.Read, isDeny: true));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    /// <summary>Document.View on the project, role scope of periods <paramref name="from"/>..<paramref name="to"/>.</summary>
    internal static async Task<string> ScopedReaderAsync(SqlServerFixture sql, TestDocument doc, int from, int to)
    {
        var (name, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var userId = await db.Users.Where(u => u.UserName == name).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var assignment = await db.RoleAssignments.SingleAsync(a => a.UserId == userId).ConfigureAwait(false);
        assignment.SetScope(RoleAssignmentScope.Create([doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }
}
