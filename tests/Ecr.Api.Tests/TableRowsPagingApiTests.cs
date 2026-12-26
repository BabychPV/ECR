using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 1 (AC-U, AC-D): rows of a document table by grid position (<c>GET …/rows</c>) and by key
/// (<c>POST …/rows/by-keys</c>), the frame (<c>/compact?rows=0</c>) and the <c>rowsetToken</c>. Real host and SQL,
/// tables created here: 300 and 10 000 rows x 60 columns, every cell filled, monthly and yearly template.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableRowsPagingApiTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private readonly SqlServerFixture sql = database.Sql;
    private const string Password = "Rows-Paging-Api-2026!";

    /// <summary>
    /// The pages of one token, concatenated, are the whole table in grid order, each row once, and each row is exactly
    /// the row of the full slice: values, version, kind, label and every per-cell map, under a column Deny (masking).
    /// </summary>
    [Theory]
    [InlineData(300, false)]
    [InlineData(300, true)]
    [InlineData(10_000, false)]
    [InlineData(10_000, true)]
    public async Task Pages_of_one_token_are_the_full_slice_in_grid_order_with_the_same_masking(int rowCount, bool yearly)
    {
        var (doc, keys) = await SeedAsync(rowCount, yearly).ConfigureAwait(true);
        var (user, deniedCode) = await ReaderAsync(doc, denyColumn: true).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";

        using var frame = await GetAsync(client, $"{table}/compact?rows=0").ConfigureAwait(true);
        var f = frame.RootElement;
        Assert.Equal(0, f.GetProperty("rows").GetArrayLength());
        Assert.Equal(rowCount, f.GetProperty("totalRows").GetInt32());
        var token = f.GetProperty("rowsetToken").GetString()!;
        var visibleColumns = f.GetProperty("slice").GetProperty("columns").GetArrayLength();
        Assert.Equal(59, visibleColumns);
        var pageRows = f.GetProperty("paging").GetProperty("pageRows").GetInt32();
        Assert.Equal(6000 / visibleColumns, pageRows);

        var pages = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<string>();
        for (var from = 0; from < rowCount; from += pageRows)
        {
            using var page = await GetAsync(client, $"{table}/rows?from={from}&count={pageRows}&rowset={token}").ConfigureAwait(true);
            var p = page.RootElement;
            Assert.False(p.GetProperty("rowsetChanged").GetBoolean());
            Assert.Equal(token, p.GetProperty("rowsetToken").GetString());
            Assert.Equal((from, rowCount), (p.GetProperty("from").GetInt32(), p.GetProperty("totalRows").GetInt32()));
            Assert.Empty(p.GetProperty("page").GetProperty("slice").GetProperty("columns").EnumerateArray());
            Assert.DoesNotContain(deniedCode, p.GetRawText(), StringComparison.Ordinal);
            foreach (var (key, row) in Expand(p.GetProperty("page")))
            {
                order.Add(key);
                pages.Add(key, row);
            }
        }

        Assert.Equal(keys, order);
        using var full = await GetAsync(client, $"{table}/compact").ConfigureAwait(true);
        var whole = Expand(full.RootElement);
        Assert.Equal(keys, whole.Select(r => r.Key));
        Assert.All(whole, r => Assert.Equal(r.Value, pages[r.Key]));
    }

    /// <summary>
    /// The rule of the pages belongs to no template: two templates in one host, the same settings. The size of a page follows the columns
    /// the reader sees, the pages together are the full slice in grid order, and the totals add the ordinary rows of that slice.
    /// </summary>
    /// <remarks>
    /// Mutation: <c>DocumentPagingOptions.For</c> takes 50 columns for a table with fewer - the page of the second template is 20 rows
    /// instead of 75, while every test of the first template (59 columns) stays green.
    /// </remarks>
    [Fact]
    public async Task A_second_template_is_paged_by_the_same_rule()
    {
        var (first, firstKeys) = await SeedAsync(60, yearly: false).ConfigureAwait(true);
        var (second, secondKeys) = await SeedSecondTemplateAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { ["Documents:Paging:CellBudget"] = "600" },
        };

        // 59 visible columns: 600 / 59 is below the smallest page (20); 8 visible columns: 600 / 8.
        foreach (var (doc, keys, pageRows) in new[] { (first, firstKeys, 20), (second, secondKeys, 75) })
        {
            var (user, deniedCode) = await ReaderAsync(doc, denyColumn: true).ConfigureAwait(true);
            using var client = await SignInAsync(app, user).ConfigureAwait(true);
            var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
            using var frame = await GetAsync(client, $"{table}/compact?rows=0").ConfigureAwait(true);
            var f = frame.RootElement;
            Assert.Equal((keys.Count, pageRows), (f.GetProperty("totalRows").GetInt32(), f.GetProperty("paging").GetProperty("pageRows").GetInt32()));
            var token = f.GetProperty("rowsetToken").GetString()!;

            var paged = new List<KeyValuePair<string, string>>();
            for (var from = 0; from < keys.Count; from += pageRows)
            {
                using var page = await GetAsync(client, $"{table}/rows?from={from}&count={pageRows}&rowset={token}").ConfigureAwait(true);
                Assert.False(page.RootElement.GetProperty("rowsetChanged").GetBoolean());
                Assert.DoesNotContain(deniedCode, page.RootElement.GetRawText(), StringComparison.Ordinal);
                paged.AddRange(Expand(page.RootElement.GetProperty("page")));
            }

            using var full = await GetAsync(client, $"{table}/compact").ConfigureAwait(true);
            Assert.Equal(keys, paged.Select(r => r.Key));
            Assert.Equal(Expand(full.RootElement), paged);

            var ordinary = full.RootElement.GetProperty("rows").EnumerateArray()
                .Where(r => TableQueryEngine.IsDataRow(r.GetProperty("t").GetString()!))
                .Select(r => r.GetProperty("k").GetString()!).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(doc == second ? keys.Count - 2 : keys.Count, ordinary.Count);
            using var totals = await GetAsync(client, $"{table}/totals").ConfigureAwait(true);
            Assert.Equal(
                ExpectedTotals(full.RootElement, ordinary).OrderBy(e => e.Key, StringComparer.Ordinal),
                TotalsOf(totals.RootElement).OrderBy(e => e.Key, StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// AC-D: a row deleted between two pages. The page fetched with the old token says <c>rowsetChanged</c> and is of
    /// the CURRENT order (glued to the old page it would lose a row); the pages of the new token are every live row
    /// exactly once. The token is a function of the row order: restoring the row gives the old token back.
    /// </summary>
    [Fact]
    public async Task A_rowset_change_between_pages_is_flagged_and_no_row_is_lost_or_duplicated()
    {
        var (doc, keys) = await SeedAsync(300, yearly: false).ConfigureAwait(true);
        var (user, _) = await ReaderAsync(doc, denyColumn: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { ["Documents:Paging:CellBudget"] = "6000", ["Documents:Paging:MaxRows"] = "150" },
        };
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        using var frame = await GetAsync(client, $"{table}/compact?rows=0").ConfigureAwait(true);
        var t0 = frame.RootElement.GetProperty("rowsetToken").GetString()!;
        Assert.Equal(150, frame.RootElement.GetProperty("paging").GetProperty("maxRows").GetInt32());

        using var first = await GetAsync(client, $"{table}/rows?from=0&count=100&rowset={t0}").ConfigureAwait(true);
        await SetDeletedAsync(doc, keys[10], deleted: true).ConfigureAwait(true);
        using var second = await GetAsync(client, $"{table}/rows?from=100&count=100&rowset={t0}").ConfigureAwait(true);
        var s = second.RootElement;
        Assert.True(s.GetProperty("rowsetChanged").GetBoolean());
        Assert.Equal(299, s.GetProperty("totalRows").GetInt32());
        var t1 = s.GetProperty("rowsetToken").GetString()!;
        Assert.NotEqual(t0, t1);
        Assert.DoesNotContain(keys[100], Expand(first.RootElement.GetProperty("page")).Concat(Expand(s.GetProperty("page"))).Select(r => r.Key));

        var live = new List<string>();
        for (var from = 0; from < 299; from += 100)
        {
            using var page = await GetAsync(client, $"{table}/rows?from={from}&count=100&rowset={t1}").ConfigureAwait(true);
            Assert.False(page.RootElement.GetProperty("rowsetChanged").GetBoolean());
            live.AddRange(Expand(page.RootElement.GetProperty("page")).Select(r => r.Key));
        }

        Assert.Equal(keys.Where((_, i) => i != 10), live);

        await SetDeletedAsync(doc, keys[10], deleted: false).ConfigureAwait(true);
        using var byKeys = await PostAsync(client, $"{table}/rows/by-keys", new { rowKeys = new[] { keys[250], keys[5], "missing", keys[120] }, rowset = t0 }).ConfigureAwait(true);
        var b = byKeys.RootElement;
        Assert.False(b.GetProperty("rowsetChanged").GetBoolean());
        Assert.False(b.TryGetProperty("from", out _));
        Assert.Equal([keys[5], keys[120], keys[250]], Expand(b.GetProperty("page")).Select(r => r.Key));

        // One key: the place of the row too, so that a jump to a row not loaded yet knows where to go; a row that is gone has none.
        using var one = await PostAsync(client, $"{table}/rows/by-keys", new { rowKeys = new[] { keys[250] } }).ConfigureAwait(true);
        Assert.Equal(250, one.RootElement.GetProperty("from").GetInt32());
        using var gone = await PostAsync(client, $"{table}/rows/by-keys", new { rowKeys = Enumerable.Repeat("missing", 1) }).ConfigureAwait(true);
        Assert.False(gone.RootElement.TryGetProperty("from", out _));

        foreach (var bad in new[] { "from=0&count=0", "from=0&count=151", "from=-1&count=10" })
        {
            using var response = await client.GetAsync(new Uri($"{table}/rows?{bad}", UriKind.Relative)).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        }
    }

    /// <summary>
    /// doc-server-paging §4 (R5): <c>GET …/totals</c> over 2 500 rows (two server chunks) equals the sum of the full slice
    /// the user sees (Deny column absent), and its <c>watermark</c> decides whether an own edit is inside: an edit made
    /// after totals A has a version above A's watermark (the client adds its delta), and the next totals contain it with a
    /// watermark at or above its version (the client drops the delta) - counted exactly once.
    /// </summary>
    /// <remarks>
    /// Two ways of summing, one result: in SQL, and through the slice pipeline (a row default sends the table there). Both see
    /// absent cells, explicitly empty cells, a column default, text that is a number and text that is not.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Totals_equal_the_masked_slice_and_the_watermark_counts_an_own_edit_exactly_once(bool pipeline)
    {
        var (doc, keys) = await SeedAsync(2500, yearly: false).ConfigureAwait(true);
        var codes = await CodesAsync(sql, doc).ConfigureAwait(true);
        await MakeUnevenAsync(doc).ConfigureAwait(true);
        if (pipeline)
        {
            await SetRowDefaultAsync(sql, doc, rowIndex: 1, codes[doc.ColumnDefIds[4]], "9.25").ConfigureAwait(true);
        }

        var (user, deniedCode) = await ReaderAsync(doc, denyColumn: true).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";

        using var full = await GetAsync(client, $"{table}/compact").ConfigureAwait(true);
        var expected = ExpectedTotals(full.RootElement);

        // The defaults and the uneven cells really took part.
        Assert.Equal(2499, expected[codes[doc.ColumnDefIds[4]]].Count); // the absent cell has the default, the one left empty has not
        Assert.Equal(2499, expected[codes[doc.ColumnDefIds[5]]].Count);
        using var before = await GetAsync(client, $"{table}/totals").ConfigureAwait(true);
        var a = before.RootElement;
        Assert.Equal(2500, a.GetProperty("totalRows").GetInt32());
        Assert.DoesNotContain(deniedCode, a.GetRawText(), StringComparison.Ordinal);
        var totals = TotalsOf(a);
        Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal), totals.OrderBy(e => e.Key, StringComparer.Ordinal));

        // Own edit of C2 in row 8 (+1000): value and row version change in one transaction, as a PATCH does.
        var c2 = await CodeOfAsync(doc.ColumnDefIds[1]).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                BEGIN TRAN;
                UPDATE doc.CellValue SET ValueNumeric = ValueNumeric + 1000 WHERE PeriodKey = {doc.PeriodKey.Value} AND TableRowId = {doc.RowIds[7]} AND ColumnDefId = {doc.ColumnDefIds[1]};
                UPDATE doc.TableRow SET Ordinal = Ordinal WHERE PeriodKey = {doc.PeriodKey.Value} AND Id = {doc.RowIds[7]};
                COMMIT;
                """).ConfigureAwait(true);
        }

        using var edited = await PostAsync(client, $"{table}/rows/by-keys", new { rowKeys = new[] { keys[7] } }).ConfigureAwait(true);
        var editVersion = edited.RootElement.GetProperty("page").GetProperty("rows")[0].GetProperty("v").GetString();
        using var after = await GetAsync(client, $"{table}/totals").ConfigureAwait(true);
        var b = after.RootElement;
        static ulong order(string? v) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(Convert.FromBase64String(v!));
        Assert.True(order(editVersion) > order(a.GetProperty("watermark").GetString()), "the edit is newer than totals A: the client adds it");
        Assert.True(order(editVersion) <= order(b.GetProperty("watermark").GetString()), "totals B contain the edit: the client drops it");
        Assert.Equal(totals[c2].Item1 + 1000, Dec(b.GetProperty("columns").GetProperty(c2).GetProperty("sum")));
        Assert.Equal(totals[c2].Item2, b.GetProperty("columns").GetProperty(c2).GetProperty("count").GetInt32());
    }

    /// <summary>Rows of a compact slice or page as row key to a canonical text of the row and every per-cell map entry of it.</summary>
    internal static List<KeyValuePair<string, string>> Expand(JsonElement compact)
    {
        var columns = compact.GetProperty("cellColumns").EnumerateArray().Select(c => c.GetString()!).ToList();
        var rows = compact.GetProperty("rows").EnumerateArray().ToList();
        var text = rows.Select(_ => new SortedSet<string>(StringComparer.Ordinal)).ToList();
        for (var r = 0; r < rows.Count; r++)
        {
            foreach (var field in rows[r].EnumerateObject().Where(f => f.Name != "c"))
            {
                text[r].Add($"{field.Name}={field.Value.GetRawText()}");
            }

            var cells = rows[r].GetProperty("c").EnumerateArray().ToList();
            for (var i = 0; i < cells.Count; i += 2)
            {
                text[r].Add($"cell.{columns[cells[i].GetInt32()]}={cells[i + 1].GetRawText()}");
            }
        }

        foreach (var map in new[] { "permissions", "formats" })
        {
            if (compact.TryGetProperty(map, out var grouped))
            {
                var values = grouped.GetProperty("values").EnumerateArray().Select(v => v.GetRawText()).ToList();
                foreach (var g in grouped.GetProperty("groups").EnumerateArray())
                {
                    foreach (var r in g.GetProperty("r").EnumerateArray())
                    {
                        text[r.GetInt32()].Add($"{map}.{columns[g.GetProperty("c").GetInt32()]}={values[g.GetProperty("v").GetInt32()]}");
                    }
                }
            }
        }

        var index = rows.Select((row, i) => (Key: row.GetProperty("k").GetString()!, i)).ToDictionary(x => x.Key, x => x.i, StringComparer.Ordinal);
        foreach (var map in compact.GetProperty("slice").EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Object))
        {
            foreach (var entry in map.Value.EnumerateObject())
            {
                var colon = entry.Name.LastIndexOf(':');
                if (colon > 0 && index.TryGetValue(entry.Name[..colon], out var at))
                {
                    text[at].Add($"{map.Name}.{entry.Name[(colon + 1)..]}={entry.Value.GetRawText()}");
                }
            }
        }

        return [.. rows.Select((row, i) => KeyValuePair.Create(row.GetProperty("k").GetString()!, string.Join('|', text[i])))];
    }

    /// <summary>
    /// A document with one table of <paramref name="rowCount"/> rows x 60 columns, every cell filled. Yearly: the version
    /// layout is <c>YearWithMonthColumns</c> and the table has 48 columns plus 12 month columns.
    /// </summary>
    /// <returns>The document and its row keys in grid order (RowDef ordinal, then row id).</returns>
    internal static async Task<(TestDocument Doc, List<string> Keys)> SeedAsync(SqlServerFixture sql, int rowCount, bool yearly)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = yearly
            ? await builder.BuildAsync(202601, columnCount: 48, rowCount: rowCount, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false)
            : await builder.BuildAsync(202601, columnCount: 60, rowCount: rowCount).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        if (yearly)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {doc.TemplateVersionId}").ConfigureAwait(false);
        }

        await FillAsync(db, doc).ConfigureAwait(false);
        var keys = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.TableInstanceId == doc.TableInstanceId)
            .OrderBy(r => r.Ordinal).ThenBy(r => r.Id).Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(false);
        return (doc, keys);
    }

    /// <summary>A value in every cell of the table of the document.</summary>
    private static Task<int> FillAsync(EcrDbContext db, TestDocument doc)
        => db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString)
            SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId,
                   CASE WHEN c.DataType = 0 THEN NULL ELSE CAST((r.Ordinal * 37 + c.Ordinal * 11) % 10000 AS decimal(18, 4)) / 7 END,
                   CASE WHEN c.DataType = 0 THEN CONCAT(N'item ', (r.Ordinal * 13) % 500) ELSE NULL END
              FROM doc.TableRow AS r CROSS JOIN cfg.ColumnDef AS c
             WHERE r.PeriodKey = @pk AND r.TableInstanceId = @instance AND c.TableDefId = @tableDef;
            """,
            new SqlParameter("@pk", doc.PeriodKey.Value),
            new SqlParameter("@instance", doc.TableInstanceId),
            new SqlParameter("@tableDef", doc.TableDefId));

    /// <summary>
    /// A second template, as unlike the first one as a template can be: 9 columns, another month, rows of the template with a group and
    /// a balance, in an order that is not the one they were made in, and 140 rows added by people after them.
    /// </summary>
    /// <returns>The document and its row keys in grid order.</returns>
    private async Task<(TestDocument Doc, List<string> Keys)> SeedSecondTemplateAsync()
    {
        const int ofTemplate = 12, added = 140;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202607, columnCount: 9, rowCount: ofTemplate, rowMode: TableRowMode.Mixed).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE cfg.RowDef SET Ordinal = {ofTemplate + 1} - Ordinal WHERE TableDefId = {doc.TableDefId};
            UPDATE cfg.RowDef SET RowKind = {(byte)RowKind.Group} WHERE Id = {doc.RowDefIds[ofTemplate - 1]};
            UPDATE cfg.RowDef SET RowKind = {(byte)RowKind.Balance} WHERE Id = {doc.RowDefIds[0]};
            """).ConfigureAwait(false);
        var firstId = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableRowSeq", added, CancellationToken.None).ConfigureAwait(false);
        var addedKeys = Enumerable.Range(1, added).Select(i => $"P{i:000}").ToList();
        for (var i = 0; i < added; i++)
        {
            db.TableRows.Add(new TableRow(
                doc.PeriodKey, firstId + i, doc.TableInstanceId, RowKey.Create(addedKeys[i]), ofTemplate + 1 + i, DateTime.UtcNow));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await FillAsync(db, doc).ConfigureAwait(false);
        var templateKeys = await db.RowDefs.AsNoTracking().Where(r => r.TableDefId == doc.TableDefId)
            .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(false);
        return (doc, [.. templateKeys, .. addedKeys]);
    }

    /// <summary>A user with Document.View and Read on the project; with <paramref name="denyColumn"/>, Deny on column 3.</summary>
    /// <returns>User name and the code of the denied column (empty without a Deny).</returns>
    internal static async Task<(string User, string DeniedCode)> ReaderAsync(SqlServerFixture sql, TestDocument doc, bool denyColumn)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var role = new Role(
            EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Rows paging" }));
        var name = $"pg_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Roles.Add(role);
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Read));
        if (denyColumn)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Column, doc.ColumnDefIds[2], GrantLevel.Read, isDeny: true));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        await db.SaveChangesAsync().ConfigureAwait(false);
        var code = denyColumn
            ? await db.ColumnDefs.AsNoTracking().Where(c => c.Id == doc.ColumnDefIds[2]).Select(c => c.Code).SingleAsync().ConfigureAwait(false)
            : string.Empty;
        return (name, '"' + code + '"');
    }

    /// <summary>Column codes of the table by <c>ColumnDefId</c>.</summary>
    internal static async Task<Dictionary<int, string>> CodesAsync(SqlServerFixture sql, TestDocument doc)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId)
            .ToDictionaryAsync(c => c.Id, c => c.Code).ConfigureAwait(false);
    }

    /// <summary>A row default (B175) on one template row; call before the host reads the template.</summary>
    internal static async Task SetRowDefaultAsync(SqlServerFixture sql, TestDocument doc, int rowIndex, string columnCode, string value)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var json = JsonSerializer.Serialize(new Dictionary<string, string> { [columnCode] = value });
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.RowDef SET CellDefaultsJson = {json} WHERE Id = {doc.RowDefIds[rowIndex]}").ConfigureAwait(false));
    }

    internal static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Sign-in {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    internal static async Task<JsonDocument> GetAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {url}: {response.StatusCode}: {body[..Math.Min(body.Length, 1000)]}");
        return JsonDocument.Parse(body);
    }

    private static async Task<JsonDocument> PostAsync(HttpClient client, string url, object payload)
    {
        using var response = await client.PostAsJsonAsync(new Uri(url, UriKind.Relative), payload).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"POST {url}: {response.StatusCode}: {body[..Math.Min(body.Length, 1000)]}");
        return JsonDocument.Parse(body);
    }

    private Task<(TestDocument Doc, List<string> Keys)> SeedAsync(int rowCount, bool yearly) => SeedAsync(sql, rowCount, yearly);

    private Task<(string User, string DeniedCode)> ReaderAsync(TestDocument doc, bool denyColumn) => ReaderAsync(sql, doc, denyColumn);

    /// <summary>The totals row the client would count over a full compact slice (gridTotals.ts).</summary>
    internal static Dictionary<string, (decimal Sum, int Count)> ExpectedTotals(
        JsonElement compact, IReadOnlySet<string>? only = null)
    {
        var described = compact.GetProperty("slice").GetProperty("columns").EnumerateArray().ToList();
        var summed = described
            .Where(c => c.GetProperty("dataType").GetString() is "Decimal" or "Int" or "Formula" or "Calculated")
            .Select(c => c.GetProperty("code").GetString()!).ToHashSet(StringComparer.Ordinal);
        var defaults = described.ToDictionary(c => c.GetProperty("code").GetString()!, c => Text(c, "defaultValue"), StringComparer.Ordinal);
        var columns = compact.GetProperty("cellColumns").EnumerateArray().Select(c => c.GetString()!).ToList();
        var totals = new Dictionary<string, (decimal Sum, int Count)>(StringComparer.Ordinal);
        foreach (var row in compact.GetProperty("rows").EnumerateArray()
                     .Where(r => only is null || only.Contains(r.GetProperty("k").GetString()!)))
        {
            // Cell, else row default, else column default; only numbers are addends. A cell left empty on purpose (null) has no default (D-491).
            var cells = row.GetProperty("c").EnumerateArray().ToList();
            var own = Enumerable.Range(0, cells.Count / 2)
                .ToDictionary(i => columns[cells[i * 2].GetInt32()], i => cells[(i * 2) + 1].ValueKind == JsonValueKind.Null ? null : cells[(i * 2) + 1].ToString());
            foreach (var code in summed)
            {
                var value = own.TryGetValue(code, out var stored)
                    ? stored
                    : (row.TryGetProperty("d", out var d) ? Text(d, code) : null) ?? defaults[code];
                if (decimal.TryParse(value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var addend))
                {
                    var (sum, count) = totals.GetValueOrDefault(code);
                    totals[code] = (sum + addend, count + 1);
                }
            }
        }

        return totals;
    }

    /// <summary>Columns of a <c>GET …/totals</c> response.</summary>
    internal static Dictionary<string, (decimal Sum, int Count)> TotalsOf(JsonElement response, string name = "columns")
        => response.GetProperty(name).EnumerateObject()
            .ToDictionary(c => c.Name, c => (Dec(c.Value.GetProperty("sum")), c.Value.GetProperty("count").GetInt32()), StringComparer.Ordinal);

    private static string? Text(JsonElement owner, string name)
        => owner.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    /// <summary>
    /// Column 5 gets a default, one absent and one explicitly empty cell; column 6 one text that is a number and one that is not.
    /// </summary>
    private async Task MakeUnevenAsync(TestDocument doc)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (p, c5, c6) = (doc.PeriodKey.Value, doc.ColumnDefIds[4], doc.ColumnDefIds[5]);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE cfg.ColumnDef SET DefaultValue = N'3.5' WHERE Id = {c5};
            DELETE doc.CellValue WHERE PeriodKey = {p} AND ColumnDefId = {c5} AND TableRowId = {doc.RowIds[1]};
            UPDATE doc.CellValue SET ValueNumeric = NULL, IsEmpty = 1 WHERE PeriodKey = {p} AND ColumnDefId = {c5} AND TableRowId = {doc.RowIds[2]};
            UPDATE doc.CellValue SET ValueNumeric = NULL, ValueString = N'12.5' WHERE PeriodKey = {p} AND ColumnDefId = {c6} AND TableRowId = {doc.RowIds[3]};
            UPDATE doc.CellValue SET ValueNumeric = NULL, ValueString = N'n/a' WHERE PeriodKey = {p} AND ColumnDefId = {c6} AND TableRowId = {doc.RowIds[4]};
            """).ConfigureAwait(false);
    }

    internal static decimal Dec(JsonElement e) => e.ValueKind == JsonValueKind.Number
        ? e.GetDecimal()
        : decimal.Parse(e.GetString()!, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture);

    private async Task<string> CodeOfAsync(int columnDefId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.ColumnDefs.AsNoTracking().Where(c => c.Id == columnDefId).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
    }

    private async Task SetDeletedAsync(TestDocument doc, string rowKey, bool deleted)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.TableRow SET IsDeleted = {deleted} WHERE PeriodKey = {doc.PeriodKey.Value} AND TableInstanceId = {doc.TableInstanceId} AND RowKey = {rowKey}").ConfigureAwait(false);
    }
}

/// <summary>Own database of a paging test class (10 000-row tables do not fit the shared one), dropped at the end.</summary>
public sealed class PagingDatabase : IAsyncLifetime
{
    /// <summary>The database.</summary>
    public SqlServerFixture Sql { get; } = SqlServerFixture.WithOwnDatabase("_paging");

    /// <inheritdoc />
    public Task InitializeAsync() => Sql.InitializeAsync();

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        await Sql.DisposeAsync().ConfigureAwait(false);
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(Sql.ConnectionString) { InitialCatalog = "master", Pooling = false };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"IF DB_ID(N'{Sql.DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{Sql.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Sql.DatabaseName}]; END";
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}
